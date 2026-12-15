using System;
using System.Collections.Generic;
using BepInEx.Logging;
using RouteGuide.Config;
using UnityEngine;
using UnityEngine.InputSystem;

namespace RouteGuide.Core;

internal enum HotkeyAction
{
    ToggleGuide,
    Record,
    Teleport,
}

/// <summary>
/// Reads configured hotkeys from both Unity input backends. Silksong ships both
/// the new Input System and the legacy Input module; whichever is active, this
/// resolves the key each frame without allocating.
/// </summary>
internal sealed class HotkeyManager
{
    private readonly ManualLogSource _log;
    private readonly PluginConfig _cfg;
    private readonly Dictionary<HotkeyAction, Key> _newKeys = new();
    private readonly Dictionary<HotkeyAction, KeyCode> _oldKeys = new();
    private bool? _useNew;
    private bool _parsed;

    public HotkeyManager(PluginConfig cfg, ManualLogSource log)
    {
        _cfg = cfg;
        _log = log;
    }

    public void Rebuild()
    {
        _newKeys.Clear();
        _oldKeys.Clear();
        Parse(HotkeyAction.ToggleGuide, _cfg.ToggleGuideKey.Value, "F1");
        Parse(HotkeyAction.Record, _cfg.RecordWaypointKey.Value, "F5");
        Parse(HotkeyAction.Teleport, _cfg.TeleportKey.Value, "F9");
        _parsed = true;
    }

    private void Parse(HotkeyAction action, string value, string fallback)
    {
        string key = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        if (!Enum.TryParse<Key>(key, true, out var newKey))
        {
            _log.LogWarning($"Hotkey '{key}' ({action}) is not a valid Input System key; using {fallback}.");
            Enum.TryParse<Key>(fallback, true, out newKey);
        }
        if (!Enum.TryParse<KeyCode>(key, true, out var oldKey))
        {
            Enum.TryParse<KeyCode>(fallback, true, out oldKey);
        }
        _newKeys[action] = newKey;
        _oldKeys[action] = oldKey;
    }

    public bool WasPressed(HotkeyAction action)
    {
        if (!_parsed) return false;

        // Prefer the active backend, re-probing once if we guessed wrong.
        if (UseNew)
        {
            try
            {
                var kbd = Keyboard.current;
                if (kbd != null)
                {
                    var control = kbd[_newKeys[action]];
                    return control != null && control.wasPressedThisFrame;
                }
            }
            catch (Exception)
            {
                _useNew = false; // Input System read failed; fall back for the rest of the session.
            }
        }

        try
        {
            return Input.GetKeyDown(_oldKeys[action]);
        }
        catch (Exception)
        {
            // Legacy backend disabled ("Input System only"): nothing to read.
            return false;
        }
    }

    private bool UseNew
    {
        get
        {
            if (_useNew.HasValue) return _useNew.Value;
            try
            {
                _useNew = Keyboard.current != null;
            }
            catch (Exception)
            {
                _useNew = false;
            }
            return _useNew.Value;
        }
    }
}
