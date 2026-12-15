using System;
using System.Collections.Generic;
using System.Linq;
using RouteGuide.Data;

namespace RouteGuide.Core;

/// <summary>
/// Decides which route node is the current target. Core idea: walk the graph
/// in order and pick the first node whose requirements are met but whose
/// completion condition is not. This naturally handles backtracking and
/// non-linear 100% routes — no "progress percentage" heuristics needed.
/// </summary>
public sealed class RouteResolver
{
    private readonly RouteGraph _graph;
    private readonly SaveStateReader _state;
    private readonly string _branch;

    private readonly Dictionary<string, RouteNode> _byId = new(StringComparer.Ordinal);
    private List<RouteNode> _ordered = new();

    public RouteNode? CurrentTarget { get; private set; }
    public IReadOnlyList<RouteNode> OrderedNodes => _ordered;
    public string? LastReason { get; private set; }

    public RouteResolver(RouteGraph graph, SaveStateReader state, string branch)
    {
        _graph = graph;
        _state = state;
        _branch = branch;
        BuildIndex();
    }

    private void BuildIndex()
    {
        _byId.Clear();
        foreach (var node in _graph.Nodes)
            if (!string.IsNullOrEmpty(node.Id))
                _byId[node.Id] = node;

        // Filter to the selected branch (empty node.Branches = belongs to all).
        _ordered = _graph.Nodes
            .Where(n => n.Branches.Count == 0 ||
                        n.Branches.Any(b => string.Equals(b, _branch, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(n => n.Order)
            .ToList();
    }

    /// <summary>Recompute the active target. Called only when state is dirty.</summary>
    public RouteNode? Resolve()
    {
        // Manual override wins.
        var manual = _byId.Values.FirstOrDefault(n =>
            string.Equals(n.Id, ManualTargetId, StringComparison.OrdinalIgnoreCase));
        if (manual != null && !IsComplete(manual))
        {
            CurrentTarget = manual;
            LastReason = "manual override";
            return CurrentTarget;
        }

        RouteNode? best = null;
        var locked = new List<string>();
        foreach (var node in _ordered)
        {
            if (IsComplete(node)) continue;
            // Skip (don't stop at) nodes whose prerequisites aren't met. On a
            // 100% route the main line can be temporarily gated (e.g. Act 3),
            // but there are still collectibles to do — keep looking.
            if (!RequirementsMet(node))
            {
                locked.Add(node.Id);
                continue;
            }
            best = node;
            break;
        }

        CurrentTarget = best;
        LastReason = best == null
            ? (locked.Count > 0
                ? $"nothing available; waiting on: {string.Join(", ", locked)}"
                : "all nodes complete on this branch")
            : $"next incomplete node: {best.Id}";
        return CurrentTarget;
    }

    public string ManualTargetId { get; set; } = "";

    private bool RequirementsMet(RouteNode node) => Eval(node.Requires, fallback: true);

    private bool IsComplete(RouteNode node) => Eval(node.CompleteWhen, fallback: false);

    private bool Eval(ConditionSet? set, bool fallback)
    {
        if (set == null) return fallback;

        if (set.All.Any(f => !EvalSingle(f))) return false;
        if (set.Any.Count > 0 && !set.Any.Any(EvalSingle)) return false;
        foreach (var check in set.Checks)
            if (!EvalCheck(check)) return false;
        return true;
    }

    /// <summary>
    /// A single field condition. Prefix with ! to negate. Bare field names are
    /// treated as bool fields; "field>=N" / "field==N" compare ints.
    /// Examples: hasNeedolin | !defeatedLace | fleasSaved>=15
    /// </summary>
    private bool EvalSingle(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return true;
        bool negate = token[0] == '!';
        if (negate) token = token.Substring(1).Trim();

        bool result;
        if (TryComparison(token, out var cmp))
        {
            result = cmp;
        }
        else if (token.StartsWith("fleaCount", StringComparison.OrdinalIgnoreCase))
        {
            result = EvalCheck(token);
        }
        else
        {
            result = _state.GetBool(token);
        }
        return negate ? !result : result;
    }

    private bool TryComparison(string token, out bool result)
    {
        result = false;
        var ops = new[] { ">=", "<=", "==", ">", "<" };
        foreach (var op in ops)
        {
            int p = token.IndexOf(op, StringComparison.Ordinal);
            if (p <= 0) continue;
            var field = token.Substring(0, p).Trim();
            if (!int.TryParse(token.Substring(p + op.Length).Trim(), out var rhs)) continue;
            int lhs = _state.GetInt(field);
            result = op switch
            {
                ">=" => lhs >= rhs,
                "<=" => lhs <= rhs,
                "==" => lhs == rhs,
                ">" => lhs > rhs,
                "<" => lhs < rhs,
                _ => false
            };
            return true;
        }
        return false;
    }

    /// <summary>Named aggregate checks computed from the snapshot.</summary>
    private bool EvalCheck(string check)
    {
        // Extend here as new aggregate checks are needed by the route data.
        if (check.StartsWith("fleaCount", StringComparison.OrdinalIgnoreCase))
        {
            int target = 0;
            var ops = new[] { ">=", "<=", "==", ">", "<" };
            foreach (var op in ops)
            {
                int p = check.IndexOf(op, StringComparison.Ordinal);
                if (p <= 0) continue;
                int.TryParse(check.Substring(p + op.Length).Trim(), out target);
                int saved = CountTruePrefix("SavedFlea_");
                return op switch
                {
                    ">=" => saved >= target,
                    "<=" => saved <= target,
                    "==" => saved == target,
                    ">" => saved > target,
                    "<" => saved < target,
                    _ => false
                };
            }
        }
        return false;
    }

    private int CountTruePrefix(string prefix)
    {
        int count = 0;
        foreach (var f in _state.WatchedFields)
            if (f.StartsWith(prefix, StringComparison.Ordinal) && _state.GetBool(f))
                count++;
        return count;
    }
}
