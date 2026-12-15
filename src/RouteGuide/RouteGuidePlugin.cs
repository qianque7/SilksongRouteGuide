using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using RouteGuide.Config;
using RouteGuide.Core;
using RouteGuide.Data;
using RouteGuide.UI;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RouteGuide;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public sealed class RouteGuidePlugin : BaseUnityPlugin
{
    public const string PluginGuid = "silksong.route-guide";
    public const string PluginName = "Silksong Route Guide";
    public const string PluginVersion = "0.1.0";

    internal static RouteGuidePlugin? Instance { get; private set; }
    internal ManualLogSource Log => Logger;

    private Harmony? _harmony;
    private PluginConfig? _cfg;
    private SaveStateReader? _state;
    private RouteResolver? _resolver;
    private WaypointHud? _hud;
    private MapMarkerGuide? _mapGuide;
    private RouteGraph? _graph;
    private HotkeyManager? _hotkeys;
    private WaypointStore? _waypoints;
    private WaypointTeleporter? _teleporter;
    private bool _ready;
    private bool _gateLogged;
    private bool _mapWasOpen;
    private float _sceneCheck;
    private string _lastSceneName = "";
    private string _lastLoggedTarget = "";
    private float _perfNextLogAt;
    private bool _perfInit;
    private int _perfLastGen0, _perfLastGen1, _perfLastGen2;
    private int _perfOpenFrames, _perfClosedFrames;
    private double _perfOpenPluginSum, _perfOpenPluginMax, _perfOpenFrameSum, _perfOpenFrameMax;
    private double _perfClosedPluginSum, _perfClosedPluginMax, _perfClosedFrameSum, _perfClosedFrameMax;

    private void Awake()
    {
        Instance = this;
        _cfg = new PluginConfig(Config);

        try
        {
            _graph = LoadRoutes();
            if (_graph == null) throw new InvalidOperationException("routes.json could not be loaded");

            _state = new SaveStateReader();
            // Subscribe to exactly the fields the route references.
            var boolFields = new HashSet<string>(StringComparer.Ordinal);
            var intFields = new HashSet<string>(StringComparer.Ordinal);
            CollectFields(_graph, boolFields, intFields);
            _state.Subscribe(boolFields, intFields);

            _resolver = new RouteResolver(_graph, _state, _cfg.RouteBranch.Value);
            _resolver.ManualTargetId = _cfg.ManualTargetId.Value;

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(RouteGuidePlugin).Assembly);

            _mapGuide = new MapMarkerGuide(Logger);
            _hud = new WaypointHud(_cfg, _state, _mapGuide);
            _hud.Build();

            _hotkeys = new HotkeyManager(_cfg, Logger);
            _hotkeys.Rebuild();
            _waypoints = new WaypointStore(Logger);
            _teleporter = new WaypointTeleporter(Logger);

            Logger.LogInfo($"{PluginName} v{PluginVersion} loaded. {_graph.Nodes.Count} route nodes, {boolFields.Count} fields watched.");
            _ready = true;
        }
        catch (Exception e)
        {
            Logger.LogError($"Init failed: {e}");
            enabled = false;
        }
    }

    private void OnDestroy()
    {
        _state?.Dispose();
        _mapGuide?.Dispose();
        _hud?.Dispose();
        _harmony?.UnpatchSelf();
        if (Instance == this) Instance = null;
    }

    private void Update()
    {
        long perfStart = Stopwatch.GetTimestamp();
        try
        {
            UpdateCore();
        }
        finally
        {
            RecordPerf(perfStart);
        }
    }

    private void UpdateCore()
    {
        if (!_ready || _state == null || _resolver == null || _hud == null || _cfg == null) return;

        // Hotkeys run before the Enabled gate so F1 can re-enable a hidden guide.
        HandleHotkeys();

        if (!_cfg.Enabled.Value)
        {
            // Hide the map marker while the guide is off, keep toast feedback alive.
            _mapGuide?.SetTarget(null);
            _hud.Tick(Time.unscaledDeltaTime, null);
            return;
        }

        // Scene changes only need a low-frequency check. The old per-frame
        // SceneManager/Hero lookup was pure overhead: the resolver itself only
        // depends on PlayerData fields, and MapMarkerGuide watches the scene on
        // its own 0.25s tick.
        _sceneCheck += Time.unscaledDeltaTime;
        if (_sceneCheck >= 0.5f)
        {
            _sceneCheck = 0f;
            string sceneNow = SceneManager.GetActiveScene().name;
            if (sceneNow != _lastSceneName)
            {
                _lastSceneName = sceneNow;
                _state.MarkDirty();
            }
        }

        // Resolve only when something relevant changed AND a real PlayerData
        // is available. On the title screen PlayerData is null (no save loaded);
        // resolving then would use an all-default snapshot and pick a bogus
        // target. Keep the dirty flag set until a save is actually loaded.
        if (_state.Dirty)
        {
            var pd = TryGetPlayerData();
            // A non-null PlayerData exists even on the title screen, but it is
            // all defaults. playTime > 0 is a reliable "a real save is loaded"
            // signal (fresh saves start at 0 and tick up immediately in-game).
            bool saveLoaded = pd != null && pd.GetInt("playTime") > 0;
            if (saveLoaded)
            {
                _state.Refresh(pd!);
                _resolver.Resolve();
                _state.ClearDirty();
                string targetId = _resolver.CurrentTarget?.Id ?? "(none)";
                if (targetId != _lastLoggedTarget)
                {
                    _lastLoggedTarget = targetId;
                    Logger.LogInfo($"Route target -> {targetId} ({_resolver.LastReason})");
                }
            }
            else if (!_gateLogged)
            {
                // Log the gate state once so a stuck target can be diagnosed.
                _gateLogged = true;
                Logger.LogDebug($"Waiting for save load (pd={pd != null}, playTime={pd?.GetInt("playTime")}). No target yet.");
            }
            // else: no save loaded yet — stay dirty, retry next frame.
        }

        // Feed the current target to the QuickMap marker guide and tick it.
        if (_mapGuide != null)
        {
            _mapGuide.SetTarget(_resolver.CurrentTarget);
            _mapGuide.Tick(Time.unscaledDeltaTime);

            // Rising edge: the player just opened the QuickMap. Restate the exit hint
            // on screen so it is readable even if the in-map marker is off-screen.
            bool open = _mapGuide.IsQuickMapOpen;
            if (open && !_mapWasOpen && !string.IsNullOrEmpty(_mapGuide.SuggestedExit))
                _hud.ShowToast("小地图　" + _mapGuide.SuggestedExit, 4.5f);
            _mapWasOpen = open;
        }

        // HUD uses scene names, so it needs no Camera reference.
        _hud.Tick(Time.unscaledDeltaTime, _resolver.CurrentTarget);
    }

    private void RecordPerf(long startTimestamp)
    {
        try
        {
            double pluginMs = (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
            double frameMs = Time.unscaledDeltaTime * 1000.0;
            bool mapOpen = _mapGuide != null && _mapGuide.IsQuickMapOpen;
            if (mapOpen)
            {
                _perfOpenFrames++;
                _perfOpenPluginSum += pluginMs;
                if (pluginMs > _perfOpenPluginMax) _perfOpenPluginMax = pluginMs;
                _perfOpenFrameSum += frameMs;
                if (frameMs > _perfOpenFrameMax) _perfOpenFrameMax = frameMs;
            }
            else
            {
                _perfClosedFrames++;
                _perfClosedPluginSum += pluginMs;
                if (pluginMs > _perfClosedPluginMax) _perfClosedPluginMax = pluginMs;
                _perfClosedFrameSum += frameMs;
                if (frameMs > _perfClosedFrameMax) _perfClosedFrameMax = frameMs;
            }

            if (!_perfInit)
            {
                _perfInit = true;
                _perfLastGen0 = GC.CollectionCount(0);
                _perfLastGen1 = GC.CollectionCount(1);
                _perfLastGen2 = GC.CollectionCount(2);
                _perfNextLogAt = Time.unscaledTime + 5f;
                return;
            }
            if (Time.unscaledTime < _perfNextLogAt) return;
            _perfNextLogAt = Time.unscaledTime + 5f;

            int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
            double oa = _perfOpenFrames > 0 ? _perfOpenPluginSum / _perfOpenFrames : 0;
            double ca = _perfClosedFrames > 0 ? _perfClosedPluginSum / _perfClosedFrames : 0;
            double of = _perfOpenFrames > 0 ? _perfOpenFrameSum / _perfOpenFrames : 0;
            double cf = _perfClosedFrames > 0 ? _perfClosedFrameSum / _perfClosedFrames : 0;
            double managedMb = GC.GetTotalMemory(false) / 1048576.0;
            Logger.LogInfo(
                $"[Perf] open(frames={_perfOpenFrames},modAvg={oa:F3}ms,modMax={_perfOpenPluginMax:F3}ms,frameAvg={of:F1}ms,frameMax={_perfOpenFrameMax:F1}ms) " +
                $"closed(frames={_perfClosedFrames},modAvg={ca:F3}ms,modMax={_perfClosedPluginMax:F3}ms,frameAvg={cf:F1}ms,frameMax={_perfClosedFrameMax:F1}ms) " +
                $"gcDelta={g0 - _perfLastGen0}/{g1 - _perfLastGen1}/{g2 - _perfLastGen2} managedMB={managedMb:F1}");

            _perfOpenFrames = _perfClosedFrames = 0;
            _perfOpenPluginSum = _perfOpenPluginMax = _perfOpenFrameSum = _perfOpenFrameMax = 0;
            _perfClosedPluginSum = _perfClosedPluginMax = _perfClosedFrameSum = _perfClosedFrameMax = 0;
            _perfLastGen0 = g0; _perfLastGen1 = g1; _perfLastGen2 = g2;
        }
        catch
        {
            // Profiling must never interfere with gameplay.
        }
    }

    private void HandleHotkeys()
    {
        if (_hotkeys == null || _cfg == null || _hud == null) return;

        if (_hotkeys.WasPressed(HotkeyAction.ToggleGuide))
        {
            _cfg.Enabled.Value = !_cfg.Enabled.Value;
            _hud.ShowToast(_cfg.Enabled.Value ? "路线引导：开" : "路线引导：关");
        }

        if (!_cfg.TeleportEnabled.Value || _waypoints == null || _teleporter == null) return;

        if (_hotkeys.WasPressed(HotkeyAction.Record))
            RecordWaypoint();

        if (_hotkeys.WasPressed(HotkeyAction.Teleport))
        {
            string scene = SceneManager.GetActiveScene().name;
            var result = _teleporter.Teleport(_waypoints.Current, scene, out string message);
            float duration = (result == TeleportResult.Ok || result == TeleportResult.OkCrossScene) ? 2.5f : 4f;
            _hud.ShowToast(message, duration);
        }
    }

    private void RecordWaypoint()
    {
        if (_hud == null || _waypoints == null) return;
        var hero = TryGetHero();
        if (hero == null)
        {
            _hud.ShowToast("记录失败：找不到角色。");
            return;
        }
        string scene = SceneManager.GetActiveScene().name;
        if (string.IsNullOrEmpty(scene))
        {
            _hud.ShowToast("记录失败：当前没有有效场景。");
            return;
        }

        bool facingRight = true;
        try
        {
            var heroCtrl = TryGetHeroController();
            var faceProp = AccessTools.Property(typeof(HeroController), "IsFacingRight")
                           ?? AccessTools.Property(typeof(HeroController), "FacingRight");
            if (faceProp != null && heroCtrl != null)
                facingRight = (bool)faceProp.GetValue(heroCtrl)!;
        }
        catch { /* facing is cosmetic; keep default */ }

        var wp = new Waypoint
        {
            Scene = scene,
            X = hero.position.x,
            Y = hero.position.y,
            Z = hero.position.z,
            FacingRight = facingRight,
            Label = "记录点",
        };
        _waypoints.Save(wp);
        _hud.ShowToast($"已记录位置：'{scene}'（{wp.X:F1}, {wp.Y:F1}）。");
    }

    private static HeroController? TryGetHeroController()
    {
        return HeroController.instance;
    }

    internal void NotifyFieldChanged(string fieldName)
    {
        _state?.NotifyChanged(fieldName);
    }

    private static Transform? TryGetHero()
    {
        var inst = HeroController.instance;
        return inst != null ? inst.transform : null;
    }

    private static PlayerData? TryGetPlayerData()
    {
        var pdType = typeof(PlayerData);
        var inst = pdType.GetProperty("instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                   ?? pdType.GetField("instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        if (inst is PlayerData pd) return pd;

        // Fallback: GameManager.instance.playerData
        var gmType = AccessTools.TypeByName("GameManager");
        var gm = gmType?.GetProperty("instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        return gm?.GetType().GetField("playerData", BindingFlags.Public | BindingFlags.Instance)?.GetValue(gm) as PlayerData;
    }

    private RouteGraph? LoadRoutes()
    {
        try
        {
            // Prefer the external file so players can edit the route without
            // recompiling. Fall back to the embedded copy shipped in the DLL.
            var path = Path.Combine(Paths.ConfigPath, "RouteGuide", "routes.json");
            if (File.Exists(path))
            {
                Logger.LogInfo($"Loading route graph from {path}");
                return JsonConvert.DeserializeObject<RouteGraph>(File.ReadAllText(path));
            }

            var asm = typeof(RouteGuidePlugin).Assembly;
            var name = Array.Find(asm.GetManifestResourceNames(),
                n => n.EndsWith("routes.json", StringComparison.Ordinal));
            if (name != null)
            {
                using var s = asm.GetManifestResourceStream(name)!;
                using var r = new StreamReader(s);
                string embedded = r.ReadToEnd();
                // Seed an editable copy on first run so the user can customize it.
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, embedded);
                    Logger.LogInfo($"Seeded default route graph to {path}");
                }
                catch (Exception ex) { Logger.LogWarning($"Could not seed routes.json: {ex.Message}"); }
                return JsonConvert.DeserializeObject<RouteGraph>(embedded);
            }
            return null;
        }
        catch (Exception e)
        {
            Logger.LogError($"LoadRoutes: {e}");
            return null;
        }
    }

    private static void CollectFields(RouteGraph graph, HashSet<string> bools, HashSet<string> ints)
    {
        foreach (var node in graph.Nodes)
        {
            Collect(node.Requires, bools, ints);
            Collect(node.CompleteWhen, bools, ints);
        }
    }

    private static void Collect(ConditionSet? set, HashSet<string> bools, HashSet<string> ints)
    {
        if (set == null) return;
        foreach (var token in set.All) AddToken(token, bools, ints);
        foreach (var token in set.Any) AddToken(token, bools, ints);
        foreach (var token in set.Checks)
            if (token.StartsWith("SavedFlea", StringComparison.Ordinal)) bools.Add(token);
    }

    private static void AddToken(string token, HashSet<string> bools, HashSet<string> ints)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        var t = token.TrimStart('!').Trim();
        bool hasCmp = t.Contains(">=") || t.Contains("<=") || t.Contains("==") || t.Contains(">") || t.Contains("<");
        if (hasCmp) ints.Add(t.Split('>', '<', '=')[0].Trim());
        else if (!t.StartsWith("fleaCount", StringComparison.OrdinalIgnoreCase)) bools.Add(t);
    }

}
