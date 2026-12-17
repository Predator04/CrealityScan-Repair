"""HTTP service for the CrealityScan AI-repair agent.

Endpoints:
    GET  /version       version info
    GET  /ping          liveness (+ version)
    GET  /health        liveness
    POST /analyze       upload a mesh -> quality report JSON
    POST /repair        upload a mesh + ops -> repaired mesh file back
    POST /agent-repair  upload a mesh -> LLM agent loop -> repaired mesh + report
"""
import json
import os
import subprocess
import traceback
import tempfile

from flask import Flask, jsonify, request, send_file, after_this_request

from repair import analyze, repair
from agent import agent_repair, apply_preset, quality_report, _default_plan

VERSION = "0.2.1"
FEATURES = ["analyze", "repair", "report", "presets", "agent-repair"]

app = Flask(__name__)
app.config["MAX_CONTENT_LENGTH"] = 2 * 1024 * 1024 * 1024  # 2 GB


def _git_hash() -> str:
    try:
        return subprocess.check_output(["git", "rev-parse", "--short", "HEAD"], stderr=subprocess.DEVNULL).decode().strip()
    except Exception:
        return "dev"


# ---- error handlers (registered immediately after app creation) ----
@app.errorhandler(400)
def _e400(e):
    return jsonify({"error": "bad request", "detail": str(e)}), 400


@app.errorhandler(404)
def _e404(e):
    return jsonify({"error": "not found"}), 404


@app.errorhandler(405)
def _e405(e):
    return jsonify({"error": "method not allowed"}), 405


@app.errorhandler(413)
def _e413(e):
    return jsonify({"error": "file too large"}), 413


@app.errorhandler(500)
def _e500(e):
    return jsonify({"error": "internal error"}), 500


@app.errorhandler(ValueError)
def _evalue(e):
    return jsonify({"error": "bad request", "detail": str(e)}), 400


@app.errorhandler(Exception)
def _eall(e):
    traceback.print_exc()
    return jsonify({"error": "internal error", "detail": str(e)}), 500


@app.get("/version")
def version():
    return jsonify({
        "version": VERSION,
        "commit": _git_hash(),
        "build_date": os.environ.get("BUILD_DATE", ""),
        "features": FEATURES,
    })


@app.get("/ping")
def ping():
    return jsonify({"status": "ok", "agent": f"crealityscan-repair {VERSION}"})


@app.get("/health")
def health():
    return jsonify({"status": "ok", "version": VERSION})


def _save_upload() -> str:
    if "file" not in request.files:
        raise ValueError("no 'file' in upload")
    f = request.files["file"]
    ext = os.path.splitext(f.filename or "")[1].lower() or ".ply"
    if ext not in (".ply", ".obj", ".stl", ".glb", ".gltf"):
        ext = ".ply"
    tmp = tempfile.NamedTemporaryFile(suffix=ext, delete=False)
    f.save(tmp.name)
    tmp.close()
    return tmp.name


def _send_mesh(path: str, extra_headers: dict | None = None):
    """Stream a mesh file as an attachment, set extra headers, then delete it."""
    resp = send_file(path, as_attachment=True, download_name=os.path.basename(path))
    for k, v in (extra_headers or {}).items():
        resp.headers[k] = v

    @after_this_request
    def _cleanup(response):
        try:
            os.remove(path)
        except OSError:
            pass
        return response

    return resp


@app.post("/analyze")
def analyze_route():
    p = _save_upload()
    try:
        return jsonify(analyze(p).to_dict())
    finally:
        os.remove(p)


@app.post("/repair")
def repair_route():
    p = _save_upload()
    try:
        preset = request.form.get("preset")
        instruction = request.form.get("instruction")
        ops_raw = request.form.get("ops")
        if instruction:
            res = agent_repair(p, llm_override=_llm_override_from_request(), instruction=instruction)
            out = res["final_path"]
        elif preset:
            res = apply_preset(p, preset, _llm_override_from_request())
            out = res["final_path"]
        elif ops_raw:
            try:
                ops = json.loads(ops_raw)
            except json.JSONDecodeError as e:
                raise ValueError(f"invalid ops JSON: {e}")
            out, _ = repair(p, ops)
        else:
            # default repair: same plan the rules agent would pick (only acts on real problems)
            out, _ = repair(p, _default_plan(analyze(p).to_dict()).get("ops", {}))
        return _send_mesh(out)
    finally:
        os.remove(p)


@app.post("/report")
def report_route():
    p = _save_upload()
    try:
        return jsonify(quality_report(p, request.form.get("instruction"), _llm_override_from_request()))
    finally:
        os.remove(p)


@app.get("/presets")
def presets_route():
    from agent import _load_config
    cfg = _load_config()
    return jsonify({k: {"label": v.get("label", k), "orient": bool(v.get("orient", False))} for k, v in cfg.get("presets", {}).items()})


def _llm_override_from_request() -> dict | None:
    """Build an LLM override dict from X-LLM-* request headers (set by the plugin)."""
    ov = {}
    if request.headers.get("X-LLM-Provider"):
        ov["provider"] = request.headers["X-LLM-Provider"]
    if request.headers.get("X-LLM-Base-Url"):
        ov["base_url"] = request.headers["X-LLM-Base-Url"]
    if request.headers.get("X-LLM-Model"):
        ov["model"] = request.headers["X-LLM-Model"]
    if request.headers.get("X-LLM-Api-Key"):
        ov["api_key"] = request.headers["X-LLM-Api-Key"]
    return ov or None


@app.post("/agent-repair")
def agent_repair_route():
    p = _save_upload()
    try:
        max_iter = int(request.form.get("max_iterations", 4))
        res = agent_repair(p, max_iterations=max_iter, llm_override=_llm_override_from_request())
        final_report = {k: v for k, v in res["final_report"].items() if k != "path"}
        report_payload = {
            "final_report": final_report,
            "iterations": res["iterations"],
            "llm": res["llm"],
            "plan": [entry.get("plan", {}).get("ops", {}) for entry in res["log"] if "plan" in entry],
        }
        header_val = json.dumps(report_payload, separators=(",", ":"))
        return _send_mesh(
            res["final_path"],
            extra_headers={"X-Repair-Report": header_val},
        )
    finally:
        os.remove(p)


if __name__ == "__main__":
    app.run(host="0.0.0.0", port=int(os.environ.get("PORT", 8890)))
