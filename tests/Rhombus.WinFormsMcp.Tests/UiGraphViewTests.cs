using System.Text.Json;
using NUnit.Framework;

namespace Rhombus.WinFormsMcp.Tests;

public class UiGraphViewTests
{
    [Test]
    public void CompactLimitsNestedResultsAndOmitsGeometry()
    {
        var tree = new List<Dictionary<string, object?>> {
            new() { ["elementId"] = "a", ["name"] = "Panel", ["boundingRectangle"] = "large",
                ["children"] = new List<Dictionary<string, object?>> {
                    new() { ["elementId"] = "b", ["name"] = "Save" },
                    new() { ["elementId"] = "c", ["name"] = "Cancel" } } }
        };
        var compact = JsonSerializer.SerializeToElement(UiGraphView.Compact(tree, 2));
        Assert.That(compact.GetArrayLength(), Is.EqualTo(2));
        Assert.That(compact[1].GetProperty("parent").GetString(), Is.EqualTo("a"));
        Assert.That(compact[0].TryGetProperty("boundingRectangle", out _), Is.False);
        Assert.That(UiGraphView.Count(tree), Is.EqualTo(3));
    }

    [Test]
    public void GraphRelationsAreBoundedAndCacheRefreshes()
    {
        var path = Path.GetTempFileName();
        try {
            File.WriteAllText(path, """{"nodes":[{"id":"a","label":"Form.Save()","source_file":"Form.cs","source_location":"L10"},{"id":"b","label":"Store.Save()","source_file":"Store.cs","source_location":"L20"}],"links":[{"source":"a","target":"b","relation":"calls"}]}""");
            var result = JsonSerializer.SerializeToElement(UiGraphView.Code(path, "Form.Save", 1));
            Assert.That(result.GetProperty("status").GetString(), Is.EqualTo("indexed"));
            Assert.That(result.GetProperty("matches").GetArrayLength(), Is.EqualTo(1));
            Assert.That(result.GetProperty("relations")[0].GetProperty("relation").GetString(), Is.EqualTo("calls"));
            var ambiguous = JsonSerializer.SerializeToElement(UiGraphView.Code(path, "Save", 1));
            Assert.That(ambiguous.GetProperty("ambiguous").GetBoolean(), Is.True);
            Assert.That(ambiguous.GetProperty("truncated").GetBoolean(), Is.True);
            File.WriteAllText(path, """{"nodes":[],"edges":[]}""");
            Assert.That(JsonSerializer.SerializeToElement(UiGraphView.Code(path, "Save", 1))
                .GetProperty("status").GetString(), Is.EqualTo("not_indexed"));
        }
        finally { File.Delete(path); }
    }

    [Test]
    public void MissingGraphDoesNotPreventUiObservation()
    {
        Assert.That(JsonSerializer.SerializeToElement(UiGraphView.Code(null, "Save", 5))
            .GetProperty("status").GetString(), Is.EqualTo("not_requested"));
        Assert.That(JsonSerializer.SerializeToElement(UiGraphView.Code(Path.Combine(Path.GetTempPath(), Guid.NewGuid()+".json"), "Save", 5))
            .GetProperty("status").GetString(), Is.EqualTo("unavailable"));
    }
}
