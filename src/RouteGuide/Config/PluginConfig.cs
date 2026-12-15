using BepInEx.Configuration;

namespace RouteGuide.Config;

/// <summary>All tunables live here and show up in BepInEx config / ModMenu.</summary>
public sealed class PluginConfig
{
    public readonly ConfigEntry<bool> Enabled;
    public readonly ConfigEntry<bool> ShowTargetName;
    public readonly ConfigEntry<int> TickRateHz;
    public readonly ConfigEntry<bool> AutoAdvance;
    public readonly ConfigEntry<string> RouteBranch;
    public readonly ConfigEntry<string> ManualTargetId;
    public readonly ConfigEntry<string> ToggleGuideKey;
    public readonly ConfigEntry<string> RecordWaypointKey;
    public readonly ConfigEntry<string> TeleportKey;
    public readonly ConfigEntry<bool> TeleportEnabled;

    public PluginConfig(ConfigFile file)
    {
        Enabled = file.Bind("General", "Enabled", true,
            "路线引导总开关（顶部信息条 + 小地图标记）。");
        ShowTargetName = file.Bind("Display", "Show target name", true,
            "在顶部信息条显示目标名称。");
        TickRateHz = file.Bind("Performance", "Tick rate (Hz)", 10,
            "文字信息刷新频率。10 足够，小地图标记由游戏地图自身驱动。");
        AutoAdvance = file.Bind("Logic", "Auto advance", true,
            "当节点完成条件满足时自动前进到下一目标。");
        RouteBranch = file.Bind("Logic", "Route branch", "100percent",
            "跟随的路线分支：100percent（全收集）| speedrun（速通）。");
        ManualTargetId = file.Bind("Logic", "Manual target id", "",
            "用 routes.json 中的节点 id 手动指定目标。留空为自动。");

        ToggleGuideKey = file.Bind("Hotkeys", "Toggle guide", "F1",
            "显示/隐藏路线引导。");
        RecordWaypointKey = file.Bind("Hotkeys", "Record waypoint", "F5",
            "把当前位置记录为传送点。");
        TeleportKey = file.Bind("Hotkeys", "Teleport", "F9",
            "传送回记录点（同场景直接传送；跨场景切场景后落地定位）。");
        TeleportEnabled = file.Bind("Teleport", "Enabled", true,
            "允许通过快捷键记录位置与传送。");
    }
}
