using NUnit.Framework;

namespace Rhombus.WinFormsMcp.Tests;

public class GridPageTests
{
    [Test]
    public void ReadsOnlyRequestedCellsFromLargeGrid()
    {
        var visited = new List<(int, int)>();
        var result = GridPage.Read(100000, 30, 90000, 2, new[] { 4, 17 }, Array.Empty<string>(), (r, c) => {
            visited.Add((r, c)); return $"{r}/{c}";
        });
        Assert.That(visited, Is.EqualTo(new[] { (90000,4), (90000,17), (90001,4), (90001,17) }));
        Assert.That(result["rowCount"], Is.EqualTo(100000));
        Assert.That(result["nextRow"], Is.EqualTo(90002));
    }

    [Test]
    public void MetadataAndEmptyPagesNeverReadCells()
    {
        GridPage.Read(10000, 5, 0, 0, null, Array.Empty<string>(), (_, _) => throw new Exception("Unexpected cell access"));
        var result = GridPage.Read(1, 5, 10, 2, null, Array.Empty<string>(), (_, _) => throw new Exception());
        Assert.That(result["rows"], Is.Empty);
    }

    [Test]
    public void RejectsUnboundedOrInvalidRequests()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => GridPage.Read(10, 5, -1, 1, null, Array.Empty<string>(), (_, _) => ""));
        Assert.Throws<ArgumentOutOfRangeException>(() => GridPage.Read(10, 5, 0, 51, null, Array.Empty<string>(), (_, _) => ""));
        Assert.Throws<ArgumentOutOfRangeException>(() => GridPage.Read(10, 5, 0, 1, new[] { 5 }, Array.Empty<string>(), (_, _) => ""));
        Assert.Throws<ArgumentOutOfRangeException>(() => GridPage.Read(10, 20, 0, 50, null, Array.Empty<string>(), (_, _) => ""));
    }
}
