using Microsoft.Extensions.Logging.Abstractions;
using Rhombus.WinFormsMcp.Server.Headless;
using Rhombus.WinFormsMcp.TestApp;

namespace Rhombus.WinFormsMcp.Tests;

[TestFixture]
public sealed class HeadlessWinFormsHostTests {
    [Test]
    public async Task InvokeMethodAsync_AwaitsTaskAndReturnsItsResultWithoutShowingForm() {
        using var host = new HeadlessWinFormsHost(
            NullLogger<HeadlessWinFormsHost>.Instance);
        var opened = await host.OpenFormAsync(
            typeof(Form1).Assembly.Location,
            typeof(Form1).FullName,
            Path.GetDirectoryName(typeof(Form1).Assembly.Location),
            constructorArgs: null,
            invokeLoad: false,
            showOffscreen: false,
            debugMode: false,
            devProfile: null,
            offlineMode: true);
        string sessionId = opened["sessionId"]!.ToString()!;

        try {
            Dictionary<string, object?> result = await host.InvokeMethodAsync(
                sessionId,
                nameof(Form1.CompleteOnUiThreadAsync),
                args: null);

            Assert.That(result["result"], Is.EqualTo(42));
        }
        finally {
            await host.CloseFormAsync(sessionId);
        }
    }
}
