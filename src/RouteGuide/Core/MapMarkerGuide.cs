using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using RouteGuide.Data;
using UnityEngine;
using UnityEngine.SceneManagement;

#pragma warning disable CS0618 // Broad Unity-version compatibility: keeps legacy lookup fallbacks.

namespace RouteGuide.Core;

/// <summary>
/// Marks the route target on the in-game QuickMap (left shoulder button) and works
/// out which exit of the current scene leads toward it.
///
/// Anchors come from the GameMapScene components actually instantiated on the map:
/// each is the sprite that draws one room, so its transform is the ground truth for
/// "where is this scene on the map". GameMap.GetSceneInfo is only a secondary source
/// (in this build it returns a position but a null scene object).
/// </summary>
public sealed class MapMarkerGuide
{
    private sealed class Anchor
    {
        public Vector3 World;
        public Transform? Parent;
        public Vector3 Local;
        public SpriteRenderer? Renderer;
        public Transform? SceneTransform;
    }

    private sealed class MapSceneEntry
    {
        public string Name = "";
        public Transform? Transform;
    }

    private readonly ManualLogSource _log;
    private readonly Dictionary<string, Anchor?> _anchorCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _teleportScenes = new();
    private readonly List<MapSceneEntry> _mapScenes = new();

    private RouteNode? _target;
    private UnityEngine.Object? _gameMap;
    private Type? _gameMapType;
    private GameObject? _marker;
    private GameObject? _exitMarker;
    private TransitionPoint? _exitPoint;
    private Sprite? _routeMarkerSprite;

    private string _lastScene = "";
    private string _lastArea = "";
    private string _lastLogKey = "";
    private float _tickAccum;
    private float _nextRetryAt;
    private float _scanAt = -999f;
    private bool _loggedNoMap;
    private bool _loggedSceneList;
    private bool _loggedMarkerFail;
    private bool _wasQuickMapOpen;
    private System.Reflection.FieldInfo? _displayingCompassField;
    private readonly FastTravelGraph _travelGraph;
    private string _lastTargetScene = "";
    private string _coarseZone = "";
    private string _coarseTargetId = "";

    private const float TickInterval = 0.25f;
    private const float RetryInterval = 5f;
    private const float RescanInterval = 15f;

    /// <summary>Chinese hint for the exit to take in the current scene.</summary>
    public string SuggestedExit { get; private set; } = "";

    /// <summary>True while the QuickMap UI is displayed.</summary>
    public bool IsQuickMapOpen { get; private set; }

    /// <summary>World-space position of the recommended exit door in the current scene, if any.</summary>
    public Vector3? ExitWorldPosition => _exitPoint != null ? (Vector3?)_exitPoint.transform.position : null;

    public MapMarkerGuide(ManualLogSource log)
    {
        _log = log;
        _travelGraph = new FastTravelGraph(log);
    }

    public void SetTarget(RouteNode? target)
    {
        if (target?.Id != _target?.Id || target?.MapArea != _target?.MapArea)
        {
            _anchorCache.Clear();
            _teleportScenes.Clear();
            _mapScenes.Clear();
            _scanAt = -999f;
            _lastScene = "";
            _lastArea = "";
            _lastLogKey = "";
            _lastTargetScene = "";
            _coarseZone = "";
            _coarseTargetId = "";
        }
        _target = target;
        if (target == null && _marker != null)
        {
            _marker.SetActive(false);
            SuggestedExit = "";
        }
        if (target == null)
        {
            _exitPoint = null;
            HideExitMarker();
        }
    }

    // ---------------------------------------------------------------- GameMap

    private void EnsureGameMap()
    {
        if (_gameMap != null) return;
        try
        {
            _gameMapType ??= AccessTools.TypeByName("GameMap");
            if (_gameMapType == null)
            {
                if (!_loggedNoMap) { _loggedNoMap = true; _log.LogWarning("[MapMarker] 程序集里没有 GameMap 类型"); }
                return;
            }

            // Include inactive objects: the QuickMap UI root is inactive while closed.
            try
            {
                var all = UnityEngine.Object.FindObjectsOfType(_gameMapType, true);
                if (all != null && all.Length > 0) _gameMap = all[0];
            }
            catch { /* older runtime without the overload */ }

            if (_gameMap == null)
            {
                var res = Resources.FindObjectsOfTypeAll(_gameMapType);
                if (res != null)
                    foreach (var o in res)
                    {
                        if (o == null) continue;
                        if (o is Component c && !c.gameObject.scene.IsValid()) continue;
                        _gameMap = o;
                        break;
                    }
            }

            if (_gameMap != null)
            {
                _loggedNoMap = false;
                _log.LogInfo("[MapMarker] 已找到游戏地图对象 GameMap");
            }
            else if (!_loggedNoMap)
            {
                _loggedNoMap = true;
                _log.LogInfo("[MapMarker] 游戏地图尚未创建，稍后重试");
            }
        }
        catch (Exception e)
        {
            if (!_loggedNoMap) { _loggedNoMap = true; _log.LogWarning($"[MapMarker] 获取 GameMap 异常：{e.Message}"); }
        }
    }

    // ------------------------------------------------------------------- Tick

    public void Tick(float deltaTime)
    {
        _tickAccum += deltaTime;
        if (_tickAccum < TickInterval) return;
        _tickAccum = 0f;

        EnsureGameMap();
        if (_gameMap == null) return;

        IsQuickMapOpen = ReadBoolField("displayingCompass");
        if (IsQuickMapOpen != _wasQuickMapOpen)
        {
            _wasQuickMapOpen = IsQuickMapOpen;
            bool tm = _marker != null && _marker.activeInHierarchy;
            bool em = _exitMarker != null && _exitMarker.activeInHierarchy;
            _log.LogInfo($"[MapMarker] QuickMap displayed={IsQuickMapOpen} targetMarkerActive={tm} exitMarkerActive={em} exitMarkerPos={(_exitMarker != null ? _exitMarker.transform.localPosition.ToString() : "none")}");
        }

        string scene = SceneManager.GetActiveScene().name;
        string area = _target?.MapArea ?? "";
        if (string.IsNullOrEmpty(area))
        {
            SuggestedExit = "";
            _exitPoint = null;
            HideExitMarker();
            return;
        }

        bool changed = scene != _lastScene || area != _lastArea;
        // A missing marker retries on a timer instead of every tick (avoids log spam).
        bool retry = _marker == null && Time.unscaledTime >= _nextRetryAt;
        if (changed || retry)
        {
            _lastScene = scene;
            _lastArea = area;
            Refresh(scene, area);
            if (_marker == null) _nextRetryAt = Time.unscaledTime + RetryInterval;
        }

        // The exit marker is only visible while the map UI is open; don't spend
        // reflection work on it during normal gameplay.
        if (IsQuickMapOpen) UpdateExitMarker();
    }

    private bool ReadBoolField(string fieldName)
    {
        try
        {
            var f = _displayingCompassField ??= AccessTools.Field(_gameMapType, fieldName);
            return f != null && _gameMap != null && (bool)f.GetValue(_gameMap)!;
        }
        catch { return false; }
    }

    private void Refresh(string currentScene, string area)
    {
        _exitPoint = null;
        try
        {
            string? targetScene = FindSceneForTarget(_target, currentScene);
            if (string.IsNullOrEmpty(targetScene))
            {
                SuggestedExit = $"目标区域「{area}」地图尚未解锁";
                HideMarker();
                HideExitMarker();
                LogOnce($"none|{currentScene}|{area}",
                    $"[MapMarker] 区域 {area} 未找到可用房间（传送表 {_teleportScenes.Count} 个 / 地图贴图 {_mapScenes.Count} 个）");
                return;
            }

            var targetAnchor = GetAnchor(targetScene!);
            var curAnchor = GetAnchor(currentScene);
            _lastTargetScene = targetScene!;

            if (targetAnchor != null)
                EnsureMarker(targetAnchor!);
            else
                HideMarker();

            SuggestedExit = BuildExitHint(currentScene, targetScene!, curAnchor, targetAnchor);

            // Keep the exit marker ready for the new room immediately, even while
            // the map is closed; otherwise the first quick map after a door would
            // still show the previous room's exit until the next tick.
            UpdateExitMarker();

            string posText = targetAnchor != null
                ? $"贴图世界坐标=({targetAnchor.World.x:F2}, {targetAnchor.World.y:F2})，父节点={targetAnchor.Parent?.name ?? "无"}"
                : "该房间无地图贴图";
            LogOnce($"{currentScene}|{targetScene}|{SuggestedExit}|{posText}",
                $"[MapMarker] {currentScene} → {targetScene}（{area}）{posText} 出口提示：{SuggestedExit}");
        }
        catch (Exception e)
        {
            LogOnce($"err|{currentScene}|{area}", $"[MapMarker] 刷新失败：{e.Message}");
        }
    }

    private void LogOnce(string key, string message)
    {
        if (key == _lastLogKey) return;
        _lastLogKey = key;
        _log.LogInfo(message);
    }

    // ------------------------------------------------------------ scene names

    /// <summary>Names registered by the game's teleport map (visited scenes only).</summary>
    private void LoadTeleportScenes()
    {
        if (_teleportScenes.Count > 0) return;
        try
        {
            var stmType = AccessTools.TypeByName("SceneTeleportMap");
            var getMap = AccessTools.Method(stmType, "GetTeleportMap", Type.EmptyTypes);
            if (getMap?.Invoke(null, null) is IDictionary dict)
                foreach (DictionaryEntry entry in dict)
                    if (entry.Key is string s && s.Length > 0) _teleportScenes.Add(s);
        }
        catch (Exception e)
        {
            _log.LogDebug($"[MapMarker] SceneTeleportMap 读取失败：{e.Message}");
        }

        if (!_loggedSceneList && _teleportScenes.Count > 0)
        {
            _loggedSceneList = true;
            _log.LogInfo($"[MapMarker] 传送表登记 {_teleportScenes.Count} 个场景名");
        }
    }

    /// <summary>
    /// Scan every GameMapScene instantiated on the map. These are the room sprites
    /// themselves and are the only reliable anchor source in this build.
    /// </summary>
    private void ScanMapScenes()
    {
        // Room sprites are static after load; one full scan is enough. Only retry
        // while the hierarchy is still incomplete.
        if (_mapScenes.Count > 100) return;
        if (_mapScenes.Count > 0 && Time.unscaledTime - _scanAt < RescanInterval) return;
        _scanAt = Time.unscaledTime;

        try
        {
            var type = AccessTools.TypeByName("GameMapScene");
            if (type == null) return;

            var objs = Resources.FindObjectsOfTypeAll(type);
            if (objs == null) return;

            var nameGetter = AccessTools.Method(type, "get_Name", Type.EmptyTypes);
            int before = _mapScenes.Count;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in _mapScenes) seen.Add(e.Name);

            foreach (var o in objs)
            {
                if (o is not Component comp || comp == null) continue;
                // Assets (prefabs) have no valid scene; only live map objects count.
                if (!comp.gameObject.scene.IsValid()) continue;

                string? name = null;
                try { name = nameGetter?.Invoke(o, null) as string; } catch { }
                if (string.IsNullOrEmpty(name)) name = comp.gameObject.name;
                if (string.IsNullOrEmpty(name)) continue;
                if (!seen.Add(name!)) continue;

                _mapScenes.Add(new MapSceneEntry { Name = name!, Transform = comp.transform });
            }

            if (_mapScenes.Count != before)
                _log.LogInfo($"[MapMarker] 地图贴图扫描：{_mapScenes.Count} 个房间对象");
        }
        catch (Exception e)
        {
            _log.LogDebug($"[MapMarker] 扫描 GameMapScene 失败：{e.Message}");
        }
    }

    private static readonly string[] SkipMarkers =
    {
        "Destroyed", "Challenge", "Bench", "Boss", "Cocoon", "Arena",
        "Menu", "Intro", "Tut_", "Pre_", "Cutscene", "Dream",
    };

    private static bool IsSecondary(string name)
    {
        foreach (var k in SkipMarkers)
            if (name.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    /// <summary>Pick the closest usable room in the target area (Cradle → Cradle_01).</summary>
    private string? FindSceneInArea(string area, string currentScene)
    {
        LoadTeleportScenes();
        ScanMapScenes();

        var curAnchor = GetAnchor(currentScene);

        string? best = null;
        float bestDist = float.MaxValue;
        // Two passes: prefer "normal" rooms with a real map sprite, then anything.
        for (int pass = 0; pass < 2 && best == null; pass++)
        {
            bool requireAnchor = pass == 0;
            foreach (var name in CandidateNames())
            {
                if (string.IsNullOrEmpty(name)) continue;
                if (!name.StartsWith(area, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(name, currentScene, StringComparison.OrdinalIgnoreCase)) continue;
                if (IsSecondary(name)) continue;

                var anchor = GetAnchor(name);
                if (requireAnchor && anchor == null) continue;

                float dist = anchor != null && curAnchor != null
                    ? (anchor.World - curAnchor.World).sqrMagnitude
                    : (anchor != null ? anchor.World.sqrMagnitude : name.Length);
                if (dist < bestDist) { bestDist = dist; best = name; }
            }
        }
        if (best != null) return best;

        // Fallback: match the game's MapZone for the area key (Cradle → CRADLE).
        string zoneKey = area.Replace(" ", "_").ToUpperInvariant();
        foreach (var name in CandidateNames())
        {
            var zone = GetSceneMapZone(name);
            if (zone != null && string.Equals(zone, zoneKey, StringComparison.OrdinalIgnoreCase) && !IsSecondary(name))
                return name;
        }

        LogCandidates(area);
        return null;
    }

    /// <summary>
    /// Pick the room for the current target. An explicit scene hint in routes.json
    /// (e.g. Cog_09 for the Architect's Melody) wins, so the marker lands on the
    /// concrete room instead of an arbitrary room in the same map area.
    /// </summary>
    private string? FindSceneForTarget(RouteNode? target, string currentScene)
    {
        LoadTeleportScenes();
        ScanMapScenes();

        if (target != null && target.Scenes.Count > 0)
        {
            var curAnchor = GetAnchor(currentScene);
            string? best = null;
            float bestDist = float.MaxValue;
            foreach (var hint in target.Scenes)
            {
                if (string.IsNullOrEmpty(hint)) continue;
                var anchor = GetAnchor(hint);
                if (anchor == null) continue;
                float dist = curAnchor != null ? (anchor.World - curAnchor.World).sqrMagnitude : 0f;
                if (dist < bestDist) { bestDist = dist; best = hint; }
            }
            if (best != null) return best;
        }

        return FindSceneInArea(target?.MapArea ?? "", currentScene);
    }

    /// <summary>Union of map-sprite rooms (preferred) and teleport-registered scenes.</summary>
    private IEnumerable<string> CandidateNames()
    {
        foreach (var e in _mapScenes) yield return e.Name;
        foreach (var n in _teleportScenes) yield return n;
    }

    /// <summary>One-shot dump of what the area actually offers, for troubleshooting.</summary>
    private void LogCandidates(string area)
    {
        var lines = new List<string>();
        foreach (var name in CandidateNames())
        {
            if (string.IsNullOrEmpty(name)) continue;
            if (!name.StartsWith(area, StringComparison.OrdinalIgnoreCase)) continue;
            if (lines.Count >= 8) break;
            lines.Add($"{name}{(IsSecondary(name) ? "(次)" : "")}{(GetAnchor(name) != null ? "[有贴图]" : "")}");
        }
        LogOnce($"cand|{area}", $"[MapMarker] 区域 {area} 候选：{(lines.Count == 0 ? "无" : string.Join("、", lines))}");
    }

    private string? GetSceneMapZone(string sceneName)
    {
        try
        {
            var zm = AccessTools.Method(_gameMapType, "GetMapZoneFromSceneName", new[] { typeof(string) });
            var v = zm?.Invoke(_gameMap, new object[] { sceneName });
            return v?.ToString();
        }
        catch { return null; }
    }

    // ---------------------------------------------------------- scene anchors

    /// <summary>Map position of a room: prefer the live map sprite, fall back to GameMap.GetSceneInfo.</summary>
    private Anchor? GetAnchor(string sceneName)
    {
        if (string.IsNullOrEmpty(sceneName)) return null;
        if (_anchorCache.TryGetValue(sceneName, out var cached)) return cached;
        if (_gameMap == null || _gameMapType == null) return null;

        Anchor? anchor = null;

        // 1) Live GameMapScene sprite (the room actually drawn on the map).
        foreach (var e in _mapScenes)
        {
            if (e.Transform == null) continue;
            if (!string.Equals(e.Name, sceneName, StringComparison.OrdinalIgnoreCase)) continue;
            var t = e.Transform;
            anchor = new Anchor
            {
                World = t.position,
                Parent = t.parent,
                Local = t.localPosition,
                Renderer = t.GetComponent<SpriteRenderer>() ?? t.GetComponentInChildren<SpriteRenderer>(true),
                SceneTransform = t,
            };
            break;
        }

        // 2) GameMap.GetSceneInfo (returns a position even when the object is null).
        if (anchor == null)
        {
            try
            {
                string? zoneName = GetSceneMapZone(sceneName);
                var zoneType = AccessTools.TypeByName("MapZone");
                var method = AccessTools.Method(_gameMapType, "GetSceneInfo");
                if (zoneName != null && zoneType != null && method != null && Enum.IsDefined(zoneType, zoneName))
                {
                    object zone = Enum.Parse(zoneType, zoneName);
                    object?[] args = { sceneName, zone, null, null, new Vector2() };
                    method.Invoke(_gameMap, args);
                    if (args[3] is GameObject obj && obj != null)
                    {
                        var t = obj.transform;
                        anchor = new Anchor
                        {
                            World = t.position,
                            Parent = t.parent,
                            Local = t.localPosition,
                            Renderer = t.GetComponent<SpriteRenderer>() ?? t.GetComponentInChildren<SpriteRenderer>(true),
                            SceneTransform = t,
                        };
                    }
                }
            }
            catch (Exception e)
            {
                _log.LogDebug($"[MapMarker] GetSceneInfo({sceneName}) 失败：{e.Message}");
            }
        }

        // Only cache successes: a null may just mean the map hierarchy was not
        // initialized yet (e.g. during the title screen), and caching it would
        // permanently hide the marker for that room.
        if (anchor != null) _anchorCache[sceneName] = anchor;
        return anchor;
    }

    // --------------------------------------------------------------- marker

    /// <summary>
    /// Place a gold marker beside the target room's own map sprite: same parent and
    /// same local position, so it sits exactly on that room whatever space the map uses.
    /// </summary>
    private void EnsureMarker(Anchor anchor)
    {
        try
        {
            if (_marker == null)
            {
                var sr = CreateRouteMarker("RouteGuideTargetMarker", anchor.Renderer, anchor.Parent,
                    new Color(1f, 0.88f, 0.12f, 1f), 1.60f);
                _marker = sr.gameObject;
                _loggedMarkerFail = false;
                _log.LogInfo($"[MapMarker] 目标标记已创建（自绘 SpriteRenderer，排序层={sr.sortingLayerID}/{sr.sortingOrder}，父节点={anchor.Parent?.name ?? "无"}）");
            }

            if (anchor.Parent != null)
            {
                if (_marker.transform.parent != anchor.Parent)
                    _marker.transform.SetParent(anchor.Parent, false);
                _marker.transform.localPosition = anchor.Local;
                SetWorldSize(_marker.transform, anchor.Parent, MarkerWorldSize(anchor.Renderer, 1.60f));
            }
            else
            {
                _marker.transform.SetParent(null, true);
                _marker.transform.position = anchor.World;
            }

            if (!_marker.activeSelf) _marker.SetActive(true);
        }
        catch (Exception e)
        {
            if (!_loggedMarkerFail) { _loggedMarkerFail = true; _log.LogWarning($"[MapMarker] 放置标记失败：{e.Message}"); }
        }
    }

    private void HideMarker()
    {
        if (_marker != null && _marker.activeSelf) _marker.SetActive(false);
    }

    // ------------------------------------------------------------ marker art

    /// <summary>
    /// Build our own map marker instead of cloning the game's compass object:
    /// a bold white ring with a diamond in the middle (tinted per marker type).
    /// A plain SpriteRenderer under the map-zone parent renders reliably with the
    /// map camera, while the cloned compass object proved to be invisible.
    /// </summary>
    private Sprite GetRouteMarkerSprite()
    {
        if (_routeMarkerSprite != null) return _routeMarkerSprite;
        const int size = 64;
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        var px = new Color32[size * size];
        float c = (size - 1) * 0.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - c, dy = y - c;
                float r = Mathf.Sqrt(dx * dx + dy * dy);
                float man = Mathf.Abs(dx) + Mathf.Abs(dy);
                bool ink = (r >= 24f && r <= 30f) || (man <= 11f);
                px[y * size + x] = ink ? new Color32(255, 255, 255, 255) : new Color32(0, 0, 0, 0);
            }
        }
        tex.SetPixels32(px);
        tex.Apply();
        tex.filterMode = FilterMode.Bilinear;
        tex.wrapMode = TextureWrapMode.Clamp;
        _routeMarkerSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), size);
        return _routeMarkerSprite;
    }

    private SpriteRenderer? FindCompassRenderer()
    {
        try
        {
            var compass = AccessTools.Field(_gameMapType, "compassIcon")?.GetValue(_gameMap) as GameObject;
            if (compass == null) return null;
            return compass.GetComponent<SpriteRenderer>() ?? compass.GetComponentInChildren<SpriteRenderer>(true);
        }
        catch { return null; }
    }

    /// <summary>Desired marker size in world units, based on the game's own compass icon.</summary>
    private float MarkerWorldSize(SpriteRenderer? sceneRenderer, float mult)
    {
        var compassSr = FindCompassRenderer();
        if (compassSr != null)
        {
            var b = compassSr.bounds.size;
            float s = Mathf.Max(b.x, b.y);
            if (s > 1e-4f) return s * mult;
        }
        if (sceneRenderer != null)
        {
            var b = sceneRenderer.bounds.size;
            float s = Mathf.Max(b.x, b.y);
            if (s > 1e-4f) return s * 0.22f * mult;
        }
        return 3f * mult;
    }

    private SpriteRenderer CreateRouteMarker(string name, SpriteRenderer? templateSr, Transform? parent, Color color, float sizeMult)
    {
        var go = new GameObject(name);
        var template = templateSr ?? FindCompassRenderer();
        if (template != null) go.layer = template.gameObject.layer;
        if (parent != null) go.transform.SetParent(parent, false);
        var sr = go.AddComponent<SpriteRenderer>();
        sr.sprite = GetRouteMarkerSprite();
        sr.color = color;
        if (template != null)
        {
            sr.sharedMaterial = template.sharedMaterial;
            sr.sortingLayerID = template.sortingLayerID;
            // Draw above room art, map pins and the player's compass/Hornet icon
            // (the old marker could be hidden under the player icon when standing
            // on the door).
            sr.sortingOrder = 30000;
        }
        go.transform.localRotation = Quaternion.identity;
        SetWorldSize(go.transform, parent, MarkerWorldSize(templateSr, sizeMult));
        return sr;
    }

    private static void SetWorldSize(Transform marker, Transform? parent, float worldSize)
    {
        Vector3 ps = parent != null ? parent.lossyScale : Vector3.one;
        float sx = Mathf.Abs(ps.x) > 1e-6f ? worldSize / ps.x : worldSize;
        float sy = Mathf.Abs(ps.y) > 1e-6f ? worldSize / ps.y : worldSize;
        marker.localScale = new Vector3(sx, sy, 1f);
    }

    // ---------------------------------------------------------- exit marker

    /// <summary>
    /// Convert a world position in the current scene into the GameMap-local space
    /// the compass icon uses, by calling the game's own GetMapPosition. This keeps
    /// the exit marker on the exact door of the current room's map sprite.
    /// </summary>
    private Vector2? GetCurrentSceneMapPosition(Vector3 worldPos)
    {
        if (_gameMap == null || _gameMapType == null) return null;
        try
        {
            var sceneType = AccessTools.TypeByName("GameMapScene");
            if (sceneType == null) return null;
            var scene = AccessTools.Field(_gameMapType, "currentScene")?.GetValue(_gameMap);
            var sceneObj = AccessTools.Field(_gameMapType, "currentSceneObj")?.GetValue(_gameMap) as GameObject;
            if (scene == null || sceneObj == null) return null;
            var scenePosObj = AccessTools.Field(_gameMapType, "currentScenePos")?.GetValue(_gameMap);
            var sceneSizeObj = AccessTools.Field(_gameMapType, "currentSceneSize")?.GetValue(_gameMap);
            if (scenePosObj is not Vector2 scenePos || sceneSizeObj is not Vector2 sceneSize) return null;
            if (sceneSize.x <= 0f || sceneSize.y <= 0f) return null;

            var method = AccessTools.Method(_gameMapType, "GetMapPosition");
            if (method == null) return null;
            var result = method.Invoke(_gameMap, new object?[]
            {
                new Vector2(worldPos.x, worldPos.y), scene, sceneObj, scenePos, sceneSize
            });
            if (result is Vector2 pos && !float.IsNaN(pos.x) && !float.IsNaN(pos.y) && pos.x > -999f)
                return pos;
        }
        catch (Exception e)
        {
            LogOnce($"exitpos|{e.Message}", $"[MapMarker] 出口坐标计算失败：{e.Message}");
        }
        return null;
    }

    private string ZoneOf(string scene)
    {
        if (string.IsNullOrEmpty(scene)) return "";
        string? z = GetSceneMapZone(scene);
        if (!string.IsNullOrEmpty(z) && !z.Equals("NONE", StringComparison.OrdinalIgnoreCase)) return z!;
        int i = scene.IndexOf('_');
        return i > 0 ? scene.Substring(0, i) : scene;
    }

    private Component? FindNextAreaDisplay(Anchor boundaryAnchor, Anchor? targetAnchor)
    {
        try
        {
            var type = AccessTools.TypeByName("MapNextAreaDisplay");
            if (type == null || boundaryAnchor.SceneTransform == null) return null;
            var comps = boundaryAnchor.SceneTransform.GetComponentsInChildren(type, true);
            if (comps == null || comps.Length == 0) return null;
            Component? best = null;
            float bestDist = float.MaxValue;
            foreach (var c in comps)
            {
                if (c == null) continue;
                if (targetAnchor == null) return c;
                float d = (c.transform.position - targetAnchor.World).sqrMagnitude;
                if (d < bestDist) { bestDist = d; best = c; }
            }
            return best;
        }
        catch { return null; }
    }

    /// <summary>
    /// Coarse map guidance: only when the target is in another map zone, place one
    /// orange marker at the entrance to that next map zone (the game's own
    /// "Next Area" arrow when available). It stays put while roaming inside the
    /// current map zone; only a map-zone change or route-target change moves it.
    /// The green marker remains the final target room.
    /// </summary>
    private void UpdateExitMarker()
    {
        if (_target == null || string.IsNullOrEmpty(_lastScene) || string.IsNullOrEmpty(_lastTargetScene))
        {
            HideExitMarker();
            return;
        }

        try
        {
            string curZone = ZoneOf(_lastScene);
            string tgtZone = ZoneOf(_lastTargetScene);
            string tid = _target.Id;
            if (string.Equals(curZone, tgtZone, StringComparison.OrdinalIgnoreCase))
            {
                _coarseZone = curZone;
                _coarseTargetId = tid;
                HideExitMarker();
                return;
            }

            // Keep the marker fixed while we remain in the same map zone.
            if (_coarseZone == curZone && _coarseTargetId == tid && _exitMarker != null)
                return;
            _coarseZone = curZone;
            _coarseTargetId = tid;

            // If the first step is Bellway/Tube fast travel, there is no next-map
            // entrance door to mark; the top banner names the station to use.
            _travelGraph.NextScene(_lastScene, _lastTargetScene, out bool viaFast, out _, out _);
            if (viaFast)
            {
                HideExitMarker();
                return;
            }

            string boundary = _travelGraph.FindAreaBoundaryScene(_lastScene, _lastTargetScene, ZoneOf, out _) ?? "";
            if (string.IsNullOrEmpty(boundary))
            {
                HideExitMarker();
                return;
            }

            var boundaryAnchor = GetAnchor(boundary);
            var targetAnchor = GetAnchor(_lastTargetScene);
            if (boundaryAnchor == null)
            {
                HideExitMarker();
                return;
            }

            Transform? parent = boundaryAnchor.Parent;
            Vector3 localPos = boundaryAnchor.Local;
            var nextAreaDisplay = FindNextAreaDisplay(boundaryAnchor, targetAnchor);
            if (nextAreaDisplay != null)
            {
                parent = nextAreaDisplay.transform.parent;
                localPos = nextAreaDisplay.transform.localPosition;
            }

            if (_exitMarker == null)
            {
                var sr = CreateRouteMarker("RouteGuideAreaMarker", boundaryAnchor.Renderer, parent,
                    new Color(1f, 0.88f, 0.12f, 1f), 1.60f);
                _exitMarker = sr.gameObject;
                _log.LogInfo($"[MapMarker] 区域入口标记已创建 → {boundary}");
            }

            if (parent != null)
            {
                if (_exitMarker.transform.parent != parent)
                    _exitMarker.transform.SetParent(parent, false);
                _exitMarker.transform.localPosition = localPos;
                SetWorldSize(_exitMarker.transform, parent, MarkerWorldSize(boundaryAnchor.Renderer, 1.60f));
            }
            else
            {
                _exitMarker.transform.SetParent(null, true);
                _exitMarker.transform.position = localPos;
            }
            if (!_exitMarker.activeSelf) _exitMarker.SetActive(true);
        }
        catch (Exception e)
        {
            LogOnce($"exitmarker|{e.Message}", $"[MapMarker] 放置出口标记失败：{e.Message}");
        }
    }

    private void HideExitMarker()
    {
        if (_exitMarker != null && _exitMarker.activeSelf) _exitMarker.SetActive(false);
    }

    /// <summary>Give a marker the compass icon's screen size regardless of its parent's scale.</summary>
    private static void ApplyMarkerScale(Transform marker, Transform parent, Vector3 desiredWorldScale)
    {
        var ps = parent.lossyScale;
        marker.localScale = new Vector3(
            Mathf.Abs(ps.x) > 1e-6f ? desiredWorldScale.x / ps.x : desiredWorldScale.x,
            Mathf.Abs(ps.y) > 1e-6f ? desiredWorldScale.y / ps.y : desiredWorldScale.y,
            Mathf.Abs(ps.z) > 1e-6f ? desiredWorldScale.z / ps.z : desiredWorldScale.z);
    }

    // ----------------------------------------------------------- exit choice

    /// <summary>
    /// Choose the exit whose next room lies most in the direction of the target
    /// (angle first, distance as tie-break), then describe it in Chinese.
    /// </summary>
    private string BuildExitHint(string currentScene, string targetScene, Anchor? curAnchor, Anchor? targetAnchor)
    {
        _exitPoint = null;
        try
        {
            if (string.Equals(currentScene, targetScene, StringComparison.OrdinalIgnoreCase))
                return "已到达目标区域，跟着金色标记走";

            var hero = HeroController.instance;
            Vector3 heroPos = hero != null ? hero.transform.position : Vector3.zero;

            var tps = UnityEngine.Object.FindObjectsOfType<TransitionPoint>();
            if (tps == null || tps.Length == 0) return $"前往 {targetScene}";

            // Prefer the precomputed room graph (door transitions + elevators +
            // unlocked Bellway/Tube fast travel) over pure map-direction guessing.
            string? graphNext = _travelGraph.NextScene(currentScene, targetScene,
                out bool viaFast, out string network, out string stationLabel);
            if (!string.IsNullOrEmpty(graphNext))
            {
                if (viaFast)
                {
                    _exitPoint = null;
                    return $"到{network}站快速旅行前往 {stationLabel}";
                }

                string? special = SpecialTransitionHint(currentScene, graphNext);
                foreach (var tp in tps)
                {
                    if (tp == null || string.IsNullOrEmpty(tp.targetScene)) continue;
                    if (!tp.isActiveAndEnabled) continue;
                    if (!string.Equals(tp.targetScene, graphNext, StringComparison.OrdinalIgnoreCase)) continue;
                    _exitPoint = tp;
                    if (special != null) return special;
                    Vector2 gdir = (Vector2)(tp.transform.position - heroPos);
                    string gs = DirectionWord(gdir);
                    string ggate = tp.targetScene;
                    return gs.Length == 0 ? $"前往 {ggate}" : $"走{gs}的门 → {ggate}";
                }
                if (special != null) return special;
            }

            Vector2 dirTarget = curAnchor != null && targetAnchor != null
                ? (Vector2)(targetAnchor!.World - curAnchor!.World)
                : Vector2.right;
            if (dirTarget.sqrMagnitude < 1e-6f) dirTarget = Vector2.right;

            TransitionPoint? best = null;
            float bestScore = float.MinValue;
            TransitionPoint? exact = null;

            foreach (var tp in tps)
            {
                if (tp == null || string.IsNullOrEmpty(tp.targetScene)) continue;
                if (!tp.isActiveAndEnabled) continue;
                if (string.Equals(tp.targetScene, targetScene, StringComparison.OrdinalIgnoreCase))
                {
                    exact = tp;
                    break;
                }

                var anchor = GetAnchor(tp.targetScene);
                if (anchor == null || curAnchor == null) continue;

                Vector2 toExit = (Vector2)(anchor.World - curAnchor.World);
                if (toExit.sqrMagnitude < 1e-6f) continue;

                float cos = Vector2.Dot(toExit.normalized, dirTarget.normalized);
                float score = cos - 0.0005f * toExit.magnitude;
                if (score > bestScore) { bestScore = score; best = tp; }
            }

            var chosen = exact ?? best;
            if (chosen == null) return $"前往 {targetScene}";
            _exitPoint = chosen;

            Vector2 dir = (Vector2)(chosen.transform.position - heroPos);
            string side;
            if (dir.sqrMagnitude < 0.0001f) side = "";
            else if (Mathf.Abs(dir.x) >= Mathf.Abs(dir.y)) side = dir.x >= 0 ? "右侧" : "左侧";
            else side = dir.y >= 0 ? "上方" : "下方";

            string gate = string.IsNullOrEmpty(chosen.targetScene) ? "出口" : chosen.targetScene;
            return side.Length == 0 ? $"前往 {gate}" : $"走{side}的门 → {gate}";
        }
        catch (Exception e)
        {
            _log.LogDebug($"[MapMarker] 出口判定失败：{e.Message}");
            return "";
        }
    }

    public void Dispose()
    {
        if (_marker != null) UnityEngine.Object.Destroy(_marker);
        _marker = null;
        if (_exitMarker != null) UnityEngine.Object.Destroy(_exitMarker);
        _exitMarker = null;
    }

    private static string DirectionWord(Vector2 dir)
    {
        if (dir.sqrMagnitude < 0.0001f) return "";
        if (Mathf.Abs(dir.x) >= Mathf.Abs(dir.y)) return dir.x >= 0 ? "右侧" : "左侧";
        return dir.y >= 0 ? "上方" : "下方";
    }

    /// <summary>Hand-written hint for transitions whose direction alone is misleading.</summary>
    private static string? SpecialTransitionHint(string currentScene, string nextScene)
    {
        if (currentScene.Equals("Cog_Dancers", StringComparison.OrdinalIgnoreCase) &&
            nextScene.Equals("Cog_04", StringComparison.OrdinalIgnoreCase))
            return "落到下层 Cog_04：左侧下到底，再从右侧爬上去";
        if (currentScene.Equals("Cog_04", StringComparison.OrdinalIgnoreCase) &&
            nextScene.Equals("Cog_08", StringComparison.OrdinalIgnoreCase))
            return "沿右侧平台爬到顶，进右上门 → Cog_08";
        if (currentScene.Equals("Cog_Dancers", StringComparison.OrdinalIgnoreCase) &&
            nextScene.Equals("Cog_08", StringComparison.OrdinalIgnoreCase))
            return "用飞针钩环上到上层，进右边的门 → Cog_08";
        return null;
    }
}
