using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using NUnit.Framework;

namespace Rhombus.WinFormsMcp.Tests;

[Apartment(ApartmentState.STA)]
public class NativeListItemsTests
{
    [TestCase(SelectionMode.MultiSimple)]
    [TestCase(SelectionMode.MultiExtended)]
    public void ReplacesAllSelectionsAndNotifiesTheApplicationOnce(SelectionMode mode)
    {
        using var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            Location = new System.Drawing.Point(-30000, -30000) };
        var list = new ListBox { SelectionMode = mode };
        list.Items.AddRange(new[] { "Alpha", "Beta", "Gamma" });
        form.Controls.Add(list);
        form.Show();
        for (int i = 0; i < list.Items.Count; i++) list.SetSelected(i, true);
        int notifications = 0;
        list.SelectedIndexChanged += (_, _) => notifications++;

        Assert.That(NativeListItems.Supports(list.Handle), Is.True);
        Assert.That(NativeListItems.Select(list.Handle, "Beta", null), Is.EqualTo("Beta"));
        Application.DoEvents();
        Assert.That(list.SelectedIndices.Cast<int>(), Is.EqualTo(new[] { 1 }));
        Assert.That(notifications, Is.EqualTo(1));
        var page = JsonSerializer.SerializeToElement(NativeListItems.Page(list.Handle, 1, 1));
        Assert.That(page.GetProperty("count").GetInt32(), Is.EqualTo(3));
        Assert.That(page.GetProperty("selectedCount").GetInt32(), Is.EqualTo(1));
        Assert.That(page.GetProperty("items")[0].GetProperty("text").GetString(), Is.EqualTo("Beta"));
        Assert.That(page.GetProperty("items")[0].GetProperty("selected").GetBoolean(), Is.True);
        Assert.That(page.GetProperty("nextIndex").GetInt32(), Is.EqualTo(2));
    }

    [Test]
    public void AppendingAnItemPreservesExistingSelections()
    {
        using var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            Location = new System.Drawing.Point(-30000, -30000) };
        var list = new ListBox { SelectionMode = SelectionMode.MultiExtended };
        list.Items.AddRange(new[] { "Alpha", "Beta", "Gamma" });
        form.Controls.Add(list);
        form.Show();
        NativeListItems.Select(list.Handle, null, 0);
        Application.DoEvents();
        NativeListItems.Select(list.Handle, "Gamma", null, true);
        Application.DoEvents();
        Assert.That(list.SelectedIndices.Cast<int>(), Is.EqualTo(new[] { 0, 2 }));
        NativeListItems.Select(list.Handle, "Beta", null);
        Application.DoEvents();
        Assert.That(list.SelectedIndices.Cast<int>(), Is.EqualTo(new[] { 1 }));
    }

    [Test]
    public void InvalidOrAmbiguousRequestsPreserveTheSelection()
    {
        using var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            Location = new System.Drawing.Point(-30000, -30000) };
        var list = new ListBox { SelectionMode = SelectionMode.One };
        list.Items.AddRange(new[] { "Alpha", "Beta", "Alpha" });
        form.Controls.Add(list);
        form.Show();
        NativeListItems.Select(list.Handle, null, 1);
        Application.DoEvents();
        Assert.That(list.SelectedIndex, Is.EqualTo(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeListItems.Select(list.Handle, null, 99));
        Assert.Throws<InvalidOperationException>(() => NativeListItems.Select(list.Handle, "Alpha", null));
        Assert.That(list.SelectedIndex, Is.EqualTo(1));
        var page = JsonSerializer.SerializeToElement(NativeListItems.Page(list.Handle, 0, 3));
        Assert.That(page.GetProperty("selectedCount").GetInt32(), Is.EqualTo(1));
    }
}
