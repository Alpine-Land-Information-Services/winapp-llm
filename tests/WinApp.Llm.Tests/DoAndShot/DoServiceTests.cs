using System.Diagnostics;
using WinApp.Llm.Core;
using Xunit;

namespace WinApp.Llm.Tests.DoAndShot;

public sealed class DoServiceTests
{
    private static readonly string InvokeJson = $$"""{"elementId":"mnu-settings-aaaa","pattern":"InvokePattern","hwnd":{{DoTestHost.MainHwnd}} }""";

    [Fact]
    public async Task Click_WithoutAllowInput_IsRefusedBeforeAnySnapshot()
    {
        using var host = new DoTestHost();

        var exception = await Assert.ThrowsAsync<WinAppLlmException>(() =>
            host.Do.RunAsync(host.Session, new DoRequest("click", "btn-save-bbbb", null, []), CancellationToken.None));

        Assert.Equal("input_not_allowed", exception.Code);
        Assert.Equal(2, exception.ExitCode);
        Assert.Empty(host.Client.Calls);
        Assert.Equal(1, host.Session.NextSnapshotNumber);
    }

    [Fact]
    public async Task Keys_SendInput_IsGated_ButPostMessageIsNot()
    {
        using var host = new DoTestHost();
        host.Client.On("send-keys", arguments => ScriptedWinAppClient.Ok(
            $$"""{"keys":"{{arguments[2]}}","via":"post-message","actionCount":1,"hwnd":{{DoTestHost.MainHwnd}},"warnings":[]}"""));

        var gated = await Assert.ThrowsAsync<WinAppLlmException>(() =>
            host.Do.RunAsync(host.Session, new DoRequest("keys", null, "escape", [], Via: "send-input"), CancellationToken.None));
        Assert.Equal("input_not_allowed", gated.Code);
        Assert.Empty(host.Client.Calls);

        var result = await host.Do.RunAsync(host.Session, new DoRequest("keys", "edt-docname-cccc", "escape", []), CancellationToken.None);

        Assert.True(result.Delivered.Ok);
        Assert.Equal("T1", result.Tier);
        Assert.Equal("keys:post-message", result.Delivered.Via);
        Assert.Equal(0, result.ExitCode);
        var sent = Assert.Single(host.Client.CallsTo("send-keys"));
        Assert.Equal(["ui", "send-keys", "escape", "-w", DoTestHost.MainHwnd.ToString(), "--target", "edt-docname-cccc", "--json"], sent);
        Assert.NotNull(result.Settle);
        Assert.Null(result.Expect);
    }

    [Fact]
    public async Task Invoke_OpensPopup_MeetsExpectations_ReportsDiffAndEvidence()
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ =>
        {
            host.OpenPopup();
            return ScriptedWinAppClient.Ok(InvokeJson);
        });

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("invoke", "mnu-settings-aaaa", null, ["appears:Preferences", "appears:window:Popup"]),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("T1", result.Tier);
        Assert.Equal(new DoTarget("mnu-settings-aaaa", "MenuItem", "Settings", DoTestHost.MainHwnd), result.Target);
        Assert.Equal(1, result.Before.Snap);
        Assert.Equal(2, result.After.Snap);
        Assert.True(result.Delivered.Ok);
        Assert.Equal("uia:InvokePattern", result.Delivered.Via);
        Assert.Equal(["ui", "invoke", "mnu-settings-aaaa", "-w", DoTestHost.MainHwnd.ToString(), "--json"], Assert.Single(host.Client.CallsTo("invoke")));

        Assert.NotNull(result.Expect);
        Assert.True(result.Expect.Met);
        Assert.Empty(result.Expect.Unmet);
        Assert.Empty(result.Expect.PreSatisfied);
        Assert.False(result.Expect.RefStale);
        Assert.Contains(host.Client.CallsTo("wait-for"), call => call[2] == "Preferences" && ScriptedWinAppClient.HwndOf(call) == DoTestHost.PopupHwnd);

        Assert.Equal(1, result.Diff.WindowsAdded);
        Assert.Equal(1, result.Diff.Added);
        Assert.Equal(0, result.Diff.Removed);
        Assert.False(result.Diff.Truncated);
        Assert.Equal("window-added", result.Diff.Top[0].Kind);
        Assert.Contains(result.Diff.Top, row => row is { Kind: "added", Ref: "mnu-prefs-eeee", Name: "Preferences", Hwnd: DoTestHost.PopupHwnd });

        Assert.Null(result.Paused);
        Assert.Equal(Path.Combine(host.Store.GetEvidenceDirectory(host.Session), "snap-0001.png"), result.Evidence.Before);
        Assert.Equal(Path.Combine(host.Store.GetEvidenceDirectory(host.Session), "snap-0002.png"), result.Evidence.After);
        Assert.Empty(result.Warnings);

        var line = Assert.Single(host.LogLines());
        Assert.Contains("\"command\":\"do\"", line);
        Assert.Contains("\"exitCode\":0", line);
        Assert.DoesNotContain("children", line);
    }

    [Fact]
    public async Task Invoke_UnmetExpectation_ExitsOne_AndStillTakesAfterSnapshot()
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ => ScriptedWinAppClient.Ok(InvokeJson));

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("invoke", "mnu-settings-aaaa", null, ["appears:Preferences", "appears:Save"], TimeoutMs: 300),
            CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.True(result.Delivered.Ok);
        Assert.NotNull(result.Expect);
        Assert.False(result.Expect.Met);
        Assert.Equal(["appears:Preferences"], result.Expect.Unmet);
        Assert.Equal(["appears:Save"], result.Expect.PreSatisfied);
        Assert.InRange(result.Expect.WaitedMs, 300, 5000);
        Assert.Equal(2, result.After.Snap);
        Assert.Contains(result.Warnings, warning => warning.Contains("appears:Save", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invoke_AllExpectationsPreSatisfied_ListsThem_WaitsZero_AndNeverProbes()
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ => ScriptedWinAppClient.Ok(InvokeJson));

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("invoke", "btn-save-bbbb", null, ["appears:Save", "toggle:chk-autosave-dddd=off"]),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(result.Expect);
        Assert.True(result.Expect.Met);
        Assert.Equal(0, result.Expect.WaitedMs);
        Assert.Empty(result.Expect.Unmet);
        Assert.Equal(["appears:Save", "toggle:chk-autosave-dddd=off"], result.Expect.PreSatisfied);
        Assert.False(result.Expect.RefStale);
        Assert.Empty(host.Client.CallsTo("wait-for"));
        Assert.Equal(2, result.Warnings.Count(warning => warning.Contains("already true", StringComparison.Ordinal)));
        Assert.Contains("\"preSatisfied\":2", Assert.Single(host.LogLines()));
    }

    [Fact]
    public async Task Invoke_MixedExpectations_ListsOnlyThePreSatisfiedOnes_AndProbesTheRest()
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ =>
        {
            host.OpenPopup();
            return ScriptedWinAppClient.Ok(InvokeJson);
        });

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("invoke", "mnu-settings-aaaa", null, ["appears:Save", "appears:Preferences"]),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Expect!.Met);
        Assert.Empty(result.Expect.Unmet);
        Assert.Equal(["appears:Save"], result.Expect.PreSatisfied);
        var probes = host.Client.CallsTo("wait-for").ToList();
        Assert.NotEmpty(probes);
        Assert.All(probes, call => Assert.Equal("Preferences", call[2]));
    }

    [Fact]
    public async Task Invoke_RecreatedControl_MeetsToggleThroughStructuralIdentity_AndFlagsRefStale()
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ =>
        {
            host.Trees[DoTestHost.MainHwnd] = TreeWithAutosave(("chk-autosave-9999", "On"));
            return ScriptedWinAppClient.Ok(InvokeJson);
        });

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("invoke", "chk-autosave-dddd", null, ["toggle:chk-autosave-dddd=on"], TimeoutMs: 200),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Expect!.Met);
        Assert.True(result.Expect.RefStale);
        Assert.Empty(result.Expect.Unmet);
        Assert.Empty(result.Expect.PreSatisfied);
        Assert.Contains(result.Warnings, warning => warning.Contains("chk-autosave-dddd", StringComparison.Ordinal) && warning.Contains("chk-autosave-9999", StringComparison.Ordinal));
        Assert.Contains("\"refStale\":true", Assert.Single(host.LogLines()));
    }

    [Fact]
    public async Task SetValue_RecreatedControl_MeetsValueThroughStructuralIdentity()
    {
        using var host = new DoTestHost();
        host.Client.On("set-value", _ =>
        {
            host.Trees[DoTestHost.MainHwnd] = "[" + DoTestHost.Element("Edit", "Document name", "edt-docname-7777", value: "Draft") + "]";
            return ScriptedWinAppClient.Ok($$"""{"elementId":"edt-docname-cccc","hwnd":{{DoTestHost.MainHwnd}} }""");
        });

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("set-value", "edt-docname-cccc", "Draft", ["value:edt-docname-cccc=Draft"], TimeoutMs: 200),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Expect!.Met);
        Assert.True(result.Expect.RefStale);
    }

    [Fact]
    public async Task Invoke_RecreatedControl_StaysUnmet_WhenStructuralIdentityIsAmbiguous()
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ =>
        {
            host.Trees[DoTestHost.MainHwnd] = TreeWithAutosave(("chk-autosave-9999", "On"), ("chk-autosave-8888", "On"));
            return ScriptedWinAppClient.Ok(InvokeJson);
        });

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("invoke", "chk-autosave-dddd", null, ["toggle:chk-autosave-dddd=on"], TimeoutMs: 200),
            CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.False(result.Expect!.Met);
        Assert.False(result.Expect.RefStale);
        Assert.Equal(["toggle:chk-autosave-dddd=on"], result.Expect.Unmet);
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("structural identity", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invoke_UpstreamFailure_ReportsCode_ExitsOne_KeepsAfterSnapshot()
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ => ScriptedWinAppClient.Error("foreground_not_target", "Another window holds the foreground."));

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("invoke", "mnu-settings-aaaa", null, ["appears:Preferences"]),
            CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.False(result.Delivered.Ok);
        Assert.Equal("foreground_not_target", result.Delivered.Code);
        Assert.Equal("Another window holds the foreground.", result.Delivered.Message);
        Assert.Equal(2, result.After.Snap);
        Assert.Empty(host.Client.CallsTo("wait-for"));
        Assert.NotNull(result.Expect);
        Assert.Equal(0, result.Expect.WaitedMs);
    }

    [Fact]
    public async Task Invoke_NewWindowWithDestructiveLanguage_Pauses()
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ =>
        {
            host.OpenPopup("Confirm", "[" + DoTestHost.Element("Button", "Delete permanently", "btn-del-ffff") + "]");
            return ScriptedWinAppClient.Ok(InvokeJson);
        });

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("invoke", "btn-save-bbbb", null, ["appears:window:Confirm"]),
            CancellationToken.None);

        Assert.Equal("confirmation_dialog", result.Paused);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Invoke_NewWindowWithEditorTypeName_DoesNotPause()
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ =>
        {
            host.OpenPopup("Data options", "[" + DoTestHost.Element("DataItem", "Widgets.Editors.DeleteButtonInfo", "dat-editor") + "]");
            return ScriptedWinAppClient.Ok(InvokeJson);
        });

        var result = await host.Do.RunAsync(
            host.Session, new DoRequest("invoke", "btn-save-bbbb", null, ["appears:window:Data options"]), CancellationToken.None);

        Assert.True(result.Expect!.Met);
        Assert.Null(result.Paused);
    }

    [Theory]
    [InlineData("expand", "Collapsed", "Expanded", true)]
    [InlineData("collapse", "Expanded", "Collapsed", true)]
    [InlineData("expand", "Collapsed", "Collapsed", false)]
    public async Task ChangeExpansion_RequiresExactPatternAndVerifiesState(
        string action, string before, string after, bool succeeds)
    {
        using var host = new DoTestHost();
        const string element = "cmb-options";
        static string Tree(string state) =>
            "[" + DoTestHost.Element("ComboBox", "Options", element, expandState: state) + "]";
        host.OpenPopup("Options dialog", Tree(before));
        host.Client.On("invoke", _ =>
        {
            host.Trees[DoTestHost.PopupHwnd] = Tree(after);
            return ScriptedWinAppClient.Ok("""{"pattern":"ExpandCollapsePattern"}""");
        });

        var result = await host.Do.RunAsync(
            host.Session, new DoRequest(action, element, null, [], TimeoutMs: 1), CancellationToken.None);

        var invocation = Assert.Single(host.Client.CallsTo("invoke"));
        Assert.Equal(["ui", "invoke", element, "-w", DoTestHost.PopupHwnd.ToString(), "--action", action, "--json"], invocation);
        Assert.Equal("T1", result.Tier);
        Assert.Equal("uia:ExpandCollapsePattern", result.Delivered.Via);
        Assert.Equal(succeeds, result.Expect!.Met);
        Assert.Equal(succeeds ? 0 : 1, result.ExitCode);
        Assert.Contains(host.Client.CallsTo("wait-for"), call => call.Contains("ExpandCollapseState"));
    }

    [Fact]
    public async Task Expand_WithoutUpstreamActionOption_RefusesBeforeAnySnapshot()
    {
        using var host = new DoTestHost();
        host.Client.On("--cli-schema", _ =>
            ScriptedWinAppClient.Ok("""{"subcommands":{"invoke":{"options":{}}}}"""));

        var exception = await Assert.ThrowsAsync<WinAppLlmException>(() => host.Do.RunAsync(
            host.Session, new DoRequest("expand", "cmb-options", null, []), CancellationToken.None));

        Assert.Equal("upstream_unsupported", exception.Code);
        Assert.Single(host.Client.Calls);
        Assert.Empty(host.Client.CallsTo("invoke"));
        Assert.Equal(1, host.Session.NextSnapshotNumber);
    }

    [Fact]
    public async Task Invoke_ExpectedProcessExit_PersistsTerminalSnapshot()
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c set /p wait=")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        })!;
        using var input = process.StandardInput;
        using var host = new DoTestHost(process);
        host.Client.On("invoke", _ =>
        {
            input.Close();
            host.Windows.Clear();
            return ScriptedWinAppClient.Ok(InvokeJson);
        });

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("invoke", "btn-save-bbbb", null, ["exits:process", "gone:btn-save-bbbb"]),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Delivered.Ok);
        Assert.True(result.Expect!.Met);
        Assert.Equal(0, result.After.Windows);
        Assert.Equal(1, result.Diff.WindowsRemoved);
        Assert.Null(result.Evidence.After);
        Assert.Single(host.Client.CallsTo("inspect"));
        var after = await host.Store.LoadSnapshotAsync(host.Session, result.After.Snap, CancellationToken.None);
        Assert.True(after.ProcessExited);
        Assert.Equal(process.Id, after.Target.ProcessId);
    }

    [Fact]
    public async Task Invoke_ExpectedProcessExit_RemainsUnmetWhenProcessSurvives()
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ => ScriptedWinAppClient.Ok(InvokeJson));

        var result = await host.Do.RunAsync(
            host.Session, new DoRequest("invoke", "btn-save-bbbb", null, ["exits:process"], TimeoutMs: 1), CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.True(result.Delivered.Ok);
        Assert.Equal(["exits:process"], result.Expect!.Unmet);
        Assert.Equal(1, result.After.Windows);
    }

    [Fact]
    public async Task InvalidRequests_AreRejectedBeforeAnySnapshot()
    {
        using var host = new DoTestHost();

        var action = await Assert.ThrowsAsync<WinAppLlmException>(() =>
            host.Do.RunAsync(host.Session, new DoRequest("hover", "btn-save-bbbb", null, []), CancellationToken.None));
        var missing = await Assert.ThrowsAsync<WinAppLlmException>(() =>
            host.Do.RunAsync(host.Session, new DoRequest("set-value", "edt-docname-cccc", null, []), CancellationToken.None));
        var expect = await Assert.ThrowsAsync<WinAppLlmException>(() =>
            host.Do.RunAsync(host.Session, new DoRequest("invoke", "btn-save-bbbb", null, ["vanishes:x"]), CancellationToken.None));

        Assert.Equal("invalid_action", action.Code);
        Assert.Equal("missing_argument", missing.Code);
        Assert.Equal("invalid_expect", expect.Code);
        Assert.All(new[] { action, missing, expect }, exception => Assert.Equal(2, exception.ExitCode));
        Assert.Empty(host.Client.Calls);
    }

    [Fact]
    public async Task SetValue_TargetsTheElementsOwnWindow_AndVerifiesValue()
    {
        using var host = new DoTestHost();
        host.OpenPopup("Dialog", "[" + DoTestHost.Element("Edit", "Author", "edt-author-1111", value: "") + "]");
        await host.SnapAsync();
        host.Client.On("set-value", _ =>
        {
            host.Trees[DoTestHost.PopupHwnd] = "[" + DoTestHost.Element("Edit", "Author", "edt-author-1111", value: "Draft") + "]";
            return ScriptedWinAppClient.Ok($$"""{"elementId":"edt-author-1111","hwnd":{{DoTestHost.PopupHwnd}} }""");
        });

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("set-value", "edt-author-1111", "Draft", ["value:edt-author-1111=Draft"]),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(DoTestHost.PopupHwnd, result.Target.Hwnd);
        Assert.Equal(["ui", "set-value", "edt-author-1111", "Draft", "-w", DoTestHost.PopupHwnd.ToString(), "--json"], Assert.Single(host.Client.CallsTo("set-value")));
        Assert.True(result.Expect!.Met);
        Assert.False(result.Expect.RefStale);
        Assert.Empty(result.Expect.PreSatisfied);
        Assert.Contains(result.Diff.Top, row => row is { Kind: "changed", Ref: "edt-author-1111", Field: "value", To: "Draft" });
    }

    [Fact]
    public async Task Settle_PollsTheTargetWindowTransiently_UntilTwoHashesMatch()
    {
        using var host = new DoTestHost();
        host.Client.On("send-keys", _ => ScriptedWinAppClient.Ok(SendKeysJson(DoTestHost.MainHwnd)));

        var result = await host.Do.RunAsync(host.Session, new DoRequest("keys", "edt-docname-cccc", "tab", []), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(result.Settle);
        Assert.True(result.Settle.Stable);
        Assert.Equal(2, result.After.Snap);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(host.Session.Directory, "snapshots")).Length);
        var inspects = host.Client.CallsTo("inspect").ToList();
        Assert.Equal(4, inspects.Count);
        Assert.All(inspects, call => Assert.Equal(DoTestHost.MainHwnd, ScriptedWinAppClient.HwndOf(call)));
    }

    [Fact]
    public async Task Settle_ReportsUnstable_WhenTargetContentKeepsChanging()
    {
        using var host = new DoTestHost();
        var tick = 0;
        host.Client.On("send-keys", _ => ScriptedWinAppClient.Ok(SendKeysJson(DoTestHost.MainHwnd)));
        host.BeforeInspect = () => host.Trees[DoTestHost.MainHwnd] =
            "[" + DoTestHost.Element("Edit", "Document name", "edt-docname-cccc", value: (++tick).ToString()) + "]";

        var result = await host.Do.RunAsync(host.Session, new DoRequest("keys", "edt-docname-cccc", "tab", [], TimeoutMs: 1), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(result.Settle);
        Assert.False(result.Settle.Stable);
        Assert.InRange(result.Settle.WaitedMs, 100, 5000);
        Assert.Equal(2, result.After.Snap);
        Assert.Contains(result.Diff.Top, row => row is { Kind: "changed", Ref: "edt-docname-cccc", Field: "value" });
    }

    [Fact]
    public async Task Settle_FallsBackToMainWindow_WhenTheActionClosesTheTargetWindow()
    {
        using var host = new DoTestHost();
        host.OpenPopup();
        await host.SnapAsync();
        host.Client.On("send-keys", _ =>
        {
            host.Windows.RemoveAll(window => window.Hwnd == DoTestHost.PopupHwnd);
            host.Trees.Remove(DoTestHost.PopupHwnd);
            return ScriptedWinAppClient.Ok(SendKeysJson(DoTestHost.PopupHwnd));
        });

        var result = await host.Do.RunAsync(host.Session, new DoRequest("keys", "mnu-prefs-eeee", "escape", []), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(DoTestHost.PopupHwnd, result.Target.Hwnd);
        Assert.NotNull(result.Settle);
        Assert.True(result.Settle.Stable);
        Assert.Equal(1, result.Diff.WindowsRemoved);
        Assert.Contains(host.Client.CallsTo("inspect"), call => ScriptedWinAppClient.HwndOf(call) == DoTestHost.MainHwnd);
    }

    [Fact]
    public async Task Digest_ChangedRowsConsumeMaxBeforeOrdinaryAddedRows()
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ =>
        {
            host.Trees[DoTestHost.MainHwnd] = "[" + string.Join(',',
                DoTestHost.Element("Text", "Status one", "txt-status-1111"),
                DoTestHost.Element("Text", "Status two", "txt-status-2222"),
                DoTestHost.Element("Text", "Status three", "txt-status-3333"),
                DoTestHost.Element("MenuItem", "Settings", "mnu-settings-aaaa", automationId: "SettingsId"),
                DoTestHost.Element("Button", "Save", "btn-save-bbbb"),
                DoTestHost.Element("Edit", "Document name", "edt-docname-cccc", value: ""),
                DoTestHost.Element("CheckBox", "Autosave", "chk-autosave-dddd", toggleState: "On")) + "]";
            return ScriptedWinAppClient.Ok(InvokeJson);
        });

        var result = await host.Do.RunAsync(
            host.Session,
            new DoRequest("invoke", "chk-autosave-dddd", null, ["toggle:chk-autosave-dddd=on"], MaxDiffRows: 2),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(3, result.Diff.Added);
        Assert.Equal(1, result.Diff.Changed);
        Assert.True(result.Diff.Truncated);
        Assert.Equal(2, result.Diff.Top.Count);
        Assert.Equal("changed", result.Diff.Top[0].Kind);
        Assert.Equal("chk-autosave-dddd", result.Diff.Top[0].Ref);
        Assert.Equal("added", result.Diff.Top[1].Kind);
    }

    /// <summary>The default tree with its Autosave checkbox replaced by re-created peers (new selectors, same structure).</summary>
    private static string TreeWithAutosave(params (string Selector, string ToggleState)[] checkboxes) =>
        "[" + string.Join(',',
            new[]
            {
                DoTestHost.Element("MenuItem", "Settings", "mnu-settings-aaaa", automationId: "SettingsId"),
                DoTestHost.Element("Button", "Save", "btn-save-bbbb"),
                DoTestHost.Element("Edit", "Document name", "edt-docname-cccc", value: ""),
            }.Concat(checkboxes.Select(checkbox => DoTestHost.Element("CheckBox", "Autosave", checkbox.Selector, toggleState: checkbox.ToggleState)))) + "]";

    private static string SendKeysJson(long hwnd) =>
        $$"""{"keys":"k","via":"post-message","actionCount":1,"hwnd":{{hwnd}},"warnings":[]}""";
}
