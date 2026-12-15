using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace RouteGuide.Data;

/// <summary>
/// A route is a graph of nodes. Each node is a "thing to do": get an ability,
/// defeat a boss, rescue a flea, buy a map, etc. Conditions are pure data so
/// they can be edited without recompiling the plugin.
/// </summary>
public sealed class RouteGraph
{
    [JsonProperty("version")]
    public int Version { get; set; }

    [JsonProperty("gameBuild")]
    public string GameBuild { get; set; } = "";

    [JsonProperty("branches")]
    public List<string> Branches { get; set; } = new();

    [JsonProperty("nodes")]
    public List<RouteNode> Nodes { get; set; } = new();
}

public sealed class RouteNode
{
    [JsonProperty("id")]
    public string Id { get; set; } = "";

    [JsonProperty("name")]
    public string Name { get; set; } = "";

    [JsonProperty("zone")]
    public string Zone { get; set; } = "";

    /// <summary>Scene(s) where this objective lives. Used for in-world arrows.</summary>
    [JsonProperty("scenes")]
    public List<string> Scenes { get; set; } = new();

    /// <summary>World-space fallback marker position, if known.</summary>
    [JsonProperty("worldPos")]
    public float[]? WorldPos { get; set; }

    /// <summary>Map area key (e.g. "Cradle") used for compass-style guidance.</summary>
    [JsonProperty("mapArea")]
    public string MapArea { get; set; } = "";

    /// <summary>All of these must be true before this node becomes the active target.</summary>
    [JsonProperty("requires")]
    public ConditionSet? Requires { get; set; }

    /// <summary>When this becomes true, the node is done and we advance.</summary>
    [JsonProperty("completeWhen")]
    public ConditionSet? CompleteWhen { get; set; }

    /// <summary>Which branch(es) this node belongs to. Empty = all branches.</summary>
    [JsonProperty("branches")]
    public List<string> Branches { get; set; } = new();

    /// <summary>Ordering hint within the same stage; lower comes first.</summary>
    [JsonProperty("order")]
    public int Order { get; set; }

    [JsonProperty("hint")]
    public string Hint { get; set; } = "";
}

/// <summary>A set of conditions. `all` AND `any` must both pass.</summary>
public sealed class ConditionSet
{
    [JsonProperty("all")]
    public List<string> All { get; set; } = new();

    [JsonProperty("any")]
    public List<string> Any { get; set; } = new();

    /// <summary>Named conditions (e.g. "fleaCount>=15") evaluated by the resolver.</summary>
    [JsonProperty("checks")]
    public List<string> Checks { get; set; } = new();
}
