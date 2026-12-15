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
    public async Task ScopedInvoke_ByExactName_UsesTheCurrentPopupRefAndRequiresInvokePattern()
    {
        using var host = new DoTestHost();
        host.OpenPopup("", "[" + DoTestHost.Element("Button", "Save", "btn-old-save-aaaa", invokable: true) + "]");
        var popupTree = "[" + string.Join(',',
            DoTestHost.Element("Button", "Save", "btn-popup-save-bbbb", invokable: true),
            DoTestHost.Element("Button", "Save As", "btn-popup-save-as-cccc", invokable: true)) + "]";
        host.Client.On("screenshot", _ =>
        {
            host.Trees[DoTestHost.PopupHwnd] = popupTree;
            return ScriptedWinAppClient.Error("test_screenshot_failed", "The popup provider regenerated its selector.");
        });
        host.Client.On("invoke", _ => ScriptedWinAppClient.Ok(InvokeJson));

        var result = await host.Do.RunAsync(
            host.Session, new DoRequest("invoke", "Save", null, [], WindowHwnd: DoTestHost.PopupHwnd), CancellationToken.None);

        Assert.True(result.Delivered.Ok);
        Assert.Equal("T1", result.Tier);
        Assert.Equal(new DoTarget("btn-popup-save-bbbb", "Button", "Save", DoTestHost.PopupHwnd), result.Target);
        Assert.Equal(
            ["ui", "invoke", "btn-popup-save-bbbb", "-w", DoTestHost.PopupHwnd.ToString(), "--type", "Button", "--action", "invoke", "--json"],
            Assert.Single(host.Client.CallsTo("invoke")));
        Assert.Empty(host.Client.CallsTo("click"));
    }

    [Theory]
    [InlineData("Save As", false, 1, "element_not_found")]
    [InlineData("Save", false, 1, "target_not_invokable")]
    [InlineData("Save", true, 2, "ref_ambiguous")]
    public async Task ScopedInvoke_RefusesMissingAmbiguousOrUnavailableCommands(
        string name, bool invokable, int matches, string expectedCode)
    {
        using var host = new DoTestHost();
        var element = DoTestHost.Element("Button", name, "btn-popup-save-bbbb", invokable: invokable);
        host.OpenPopup("", "[" + string.Join(',', Enumerable.Repeat(element, matches)) + "]");

        var exception = await Assert.ThrowsAsync<WinAppLlmException>(() => host.Do.RunAsync(
            host.Session, new DoRequest("invoke", "Save", null, [], WindowHwnd: DoTestHost.PopupHwnd), CancellationToken.None));

        Assert.Equal(expectedCode, exception.Code);
        Assert.Equal(2, exception.ExitCode);
        Assert.Empty(host.Client.CallsTo("invoke"));
    }

    [Fact]
    public async Task ContainerScopedInvoke_RecreatedToolbar_UsesRuntimeSelectorOnlyInsideContainer()
    {
        using var host = new DoTestHost();
        host.Trees[DoTestHost.MainHwnd] = ContainerTree("Group1", "Link1");
        host.Client.On("screenshot", _ =>
        {
            host.Trees[DoTestHost.MainHwnd] = ContainerTree("Group2", "Link2");
            return ScriptedWinAppClient.Error("test_screenshot_failed", "Toolbar recreated.");
        });
        var match = DoTestHost.Element("Button", "Save", "btn-link2-aabb", automationId: "Link2", invokable: true);
        host.Client.On("search", _ => ScriptedWinAppClient.Ok($$"""{"matches":[{{match}}],"hasMore":false}"""));
        host.Client.On("invoke", _ => ScriptedWinAppClient.Ok(InvokeJson));

        var result = await host.Do.RunAsync(
            host.Session, new DoRequest("invoke", "Save", null, [], WindowHwnd: DoTestHost.MainHwnd, InRef: "TestPanel"),
            CancellationToken.None);

        Assert.True(result.Delivered.Ok);
        Assert.Equal("T1", result.Tier);
        Assert.Equal(new DoTarget("btn-link2-aabb", "Button", "Save", DoTestHost.MainHwnd), result.Target);
        Assert.Equal(
            ["ui", "search", "Save", "-w", DoTestHost.MainHwnd.ToString(), "--root", "TestPanel", "--type", "Button",
                "--max", "32", "--json"],
            Assert.Single(host.Client.CallsTo("search")));
        Assert.Equal(
            ["ui", "invoke", "btn-link2-aabb", "-w", DoTestHost.MainHwnd.ToString(), "--type", "Button",
                "--action", "invoke", "--json", "--root", "TestPanel"],
            Assert.Single(host.Client.CallsTo("invoke")));
        Assert.Empty(host.Client.CallsTo("click"));
    }

    [Theory]
    [InlineData("Link1", false, false)]
    [InlineData("btn-link1-aabb", true, false)]
    [InlineData("btn-link1-aabb", false, true)]
    public async Task ContainerScopedInvoke_RefusesRawOrAmbiguousSearchResults(
        string selector, bool duplicate, bool truncated)
    {
        using var host = new DoTestHost();
        host.Trees[DoTestHost.MainHwnd] = ContainerTree("Group1", "Link1");
        var match = DoTestHost.Element("Button", "Save", selector, automationId: "Link1", invokable: true);
        var matches = duplicate
            ? $"{match},{DoTestHost.Element("Button", "Save", "btn-other-ccdd", x: 40, invokable: true)}"
            : match;
        host.Client.On("search", _ => ScriptedWinAppClient.Ok(
            $$"""{"matches":[{{matches}}],"hasMore":{{truncated.ToString().ToLowerInvariant()}}}"""));

        var error = await Assert.ThrowsAsync<WinAppLlmException>(() => host.Do.RunAsync(
            host.Session, new DoRequest("invoke", "Save", null, [], WindowHwnd: DoTestHost.MainHwnd, InRef: "TestPanel"),
            CancellationToken.None));

        Assert.Equal("target_changed", error.Code);
        Assert.Empty(host.Client.CallsTo("invoke"));
    }

    [Fact]
    public async Task ContainerScopedInvoke_RecreatedCommandMoves_RefusesBeforeSearch()
    {
        using var host = new DoTestHost();
        host.Trees[DoTestHost.MainHwnd] = ContainerTree("Group1", "Link1");
        host.Client.On("screenshot", _ =>
        {
            host.Trees[DoTestHost.MainHwnd] = ContainerTree("Group2", "Link2", x: 20);
            return ScriptedWinAppClient.Error("test_screenshot_failed", "Toolbar recreated.");
        });

        var error = await Assert.ThrowsAsync<WinAppLlmException>(() => host.Do.RunAsync(
            host.Session, new DoRequest("invoke", "Save", null, [], WindowHwnd: DoTestHost.MainHwnd, InRef: "TestPanel"),
            CancellationToken.None));

        Assert.Equal("target_changed", error.Code);
        Assert.Empty(host.Client.CallsTo("search"));
        Assert.Empty(host.Client.CallsTo("invoke"));
    }

    private static string ContainerTree(string toolbarId, string commandId, int x = 1)
    {
        var command = DoTestHost.Element("Button", "Save", commandId, automationId: commandId, x: x, invokable: true);
        var toolbar = DoTestHost.Element("ToolBar", "", toolbarId, automationId: toolbarId, children: $"[{command}]");
        var panel = DoTestHost.Element("Custom", "", "TestPanel", automationId: "TestPanel", children: $"[{toolbar}]");
        var outside = DoTestHost.Element("Button", "Save", "btn-outside-bbcc", invokable: true);
        return $"[{panel},{outside}]";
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UntitledMenuPausesOnlyWhenTheWindowAlsoContainsAConfirmationControl(bool includeButton)
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ =>
        {
            var menu = DoTestHost.Element("Menu", "", "mnu-actions", children:
                "[" + DoTestHost.Element("MenuItem", "Delete", "mnu-delete") + "]");
            var button = includeButton
                ? "," + DoTestHost.Element("Button", "Delete permanently", "btn-delete")
                : "";
            host.OpenPopup("", "[" + menu + button + "]");
            return ScriptedWinAppClient.Ok(InvokeJson);
        });

        var result = await host.Do.RunAsync(
            host.Session, new DoRequest("invoke", "btn-save-bbbb", null, ["appears:Delete"]),
            CancellationToken.None);

        Assert.Equal(includeButton ? "confirmation_dialog" : null, result.Paused);
    }

    [Theory]
    [InlineData("Vendor.Editors.DeleteButtonInfo", false)]
    [InlineData("Delete stored value permanently", true)]
    public async Task EditorTypeMetadataDoesNotMaskDestructiveText(string label, bool shouldPause)
    {
        using var host = new DoTestHost();
        host.Client.On("invoke", _ =>
        {
            var editor = DoTestHost.Element("Edit", "Distance", "edt-distance", children:
                "[" + DoTestHost.Element("DataItem", label, "dat-editor-action") + "]");
            host.OpenPopup("Input coordinates", "[" + editor + "]");
            return ScriptedWinAppClient.Ok(InvokeJson);
        });

        var result = await host.Do.RunAsync(
            host.Session, new DoRequest("invoke", "btn-save-bbbb", null, ["appears:window:Input coordinates"]),
            CancellationToken.None);

        Assert.Equal(shouldPause ? "confirmation_dialog" : null, result.Paused);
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
