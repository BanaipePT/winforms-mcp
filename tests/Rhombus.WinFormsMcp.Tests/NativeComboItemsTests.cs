using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using NUnit.Framework;

namespace Rhombus.WinFormsMcp.Tests;

[Apartment(ApartmentState.STA)]
public class NativeComboItemsTests
{
    [Test]
    public void ReadsPagesAndSelectsNativeOptionsWithApplicationEvents()
    {
        using var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            Location = new System.Drawing.Point(-30000, -30000) };
        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        combo.Items.AddRange(new[] { "Previsto", "Em curso", "Pronto" });
        combo.SelectedIndex = 0;
        form.Controls.Add(combo);
        form.Show();
        int notifications = 0;
        combo.SelectedIndexChanged += (_, _) => notifications++;
        Assert.That(NativeComboItems.Supports(combo.Handle), Is.True);
        var page = JsonSerializer.SerializeToElement(NativeComboItems.Page(combo.Handle, 1, 1));
        Assert.That(page.GetProperty("count").GetInt32(), Is.EqualTo(3));
        Assert.That(page.GetProperty("items")[0].GetProperty("text").GetString(), Is.EqualTo("Em curso"));
        Assert.That(page.GetProperty("nextIndex").GetInt32(), Is.EqualTo(2));
        NativeComboItems.Select(combo.Handle, "Pronto", null);
        Application.DoEvents();
        Assert.That(combo.SelectedIndex, Is.EqualTo(2));
        Assert.That(notifications, Is.EqualTo(1));
        NativeComboItems.Select(combo.Handle, null, 0);
        Application.DoEvents();
        Assert.That(combo.SelectedItem, Is.EqualTo("Previsto"));
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeComboItems.Select(combo.Handle, null, 99));
        combo.Items.Add("Pronto");
        Assert.Throws<InvalidOperationException>(() => NativeComboItems.Select(combo.Handle, "Pronto", null));
    }
}
