using WinApp.Llm.Core;
using Xunit;

namespace WinApp.Llm.Tests.DoAndShot;

/// <summary>
/// <c>do click-point</c>: a real mouse click at a screen point inside one element, for custom-drawn canvases that
/// UI Automation exposes as a single pane. The canvas used here occupies x 100..149, y 200..239.
/// </summary>
public sealed class DoClickPointTests
{
    private const string Canvas = "pane-map-9999";
    private const string InsidePoint = "110,210";

    [Fact]
    public async Task HoverPath_RequiresApprovalAndValidatesEveryPoint()
    {
        using var host = HostWithCanvas();
        var denied = await RefusedAsync(host, new DoRequest("hover-path", Canvas, "110,210 120,220", [], HeldKey: "h"));
        Assert.Equal("input_not_allowed", denied.Code);
        Assert.Empty(host.Client.Calls);
        var outside = await RefusedAsync(host, new DoRequest("hover-path", Canvas, "110,210 150,220", [], AllowInput: true, HeldKey: "h"));
        Assert.Equal("point_out_of_bounds", outside.Code);
        Assert.Empty(host.Client.CallsTo("hover"));
    }

    [Fact]
    public async Task HoverPath_SendsOneHeldKeyGesture()
    {
        using var host = HostWithCanvas();
        host.Client.On("hover", _ => ScriptedWinAppClient.Ok("{}"));
        using var cancellation = new CancellationTokenSource();
        var result = await host.Do.RunAsync(host.Session,
            new DoRequest("hover-path", Canvas, "110,210 120,220", [], AllowInput: true, HeldKey: "h"), cancellation.Token);
        Assert.True(result.Delivered.Ok);
        Assert.False(Assert.Single(host.Client.Tokens, call => call.Verb == "hover").Token.CanBeCanceled);
        Assert.Equal(["ui", "hover", "--path", "110,210 120,220", "--hold-key", "h", "-w", DoTestHost.MainHwnd.ToString(), "--json"],
            Assert.Single(host.Client.CallsTo("hover")));
    }

    [Fact]
    public async Task HoverPath_RejectsMissingKeyAndUnsupportedUpstream()
    {
        using var host = HostWithCanvas();
        var invalid = await RefusedAsync(host, new DoRequest("hover-path", Canvas, "110,210", [], AllowInput: true));
        Assert.Equal("invalid_path", invalid.Code);
        host.UpstreamSupportsClickAt = false;
        var unsupported = await RefusedAsync(host, new DoRequest("hover-path", Canvas, "110,210", [], AllowInput: true, HeldKey: "h"));
        Assert.Equal("upstream_unsupported", unsupported.Code);
        Assert.Empty(host.Client.CallsTo("hover"));
    }

    [Fact]
    public async Task HoverPoint_RequiresApprovalAndUpstreamSupport()
    {
        using var host = HostWithCanvas();
        var denied = await RefusedAsync(host, new DoRequest("hover-point", Canvas, InsidePoint, [], AllowInput: false));
        Assert.Equal("input_not_allowed", denied.Code);
        Assert.Empty(host.Client.Calls);
        host.UpstreamSupportsClickAt = false;
        var unsupported = await RefusedAsync(host, new DoRequest("hover-point", Canvas, InsidePoint, [], AllowInput: true));
        Assert.Equal("upstream_unsupported", unsupported.Code);
        Assert.Empty(host.Client.CallsTo("hover"));
    }

    [Fact]
    public async Task HoverPoint_UsesWindowGuardAndDoesNotClick()
    {
        using var host = HostWithCanvas();
        host.Client.On("hover", _ => ScriptedWinAppClient.Ok("{}"));
        var result = await host.Do.RunAsync(host.Session,
            new DoRequest("hover-point", Canvas, InsidePoint, [], AllowInput: true), CancellationToken.None);
        Assert.True(result.Delivered.Ok);
        Assert.Equal("mouse:hover-point", result.Delivered.Via);
        Assert.Equal(["ui", "hover", "--at", InsidePoint, "-w", DoTestHost.MainHwnd.ToString(), "--json"],
            Assert.Single(host.Client.CallsTo("hover")));
        Assert.Empty(host.Client.CallsTo("click"));
        Assert.Equal(new double[] { 100, 200, 50, 40 }, result.Point!.TargetBounds);
    }

    [Fact]
    public async Task HoverPoint_TargetMovesOrPointOutside_RefusesInput()
    {
        using var outside = HostWithCanvas();
        var error = await RefusedAsync(outside, new DoRequest("hover-point", Canvas, "150,200", [], AllowInput: true));
        Assert.Equal("point_out_of_bounds", error.Code);
        using var moved = HostWithCanvas();
        var inspects = 0;
        moved.BeforeInspect = () => { if (++inspects == 2) moved.Trees[DoTestHost.MainHwnd] = "[" + CanvasElement(x: 95) + "]"; };
        error = await RefusedAsync(moved, new DoRequest("hover-point", Canvas, InsidePoint, [], AllowInput: true));
        Assert.Equal("target_moved", error.Code);
        Assert.Empty(moved.Client.CallsTo("hover"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutAllowInput_IsRefusedBeforeAnyUpstreamCall(bool holdShift)
    {
        using var host = HostWithCanvas();

        var exception = await RefusedAsync(host, ClickPoint(InsidePoint, allowInput: false) with { HoldShift = holdShift });

        Assert.Equal("input_not_allowed", exception.Code);
        Assert.Contains("mouse", exception.Message, StringComparison.Ordinal);
        Assert.Empty(host.Client.Calls);
        Assert.Equal(1, host.Session.NextSnapshotNumber);
    }

    [Fact]
    public async Task UpstreamWithoutClickAt_IsRefusedBeforeAnySnapshot()
    {
        using var tooOld = HostWithCanvas();
        tooOld.UpstreamSupportsClickAt = false;
        using var broken = HostWithCanvas();
        broken.Client.On("--cli-schema", _ => ScriptedWinAppClient.Error("failed", "schema unavailable"));

        foreach (var host in new[] { tooOld, broken })
        {
            var exception = await RefusedAsync(host, ClickPoint(InsidePoint));

            Assert.Equal("upstream_unsupported", exception.Code);
            Assert.Contains("0.8.0", exception.RecoveryHint, StringComparison.Ordinal);
            Assert.Contains("Upgrade", exception.RecoveryHint, StringComparison.Ordinal);
            Assert.Equal(["ui", "--cli-schema"], Assert.Single(host.Client.Calls));
            Assert.Equal(1, host.Session.NextSnapshotNumber);
        }
    }

    [Fact]
    public async Task ShiftClick_WithoutUpstreamSupport_RefusesBeforeAnySnapshot()
    {
        using var host = HostWithCanvas();

        var exception = await RefusedAsync(host, ClickPoint(InsidePoint) with { HoldShift = true });

        Assert.Equal("upstream_unsupported", exception.Code);
        Assert.Contains("--shift", exception.Message, StringComparison.Ordinal);
        Assert.Equal(["ui", "--cli-schema"], Assert.Single(host.Client.Calls));
        Assert.Equal(1, host.Session.NextSnapshotNumber);
    }

    [Fact]
    public async Task ShiftClick_PassesOneModifiedClickThroughTheDoPipeline()
    {
        using var host = HostWithCanvas();
        host.Client.On("--cli-schema", _ => ScriptedWinAppClient.Ok(
            """{"schemaVersion":"1.0","subcommands":{"click":{"options":{"--at":{},"--shift":{}}}}}"""));
        host.Client.On("click", _ => ClickOk(DoTestHost.MainHwnd));

        using var cancellation = new CancellationTokenSource();
        var result = await host.Do.RunAsync(
            host.Session, ClickPoint(InsidePoint) with { HoldShift = true }, cancellation.Token);
        Assert.False(Assert.Single(host.Client.Tokens, call => call.Verb == "click").Token.CanBeCanceled);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("mouse:click-point:shift", result.Delivered.Via);
        Assert.Equal(
            ["ui", "click", "--at", InsidePoint, "--shift", "-w", DoTestHost.MainHwnd.ToString(), "--json"],
            Assert.Single(host.Client.CallsTo("click")));
        Assert.Empty(host.Client.CallsTo("send-keys"));
        Assert.Contains("\"via\":\"mouse:click-point:shift\"", Assert.Single(host.LogLines()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShiftAndRightClickAreRejectedBeforeAnyUpstreamCall()
    {
        using var host = HostWithCanvas();
        var request = ClickPoint(InsidePoint) with { HoldShift = true, RightClick = true };
        Assert.Equal("invalid_option", (await RefusedAsync(host, request)).Code);
        Assert.Empty(host.Client.Calls);
    }

    [Fact]
    public async Task RightClick_IsRefusedWithoutApproval()
    {
        using var host = HostWithCanvas();

        var request = ClickPoint(InsidePoint, allowInput: false) with { RightClick = true };
        var exception = await RefusedAsync(host, request);

        Assert.Equal("input_not_allowed", exception.Code);
        Assert.Empty(host.Client.Calls);
    }

    [Fact]
    public async Task RightClickWithoutUpstreamSupport_DoesNotFallBackToLeftClick()
    {
        using var host = HostWithCanvas();

        var exception = await RefusedAsync(host, ClickPoint(InsidePoint) with { RightClick = true });

        Assert.Equal("upstream_unsupported", exception.Code);
        Assert.Contains("--right", exception.Message, StringComparison.Ordinal);
        Assert.Equal(["ui", "--cli-schema"], Assert.Single(host.Client.Calls));
        Assert.Equal(1, host.Session.NextSnapshotNumber);
    }

    [Fact]
    public async Task RightClick_UsesTheValidatedPointAndRecordsItsDelivery()
    {
        using var host = HostWithCanvas();
        host.Client.On("--cli-schema", _ => ScriptedWinAppClient.Ok(
            """{"schemaVersion":"1.0","subcommands":{"click":{"options":{"--at":{},"--right":{}}}}}"""));

        var result = await host.Do.RunAsync(
            host.Session, ClickPoint(InsidePoint) with { RightClick = true }, CancellationToken.None);

        Assert.True(result.Delivered.Ok);
        Assert.Equal("mouse:click-point:right", result.Delivered.Via);
        Assert.Equal(
            ["ui", "click", "--at", InsidePoint, "--right", "-w", DoTestHost.MainHwnd.ToString(), "--json"],
            Assert.Single(host.Client.CallsTo("click")));
        Assert.Contains("mouse:click-point:right", Assert.Single(host.LogLines()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("110")]
    [InlineData("110,")]
    [InlineData(",210")]
    [InlineData("110;210")]
    [InlineData("110,210,5")]
    [InlineData("110.5,210")]
    [InlineData("left,top")]
    [InlineData("99999999999,210")]
    public async Task MalformedPoint_IsRejectedBeforeAnyUpstreamCall(string point)
    {
        using var host = HostWithCanvas();

        var exception = await RefusedAsync(host, ClickPoint(point));

        Assert.Equal("invalid_point", exception.Code);
        Assert.Empty(host.Client.Calls);
    }

    [Fact]
    public async Task MissingPointOrRef_IsRejectedBeforeAnyUpstreamCall()
    {
        using var host = HostWithCanvas();

        var noPoint = await RefusedAsync(host, new DoRequest("click-point", Canvas, null, [], AllowInput: true));
        var noRef = await RefusedAsync(host, new DoRequest("click-point", " ", InsidePoint, [], AllowInput: true));

        Assert.Equal("missing_argument", noPoint.Code);
        Assert.Equal("missing_argument", noRef.Code);
        Assert.Empty(host.Client.Calls);
    }

    [Theory]
    [InlineData("100,200")]
    [InlineData("149,239")]
    [InlineData(" 125 , 220 ")]
    public async Task PointOnOrInsideTheBounds_IsDelivered(string point)
    {
        using var host = HostWithCanvas();

        var result = await host.Do.RunAsync(host.Session, ClickPoint(point), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Delivered.Ok);
        var normalized = point.Replace(" ", "", StringComparison.Ordinal);
        Assert.Equal(
            ["ui", "click", "--at", normalized, "-w", DoTestHost.MainHwnd.ToString(), "--json"],
            Assert.Single(host.Client.CallsTo("click")));
    }

    [Theory]
    [InlineData("99,200")]
    [InlineData("100,199")]
    [InlineData("150,200")]
    [InlineData("100,240")]
    [InlineData("-110,210")]
    public async Task PointOutsideTheBounds_IsRefusedWithoutInput(string point)
    {
        using var host = HostWithCanvas();

        var exception = await RefusedAsync(host, ClickPoint(point));

        Assert.Equal("point_out_of_bounds", exception.Code);
        Assert.Contains("100,200,50,40", exception.Message, StringComparison.Ordinal);
        Assert.Contains("No input was sent", exception.Message, StringComparison.Ordinal);
        Assert.Empty(host.Client.CallsTo("click"));
    }

    [Fact]
    public async Task NegativeScreenCoordinates_AreDelivered()
    {
        using var host = HostWithCanvas(CanvasElement(x: -300, y: -50));

        var result = await host.Do.RunAsync(host.Session, ClickPoint("-290,-40"), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            ["ui", "click", "--at", "-290,-40", "-w", DoTestHost.MainHwnd.ToString(), "--json"],
            Assert.Single(host.Client.CallsTo("click")));
    }

    [Fact]
    public async Task Delivers_ThroughTheDoPipeline_AndRecordsThePoint()
    {
        using var host = HostWithCanvas();
        host.Client.On("click", _ =>
        {
            host.Trees[DoTestHost.MainHwnd] = "[" + CanvasElement() + "," + DoTestHost.Element("Text", "Feature selected", "txt-status-1111") + "]";
            return ScriptedWinAppClient.Ok(
                $$"""{"elementId":"","clickType":"click","x":120,"y":215,"hwnd":{{DoTestHost.MainHwnd}},"warnings":["Pointer was already down."]}""");
        });

        var result = await host.Do.RunAsync(
            host.Session,
            ClickPoint("120,215", expect: "appears:Feature selected"),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("click-point", result.Action);
        Assert.Equal("T2", result.Tier);
        Assert.Equal(new DoTarget(Canvas, "Pane", "Map", DoTestHost.MainHwnd), result.Target);
        Assert.NotNull(result.Point);
        Assert.Equal((120, 215), (result.Point.X, result.Point.Y));
        Assert.Equal(new double[] { 100, 200, 50, 40 }, result.Point.TargetBounds);
        Assert.True(result.Delivered.Ok);
        Assert.Equal("mouse:click-point", result.Delivered.Via);
        Assert.Equal(["Pointer was already down."], result.Delivered.Warnings);
        Assert.Equal(1, result.Before.Snap);
        Assert.Equal(2, result.After.Snap);
        Assert.True(result.Expect!.Met);
        Assert.Empty(result.Expect.PreSatisfied);
        Assert.Contains(result.Diff.Top, row => row is { Kind: "added", Ref: "txt-status-1111" });
        Assert.NotNull(result.Evidence.Before);
        Assert.NotNull(result.Evidence.After);

        // The stability probe of the target is the last upstream call before real input.
        var calls = host.Client.Calls;
        var click = calls.FindIndex(call => call.Count > 1 && call[1] == "click");
        Assert.Equal(["ui", "inspect", "-w", DoTestHost.MainHwnd.ToString(), "--depth", "25", "--json"], calls[click - 1]);

        var line = Assert.Single(host.LogLines());
        Assert.Contains("\"action\":\"click-point\"", line, StringComparison.Ordinal);
        Assert.Contains("\"point\":\"120,215\"", line, StringComparison.Ordinal);
        Assert.Contains("\"tier\":\"T2\"", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NameCollidingWithCanvasRef_UsesUniqueSnapshotSelector()
    {
        using var host = HostWithCanvas();
        var other = DoTestHost.Element("Group", "Map", "group-map-other", x: 5, y: 5);
        host.Trees[DoTestHost.MainHwnd] = "[" + other + "," + CanvasElement() + "]";

        var result = await host.Do.RunAsync(host.Session, ClickPoint(InsidePoint), CancellationToken.None);

        Assert.True(result.Delivered.Ok);
        Assert.DoesNotContain(host.Client.CallsTo("inspect"), call => call[2] == Canvas);
        Assert.Single(host.Client.CallsTo("click"));
    }

    [Fact]
    public async Task TargetsTheElementsOwnWindow_NotThePinnedMainWindow()
    {
        using var host = new DoTestHost();
        host.OpenPopup("Map", "[" + CanvasElement() + "]");
        host.Client.On("click", _ => ClickOk(DoTestHost.PopupHwnd));

        var result = await host.Do.RunAsync(host.Session, ClickPoint(InsidePoint), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(DoTestHost.PopupHwnd, result.Target.Hwnd);
        Assert.Equal(
            ["ui", "click", "--at", InsidePoint, "-w", DoTestHost.PopupHwnd.ToString(), "--json"],
            Assert.Single(host.Client.CallsTo("click")));
        Assert.Contains(host.Client.CallsTo("inspect"), call => call[2] == "-w" && ScriptedWinAppClient.HwndOf(call) == DoTestHost.PopupHwnd);
    }

    [Fact]
    public async Task ProjectedMenuRef_RequiresExplicitWindowAndClicksOnlyThatWindow()
    {
        using var host = new DoTestHost();
        const string menu = "mnu-popup";
        var popup = DoTestHost.Element("Menu", "", menu, x: 100, y: 200, width: 100, height: 80);
        var windowWithProjection = DoTestHost.Element("Window", "Main", "win-main", children: "[" + popup + "]");
        host.Trees[DoTestHost.MainHwnd] = "[" + windowWithProjection + "]";
        host.OpenPopup("", "[" + popup + "]");
        host.Client.On("click", _ => ClickOk(DoTestHost.PopupHwnd));
        var request = ClickPoint(InsidePoint) with { Ref = menu };

        var exception = await RefusedAsync(host, request);
        Assert.Equal("ref_ambiguous", exception.Code);
        Assert.Empty(host.Client.CallsTo("click"));

        var result = await host.Do.RunAsync(
            host.Session, request with { WindowHwnd = DoTestHost.PopupHwnd }, CancellationToken.None);

        Assert.True(result.Delivered.Ok);
        Assert.Equal(DoTestHost.PopupHwnd, result.Target.Hwnd);
        Assert.Equal(
            ["ui", "click", "--at", InsidePoint, "-w", DoTestHost.PopupHwnd.ToString(), "--json"],
            Assert.Single(host.Client.CallsTo("click")));
        var calls = host.Client.Calls;
        var click = calls.FindIndex(call => call.Count > 1 && call[1] == "click");
        Assert.Equal("inspect", calls[click - 1][1]);
        Assert.Equal(DoTestHost.PopupHwnd, ScriptedWinAppClient.HwndOf(calls[click - 1]));
    }

    [Theory]
    [InlineData(0, "element_not_found")]
    [InlineData(2, "ref_ambiguous")]
    public async Task ExplicitWindow_RequiresExactlyOneMatchThere(int matches, string expectedCode)
    {
        using var host = HostWithCanvas();
        host.OpenPopup("", "[" + string.Join(',', Enumerable.Repeat(CanvasElement(), matches)) + "]");

        var exception = await RefusedAsync(host, ClickPoint(InsidePoint) with { WindowHwnd = DoTestHost.PopupHwnd });

        Assert.Equal(expectedCode, exception.Code);
        Assert.Contains($"in window {DoTestHost.PopupHwnd}", exception.Message, StringComparison.Ordinal);
        Assert.Empty(host.Client.CallsTo("click"));
    }

    [Fact]
    public async Task PopupClosedDuringRevalidation_DoesNotRetargetTheRemainingProjection()
    {
        using var host = HostWithCanvas();
        host.OpenPopup("", "[" + CanvasElement() + "]");
        host.Client.On("screenshot", _ =>
        {
            host.Windows.RemoveAll(window => window.Hwnd == DoTestHost.PopupHwnd);
            return ScriptedWinAppClient.Error("test_screenshot_failed", "The popup closed during capture.");
        });

        var exception = await RefusedAsync(host, ClickPoint(InsidePoint) with { WindowHwnd = DoTestHost.PopupHwnd });

        Assert.Equal("scope_not_found", exception.Code);
        Assert.Empty(host.Client.CallsTo("click"));
    }

    [Fact]
    public async Task UpstreamRefusal_IsReportedAsUndelivered_WithTheAfterSnapshot()
    {
        using var host = HostWithCanvas();
        host.Client.On("click", _ => ScriptedWinAppClient.Error("foreground_not_target", "Another window holds the foreground."));

        var result = await host.Do.RunAsync(host.Session, ClickPoint(InsidePoint), CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.False(result.Delivered.Ok);
        Assert.Equal("foreground_not_target", result.Delivered.Code);
        Assert.Equal(2, result.After.Snap);
    }

    public static TheoryData<string, string> UnavailableTargets => new()
    {
        { "[" + DoTestHost.Element("Button", "Save", "btn-save-bbbb") + "]", "element_not_found" },
        { "[" + CanvasElement() + "," + CanvasElement(x: 300) + "]", "ref_ambiguous" },
        { "[" + CanvasElement(enabled: false) + "]", "target_not_clickable" },
        { "[" + CanvasElement(offscreen: true) + "]", "target_not_clickable" },
        { "[" + CanvasElement(width: 0) + "]", "target_not_clickable" },
    };

    [Theory]
    [MemberData(nameof(UnavailableTargets))]
    public async Task StaleAmbiguousOrUnavailableTarget_IsRefusedWithoutInput(string tree, string expectedCode)
    {
        using var host = HostWithCanvas();
        host.Trees[DoTestHost.MainHwnd] = tree;

        var exception = await RefusedAsync(host, ClickPoint(InsidePoint));

        Assert.Equal(expectedCode, exception.Code);
        Assert.Contains("No input was sent", exception.Message, StringComparison.Ordinal);
        Assert.Empty(host.Client.CallsTo("click"));
    }

    public static TheoryData<string, string> Drift => new()
    {
        // The window moved 5 px: the point is still inside the element, but no longer where the caller aimed.
        { "[" + CanvasElement(x: 95) + "]", "100,200,50,40 -> 95,200,50,40" },
        { "[" + CanvasElement(height: 60) + "]", "moved or resized" },
        { "[" + DoTestHost.Element("Button", "Map", Canvas, x: 100, y: 200, width: 50, height: 40) + "]", "changed identity" },
        { "[" + CanvasElement(enabled: false) + "]", "became disabled" },
        { "[" + CanvasElement(offscreen: true) + "]", "went offscreen" },
        { "[" + DoTestHost.Element("Button", "Save", "btn-save-bbbb") + "]", "no longer resolves" },
        { "[" + CanvasElement() + "," + CanvasElement(x: 300) + "]", "more than one element" },
    };

    [Theory]
    [MemberData(nameof(Drift))]
    public async Task TargetDriftAfterTheBeforeSnapshot_IsRefusedWithoutInput(string driftedTree, string expectedDetail)
    {
        using var host = HostWithCanvas();
        var inspects = 0;
        host.BeforeInspect = () =>
        {
            // Inspect 1 is the before snapshot; inspect 2 is the pre-delivery probe.
            if (++inspects == 2)
            {
                host.Trees[DoTestHost.MainHwnd] = driftedTree;
            }
        };

        var exception = await RefusedAsync(host, ClickPoint(InsidePoint));

        Assert.Equal("target_moved", exception.Code);
        Assert.Contains(expectedDetail, exception.Message, StringComparison.Ordinal);
        Assert.Contains("No input was sent", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, inspects);
        Assert.Empty(host.Client.CallsTo("click"));
    }

    [Fact]
    public async Task PinnedWindowReassignedAfterTheBeforeSnapshot_IsRefusedWithoutInput()
    {
        using var host = HostWithCanvas();
        var snapshotTaken = false;
        host.BeforeInspect = () => snapshotTaken = true;
        host.Client.On(
            arguments => snapshotTaken && arguments.Count > 1 && arguments[1] == "status",
            _ => ScriptedWinAppClient.Ok(
                $$"""{"processId":{{Environment.ProcessId + 1}},"processName":"other","windowTitle":"Other","hwnd":{{DoTestHost.MainHwnd}} }"""));

        var exception = await RefusedAsync(host, ClickPoint(InsidePoint));

        Assert.Equal("target_changed", exception.Code);
        Assert.Empty(host.Client.CallsTo("click"));
    }

    [Fact]
    public async Task CtrlHover_RequiresApprovalAndPreviewSupportBeforeSnapshot()
    {
        using var host = HostWithCanvas();
        var request = new DoRequest("ctrl-hover", Canvas, InsidePoint, [], AllowInput: false);
        Assert.Equal("input_not_allowed", (await RefusedAsync(host, request)).Code);
        Assert.Empty(host.Client.Calls);
        host.Client.On("--cli-schema", _ => ScriptedWinAppClient.Ok(
            """{"subcommands":{"hover":{"options":{"--at":{}}}}}"""));
        Assert.Equal("upstream_unsupported", (await RefusedAsync(host, request with { AllowInput = true })).Code);
        Assert.Equal(["ui", "--cli-schema"], Assert.Single(host.Client.Calls));
    }

    [Fact]
    public async Task CtrlHover_RefusesPointOutsideElement()
    {
        using var host = HostWithPreview();
        var request = new DoRequest("ctrl-hover", Canvas, "150,210", [], AllowInput: true);
        Assert.Equal("point_out_of_bounds", (await RefusedAsync(host, request)).Code);
        Assert.Empty(host.Client.CallsTo("hover"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CtrlHover_CapturesOneGestureOnPinnedWindowAndRequiresEvidence(bool captured)
    {
        using var host = HostWithPreview();
        host.Client.On("hover", args =>
        {
            if (captured)
            {
                File.WriteAllBytes(ScriptedWinAppClient.OptionValue(args, "--ctrl-preview"), [137, 80, 78, 71]);
            }
            return ScriptedWinAppClient.Ok("""{"x":110,"y":210}""");
        });
        using var cancellation = new CancellationTokenSource();
        var result = await host.Do.RunAsync(host.Session,
            new DoRequest("ctrl-hover", Canvas, InsidePoint, [], AllowInput: true), cancellation.Token);
        Assert.False(Assert.Single(host.Client.Tokens, call => call.Verb == "hover").Token.CanBeCanceled);
        var call = Assert.Single(host.Client.CallsTo("hover"));
        Assert.Equal(DoTestHost.MainHwnd, ScriptedWinAppClient.HwndOf(call));
        Assert.Equal(InsidePoint, ScriptedWinAppClient.OptionValue(call, "--at"));
        Assert.Empty(host.Client.CallsTo("click"));
        Assert.Empty(host.Client.CallsTo("send-keys"));
        Assert.Equal("T2", result.Tier);
        Assert.Equal(captured, result.Delivered.Ok);
        Assert.Equal(captured, File.Exists(result.Evidence.Preview));
        Assert.Equal(captured ? null : "preview_missing", result.Delivered.Code);
        Assert.True(result.After.Snap > result.Before.Snap);
    }

    private static DoTestHost HostWithPreview()
    {
        var host = HostWithCanvas();
        host.Client.On("--cli-schema", _ => ScriptedWinAppClient.Ok(
            """{"subcommands":{"hover":{"options":{"--at":{},"--ctrl-preview":{}}}}}"""));
        return host;
    }

    private static DoTestHost HostWithCanvas(string? canvas = null)
    {
        var host = new DoTestHost();
        host.Trees[DoTestHost.MainHwnd] = "[" + (canvas ?? CanvasElement()) + "]";
        host.Client.On("click", _ => ClickOk(DoTestHost.MainHwnd));
        return host;
    }

    private static string CanvasElement(
        int x = 100,
        int y = 200,
        int width = 50,
        int height = 40,
        bool enabled = true,
        bool offscreen = false) =>
        DoTestHost.Element("Pane", "Map", Canvas, x: x, y: y, width: width, height: height, enabled: enabled, offscreen: offscreen);

    private static DoRequest ClickPoint(string point, bool allowInput = true, string? expect = null) =>
        new("click-point", Canvas, point, expect is null ? [] : [expect], AllowInput: allowInput);

    private static WinAppResult ClickOk(long hwnd) =>
        ScriptedWinAppClient.Ok($$"""{"elementId":"","clickType":"click","x":0,"y":0,"hwnd":{{hwnd}} }""");

    /// <summary>Every refusal is a safety refusal: exit code 2, thrown before real input.</summary>
    private static async Task<WinAppLlmException> RefusedAsync(DoTestHost host, DoRequest request)
    {
        var exception = await Assert.ThrowsAsync<WinAppLlmException>(() =>
            host.Do.RunAsync(host.Session, request, CancellationToken.None));
        Assert.Equal(2, exception.ExitCode);
        return exception;
    }
}
