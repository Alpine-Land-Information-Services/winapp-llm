using WinApp.Llm.Core;
using Xunit;

namespace WinApp.Llm.Tests.DoAndShot;

public sealed class WindowInputTests
{
    [Fact]
    public async Task CoordinatesUseTheGuardedWindowPathWithoutElementInspection()
    {
        using var host = new DoTestHost();
        bool delivered = false;
        var pid = Environment.ProcessId;
        host.Client.On("list-windows", _ => ScriptedWinAppClient.Ok(delivered
            ? $$"""[{"processId":{{pid}},"hwnd":4242,"isForeground":false},{"processId":{{pid}},"hwnd":5151,"ownerHwnd":4242,"isForeground":true,"title":"Options"}]"""
            : $$"""[{"processId":{{pid}},"hwnd":4242,"isForeground":true}]"""));
        host.Client.On("click", _ =>
        {
            delivered = true;
            return ScriptedWinAppClient.Ok("{}");
        });
        var service = new WindowInputService(host.Client, host.Store, new TargetValidator(host.Client), host.Shots);
        using var cancellation = new CancellationTokenSource();
        var result = await service.RunAsync(host.Session, new WindowInputRequest("80,40", null, true, true, true, 0, "Options"), cancellation.Token);
        Assert.False(Assert.Single(host.Client.Tokens, call => call.Verb == "click").Token.CanBeCanceled);

        Assert.True(result.Ok);
        Assert.Equal(DoTestHost.PopupHwnd, Assert.Single(result.Opened).Hwnd);
        Assert.Equal(["ui", "click", "--at", "80,40", "--window-relative", "-w", "4242", "--json", "--shift"],
            Assert.Single(host.Client.CallsTo("click")));
        Assert.Empty(host.Client.CallsTo("inspect"));
        Assert.Empty(host.Client.CallsTo("get-focused"));
        Assert.Equal(2, host.Client.CallsTo("screenshot").Count());
        Assert.All(host.Client.CallsTo("screenshot"), call => Assert.Contains("--native-window", call));
    }

    [Fact]
    public async Task Activate_UsesTheOwnedDialogHandleWithoutSendingInput()
    {
        using var host = new DoTestHost();
        var pid = Environment.ProcessId;
        bool activated = false;
        host.Client.On("list-windows", _ => ScriptedWinAppClient.Ok(activated
            ? $$"""[{"processId":{{pid}},"hwnd":4242},{"processId":{{pid}},"hwnd":5151,"ownerHwnd":4242,"isForeground":true}]"""
            : $$"""[{"processId":{{pid}},"hwnd":4242},{"processId":{{pid}},"hwnd":5151,"ownerHwnd":4242}]"""));
        host.Client.On("focus", _ =>
        {
            activated = true;
            return ScriptedWinAppClient.Ok("{}");
        });
        var service = new WindowInputService(host.Client, host.Store, new TargetValidator(host.Client), host.Shots);

        var outside = await Assert.ThrowsAsync<WinAppLlmException>(
            () => service.ActivateAsync(host.Session, 7777, CancellationToken.None));
        Assert.Equal("window_not_owned", outside.Code);
        Assert.Empty(host.Client.CallsTo("focus"));

        var target = await service.ActivateAsync(host.Session, DoTestHost.PopupHwnd, CancellationToken.None);
        Assert.Equal(DoTestHost.PopupHwnd, target.Hwnd);
        Assert.True(target.Foreground);
        Assert.Equal(["ui", "focus", "-w", "5151", "--json"], Assert.Single(host.Client.CallsTo("focus")));
        Assert.Empty(host.Client.CallsTo("inspect"));
        Assert.Empty(host.Client.CallsTo("click"));
        Assert.Empty(host.Client.CallsTo("send-keys"));
    }

    [Fact]
    public async Task MissingApprovalAndUnownedWindowsNeverReceiveInput()
    {
        using var host = new DoTestHost();
        var service = new WindowInputService(host.Client, host.Store, new TargetValidator(host.Client), host.Shots);
        var request = new WindowInputRequest("80,40", 7777, true, false, false, 0, null);
        var approval = await Assert.ThrowsAsync<WinAppLlmException>(
            () => service.RunAsync(host.Session, request, CancellationToken.None));
        Assert.Equal("input_confirmation_required", approval.Code);
        Assert.Empty(host.Client.Calls);

        var window = await Assert.ThrowsAsync<WinAppLlmException>(
            () => service.RunAsync(host.Session, request with { AllowInput = true }, CancellationToken.None));
        Assert.Equal("window_not_owned", window.Code);
        Assert.Empty(host.Client.CallsTo("click"));
        Assert.Empty(host.Client.CallsTo("screenshot"));
    }
}
