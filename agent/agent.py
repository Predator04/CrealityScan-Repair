"""LLM agent that drives scan repair.

The agent loops: analyze the mesh -> ask the LLM (or fall back to rules) for a
repair plan -> execute -> re-analyze, until the mesh is clean or iterations run
out. The LLM never does geometry itself; it only picks which tools (repair ops)
to run and with what parameters.

Provider-agnostic: any OpenAI-compatible chat API (DeepSeek, GLM/Z.ai, local
Ollama, OpenAI). Configured via env vars:
    LLM_API_KEY   (required; also falls back to DEEPSEEK_API_KEY)
    LLM_BASE_URL  (default https://api.deepseek.com/v1)
    LLM_MODEL     (default deepseek-chat)
"""
from __future__ import annotations

import json
import os

import requests

from repair import analyze, repair

TOOL_DESCRIPTIONS = {
    "fill_holes": "close boundary holes. value: -1 = all holes, or max perimeter edge count to cap hole size",
    "smooth": "taubin smoothing iterations to reduce noise. value 0-10, higher = smoother",
    "decimate_target": "reduce mesh to this many faces (0 = keep as-is). use if the scan is too dense",
    "fix_normals": "re-orient face normals consistently. true/false",
    "remove_degenerate": "drop zero-area and non-manifold faces. true/false",
    "remove_duplicates": "merge duplicate vertices/triangles. true/false",
}


def _llm(messages: list[dict], api_key: str, base_url: str, model: str, temperature: float = 0.2) -> str:
    url = base_url.rstrip("/")
    if "anthropic" in url or "claude" in model.lower():
        # Anthropic Messages API (system prompt separated)
        system = "\n".join(m["content"] for m in messages if m["role"] == "system")
        msgs = [m for m in messages if m["role"] in ("user", "assistant")]
        body = {"model": model, "max_tokens": 1024, "messages": msgs}
        if system:
            body["system"] = system
        resp = requests.post(
            url + "/messages",
            headers={"x-api-key": api_key, "anthropic-version": "2023-06-01", "content-type": "application/json"},
            json=body, timeout=60,
        )
        resp.raise_for_status()
        return resp.json()["content"][0]["text"]
    # OpenAI-compatible (DeepSeek, GLM/Z.ai, OpenAI, Ollama)
    resp = requests.post(
        url + "/chat/completions",
        headers={"Authorization": f"Bearer {api_key}", "Content-Type": "application/json"},
        json={"model": model, "messages": messages, "temperature": temperature},
        timeout=60,
    )
    resp.raise_for_status()
    return resp.json()["choices"][0]["message"]["content"]


def _load_config() -> dict:
    cfg_path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "config.json")
    try:
        with open(cfg_path) as f:
            return json.load(f)
    except Exception:
        return {"providers": {}, "default_provider": "deepseek"}


def _llm_config(override: dict | None = None) -> tuple[str, str, str] | None:
    """Resolve (api_key, base_url, model). Priority: per-request override > env > config.json."""
    cfg = _load_config()
    override = override or {}
    provider = override.get("provider") or os.environ.get("LLM_PROVIDER") or cfg.get("default_provider", "deepseek")
    p = cfg.get("providers", {}).get(provider, {})
    base = override.get("base_url") or os.environ.get("LLM_BASE_URL") or p.get("base_url", "https://api.deepseek.com/v1")
    model = override.get("model") or os.environ.get("LLM_MODEL") or p.get("model", "deepseek-chat")
    key_env = p.get("key_env", "")
    key = (
        override.get("api_key")
        or os.environ.get("LLM_API_KEY")
        or (os.environ.get(key_env) if key_env else "")
        or os.environ.get("DEEPSEEK_API_KEY")
        or ""
    )
    if not key and p.get("key_env"):
        return None  # this provider requires a key and it's missing (e.g. ollama has none)
    return key, base, model


def _plan_with_llm(report: dict, history: list[dict], cfg, instruction: str | None = None) -> dict:
    key, base, model = cfg
    system = (
        "You repair 3D scans. Given a mesh quality report and a list of tools, "
        "output ONE JSON object: {\"ops\": {...}, \"done\": bool}. "
        "Choose ops to fix the reported problems. Only use tools that help. "
        "If the mesh is already clean (watertight, no holes, no degenerate faces), "
        "return {\"ops\": {}, \"done\": true}. "
        f"Available tools: {json.dumps(TOOL_DESCRIPTIONS)}. "
        "Reply with JSON only."
    )
    if instruction:
        system += f"\nThe user also asked: \"{instruction}\". Honor that first — map it to the available tools."
    msgs = [{"role": "system", "content": system}]
    msgs += history
    msgs.append({"role": "user", "content": json.dumps(report)})
    text = _llm(msgs, key, base, model)
    # strip markdown fences if present
    text = text.strip()
    if text.startswith("```"):
        text = text.strip("`")
        if text.startswith("json"):
            text = text[4:]
    try:
        plan = json.loads(text)
    except json.JSONDecodeError:
        # best-effort: find the first {...} block
        s, e = text.find("{"), text.rfind("}")
        try:
            plan = json.loads(text[s:e + 1]) if s >= 0 and e > s else {"ops": {}, "done": False}
        except Exception:
            plan = {"ops": {}, "done": False}
    if not isinstance(plan, dict):
        plan = {"ops": {}, "done": False}
    if not isinstance(plan.get("ops"), dict):
        plan["ops"] = {}
    plan.setdefault("done", False)
    return plan


def _default_plan(report: dict) -> dict:
    """Deterministic fallback when no LLM is configured. Terminates once clean."""
    ops: dict = {}
    if report.get("holes", 0) > 0 or report.get("boundary_edges", 0) > 0:
        ops["fill_holes"] = -1
    if report.get("degenerate_faces", 0) > 0 or report.get("non_manifold_edges", 0) > 0:
        ops["remove_degenerate"] = True
    if not report.get("watertight"):
        ops["fix_normals"] = True
    if report.get("faces", 0) > 2_000_000:
        ops["decimate_target"] = 2_000_000
    if "fill_holes" in ops:
        ops["smooth"] = 2  # blend the filled patches
    if ops:
        ops["remove_duplicates"] = True  # scans always carry duplicated vertices; merge them
        return {"ops": ops, "done": False}
    return {"ops": {}, "done": True}


def agent_repair(path: str, max_iterations: int = 4, out_dir: str | None = None, llm_override: dict | None = None, instruction: str | None = None) -> dict:
    """Run the repair agent loop. Returns a result dict with the final path + report + log."""
    cfg = _llm_config(llm_override)
    history: list[dict] = []
    log: list[dict] = []
    current = path
    prev_out: str | None = None

    for i in range(max_iterations):
        report = analyze(current).to_dict()
        if cfg:
            plan = _plan_with_llm(report, history, cfg, instruction)
        else:
            plan = _default_plan(report)

        ops = plan.get("ops", {})
        if ops:
            ops = dict(ops)
            ops.setdefault("remove_duplicates", True)  # scans carry dup vertices; merge them
        log.append({"iteration": i, "before": report, "plan": plan})

        if plan.get("done") or not ops:
            log.append({"iteration": i, "result": "done"})
            break

        out, after = repair(current, ops)
        log[-1]["after"] = after.to_dict()
        # bail early if the repair didn't change anything (avoids wasted iterations)
        if (after.vertices == report.get("vertices")
                and after.faces == report.get("faces")
                and after.holes == report.get("holes")
                and after.boundary_edges == report.get("boundary_edges")
                and after.degenerate_faces == report.get("degenerate_faces")
                and after.non_manifold_edges == report.get("non_manifold_edges")):
            try:
                os.remove(out)  # orphaned duplicate of current
            except OSError:
                pass
            log.append({"iteration": i, "result": "no_progress"})
            break
        # superseded intermediate — clean it up
        if prev_out:
            try:
                os.remove(prev_out)
            except OSError:
                pass
        prev_out = out
        history.append({"role": "assistant", "content": json.dumps(plan)})
        history.append({"role": "user", "content": json.dumps({"after": after.to_dict()})})
        current = out

    final = analyze(current)
    final_path = current
    if final_path == path:
        # nothing was applied — copy to a fresh file so the server can stream and
        # clean it without colliding with the upload's own lifecycle.
        import shutil
        final_path = path + "_clean.ply"
        shutil.copy(path, final_path)
    return {
        "final_path": final_path,
        "final_report": final.to_dict(),
        "iterations": len(log),
        "llm": bool(cfg),
        "log": log,
    }


def apply_preset(path: str, preset_name: str, llm_override: dict | None = None) -> dict:
    """Apply a named preset (print/render/cad) in a single pass. Falls back to the agent if unknown."""
    cfg = _load_config()
    preset = cfg.get("presets", {}).get(preset_name)
    if not preset:
        return agent_repair(path, llm_override=llm_override)
    ops = dict(preset.get("ops", {}))
    if preset.get("orient"):
        ops["orient"] = True
    out, report = repair(path, ops)
    return {
        "final_path": out,
        "final_report": report.to_dict(),
        "preset": preset_name,
        "label": preset.get("label", preset_name),
    }


def quality_report(path: str, instruction: str | None = None, llm_override: dict | None = None) -> dict:
    """Human-readable quality report (rules-based; LLM narrative if a provider is configured)."""
    r = analyze(path).to_dict()
    issues = []
    if not r.get("watertight"):
        issues.append(f"not watertight — {r.get('holes', 0)} hole(s), {r.get('boundary_edges', 0)} boundary edges")
    if r.get("non_manifold_edges", 0) > 0:
        issues.append(f"{r['non_manifold_edges']} non-manifold edges")
    if r.get("degenerate_faces", 0) > 0:
        issues.append(f"{r['degenerate_faces']} degenerate faces")
    if r.get("faces", 0) > 2_000_000:
        issues.append(f"very dense — {r['faces']} faces")
    summary = {
        "vertices": r.get("vertices"), "faces": r.get("faces"),
        "watertight": r.get("watertight"), "holes": r.get("holes"),
        "non_manifold_edges": r.get("non_manifold_edges"),
        "degenerate_faces": r.get("degenerate_faces"),
        "issues": issues,
        "verdict": "clean" if not issues else f"{len(issues)} issue(s) found",
    }
    cfg = _llm_config(llm_override)
    if cfg and (issues or instruction):
        try:
            prompt = f"Mesh report: {json.dumps(summary)}"
            if instruction:
                prompt += f"\nUser asked: {instruction}"
            prompt += "\nIn 2-3 plain sentences, say what's wrong and what you'd fix."
            summary["llm_report"] = _llm([{"role": "user", "content": prompt}], *cfg)
        except Exception:
            pass
    return summary


if __name__ == "__main__":
    import sys
    if len(sys.argv) < 2:
        print("usage: agent.py <mesh.ply|obj|stl>")
        sys.exit(1)
    res = agent_repair(sys.argv[1])
    print(json.dumps({"final_path": res["final_path"], "final_report": res["final_report"], "iterations": res["iterations"], "llm": res["llm"]}, indent=2))
