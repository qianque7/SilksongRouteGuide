using System;
using System.Collections.Generic;
using UnityEngine;

namespace RouteGuide.Core;

/// <summary>
/// Lightweight, event-driven view of the parts of PlayerData that the route
/// graph cares about. We never poll the whole save: Prepatcher tells us exactly
/// which field changed, and we only mark the snapshot dirty if it is one we use.
/// </summary>
public sealed class SaveStateReader : IDisposable
{
    // Fields the route graph may reference. Kept as a set for O(1) filtering.
    private readonly HashSet<string> _watched = new(StringComparer.Ordinal);

    // Snapshot values, cached so the per-frame path never touches PlayerData.
    private readonly Dictionary<string, bool> _bools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _ints = new(StringComparer.Ordinal);

    private bool _dirty = true;
    public bool Dirty => _dirty;
    public void ClearDirty() => _dirty = false;
    public void MarkDirty() => _dirty = true;

    public string CurrentScene { get; private set; } = "";
    public Vector3 HeroPosition { get; private set; }

    public void Subscribe(IEnumerable<string> boolFields, IEnumerable<string> intFields)
    {
        foreach (var f in boolFields) _watched.Add(f);
        foreach (var f in intFields) _watched.Add(f);
        // Change notifications come from the Harmony postfixes in PlayerDataSetPatch,
        // which call NotifyChanged() -> MarkDirty() when a watched field is written.
    }

    /// <summary>Called by the Set* Harmony postfix when any field is written.</summary>
    public void NotifyChanged(string fieldName)
    {
        if (_watched.Contains(fieldName)) _dirty = true;
    }

    /// <summary>
    /// Rebuild the snapshot from live PlayerData. Called on scene load / save load /
    /// after a batch of changes — NOT per frame.
    /// </summary>
    public void Refresh(PlayerData pd)
    {
        if (pd == null) return;
        foreach (var f in _watched)
        {
            // PlayerData.GetBool/GetInt return the value directly (Prepatcher
            // hooks these). A field read as the wrong type simply returns the
            // default, which is harmless for our condition checks.
            _bools[f] = pd.GetBool(f);
            _ints[f] = pd.GetInt(f);
        }
        _dirty = true;
    }

    public bool GetBool(string field) => _bools.TryGetValue(field, out var v) && v;
    public int GetInt(string field) => _ints.TryGetValue(field, out var v) ? v : 0;
    public IEnumerable<string> WatchedFields => _watched;

    public void UpdateHero(string scene, Vector3 heroPos)
    {
        if (!string.Equals(CurrentScene, scene, StringComparison.Ordinal))
        {
            CurrentScene = scene;
            _dirty = true; // scene change can change which node is relevant
        }
        HeroPosition = heroPos;
    }

    public void Dispose()
    {
        // Harmony patches are unpatched by the plugin's OnDestroy.
    }
}
