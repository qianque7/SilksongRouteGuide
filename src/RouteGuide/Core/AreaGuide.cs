using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using Newtonsoft.Json;
using RouteGuide.Data;

namespace RouteGuide.Core;

/// <summary>
/// Compass-style guidance using the game's map-area coordinates. The game
/// stores each area/scene at a normalized (0..1) position on the world map.
/// Given the player's current scene and a target's mapArea, we compute a
/// direction vector and a compass label. This needs no camera/world position,
/// so it works reliably everywhere (including the title/transition scenes).
/// </summary>
public sealed class AreaGuide
{
    private readonly Dictionary<string, float[]> _areas = new(StringComparer.OrdinalIgnoreCase);
    private readonly ManualLogSource _log;

    public AreaGuide(ManualLogSource log)
    {
        _log = log;
        Load();
    }

    private void Load()
    {
        string path = Path.Combine(Paths.ConfigPath, "RouteGuide", "areas.json");
        string? json = null;
        if (File.Exists(path))
        {
            json = File.ReadAllText(path);
        }
        else
        {
            // Embedded fallback.
            var asm = typeof(AreaGuide).Assembly;
            var name = Array.Find(asm.GetManifestResourceNames(),
                n => n.EndsWith("areas.json", StringComparison.Ordinal));
            if (name != null)
            {
                using var s = asm.GetManifestResourceStream(name)!;
                using var r = new StreamReader(s);
                json = r.ReadToEnd();
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, json);
                }
                catch { /* non-fatal */ }
            }
        }

        if (json == null) { _log.LogWarning("areas.json not found; compass disabled."); return; }
        try
        {
            var data = JsonConvert.DeserializeObject<Dictionary<string, float[]>>(json);
            if (data != null)
                foreach (var kv in data)
                    if (kv.Value != null && kv.Value.Length >= 2)
                        _areas[kv.Key] = kv.Value;
            _log.LogInfo($"Area guide loaded: {_areas.Count} map areas.");
        }
        catch (Exception e) { _log.LogWarning($"areas.json parse failed: {e.Message}"); }
    }

    /// <summary>Extract the area key from a Unity scene name, e.g. "Cradle_02b" -> "Cradle".</summary>
    public static string AreaFromScene(string scene)
    {
        if (string.IsNullOrEmpty(scene)) return "";
        int i = 0;
        while (i < scene.Length && char.IsLetter(scene[i])) i++;
        return i > 0 ? scene.Substring(0, i) : "";
    }

    /// <summary>
    /// Compute compass guidance from current scene to a target node.
    /// Returns false if either area is unknown.
    /// </summary>
    public bool TryGuide(string currentScene, RouteNode target, out float angleDeg, out string compass, out string distanceText, out string targetArea)
    {
        angleDeg = 0f; compass = ""; distanceText = ""; targetArea = target.MapArea ?? "";
        if (string.IsNullOrEmpty(targetArea) || !_areas.TryGetValue(targetArea, out var tgt))
            return false;

        string curKey = AreaFromScene(currentScene);
        if (string.IsNullOrEmpty(curKey) || !_areas.TryGetValue(curKey, out var cur))
            return false;

        float dx = tgt[0] - cur[0];
        float dy = tgt[1] - cur[1];

        // Map y grows downward (0 top -> 1 bottom). Convert to screen-style up-positive.
        float upY = -dy;
        angleDeg = (float)(Math.Atan2(dx, upY) * 180.0 / Math.PI); // 0=up/north, clockwise
        if (angleDeg < 0) angleDeg += 360f;
        compass = CompassOf(angleDeg);

        // Map is normalized; assume ~1.0 span ≈ 4000m for a readable magnitude.
        float norm = (float)Math.Sqrt(dx * dx + dy * dy);
        int metres = (int)Math.Round(norm * 4000);
        distanceText = $"约 {MetersLabel(metres)}";
        targetArea = target.Zone ?? targetArea;
        return true;
    }

    private static string MetersLabel(int m)
    {
        if (m < 100) return Math.Max(50, m) + "m";
        if (m < 1000) return (m / 100 * 100) + "m";
        return (m / 1000f).ToString("0.0") + "km";
    }

    private static string CompassOf(float deg)
    {
        // deg: 0 north(up), 90 east(right), 180 south, 270 west
        string[] names = { "正北", "东北", "正东", "东南", "正南", "西南", "正西", "西北" };
        int idx = (int)Math.Round(deg / 45f) % 8;
        return names[idx];
    }
}
