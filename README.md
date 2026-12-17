# CrealityScan AI-Repair Plugin

Replace Creality's coin-gated cloud AI with a **local/self-hosted AI agent** that
repairs 3D scans for free. Two parts:

1. **`agent/`** — a Python (Flask) HTTP service that analyzes and repairs meshes,
   optionally driven by an LLM agent (DeepSeek default; any OpenAI-compatible API).
2. **`plugin/`** — a BepInEx 6 (IL2CPP) plugin that adds an in-app "Scan Repair"
   panel to CrealityScan: preset repair (print/render/cad), natural-language repair,
   quality report, batch repair, undo, before/after, and a file open/save browser.

The LLM never touches geometry — it only picks which repair ops to run. The
geometry (hole-fill, smoothing, dedup, orient-for-print) is done locally.

---

## Requirements

- **Agent:** Python 3.12 (open3d has no 3.13+ wheels), `uv` or `pip`.
- **Plugin:** CrealityScan installed (Unity 2022.3 IL2CPP, Windows x64).
- **LLM (optional):** a DeepSeek API key (or any OpenAI-compatible key). Without
  one the agent still repairs — it just uses the deterministic rules fallback
  instead of natural-language instructions.

---

## Part 1 — Install & run the agent

```bash
cd agent
uv venv --python 3.12
uv pip install --python .venv/bin/python -r requirements.txt

# run (with LLM; key is read from the env):
set -a; source /path/to/your/.env; set +a   # or just: export DEEPSEEK_API_KEY=sk-...
.venv/bin/python server.py
```

The server listens on `0.0.0.0:8890`. Verify: `curl http://127.0.0.1:8890/health`.

> **Gotcha:** if you source a `.env` that uses bare `KEY=value` lines (no `export`),
> the key won't reach the server. Use `set -a; source .env; set +a` or `export` the
> key explicitly — otherwise the LLM silently falls back to rules.

### Endpoints

| Method | Path | Purpose |
|---|---|---|
| GET | `/health` `/ping` `/version` | liveness + version |
| GET | `/presets` | list repair presets |
| POST | `/analyze` | upload mesh (multipart `file`) → quality report JSON |
| POST | `/report` | upload mesh + `instruction` → human-readable report |
| POST | `/repair` | upload mesh + `preset` / `instruction` / `ops` → repaired mesh file |
| POST | `/agent-repair` | upload mesh + `instruction` → LLM loop → repaired mesh + `X-Repair-Report` header |

Repair ops (all optional): `fill_holes` (-1 = all, or max perimeter), `smooth`
(iterations), `decimate_target` (max faces), `fix_normals`, `remove_degenerate`,
`remove_duplicates`.

LLM override per request: `X-LLM-Provider` / `X-LLM-Model` / `X-LLM-Base-Url` /
`X-LLM-Api-Key` headers (the plugin sends these).

---

## Part 2 — Install the plugin into CrealityScan

1. **Install BepInEx 6 (IL2CPP).** Download
   `BepInEx-Unity.IL2CPP-win-x64-*.zip` from
   `https://builds.bepinex.dev/projects/bepinex_be` (IL2CPP is bleeding-edge —
   there is no stable release). Extract into the CrealityScan install folder so
   `winhttp.dll`, `BepInEx/`, and `dotnet/` sit **next to CrealityScan.exe**.

2. **Run CrealityScan once.** This makes BepInEx generate `BepInEx/interop/*.dll`
   (the assemblies the plugin is built against).

3. **Copy the plugin.** Build `plugin/` (see below) or use the prebuilt
   `RepairPlugin.dll`, and drop it into `BepInEx/plugins/`.

4. **Run CrealityScan.** The panel appears top-left. Confirm in
   `BepInEx/LogOutput.log`: `Scan Repair Agent <version> loaded`.

### Build the plugin (only if you changed it)

```bash
cd plugin
# build on WSL/Linux with dotnet; ship the DLL to Windows
DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 dotnet build -c Release
# output: bin/Release/net6.0/RepairPlugin.dll
```

### Configure

On first run the plugin writes `BepInEx/config/com.crealityscan.repair.cfg`:

```ini
[Agent]
Url = http://127.0.0.1:8890/repair

[LLM]
Provider = deepseek
BaseUrl = https://api.deepseek.com/v1
Model = deepseek-chat
ApiKey =            # leave empty to use the key in the agent's environment
```

Point `Url` at wherever the agent runs (localhost if on the same machine).

---

## Using the panel

- **3D Print / Render / CAD** — one-click preset repair.
- **Type an instruction** (e.g. "fill the holes, keep fine detail") then **Repair**
  — the LLM maps your words to repair ops.
- **Analyze** — quality report (holes, non-manifold, degenerate faces).
- **Batch** — repair every mesh in the scene at once.
- **Original/Repaired** — toggle before/after. **Undo** — revert.
- **Load** — open a `.ply/.obj/.stl/.glb/.gltf` scan file.
- **Save repaired as…** — export the fixed mesh anywhere.

---

## Troubleshooting

- `ModuleNotFoundError: No module named 'networkx'` → `networkx` is required by
  `trimesh.repair.fix_normals`; install it (it's in `requirements.txt`).
- LLM ignored / rules-only → the server process didn't get the API key exported
  (see the `.env` gotcha above).
- Copying `RepairPlugin.dll` fails "Permission denied" → CrealityScan is running
  and has the DLL locked; close it first.
- `Method unstripping failed` in the log → a plugin is using an IMGUI control
  (e.g. `GUI.TextField`) that IL2CPP can't unstrip; use buttons + key-capture
  input instead (the panel already does).
