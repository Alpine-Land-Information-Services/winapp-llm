using WinApp.Llm.Core;
using WinApp.Llm.Tests.DoAndShot;
using Xunit;

namespace WinApp.Llm.Tests;

public sealed class SessionManagerTests
{
    [Fact]
    public async Task Open_WithExpectedTitle_RejectsStartupWindowUntilMainWindowExists()
    {
        using var host = new DoTestHost();
        host.Windows.Clear();
        host.Windows.Add((DoTestHost.PopupHwnd, "Loading"));
        var sessions = new SessionManager(host.Client, host.Store);

        var error = await Assert.ThrowsAsync<WinAppLlmException>(() =>
            sessions.OpenByPidAsync(Environment.ProcessId, CancellationToken.None, "Editor"));
        Assert.Equal("window_not_found", error.Code);
        Assert.Contains("Editor", error.Message, StringComparison.Ordinal);
        Assert.Single(Directory.GetDirectories(host.Root));

        host.Windows.Add((DoTestHost.MainHwnd, "EDITOR - Document"));
        var opened = await sessions.OpenByPidAsync(Environment.ProcessId, CancellationToken.None, "Editor");

        Assert.Equal(DoTestHost.MainHwnd, opened.MainHwnd);
        Assert.Equal("EDITOR - Document", opened.InitialWindowTitle);
    }
}
