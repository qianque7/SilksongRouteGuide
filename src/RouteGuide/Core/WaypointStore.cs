using System;
using System.IO;
using BepInEx.Logging;
using BepInEx;
using Newtonsoft.Json;

namespace RouteGuide.Core;

/// <summary>A single recorded position. Deliberately stored outside the game save.</summary>
[Serializable]
public sealed class Waypoint
{
    public string Scene = "";
    public float X;
    public float Y;
    public float Z;
    public bool FacingRight = true;
    public string Label = "";

    public override string ToString() => $"{Label} [{Scene}] ({X:F1}, {Y:F1})";
}

/// <summary>
/// Persists one waypoint to BepInEx/config/RouteGuide/waypoints.json. This file
/// is separate from the encrypted user1.dat save and is never read/written by
/// the game, so recording or teleporting can never corrupt a save.
/// </summary>
internal sealed class WaypointStore
{
    private readonly ManualLogSource _log;
    private readonly string _path;

    public Waypoint? Current { get; private set; }

    public WaypointStore(ManualLogSource log)
    {
        _log = log;
        _path = Path.Combine(Paths.ConfigPath, "RouteGuide", "waypoints.json");
        Load();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var json = File.ReadAllText(_path);
            Current = JsonConvert.DeserializeObject<Waypoint>(json);
            if (Current != null)
                _log.LogInfo($"Waypoint loaded: {Current}");
        }
        catch (Exception e)
        {
            _log.LogWarning($"Could not read waypoint file ({_path}): {e.Message}");
            Current = null;
        }
    }

    public void Save(Waypoint wp)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonConvert.SerializeObject(wp, Formatting.Indented));
            Current = wp;
            _log.LogInfo($"Waypoint recorded: {wp}");
        }
        catch (Exception e)
        {
            _log.LogWarning($"Could not write waypoint file ({_path}): {e.Message}");
        }
    }
}
