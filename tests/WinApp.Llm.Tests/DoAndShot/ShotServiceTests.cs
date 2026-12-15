using WinApp.Llm.Core;
using Xunit;

namespace WinApp.Llm.Tests.DoAndShot;

public sealed class ShotServiceTests
{
    [Fact]
    public async Task Capture_DefaultsToMainWindow_InEvidenceDirectory_AndLogs()
    {
        using var host = new DoTestHost();

        var result = await host.Shots.CaptureAsync(host.Session, new ShotRequest(), CancellationToken.None);

        var call = Assert.Single(host.Client.CallsTo("screenshot"));
        Assert.Equal(["ui", "screenshot", "-w", DoTestHost.MainHwnd.ToString(), "-o", result.Path, "--json"], call);
        Assert.StartsWith(host.Store.GetEvidenceDirectory(host.Session), result.Path, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".png", result.Path, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(800, result.Width);
        Assert.Equal(600, result.Height);
        Assert.Equal(DoTestHost.MainHwnd, result.Hwnd);
        Assert.False(result.ForegroundChanged);
        var line = Assert.Single(host.LogLines());
        Assert.Contains("\"command\":\"shot\"", line);
    }

    [Fact]
    public async Task Capture_ByRef_UsesTheRefsWindowFromTheLatestSnapshot()
    {
        using var host = new DoTestHost();
        host.OpenPopup();
        await host.SnapAsync();

        var result = await host.Shots.CaptureAsync(host.Session, new ShotRequest(Ref: "mnu-prefs-eeee"), CancellationToken.None);

        var call = Assert.Single(host.Client.CallsTo("screenshot"));
        Assert.Equal(["ui", "screenshot", "mnu-prefs-eeee", "-w", DoTestHost.PopupHwnd.ToString(), "-o", result.Path, "--json"], call);
        Assert.Equal("mnu-prefs-eeee", result.Ref);
        Assert.Equal(DoTestHost.PopupHwnd, result.Hwnd);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Capture_ByAutomationId_UsesSnapshotTypeWhenSupported(bool supportsType)
    {
        using var host = new DoTestHost();
        host.Trees[DoTestHost.MainHwnd] = "[" + string.Join(',',
            DoTestHost.Element("ComboBox", "Canvas scale", "cmb-canvas-scale-abcd"),
            DoTestHost.Element("Pane", "", "Canvas", automationId: "Canvas")) + "]";
        host.Client.On("--cli-schema", _ => ScriptedWinAppClient.Ok(supportsType
            ? """{"subcommands":{"screenshot":{"options":{"--type":{}}}}}"""
            : """{"subcommands":{"screenshot":{"options":{}}}}"""));
        await host.SnapAsync();

        var shot = await host.Shots.CaptureAsync(host.Session, new ShotRequest(Ref: "Canvas"), CancellationToken.None);

        var call = Assert.Single(host.Client.CallsTo("screenshot"));
        Assert.Equal("Canvas", shot.Ref);
        Assert.Equal(supportsType, call.Contains("--type"));
        if (supportsType)
        {
            Assert.Equal("Pane", ScriptedWinAppClient.OptionValue(call, "--type"));
        }
    }

    [Fact]
    public async Task Capture_Screen_UsesCaptureScreen_AndReportsForegroundChange()
    {
        using var host = new DoTestHost();
        var output = Path.Combine(host.Root, "custom", "shot.png");

        var result = await host.Shots.CaptureAsync(host.Session, new ShotRequest(Hwnd: 9999, Screen: true, Output: output), CancellationToken.None);

        var call = Assert.Single(host.Client.CallsTo("screenshot"));
        Assert.Equal(["ui", "screenshot", "-w", "9999", "-o", output, "--capture-screen", "--json"], call);
        Assert.Equal(output, result.Path);
        Assert.True(result.ForegroundChanged);
        Assert.True(Directory.Exists(Path.GetDirectoryName(output)));
    }

    [Fact]
    public async Task Capture_UpstreamFailure_SurfacesWinAppError()
    {
        using var host = new DoTestHost();
        host.Client.On("screenshot", _ => ScriptedWinAppClient.Error("window_not_found", "gone"));

        var exception = await Assert.ThrowsAsync<WinAppLlmException>(() =>
            host.Shots.CaptureAsync(host.Session, new ShotRequest(), CancellationToken.None));

        Assert.Equal("winapp_failed", exception.Code);
        Assert.Empty(host.LogLines());
    }
}
