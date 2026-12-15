using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Logging;
using Newtonsoft.Json;

namespace RouteGuide.Core;

/// <summary>
/// Scene-level travel graph used to pick the next door. Edges come from real
/// room-to-room transitions (including elevators/lifts) extracted from the game's
/// scene data. On top of that, unlocked Bellway (钟道) and Tube (管道) stations are
/// connected as fast-travel edges, so the guide can recommend using the subway
/// instead of walking through dozens of rooms.
/// </summary>
public sealed class FastTravelGraph
{
    private sealed class GraphFile
    {
        public Dictionary<string, List<string>> Edges { get; set; } = new();
        public Dictionary<string, string> BellwayStations { get; set; } = new();
        public Dictionary<string, string> TubeStations { get; set; } = new();
        public Dictionary<string, string> StationNames { get; set; } = new();
        public List<ConditionalEdge> ConditionalEdges { get; set; } = new();
    }

    private sealed class ConditionalEdge
    {
        public string From { get; set; } = "";
        public string To { get; set; } = "";
        public string RequiresVisited { get; set; } = "";
        public List<string> RequiresAll { get; set; } = new();
    }

    private readonly ManualLogSource _log;
    private readonly Dictionary<string, List<string>> _edges = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _bellway = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _tube = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ConditionalEdge> _conditional = new();

    public bool Loaded => _edges.Count > 0;

    public FastTravelGraph(ManualLogSource log)
    {
        _log = log;
        try
        {
            string? json = null;
            string path = Path.Combine(Paths.ConfigPath, "RouteGuide", "map_graph.json");
            if (File.Exists(path)) json = File.ReadAllText(path);
            if (json == null)
            {
                var asm = typeof(FastTravelGraph).Assembly;
                string? name = Array.Find(asm.GetManifestResourceNames(),
                    n => n.EndsWith("map_graph.json", StringComparison.OrdinalIgnoreCase));
                if (name != null)
                {
                    using var s = asm.GetManifestResourceStream(name)!;
                    using var r = new StreamReader(s);
                    json = r.ReadToEnd();
                }
            }
            if (json == null)
            {
                _log.LogWarning("[TravelGraph] 找不到 map_graph.json，路线只按地图方向判断出口。");
                return;
            }

            var data = JsonConvert.DeserializeObject<GraphFile>(json);
            if (data == null) return;
            foreach (var kv in data.Edges)
                _edges[kv.Key] = kv.Value ?? new List<string>();
            foreach (var kv in data.BellwayStations) _bellway[kv.Key] = kv.Value;
            foreach (var kv in data.TubeStations) _tube[kv.Key] = kv.Value;
            foreach (var kv in data.StationNames) _names[kv.Key] = kv.Value;
            _conditional.AddRange(data.ConditionalEdges ?? new List<ConditionalEdge>());
            _log.LogInfo($"[TravelGraph] 场景图已加载：{_edges.Count} 个房间，钟道站 {_bellway.Count} 个，管道站 {_tube.Count} 个。");
        }
        catch (Exception e)
        {
            _log.LogWarning($"[TravelGraph] 加载失败：{e.Message}");
        }
    }

    private bool IsUnlocked(string scene, bool bellway)
    {
        var table = bellway ? _bellway : _tube;
        if (!table.TryGetValue(scene, out var field)) return false;
        try
        {
            var pd = PlayerData.instance;
            return pd != null && pd.GetBool(field);
        }
        catch { return false; }
    }

    private List<string> FastNeighbors(string scene, bool bellway)
    {
        var table = bellway ? _bellway : _tube;
        var result = new List<string>();
        if (!IsUnlocked(scene, bellway)) return result;
        foreach (var other in table.Keys)
        {
            if (string.Equals(other, scene, StringComparison.OrdinalIgnoreCase)) continue;
            if (IsUnlocked(other, bellway)) result.Add(other);
        }
        return result;
    }

    public string? StationLabel(string scene)
    {
        if (_names.TryGetValue(scene, out var name) && !string.IsNullOrEmpty(name))
            return $"{name}（{scene}）";
        return scene;
    }

    /// <summary>
    /// Next scene to walk/travel to on the shortest path, or null if no route is
    /// known. viaFastTravel is true when the current scene is a station and the
    /// best move is to use the Bellway/Tube network instead of a door.
    /// </summary>
    public string? NextScene(string currentScene, string targetScene, out bool viaFastTravel, out string network, out string stationLabel)
    {
        viaFastTravel = false;
        network = "";
        stationLabel = "";
        if (!Loaded || string.IsNullOrEmpty(currentScene) || string.IsNullOrEmpty(targetScene))
            return null;
        if (string.Equals(currentScene, targetScene, StringComparison.OrdinalIgnoreCase))
            return null;

        // BFS. Base edges are visited before fast-travel edges so that a real
        // walk-through door is preferred when both exist.
        var prev = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var viaFast = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var viaNet = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        queue.Enqueue(currentScene);
        prev[currentScene] = "";
        bool found = false;
        bool act3 = FlagTrue("act3_wokeUp");

        while (queue.Count > 0)
        {
            string u = queue.Dequeue();
            if (string.Equals(u, targetScene, StringComparison.OrdinalIgnoreCase)) { found = true; break; }

            if (_edges.TryGetValue(u, out var baseNeighbors))
                foreach (var v in baseNeighbors)
                    if (!prev.ContainsKey(v) && SceneAllowed(v, act3))
                    {
                        prev[v] = u; viaFast[v] = false; viaNet[v] = "";
                        queue.Enqueue(v);
                    }

            // Shortcut edges that only become usable after visiting a scene
            // (e.g. the Cogwork Core Clawline hook, unlocked from Upper Cog Core).
            foreach (var ce in _conditional)
            {
                if (!string.Equals(ce.From, u, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrEmpty(ce.To) || prev.ContainsKey(ce.To)) continue;
                if (!string.IsNullOrEmpty(ce.RequiresVisited) && !SceneVisited(ce.RequiresVisited)) continue;
                if (ce.RequiresAll != null && !ce.RequiresAll.All(FlagTrue)) continue;
                if (!SceneAllowed(ce.To, act3)) continue;
                prev[ce.To] = u; viaFast[ce.To] = false; viaNet[ce.To] = "";
                queue.Enqueue(ce.To);
            }

            foreach (var v in FastNeighbors(u, bellway: true))
                if (!prev.ContainsKey(v))
                {
                    prev[v] = u; viaFast[v] = true; viaNet[v] = "钟道";
                    queue.Enqueue(v);
                }

            foreach (var v in FastNeighbors(u, bellway: false))
                if (!prev.ContainsKey(v))
                {
                    prev[v] = u; viaFast[v] = true; viaNet[v] = "管道";
                    queue.Enqueue(v);
                }
        }

        if (!found) return null;
        // Reconstruct so we can inspect the first edge from the current scene.
        var path = new List<string>();
        string? cur = targetScene;
        while (!string.IsNullOrEmpty(cur))
        {
            path.Add(cur);
            cur = prev.TryGetValue(cur, out var p) ? p : null;
        }
        path.Reverse();
        if (path.Count < 2) return null;
        string next = path[1];
        bool fast = viaFast.TryGetValue(next, out var f) && f;
        if (fast)
        {
            viaFastTravel = true;
            network = viaNet.TryGetValue(next, out var n) ? n : "快速旅行";
            stationLabel = StationLabel(next) ?? next;
        }
        return next;
    }

    /// <summary>
    /// For coarse map guidance: return the last scene of the current map zone on
    /// the path toward the target (i.e. the room containing the entrance to the
    /// next map zone). Returns null when the target is already in the same zone.
    /// </summary>
    public string? FindAreaBoundaryScene(string currentScene, string targetScene, Func<string, string> zoneOf, out string nextZone)
    {
        nextZone = "";
        if (!Loaded || string.IsNullOrEmpty(currentScene) || string.IsNullOrEmpty(targetScene)) return null;
        if (string.Equals(currentScene, targetScene, StringComparison.OrdinalIgnoreCase)) return null;

        var prev = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        queue.Enqueue(currentScene);
        prev[currentScene] = "";
        bool found = false;
        bool act3 = FlagTrue("act3_wokeUp");
        while (queue.Count > 0)
        {
            string u = queue.Dequeue();
            if (string.Equals(u, targetScene, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
            if (_edges.TryGetValue(u, out var baseNeighbors))
                foreach (var v in baseNeighbors)
                    if (!prev.ContainsKey(v) && SceneAllowed(v, act3))
                    {
                        prev[v] = u;
                        queue.Enqueue(v);
                    }
            foreach (var ce in _conditional)
            {
                if (!string.Equals(ce.From, u, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrEmpty(ce.To) || prev.ContainsKey(ce.To)) continue;
                if (!string.IsNullOrEmpty(ce.RequiresVisited) && !SceneVisited(ce.RequiresVisited)) continue;
                if (ce.RequiresAll != null && !ce.RequiresAll.All(FlagTrue)) continue;
                if (!SceneAllowed(ce.To, act3)) continue;
                prev[ce.To] = u;
                queue.Enqueue(ce.To);
            }
            foreach (var v in FastNeighbors(u, bellway: true))
                if (!prev.ContainsKey(v)) { prev[v] = u; queue.Enqueue(v); }
            foreach (var v in FastNeighbors(u, bellway: false))
                if (!prev.ContainsKey(v)) { prev[v] = u; queue.Enqueue(v); }
        }
        if (!found) return null;

        var path = new List<string>();
        string? cur = targetScene;
        while (!string.IsNullOrEmpty(cur))
        {
            path.Add(cur);
            cur = prev.TryGetValue(cur, out var p) ? p : null;
        }
        path.Reverse();
        if (path.Count < 2) return null;

        string startZone = zoneOf(currentScene);
        for (int i = 1; i < path.Count; i++)
        {
            string z = zoneOf(path[i]);
            if (!string.Equals(z, startZone, StringComparison.OrdinalIgnoreCase))
            {
                nextZone = z;
                return path[i - 1];
            }
        }
        return null;
    }

    private bool SceneVisited(string scene)
    {
        try
        {
            var pd = PlayerData.instance;
            return pd != null && pd.scenesVisited != null && pd.scenesVisited.Contains(scene);
        }
        catch { return false; }
    }

    private bool FlagTrue(string field)
    {
        try
        {
            var pd = PlayerData.instance;
            return pd != null && pd.GetBool(field);
        }
        catch { return false; }
    }

    /// <summary>Never route through memory cutscenes, and keep Act 3 ruined scenes out of Act 2 paths.</summary>
    private static bool SceneAllowed(string scene, bool act3)
    {
        if (string.IsNullOrEmpty(scene)) return false;
        if (scene.StartsWith("Memory_", StringComparison.OrdinalIgnoreCase)) return false;
        if (!act3 && scene.IndexOf("Destroyed", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        return true;
    }
}
