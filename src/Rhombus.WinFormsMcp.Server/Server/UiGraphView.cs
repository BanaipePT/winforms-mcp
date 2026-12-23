using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

/// <summary>Compact live UI observations and explicit static Graphify relations.</summary>
public static class UiGraphView
{
    private sealed record Index(long Stamp, long Size, Dictionary<string, JsonElement> Nodes,
        Dictionary<string, List<JsonElement>> Links);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Index> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static int Count(IEnumerable<Dictionary<string, object?>> tree) =>
        tree.Sum(node => 1 + (node.GetValueOrDefault("children") is IEnumerable<Dictionary<string, object?>> children ? Count(children) : 0));

    public static object[] Compact(IEnumerable<Dictionary<string, object?>> tree, int limit)
    {
        var result = new List<object>();
        void Visit(IEnumerable<Dictionary<string, object?>> nodes, object? parent)
        {
            foreach (var node in nodes) {
                if (result.Count >= Math.Clamp(limit, 1, 10)) return;
                var id = node.GetValueOrDefault("elementId");
                result.Add(new { id, parent, automationId = node.GetValueOrDefault("automationId"),
                    name = node.GetValueOrDefault("name"), type = node.GetValueOrDefault("controlType"),
                    enabled = node.GetValueOrDefault("isEnabled"), offscreen = node.GetValueOrDefault("isOffscreen") });
                if (node.GetValueOrDefault("children") is IEnumerable<Dictionary<string, object?>> children)
                    Visit(children, id);
            }
        }
        Visit(tree, null);
        return result.ToArray();
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.ToString() : "";

    private static Index Load(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("graphPath must be absolute.");
        var file = new FileInfo(path);
        lock (Gate) {
            if (Cache.TryGetValue(path, out var cached) && cached.Stamp == file.LastWriteTimeUtc.Ticks && cached.Size == file.Length)
                return cached;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var nodes = doc.RootElement.GetProperty("nodes").EnumerateArray()
                .ToDictionary(n => Text(n, "id"), n => n.Clone());
            var links = new Dictionary<string, List<JsonElement>>();
            var edges = doc.RootElement.TryGetProperty("links", out var linked) ? linked : doc.RootElement.GetProperty("edges");
            foreach (var edge in edges.EnumerateArray()) {
                foreach (var id in new[] { Text(edge, "source"), Text(edge, "target") }.Distinct()) {
                    if (!links.TryGetValue(id, out var list)) links[id] = list = new();
                    list.Add(edge.Clone());
                }
            }
            var index = new Index(file.LastWriteTimeUtc.Ticks, file.Length, nodes, links);
            if (Cache.Count >= 4) Cache.Clear();
            return Cache[path] = index;
        }
    }

    public static object Code(string? path, string? symbol, int limit)
    {
        if (string.IsNullOrWhiteSpace(path)) return new { status = "not_requested" };
        if (string.IsNullOrWhiteSpace(symbol)) return new { status = "missing_symbol" };
        try {
            var graph = Load(path);
            string Normalize(string value) => value.EndsWith("()") ? value[..^2] : value;
            var wanted = Normalize(symbol);
            var found = graph.Nodes.Values.Where(n => {
                var label = Normalize(Text(n, "label"));
                return label.Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
                    label.Split('.').Last().Equals(wanted, StringComparison.OrdinalIgnoreCase);
            }).ToArray();
            var cap = Math.Clamp(limit, 1, 10);
            var ids = found.Select(n => Text(n, "id")).ToHashSet();
            var edges = ids.SelectMany(id => graph.Links.GetValueOrDefault(id) ?? new List<JsonElement>())
                .DistinctBy(e => e.GetRawText()).ToArray();
            object Node(JsonElement n) => new { id = Text(n, "id"), symbol = Text(n, "label"),
                file = Text(n, "source_file"), line = Text(n, "source_location") };
            return new { status = found.Length == 0 ? "not_indexed" : "indexed",
                ambiguous = found.Length > 1, matches = found.Take(cap).Select(Node).ToArray(),
                relations = edges.Take(cap).Select(e => new {
                    source = graph.Nodes.TryGetValue(Text(e, "source"), out var s) ? Node(s) : Text(e, "source"),
                    target = graph.Nodes.TryGetValue(Text(e, "target"), out var t) ? Node(t) : Text(e, "target"),
                    relation = Text(e, "relation")
                }).ToArray(),
                truncated = found.Length > cap || edges.Length > cap,
                indexedUtc = new DateTime(graph.Stamp, DateTimeKind.Utc),
                binding = "Static graph evidence only; live controls are observed separately."
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or KeyNotFoundException) {
            return new { status = "unavailable", error = ex.Message };
        }
    }
}
