using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;

namespace JeekRemoteManager.Services;

/// <summary>
/// Records wall-clock startup milestones from process entry through the main window's
/// first rendered frame so startup latency can be inspected directly via Debug MCP.
/// </summary>
public static class StartupTiming
{
    public sealed record Milestone(string Name, double ElapsedMs, double DeltaMs);

    private static readonly object Gate = new();
    private static readonly List<Milestone> Entries = new(32);
    private static long _startTimestamp = Stopwatch.GetTimestamp();
    private static long _lastTimestamp = _startTimestamp;

    public static void Reset()
    {
        lock (Gate)
        {
            Entries.Clear();
            _startTimestamp = Stopwatch.GetTimestamp();
            _lastTimestamp = _startTimestamp;
        }
    }

    public static void Mark(string name)
    {
        var now = Stopwatch.GetTimestamp();
        lock (Gate)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(_startTimestamp, now).TotalMilliseconds;
            var deltaMs = Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalMilliseconds;
            _lastTimestamp = now;
            Entries.Add(new Milestone(name, Math.Round(elapsedMs, 1), Math.Round(deltaMs, 1)));
        }
    }

    public static IReadOnlyList<Milestone> GetMilestones()
    {
        lock (Gate)
            return Entries.ToArray();
    }

    public static JsonObject ToJson()
    {
        var milestones = GetMilestones();
        var items = new JsonArray();
        foreach (var entry in milestones)
        {
            items.Add((JsonNode)new JsonObject
            {
                ["name"] = entry.Name,
                ["elapsedMs"] = entry.ElapsedMs,
                ["deltaMs"] = entry.DeltaMs,
            });
        }

        return new JsonObject
        {
            ["totalMs"] = milestones.Count > 0 ? milestones[^1].ElapsedMs : 0,
            ["milestones"] = items,
        };
    }

    public static string FormatSummary()
    {
        var milestones = GetMilestones();
        return string.Join(", ", milestones.Select(m => $"{m.Name}={m.ElapsedMs:F0}ms(+{m.DeltaMs:F0})"));
    }
}
