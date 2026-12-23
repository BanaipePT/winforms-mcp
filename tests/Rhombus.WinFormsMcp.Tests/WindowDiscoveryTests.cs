using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using NUnit.Framework;

namespace Rhombus.WinFormsMcp.Tests;

[NonParallelizable, Apartment(ApartmentState.STA)]
public class WindowDiscoveryTests
{
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);

    [Test]
    public void IsolatedDesktopSupportsMenusSubformsAndDirectInputWithoutVisibleWindows()
    {
        var fixture = Environment.GetEnvironmentVariable("UI_TOOLKIT_FIXTURE");
        if (string.IsNullOrEmpty(fixture)) Assert.Ignore("UI_TOOLKIT_FIXTURE is required.");
        using var automation = new Rhombus.WinFormsMcp.Server.Automation.AutomationHelper();
        var process = automation.LaunchApp(fixture!, null, null, isolatedDesktop: true);
        FlaUI.Core.AutomationElements.AutomationElement? main = null;
        Assert.That(() => { main = automation.GetMainWindow(process.Id); return main != null; }, Is.True.After(10000, 100));
        var visible = JsonSerializer.SerializeToElement(NativeWindows.Observe(process.Id));
        Assert.That(visible.GetProperty("windows").GetArrayLength(), Is.Zero, "No fixture window may appear on the user's desktop.");
        Assert.That(() => JsonSerializer.SerializeToElement(automation.ObserveWindows(process.Id)).GetProperty("windows").GetArrayLength(),
            Is.GreaterThan(0).After(10000, 100), "Native discovery must inspect the process's isolated desktop once the fixture is visible.");
        Assert.Throws<InvalidOperationException>(() => automation.SendKeys("x"));
        Assert.Throws<InvalidOperationException>(() => automation.SendKeys("x", process.Id));
        automation.ClickMenuItem(new[] { "MCP", "Abrir detalhe" }, process.Id);
        Dictionary<string, object?>? detailInfo = null;
        Assert.That(() => {
            detailInfo = automation.ListWindows(process.Id).FirstOrDefault(w => (string?)w["title"] == "MCP detalhe");
            return detailInfo != null;
        }, Is.True.After(5000, 100));
        var detail = automation.GetWindowElement(process.Id, new IntPtr(Convert.ToInt64(detailInfo!["nativeWindowHandle"])));
        var input = automation.FindByAutomationId("txtDetalhe", detail)!;
        automation.SetValue(input, "Isolado confirmado");
        var time = automation.FindByAutomationId("dtHora", detail)!;
        Assert.That(automation.GetProperty(time, "value"), Is.EqualTo("17:00"));
        automation.SetValue(time, "08:15");
        Assert.That(automation.GetProperty(time, "value"), Is.EqualTo("08:15"));
        var people = automation.FindByAutomationId("numPessoas", detail)!;
        automation.SetValue(people, "1");
        var button = automation.FindByAutomationId("btnDetalhe", detail)!;
        NativePointer.Apply(button, 10, 10, null, null);
        Assert.That(() => automation.FindByAutomationId("lblDetalhe", detail)!.Name,
            Is.EqualTo("Isolado confirmado|08:15|1").After(5000, 100));
        var modalButton = automation.FindByAutomationId("btnModal", detail)!;
        NativePointer.Apply(modalButton, 10, 10, null, null);
        Dictionary<string, object?>? message = null;
        Assert.That(() => {
            message = automation.ListWindows(process.Id).FirstOrDefault(w => (string?)w["title"] == "MCP bloqueio");
            return message != null;
        }, Is.True.After(5000, 100));
        Assert.That(automation.GetProperty(input, "isEnabled"), Is.False);
        Assert.Throws<InvalidOperationException>(() => automation.SetValue(input, "Não pode alterar"));
        Assert.Throws<InvalidOperationException>(() => automation.Click(button));
        Assert.Throws<InvalidOperationException>(() => NativePointer.Apply(button, 10, 10, null, null));
        var box = automation.GetWindowElement(process.Id, new IntPtr(Convert.ToInt64(message!["nativeWindowHandle"])));
        automation.Click(automation.FindByName("OK", box)!);
        Assert.That(() => automation.GetProperty(input, "isEnabled"), Is.EqualTo(true).After(5000, 100));
        var image = Path.Combine(Path.GetTempPath(), "mcp-isolated-" + Guid.NewGuid().ToString("N") + ".png");
        try {
            automation.TakeScreenshot(image, detail, process.Id);
            Assert.That(new FileInfo(image).Length, Is.GreaterThan(100));
        }
        finally { if (File.Exists(image)) File.Delete(image); }
        visible = JsonSerializer.SerializeToElement(NativeWindows.Observe(process.Id));
        Assert.That(visible.GetProperty("windows").GetArrayLength(), Is.Zero);
    }

    [Test]
    public void ChildOverlapExcludesParentsAndIdentifiesTopSibling()
    {
        using var form = new Form { Width = 400, Height = 350, ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Location = new(-30000, -30000) };
        var panel = new Panel { Bounds = new(10, 10, 300, 240) };
        var a = new Button { Text = "A", Bounds = new(10, 10, 100, 50) };
        var b = new Button { Text = "B", Bounds = new(60, 20, 100, 50) };
        panel.Controls.Add(a); panel.Controls.Add(b); b.BringToFront(); form.Controls.Add(panel);
        form.Show(); Application.DoEvents();
        var result = JsonSerializer.SerializeToElement(NativeOverlaps.Inspect(Environment.ProcessId, form.Handle, 3));
        Assert.That(result.GetProperty("intersections").GetInt32(), Is.EqualTo(1));
        var overlap = result.GetProperty("overlaps")[0];
        Assert.That(overlap.GetProperty("covering").GetProperty("text").GetString(), Is.EqualTo("B"));
        Assert.That(overlap.GetProperty("covered").GetProperty("text").GetString(), Is.EqualTo("A"));
        Assert.That(NativeOverlaps.Related(new[] { 1 }, new[] { 1, 2 }), Is.True);
        Assert.That(NativeOverlaps.Related(new[] { 1, 2 }, new[] { 1, 3 }), Is.False);
    }

    [Test]
    public void DetectsModalAndNestedMessageBoxWithoutReadingDisabledOwner()
    {
        using var owner = new Form { Text = "MCP owner", ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Location = new(-30000, -30000) };
        using var modal = new Form { Text = "MCP modal", ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Location = new(-30000, -30000) };
        Exception? error = null;
        using var timer = new System.Windows.Forms.Timer { Interval = 50 };
        timer.Tick += (_, _) => {
            var snapshot = JsonSerializer.SerializeToElement(NativeWindows.Observe(Environment.ProcessId));
            var box = snapshot.GetProperty("windows").EnumerateArray().FirstOrDefault(w => w.GetProperty("title").GetString() == "MCP message");
            if (box.ValueKind == JsonValueKind.Undefined) return;
            timer.Stop();
            try { Assert.That(box.GetProperty("kind").GetString(), Is.EqualTo("messagebox")); Assert.That(box.GetProperty("modal").GetBoolean(), Is.True); }
            catch (Exception ex) { error = ex; }
            finally { PostMessage((IntPtr)Convert.ToInt64(box.GetProperty("hwnd").GetString(), 16), 0x0010, IntPtr.Zero, IntPtr.Zero); }
        };
        modal.Shown += (_, _) => modal.BeginInvoke((Action)(() => {
            try {
                var snapshot = JsonSerializer.SerializeToElement(NativeWindows.Observe(Environment.ProcessId));
                Assert.That(snapshot.GetProperty("windows").EnumerateArray().Any(w => w.GetProperty("title").GetString() == "MCP modal" && w.GetProperty("modal").GetBoolean()), Is.True);
                timer.Start();
                MessageBox.Show(modal, "Mensagem controlada", "MCP message", MessageBoxButtons.OK);
            } catch (Exception ex) { error = ex; }
            finally { modal.Close(); }
        }));
        owner.Show(); modal.ShowDialog(owner);
        if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }
}
