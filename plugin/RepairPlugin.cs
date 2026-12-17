// CrealityScan Repair Plugin — BepInEx 6 (IL2CPP).
//
// On-screen panel: preset repair (print/render/cad), natural-language repair,
// quality report, batch repair, undo, and before/after toggle. Exports the
// current scan mesh, sends it to the local repair agent, reimports the result.
//
// Config: BepInEx/config/com.crealityscan.repair.cfg (auto-generated).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace CrealityScanRepair
{
    [BepInPlugin(PluginInfo.GUID, PluginInfo.Name, PluginInfo.Version)]
    public class RepairPlugin : BasePlugin
    {
        internal static new ManualLogSource Log;
        internal static ConfigEntry<string> AgentUrl;
        internal static ConfigEntry<string> LlmProvider;
        internal static ConfigEntry<string> LlmBaseUrl;
        internal static ConfigEntry<string> LlmModel;
        internal static ConfigEntry<string> LlmApiKey;

        public override void Load()
        {
            Log = base.Log;

            AgentUrl = Config.Bind("Agent", "Url", "http://127.0.0.1:8890/repair",
                "Repair agent endpoint (repair or agent-repair)");
            LlmProvider = Config.Bind("LLM", "Provider", "deepseek",
                "Provider name matching the agent's config.json providers");
            LlmBaseUrl = Config.Bind("LLM", "BaseUrl", "https://api.deepseek.com/v1",
                "LLM API base URL (overrides the provider default)");
            LlmModel = Config.Bind("LLM", "Model", "deepseek-chat",
                "Model name (overrides the provider default)");
            LlmApiKey = Config.Bind("LLM", "ApiKey", "",
                "Your API key. Leave empty to use the key stored in the agent's environment");

            Log.LogInfo($"{PluginInfo.Name} {PluginInfo.Version} loaded");
            Log.LogInfo($"Agent URL: {AgentUrl.Value}");
            Log.LogInfo($"LLM provider: {LlmProvider.Value} model: {LlmModel.Value} key: {(string.IsNullOrEmpty(LlmApiKey.Value) ? "(from agent env)" : "SET")}");

            AddComponent<RepairHook>();
        }
    }

    public static class PluginInfo
    {
        public const string GUID = "com.crealityscan.repair";
        public const string Name = "Scan Repair Agent";
        public const string Version = "0.6.2";
    }

    public class RepairHook : MonoBehaviour
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

        private static readonly string[] PresetKeys = { "print", "render", "cad" };
        private static readonly string[] PresetLabels = { "3D Print", "Render", "CAD" };

        private bool _busy;
        private string _status = "";
        private string _instruction = "";
        private bool _typing;
        private string _preset = "print";
        private bool _showOriginal;
        private MeshFilter _target;
        private Mesh _original, _repaired;
        private string _reportText = "";
        private volatile System.Action _pendingApply;
        private Vector2 _reportScroll;

        // file browser (0=off, 1=open, 2=save)
        private int _browseMode;
        private string _browseDir = "";
        private string[] _browseEntries = new string[0];
        private Vector2 _browseScroll;
        private string _saveName = "scan_repaired.ply";
        private bool _typingSave;
        private static readonly string[] ScanExts = { ".ply", ".obj", ".stl", ".glb", ".gltf" };

        private static Texture2D _panelTex, _panelTexLarge, _btnTex, _btnHoverTex, _accTex, _accHoverTex, _accActiveTex, _fieldTex;
        private static GUIStyle _titleStyle, _btnStyle, _accStyle, _accActiveStyle, _fieldStyle, _smallStyle, _reportStyle;

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.F8))
                RunRepair();
            if (_typing)
            {
                string s = Input.inputString;
                if (!string.IsNullOrEmpty(s))
                {
                    foreach (char c in s)
                    {
                        if (c == '\b')
                        {
                            if (_instruction.Length > 0) _instruction = _instruction.Substring(0, _instruction.Length - 1);
                        }
                        else if (c == '\n' || c == '\r')
                        {
                            _typing = false;
                        }
                        else if (c >= ' ')
                        {
                            _instruction += c;
                        }
                    }
                }
            }
            if (_typingSave)
            {
                string s = Input.inputString;
                if (!string.IsNullOrEmpty(s))
                {
                    foreach (char c in s)
                    {
                        if (c == '\b')
                        {
                            if (_saveName.Length > 0) _saveName = _saveName.Substring(0, _saveName.Length - 1);
                        }
                        else if (c == '\n' || c == '\r')
                        {
                            _typingSave = false;
                        }
                        else if (c >= ' ')
                        {
                            _saveName += c;
                        }
                    }
                }
            }
            if (_pendingApply != null)
            {
                var act = _pendingApply;
                _pendingApply = null;
                try { act(); }
                catch (Exception e) { _status = "Error: " + e.Message; }
                _busy = false;
            }
        }

        // ---------------------------------------------------------------- UI
        private void OnGUI()
        {
            if (_panelTex == null)
                BuildStyles();

            const int X = 10, Y = 10, W = 288;
            GUI.DrawTexture(new Rect(X, Y, W, 360), _panelTex);
            GUI.Label(new Rect(X + 16, Y + 10, W - 32, 22), "Scan Repair", _titleStyle);

            // preset buttons
            float pw = (W - 32 - 12) / 3f;
            for (int i = 0; i < PresetKeys.Length; i++)
            {
                var r = new Rect(X + 16 + i * (pw + 6), Y + 40, pw, 30);
                bool active = _preset == PresetKeys[i];
                if (GUI.Button(r, PresetLabels[i], active ? _accActiveStyle : _accStyle))
                    _preset = PresetKeys[i];
            }

            // instruction input (button toggle + key capture; IMGUI TextField crashes IL2CPP)
            string instrLabel = _typing
                ? "Typing... (Enter=done): " + _instruction
                : (_instruction.Length > 0 ? "Ask: " + _instruction : "Type an instruction...");
            if (GUI.Button(new Rect(X + 16, Y + 78, W - 32, 28), instrLabel, _accStyle))
                _typing = !_typing;

            // action buttons
            float aw = (W - 32 - 12) / 3f;
            if (GUI.Button(new Rect(X + 16, Y + 114, aw, 32), _busy ? "..." : "Repair", _btnStyle))
                RunRepair();
            if (GUI.Button(new Rect(X + 16 + aw + 6, Y + 114, aw, 32), "Analyze", _btnStyle))
                RunReport();
            if (GUI.Button(new Rect(X + 16 + 2 * (aw + 6), Y + 114, aw, 32), "Batch", _btnStyle))
                RunBatch();

            // undo / before-after / load
            float tw = (W - 32 - 12) / 3f;
            if (GUI.Button(new Rect(X + 16, Y + 152, tw, 28), _showOriginal ? "Original" : "Repaired", _accStyle))
            {
                _showOriginal = !_showOriginal;
                ApplyMesh();
            }
            if (GUI.Button(new Rect(X + 16 + tw + 6, Y + 152, tw, 28), "Undo", _accStyle))
                Undo();
            if (GUI.Button(new Rect(X + 16 + 2 * (tw + 6), Y + 152, tw, 28), "Load", _accStyle))
                EnterBrowse(1);

            // save / export
            if (GUI.Button(new Rect(X + 16, Y + 186, W - 32, 28), "Save repaired as...", _accStyle))
                EnterBrowse(2);

            // report / status
            if (!string.IsNullOrEmpty(_status))
                GUI.Label(new Rect(X + 16, Y + 222, W - 32, 20), _status, _smallStyle);
            if (!string.IsNullOrEmpty(_reportText))
            {
                _reportScroll = GUI.BeginScrollView(
                    new Rect(X + 16, Y + 242, W - 32, 110),
                    _reportScroll,
                    new Rect(0, 0, W - 48, 400));
                GUI.Label(new Rect(0, 0, W - 48, 400), _reportText, _reportStyle);
                GUI.EndScrollView();
            }

            if (_browseMode != 0)
                BrowseOnGUI();
        }

        private static void BuildStyles()
        {
            _panelTex = RoundedRect(288, 360, 14, new Color(0.07f, 0.09f, 0.13f, 0.86f), new Color(1f, 1f, 1f, 0.10f), 1);
            _panelTexLarge = RoundedRect(340, 400, 14, new Color(0.07f, 0.09f, 0.13f, 0.92f), new Color(1f, 1f, 1f, 0.10f), 1);
            _btnTex = RoundedRect(86, 32, 8, new Color(0.25f, 0.55f, 0.95f, 0.92f), new Color(1f, 1f, 1f, 0.18f), 1);
            _btnHoverTex = RoundedRect(86, 32, 8, new Color(0.35f, 0.65f, 1f, 0.98f), new Color(1f, 1f, 1f, 0.30f), 1);
            _accTex = RoundedRect(86, 30, 8, new Color(0.18f, 0.24f, 0.33f, 0.85f), new Color(1f, 1f, 1f, 0.10f), 1);
            _accHoverTex = RoundedRect(86, 30, 8, new Color(0.30f, 0.62f, 0.55f, 0.95f), new Color(1f, 1f, 1f, 0.22f), 1);
            _accActiveTex = RoundedRect(86, 30, 8, new Color(0.30f, 0.62f, 0.55f, 0.95f), new Color(1f, 1f, 1f, 0.28f), 1);
            _fieldTex = RoundedRect(256, 28, 6, new Color(0.10f, 0.13f, 0.18f, 0.95f), new Color(1f, 1f, 1f, 0.10f), 1);

            _titleStyle = new GUIStyle { fontSize = 15, fontStyle = FontStyle.Bold, normal = { textColor = new Color(0.93f, 0.96f, 1f, 1f) } };
            _btnStyle = new GUIStyle { fontSize = 13, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, border = new RectOffset(8, 8, 8, 8) };
            _btnStyle.normal.background = _btnTex;
            _btnStyle.hover.background = _btnHoverTex;
            _btnStyle.active.background = _btnHoverTex;
            _btnStyle.normal.textColor = Color.white;
            _btnStyle.hover.textColor = Color.white;
            _btnStyle.active.textColor = Color.white;
            _accStyle = new GUIStyle { fontSize = 12, alignment = TextAnchor.MiddleCenter, border = new RectOffset(8, 8, 8, 8) };
            _accStyle.normal.background = _accTex;
            _accStyle.hover.background = _accHoverTex;
            _accStyle.active.background = _accHoverTex;
            _accStyle.normal.textColor = new Color(0.85f, 0.9f, 0.97f, 1f);
            _accActiveStyle = new GUIStyle { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, border = new RectOffset(8, 8, 8, 8) };
            _accActiveStyle.normal.background = _accActiveTex;
            _accActiveStyle.hover.background = _accActiveTex;
            _accActiveStyle.normal.textColor = Color.white;
            _fieldStyle = new GUIStyle { fontSize = 12, border = new RectOffset(6, 6, 6, 6), padding = new RectOffset(6, 6, 4, 4) };
            _fieldStyle.normal.background = _fieldTex;
            _fieldStyle.focused.background = _fieldTex;
            _fieldStyle.normal.textColor = Color.white;
            _fieldStyle.focused.textColor = Color.white;
            _smallStyle = new GUIStyle { fontSize = 11, normal = { textColor = new Color(0.72f, 0.78f, 0.88f, 1f) } };
            _reportStyle = new GUIStyle { fontSize = 11, wordWrap = true, normal = { textColor = new Color(0.65f, 0.72f, 0.84f, 1f) } };
        }

        private static Texture2D RoundedRect(int w, int h, int r, Color fill, Color border, int borderW)
        {
            var tex = new Texture2D(w, h, TextureFormat.ARGB32, false);
            var px = new Color[w * h];
            float cx = (w - 1) / 2f, cy = (h - 1) / 2f;
            float rx = w / 2f - 0.5f, ry = h / 2f - 0.5f;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float dx = Mathf.Abs(x - cx) - (rx - r);
                    float dy = Mathf.Abs(y - cy) - (ry - r);
                    float ox = Mathf.Max(dx, 0), oy = Mathf.Max(dy, 0);
                    float d = Mathf.Sqrt(ox * ox + oy * oy) + Mathf.Min(Mathf.Max(dx, dy), 0) - r;
                    float aa = Mathf.Clamp01(0.5f - d);
                    Color c = (borderW > 0 && d > -borderW) ? border : fill;
                    c.a *= aa;
                    px[y * w + x] = c;
                }
            tex.SetPixels(px);
            tex.Apply();
            return tex;
        }

        // ------------------------------------------------------------- logic
        private void RunRepair()
        {
            if (_busy) return;
            _busy = true;
            _status = "Repairing...";
            var best = FindLargestMesh();
            if (best == null) { _status = "No mesh found in scene"; _busy = false; return; }
            _target = best;
            _original = best.sharedMesh;
            string srcPly = ExportPath();
            WritePly(best.sharedMesh, srcPly);
            string preset = _preset;
            string instruction = string.IsNullOrEmpty(_instruction) ? null : _instruction;
            var target = best;
            Task.Run(() =>
            {
                try
                {
                    byte[] result = PostToAgent(srcPly, preset, instruction).GetAwaiter().GetResult();
                    _pendingApply = () =>
                    {
                        _repaired = ParsePlyAscii(result);
                        if (target == null) { _status = "Target mesh destroyed"; return; }
                        _showOriginal = false;
                        target.mesh = _repaired;
                        _status = $"Done: {_repaired.vertexCount} verts, {_repaired.triangles.Length / 3} tris";
                    };
                }
                catch (Exception e)
                {
                    RepairPlugin.Log.LogError("Repair failed: " + e);
                    _pendingApply = () => { _status = "Repair failed: " + e.Message; };
                }
            });
        }

        private void RunReport()
        {
            if (_busy) return;
            _busy = true;
            _status = "Analyzing...";
            var best = FindLargestMesh();
            if (best == null) { _status = "No mesh found in scene"; _busy = false; return; }
            string srcPly = ExportPath();
            WritePly(best.sharedMesh, srcPly);
            string instruction = string.IsNullOrEmpty(_instruction) ? null : _instruction;
            Task.Run(() =>
            {
                try
                {
                    string report = PostReport(srcPly, instruction).GetAwaiter().GetResult();
                    _pendingApply = () => { _reportText = report; _status = "Report ready"; };
                }
                catch (Exception e)
                {
                    RepairPlugin.Log.LogError("Report failed: " + e);
                    _pendingApply = () => { _status = "Report failed: " + e.Message; };
                }
            });
        }

        private void RunBatch()
        {
            if (_busy) return;
            _busy = true;
            _status = "Batch repairing...";
            var jobs = new List<(MeshFilter filter, string path)>();
            var objs = UnityEngine.Object.FindObjectsOfTypeAll(Il2CppType.Of<MeshFilter>());
            foreach (var o in objs)
            {
                if (o == null) continue;
                var f = (MeshFilter)o;
                var m = f == null ? null : f.sharedMesh;
                if (m == null || m.vertexCount < 50) continue;
                if (!HasRenderer(f)) continue;
                string dir = Path.GetDirectoryName(ExportPath()) ?? ".";
                string path = Path.Combine(dir, $"batch_{jobs.Count}.ply");
                WritePly(m, path);
                jobs.Add((f, path));
            }
            string preset = _preset;
            Task.Run(() =>
            {
                var results = new List<(MeshFilter filter, byte[] bytes)>();
                int done = 0;
                string err = null;
                foreach (var j in jobs)
                {
                    try
                    {
                        results.Add((j.filter, PostToAgent(j.path, preset, null).GetAwaiter().GetResult()));
                        done++;
                    }
                    catch (Exception e) { err = e.Message; }
                }
                _pendingApply = () =>
                {
                    foreach (var r in results)
                        if (r.filter != null)
                            r.filter.mesh = ParsePlyAscii(r.bytes);
                    _status = err != null ? $"Batch repaired {done} (last error: {err})" : $"Batch repaired {done} meshes";
                };
            });
        }

        private void ApplyMesh()
        {
            if (_target == null || _original == null || _repaired == null) return;
            _target.mesh = _showOriginal ? _original : _repaired;
        }

        private void Undo()
        {
            if (_target == null || _original == null) return;
            _target.mesh = _original;
            _showOriginal = true;
            _status = "Reverted to original";
        }

        private void LoadScanFromPath(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    _status = "No such file: " + Path.GetFileName(path);
                    return;
                }
                byte[] data = File.ReadAllBytes(path);
                Mesh m = ParsePlyAscii(data);
                var go = new GameObject(Path.GetFileNameWithoutExtension(path));
                var mf = go.AddComponent<MeshFilter>();
                mf.mesh = m;
                try
                {
                    var shader = Shader.Find("Standard");
                    if (shader != null)
                    {
                        var mr = go.AddComponent<MeshRenderer>();
                        mr.material = new Material(shader);
                    }
                }
                catch (Exception re)
                {
                    RepairPlugin.Log.LogWarning("Could not add renderer: " + re.Message);
                }
                _target = mf;
                _original = m;
                _repaired = null;
                _showOriginal = true;
                _status = $"Loaded: {m.vertexCount} verts, {m.triangles.Length / 3} tris";
                RepairPlugin.Log.LogInfo($"Loaded scan from {path}");
            }
            catch (Exception e)
            {
                RepairPlugin.Log.LogError("Load scan failed: " + e);
                _status = "Load failed: " + e.Message;
            }
        }

        private void SaveScanToPath(string path)
        {
            try
            {
                Mesh m = _repaired != null ? _repaired : (_original != null ? _original : (_target != null ? _target.sharedMesh : null));
                if (m == null) { _status = "No mesh to save"; return; }
                WritePly(m, path);
                _status = "Saved: " + Path.GetFileName(path);
                RepairPlugin.Log.LogInfo($"Saved mesh to {path}");
            }
            catch (Exception e)
            {
                RepairPlugin.Log.LogError("Save failed: " + e);
                _status = "Save failed: " + e.Message;
            }
        }

        private void EnterBrowse(int mode)
        {
            _browseMode = mode;
            _browseDir = Path.GetDirectoryName(Environment.GetCommandLineArgs()[0]) ?? ".";
            _saveName = "scan_repaired.ply";
            _typingSave = false;
            RefreshBrowse();
        }

        private void RefreshBrowse()
        {
            var entries = new List<string>();
            try
            {
                if (Directory.Exists(_browseDir))
                {
                    entries.Add("..");
                    foreach (var d in Directory.GetDirectories(_browseDir))
                    {
                        string n = Path.GetFileName(d);
                        if (!string.IsNullOrEmpty(n)) entries.Add(n + "/");
                    }
                    foreach (var f in Directory.GetFiles(_browseDir))
                    {
                        string n = Path.GetFileName(f);
                        if (n == null) continue;
                        foreach (var ext in ScanExts)
                            if (n.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) { entries.Add(n); break; }
                    }
                }
            }
            catch (Exception e)
            {
                entries.Add("(error: " + e.Message + ")");
            }
            _browseEntries = entries.ToArray();
        }

        private void BrowseOnGUI()
        {
            const int X = 320, Y = 10, W = 340, H = 400;
            GUI.DrawTexture(new Rect(X, Y, W, H), _panelTexLarge);
            GUI.Label(new Rect(X + 16, Y + 10, W - 32, 22), _browseMode == 1 ? "Open scan file" : "Save repaired mesh", _titleStyle);
            GUI.Label(new Rect(X + 16, Y + 34, W - 32, 18), _browseDir, _smallStyle);

            if (_browseMode == 2)
            {
                string label = _typingSave ? "Filename (Enter=save): " + _saveName : "Filename: " + _saveName;
                if (GUI.Button(new Rect(X + 16, Y + 54, W - 32, 24), label, _accStyle))
                    _typingSave = !_typingSave;
            }

            float top = _browseMode == 2 ? Y + 84 : Y + 56;
            float bot = Y + H - (_browseMode == 2 ? 48 : 16);
            _browseScroll = GUI.BeginScrollView(new Rect(X + 16, top, W - 32, bot - top), _browseScroll, new Rect(0, 0, W - 48, _browseEntries.Length * 24));
            for (int i = 0; i < _browseEntries.Length; i++)
            {
                string e = _browseEntries[i];
                if (GUI.Button(new Rect(0, i * 24, W - 48, 22), e, _accStyle))
                {
                    if (e == "..")
                    {
                        var parent = Directory.GetParent(_browseDir);
                        if (parent != null) { _browseDir = parent.FullName; RefreshBrowse(); }
                    }
                    else if (e.EndsWith("/"))
                    {
                        _browseDir = Path.Combine(_browseDir, e.TrimEnd('/'));
                        RefreshBrowse();
                    }
                    else if (e.StartsWith("(error"))
                    {
                        // ignore
                    }
                    else if (_browseMode == 1)
                    {
                        _browseMode = 0;
                        LoadScanFromPath(Path.Combine(_browseDir, e));
                    }
                    else
                    {
                        _saveName = e;
                        _typingSave = true;
                    }
                }
            }
            GUI.EndScrollView();

            if (_browseMode == 2)
            {
                if (GUI.Button(new Rect(X + 16, Y + H - 40, W - 32, 28), "Save", _btnStyle))
                {
                    string full = Path.Combine(_browseDir, _saveName);
                    if (string.IsNullOrEmpty(Path.GetExtension(full))) full += ".ply";
                    _browseMode = 0;
                    SaveScanToPath(full);
                }
            }

            if (GUI.Button(new Rect(X + W - 40, Y + 6, 28, 22), "X", _btnStyle))
                _browseMode = 0;
        }

        // ------------------------------------------------------------ helpers
        private MeshFilter FindLargestMesh()
        {
            var objs = UnityEngine.Object.FindObjectsOfTypeAll(Il2CppType.Of<MeshFilter>());
            MeshFilter best = null;
            int bestCount = -1;
            foreach (var o in objs)
            {
                if (o == null) continue;
                var f = (MeshFilter)o;
                var m = f == null ? null : f.sharedMesh;
                if (m != null && m.vertexCount > bestCount && HasRenderer(f))
                {
                    bestCount = m.vertexCount;
                    best = f;
                }
            }
            return best;
        }

        private static bool HasRenderer(MeshFilter f)
        {
            var mr = f.GetComponent<MeshRenderer>();
            return mr != null && f.gameObject.layer != 5;  // skip renderer-less and UI-layer meshes
        }

        private static string ExportPath()
        {
            string dir = Path.GetDirectoryName(Environment.GetCommandLineArgs()[0]) ?? ".";
            return Path.Combine(dir, "crealityscan_export.ply");
        }

        private static void AddLlmHeaders(HttpRequestMessage req)
        {
            req.Headers.TryAddWithoutValidation("X-LLM-Provider", RepairPlugin.LlmProvider.Value);
            if (!string.IsNullOrEmpty(RepairPlugin.LlmBaseUrl.Value))
                req.Headers.TryAddWithoutValidation("X-LLM-Base-Url", RepairPlugin.LlmBaseUrl.Value);
            if (!string.IsNullOrEmpty(RepairPlugin.LlmModel.Value))
                req.Headers.TryAddWithoutValidation("X-LLM-Model", RepairPlugin.LlmModel.Value);
            if (!string.IsNullOrEmpty(RepairPlugin.LlmApiKey.Value))
                req.Headers.TryAddWithoutValidation("X-LLM-Api-Key", RepairPlugin.LlmApiKey.Value);
        }

        private async Task<byte[]> PostToAgent(string srcPly, string preset, string instruction)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(File.ReadAllBytes(srcPly)), "file", "scan.ply");
            if (!string.IsNullOrEmpty(preset))
                form.Add(new StringContent(preset), "preset");
            if (!string.IsNullOrEmpty(instruction))
                form.Add(new StringContent(instruction), "instruction");
            using var req = new HttpRequestMessage(HttpMethod.Post, RepairPlugin.AgentUrl.Value) { Content = form };
            AddLlmHeaders(req);
            using var resp = await Http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync();
        }

        private async Task<string> PostReport(string srcPly, string instruction)
        {
            string reportUrl = ReportUrl();
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(File.ReadAllBytes(srcPly)), "file", "scan.ply");
            if (!string.IsNullOrEmpty(instruction))
                form.Add(new StringContent(instruction), "instruction");
            using var req = new HttpRequestMessage(HttpMethod.Post, reportUrl) { Content = form };
            AddLlmHeaders(req);
            using var resp = await Http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync();
            return FormatReport(json);
        }

        private static string ReportUrl()
        {
            string agentUrl = RepairPlugin.AgentUrl.Value.TrimEnd('/');
            int schemeEnd = agentUrl.IndexOf("://");
            int searchFrom = schemeEnd >= 0 ? schemeEnd + 3 : 0;
            int slash = agentUrl.LastIndexOf('/');
            if (slash > searchFrom)
                return agentUrl.Substring(0, slash) + "/report";
            return agentUrl + "/report";
        }

        private static string FormatReport(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var sb = new StringBuilder();
                if (root.TryGetProperty("verdict", out var v) && v.ValueKind == JsonValueKind.String)
                    sb.AppendLine("Verdict: " + v.GetString());
                if (root.TryGetProperty("issues", out var iss) && iss.ValueKind == JsonValueKind.Array)
                    foreach (var e in iss.EnumerateArray())
                        sb.AppendLine("• " + e.GetString());
                if (root.TryGetProperty("llm_report", out var lr) && lr.ValueKind == JsonValueKind.String)
                    sb.AppendLine(lr.GetString());
                return sb.ToString().TrimEnd();
            }
            catch
            {
                return json;
            }
        }

        private static void WritePly(Mesh mesh, string path)
        {
            Vector3[] verts = mesh.vertices;
            int[] tris = mesh.triangles;
            Color[] cols = mesh.colors;
            bool hasColor = cols != null && cols.Length == verts.Length;
            using var sw = new StreamWriter(path);
            sw.WriteLine("ply");
            sw.WriteLine("format ascii 1.0");
            sw.WriteLine($"element vertex {verts.Length}");
            sw.WriteLine("property float x");
            sw.WriteLine("property float y");
            sw.WriteLine("property float z");
            if (hasColor)
            {
                sw.WriteLine("property uchar red");
                sw.WriteLine("property uchar green");
                sw.WriteLine("property uchar blue");
            }
            sw.WriteLine($"element face {tris.Length / 3}");
            sw.WriteLine("property list uchar int vertex_indices");
            sw.WriteLine("end_header");
            for (int i = 0; i < verts.Length; i++)
            {
                var v = verts[i];
                if (hasColor)
                    sw.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:R} {1:R} {2:R} {3} {4} {5}",
                        v.x, v.y, v.z, (int)(cols[i].r * 255f), (int)(cols[i].g * 255f), (int)(cols[i].b * 255f)));
                else
                    sw.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0:R} {1:R} {2:R}", v.x, v.y, v.z));
            }
            for (int i = 0; i < tris.Length; i += 3)
                sw.WriteLine($"3 {tris[i]} {tris[i + 1]} {tris[i + 2]}");
        }

        private static Mesh ParsePlyAscii(byte[] data)
        {
            string text = Encoding.ASCII.GetString(data);
            string[] lines = text.Split('\n');
            int i = 0;
            int nVerts = 0, nFaces = 0;
            bool hasColor = false;
            for (; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("element vertex "))
                    nVerts = int.Parse(line.Substring("element vertex ".Length));
                else if (line.StartsWith("element face "))
                    nFaces = int.Parse(line.Substring("element face ".Length));
                else if (line == "property uchar red" || line == "property uchar green" || line == "property uchar blue")
                    hasColor = true;
                else if (line == "end_header") { i++; break; }
            }
            var verts = new List<Vector3>(nVerts);
            var cols = new List<Color>(hasColor ? nVerts : 0);
            for (int v = 0; v < nVerts && i < lines.Length; v++, i++)
            {
                var parts = lines[i].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) continue;
                verts.Add(new Vector3(
                    float.Parse(parts[0], CultureInfo.InvariantCulture),
                    float.Parse(parts[1], CultureInfo.InvariantCulture),
                    float.Parse(parts[2], CultureInfo.InvariantCulture)));
                if (hasColor && parts.Length >= 6)
                    cols.Add(new Color(
                        int.Parse(parts[3]) / 255f,
                        int.Parse(parts[4]) / 255f,
                        int.Parse(parts[5]) / 255f));
            }
            var tris = new List<int>(nFaces * 3);
            for (int f = 0; f < nFaces && i < lines.Length; f++, i++)
            {
                var parts = lines[i].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4) continue;
                for (int k = 2; k < parts.Length - 1; k++)
                {
                    tris.Add(int.Parse(parts[1]));
                    tris.Add(int.Parse(parts[k]));
                    tris.Add(int.Parse(parts[k + 1]));
                }
            }
            var m = new Mesh();
            m.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            m.vertices = verts.ToArray();
            m.triangles = tris.ToArray();
            if (hasColor && cols.Count == verts.Count)
                m.colors = cols.ToArray();
            m.RecalculateNormals();
            m.RecalculateBounds();
            return m;
        }
    }
}
