using System.Diagnostics;
using System.Text.Json;
using FlaUI.UIA3;
using NUnit.Framework;

namespace Rhombus.WinFormsMcp.Tests;

[NonParallelizable]
public class GridActionsTests
{
    [Test]
    public void NativeGridRetainsMultipleRowsCellsAndDeletesExactlyRequestedRows()
    {
        string? executable = Environment.GetEnvironmentVariable("UI_TOOLKIT_FIXTURE");
        Assert.That(executable, Is.Not.Null.And.Not.Empty, "Run through fg.cmd dev winforms-test.");
        using var process = Process.Start(new ProcessStartInfo(executable!) { UseShellExecute = false })!;
        try {
            Assert.That(process.WaitForInputIdle(10000), Is.True);
            using var automation = new UIA3Automation();
            var app = FlaUI.Core.Application.Attach(process.Id);
            var window = app.GetMainWindow(automation);
            var grid = window.FindFirstDescendant(cf => cf.ByAutomationId("dgvExemplo"));
            var state = window.FindFirstDescendant(cf => cf.ByAutomationId("lblSelection"));
            Assert.That(grid, Is.Not.Null);
            var selected = JsonSerializer.SerializeToElement(GridActions.Execute(grid, "select-rows", new[] { 2, 4 }, Array.Empty<int>(), false));
            Assert.That(selected.GetProperty("selected").GetInt32(), Is.EqualTo(2));
            Assert.That(state.Name, Does.StartWith("rows=2,4;"));
            GridActions.Execute(grid, "select-rows", new[] { 6 }, Array.Empty<int>(), true);
            Assert.That(state.Name, Does.StartWith("rows=2,4,6;"));
            GridActions.Execute(grid, "select-rows", new[] { 8 }, Array.Empty<int>(), false);
            Assert.That(state.Name, Does.StartWith("rows=8;"));
            GridActions.Execute(grid, "select-cells", new[] { 5, 6 }, new[] { 1, 2 }, false);
            Assert.That(state.Name, Does.EndWith("cells=4"));
            var result = JsonSerializer.SerializeToElement(GridActions.Execute(grid, "delete-rows", new[] { 2, 4 }, Array.Empty<int>(), false));
            Assert.That(result.GetProperty("success").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("before").GetInt32(), Is.EqualTo(1000));
            Assert.That(result.GetProperty("after").GetInt32(), Is.EqualTo(998));
            var pattern = grid.Patterns.Grid.Pattern;
            Assert.That(pattern.GetItem(2, 0).Patterns.Value.Pattern.Value.Value, Is.EqualTo("4"));
            Assert.That(pattern.GetItem(3, 0).Patterns.Value.Pattern.Value.Value, Is.EqualTo("6"));
        }
        finally {
            if (!process.HasExited) {
                process.CloseMainWindow();
                if (!process.WaitForExit(3000)) process.Kill();
            }
        }
    }
}
