using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace RouteGuide.Core;

public enum TeleportResult
{
    Ok,
    OkCrossScene,
    NoWaypoint,
    NoHero,
    Failed,
}

/// <summary>
/// Same-scene teleport moves the Rigidbody2D directly. Cross-scene teleport
/// starts a normal scene transition (default entry) and parks a pending target;
/// the FinishedEnteringScene patch applies the exact coordinates once the hero
/// has landed. Neither path reads or writes the game save.
/// </summary>
internal sealed class WaypointTeleporter
{
    private static ManualLogSource? _log;
    private static Waypoint? _pending;
    private static float _pendingAt;

    public WaypointTeleporter(ManualLogSource log)
    {
        _log = log;
    }

    public TeleportResult Teleport(Waypoint? wp, string currentScene, out string message)
    {
        message = "";
        if (wp == null)
        {
            message = "尚未记录位置。请先按 F5 记录。";
            return TeleportResult.NoWaypoint;
        }

        var hero = TryGetHero();
        if (hero == null)
        {
            message = "找不到角色。";
            return TeleportResult.NoHero;
        }

        bool sameScene = string.Equals(wp.Scene, currentScene, StringComparison.OrdinalIgnoreCase);

        if (sameScene)
        {
            try
            {
                PlaceHero(hero, wp);
                message = $"已传送到记录点（{wp.X:F1}, {wp.Y:F1}）。";
                _log?.LogInfo(message);
                return TeleportResult.Ok;
            }
            catch (Exception e)
            {
                message = $"传送失败：{e.Message}";
                _log?.LogWarning(message);
                return TeleportResult.Failed;
            }
        }

        // Cross-scene: start a normal transition, then let the landing patch
        // place the hero. No entry gate name is needed because the patch
        // overrides whatever spawn point the game picks.
        try
        {
            _pending = wp;
            _pendingAt = Time.realtimeSinceStartup;
            BeginSceneTransition(wp.Scene);
            message = $"正在前往 '{wp.Scene}'，落地后定位到（{wp.X:F1}, {wp.Y:F1}）。";
            _log?.LogInfo(message);
            return TeleportResult.OkCrossScene;
        }
        catch (Exception e)
        {
            _pending = null;
            message = $"跨场景传送失败：{e.Message}";
            _log?.LogWarning(message);
            return TeleportResult.Failed;
        }
    }

    /// <summary>Called from the FinishedEnteringScene postfix once per landing.</summary>
    internal static void OnFinishedEnteringScene(string currentScene)
    {
        var wp = _pending;
        if (wp == null) return;

        // Stale pending from a failed transition: discard instead of hijacking
        // an unrelated later scene change.
        if (Time.realtimeSinceStartup - _pendingAt > 20f)
        {
            _pending = null;
            return;
        }

        if (!string.Equals(wp.Scene, currentScene, StringComparison.OrdinalIgnoreCase))
            return; // not our destination yet

        _pending = null; // consume exactly once
        try
        {
            var hero = TryGetHero();
            if (hero != null)
            {
                PlaceHero(hero, wp);
                _log?.LogInfo($"跨场景传送落地：{currentScene} ({wp.X:F1}, {wp.Y:F1})");
            }
        }
        catch (Exception e)
        {
            _log?.LogWarning($"跨场景落地定位失败：{e.Message}");
        }
    }

    internal void Detach() => _pending = null;

    private static void PlaceHero(HeroController hero, Waypoint wp)
    {
        var body = hero.Body;
        if (body == null) throw new InvalidOperationException("找不到角色刚体");

        body.position = new Vector2(wp.X, wp.Y);
        body.linearVelocity = Vector2.zero;
        hero.transform.position = new Vector3(wp.X, wp.Y, wp.Z);

        if (wp.FacingRight) Invoke(hero, "FaceRight");
        else Invoke(hero, "FaceLeft");

        hero.SendHeroInPosition(true);
    }

    private static void BeginSceneTransition(string targetScene)
    {
        var gmType = AccessTools.TypeByName("GameManager");
        var gm = gmType?.GetProperty("instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                 ?? gmType?.GetField("instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        if (gm == null) throw new InvalidOperationException("找不到 GameManager 实例");

        var sliType = gmType!.GetNestedType("SceneLoadInfo", BindingFlags.Public | BindingFlags.NonPublic);
        if (sliType == null) throw new InvalidOperationException("找不到 SceneLoadInfo 类型");

        var info = Activator.CreateInstance(sliType)!;
        Set(sliType, info, "SceneName", targetScene);
        // Must be non-empty. With an empty gate name GameManager.EnterHero takes
        // the "no transition point" shortcut: it calls GameManager.FinishedEnteringScene
        // directly, never runs HeroController.EnterScene (so no fade-in -> black
        // screen) and never fires our FinishedEnteringScene patch. A non-empty
        // sentinel makes FindTransitionPoint fall back to the scene's first gate
        // and run the normal enter + fade + patch path; the patch then moves Hornet
        // to the exact saved waypoint once she has entered.
        Set(sliType, info, "EntryGateName", "RouteGuideEntry");
        Set(sliType, info, "EntrySkip", true);
        Set(sliType, info, "IsFirstLevelForPlayer", false);

        var method = AccessTools.Method(gmType, "BeginSceneTransition", new[] { sliType });
        if (method == null) throw new InvalidOperationException("找不到 BeginSceneTransition 方法");
        method.Invoke(gm, new[] { info });
    }

    private static void Set(Type type, object obj, string field, object value)
    {
        var f = type.GetField(field, BindingFlags.Public | BindingFlags.Instance);
        f?.SetValue(obj, value);
    }

    private static HeroController? TryGetHero()
    {
        var t = AccessTools.TypeByName("HeroController");
        var inst = t?.GetProperty("instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                   ?? t?.GetField("instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        return inst as HeroController;
    }

    private static void Invoke(HeroController hero, string method)
    {
        var mi = AccessTools.Method(typeof(HeroController), method);
        mi?.Invoke(hero, null);
    }
}

/// <summary>
/// Applies a pending cross-scene teleport the moment the hero finishes entering
/// a scene. Harmony patches the official "finished entering scene" method.
/// </summary>
[HarmonyPatch(typeof(HeroController), "FinishedEnteringScene")]
internal static class FinishedEnteringScenePatch
{
    [HarmonyPostfix]
    static void Postfix()
    {
        string scene = SceneManager.GetActiveScene().name;
        WaypointTeleporter.OnFinishedEnteringScene(scene);
    }
}
