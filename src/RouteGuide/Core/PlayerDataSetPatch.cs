using HarmonyLib;

namespace RouteGuide.Core;

/// <summary>
/// Lightweight change notification without a hard dependency on Prepatcher.
/// We hook the vanilla PlayerData setters (stable API across versions) and
/// simply flag the watched field as dirty. We never alter the value.
/// If Prepatcher is installed hooking the same methods, Harmony chains both.
/// </summary>
[HarmonyPatch(typeof(PlayerData), "SetBool")]
internal static class SetBoolPatch
{
    [HarmonyPostfix]
    // __0 = first argument of SetBool, independent of the game's parameter name.
    private static void Postfix(string __0)
    {
        var p = RouteGuidePlugin.Instance;
        p?.NotifyFieldChanged(__0);
    }
}

[HarmonyPatch(typeof(PlayerData), "SetInt")]
internal static class SetIntPatch
{
    [HarmonyPostfix]
    private static void Postfix(string __0)
    {
        var p = RouteGuidePlugin.Instance;
        p?.NotifyFieldChanged(__0);
    }
}
