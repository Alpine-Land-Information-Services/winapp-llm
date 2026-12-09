using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WinApp.Llm.Core;

internal sealed record DoRequest(
    string Action,
    string? Ref,
    string? Value,
    IReadOnlyList<string> Expect,
    int TimeoutMs = 5000,
    bool AllowInput = false,
    string Via = "post-message",
    int MaxDiffRows = 20);

internal sealed class DoResult
{
    public required string Action { get; init; }

    public required string Tier { get; init; }

    public required DoTarget Target { get; init; }

    public DoPoint? Point { get; init; }

    public required DoSnapshotRef Before { get; init; }

    public required DoDelivery Delivered { get; init; }

    public required DoSnapshotRef After { get; init; }

    public required DoDiffDigest Diff { get; init; }

    public DoExpectResult? Expect { get; init; }

    public DoSettleResult? Settle { get; init; }

    public string? Paused { get; init; }

    public required DoEvidence Evidence { get; init; }

    public List<string> Warnings { get; init; } = [];

    [JsonIgnore]
    public int ExitCode { get; init; }
}

internal sealed record DoTarget(string Ref, string? Type, string? Name, long Hwnd);

/// <summary>A delivered <c>click-point</c>: the screen point and the target bounds it was validated against.</summary>
internal sealed record DoPoint(int X, int Y, IReadOnlyList<double> TargetBounds);

/// <summary>A point in physical screen pixels, written <c>x,y</c> as upstream <c>ui click --at</c> expects.</summary>
internal readonly record struct ScreenPoint(int X, int Y)
{
    public static bool TryParse(string? text, out ScreenPoint point)
    {
        point = default;
        var parts = text?.Split(',');
        if (parts is not { Length: 2 }
            || !int.TryParse(parts[0].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var x)
            || !int.TryParse(parts[1].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var y))
        {
            return false;
        }

        point = new ScreenPoint(x, y);
        return true;
    }

    public bool IsInside(IReadOnlyList<double> bounds) =>
        X >= bounds[0] && X < bounds[0] + bounds[2] && Y >= bounds[1] && Y < bounds[1] + bounds[3];

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{X},{Y}");
}

internal sealed record DoSnapshotRef(int Snap, int Elements, int Windows);

internal sealed record DoDelivery(bool Ok, string Via, string? Code, string? Message, IReadOnlyList<string> Warnings);

internal sealed record DoExpectResult(
    bool Met,
    int WaitedMs,
    IReadOnlyList<string> Unmet,
    IReadOnlyList<string> PreSatisfied,
    bool RefStale);

internal sealed record DoSettleResult(bool Stable, int WaitedMs);

internal sealed record DoEvidence(string? Before, string? After);

internal sealed class DoDiffDigest
{
    public int Added { get; init; }

    public int Removed { get; init; }

    public int Changed { get; init; }

    public int WindowsAdded { get; init; }

    public int WindowsRemoved { get; init; }

    public int Total { get; init; }

    public bool Truncated { get; init; }

    public IReadOnlyList<DoDiffRow> Top { get; init; } = [];
}

internal sealed record DoDiffRow(
    string Kind,
    string Ref,
    string Type,
    string? Name,
    long? Hwnd,
    string? Field,
    object? From,
    object? To,
    bool? Unrealized);

/// <summary>
/// The atomic <c>do</c> pipeline: before snap → act → expectations or settle → after snap → bounded diff.
/// Real input (T2) is refused before the first snapshot unless <see cref="DoRequest.AllowInput"/> is set.
/// </summary>
internal sealed partial class DoService
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(150);

    private const int ProbeTimeoutMs = 200;
    private const int MaxSettleMs = 1500;
    private static readonly string[] SupportedActions = ["invoke", "expand", "collapse", "set-value", "keys", "click", "click-point"];

    private readonly IWinAppClient _client;
    private readonly SessionStore _store;
    private readonly SnapshotService _snapshots;
    private readonly ShotService _shots;

    public DoService(IWinAppClient client, SessionStore store, SnapshotService snapshots, ShotService shots)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
        _shots = shots ?? throw new ArgumentNullException(nameof(shots));
    }

    public async Task<DoResult> RunAsync(SessionDocument session, DoRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);

        var plan = ActionPlan.Create(request);
        var expectations = request.Expect.Select(Expectation.Parse).ToList();
        if (plan.Action is "expand" or "collapse")
        {
            var state = plan.Action == "expand" ? "Expanded" : "Collapsed";
            var raw = $"expand:{plan.Ref}={state.ToLowerInvariant()}";
            if (!expectations.Any(expectation => string.Equals(expectation.Raw, raw, StringComparison.OrdinalIgnoreCase)))
            {
                expectations.Add(new Expectation(ExpectationKind.Expand, raw, plan.Ref!, plan.Ref, state));
            }
        }
        if (plan.Tier == 2 && !request.AllowInput)
        {
            throw new WinAppLlmException(
                "input_not_allowed",
                $"Action '{plan.Action}' synthesizes real {(plan.Action == "keys" ? "keyboard" : "mouse")} input and was refused.",
                "Obtain the user's approval, then rerun with --allow-input.",
                2);
        }

        if (plan.Point is not null)
        {
            await EnsureUpstreamOptionSupportedAsync("click", "--at", plan.Action, cancellationToken).ConfigureAwait(false);
        }
        else if (plan.Action is "expand" or "collapse")
        {
            await EnsureUpstreamOptionSupportedAsync("invoke", "--action", plan.Action, cancellationToken).ConfigureAwait(false);
        }

        var warnings = new List<string>();
        var before = await _snapshots.TakeAsync(session, scope: null, persist: true, cancellationToken).ConfigureAwait(false);
        var pointTarget = plan.Point is { } point ? ResolvePointTarget(before, plan.Ref!, point) : null;
        var target = pointTarget is null
            ? ResolveTarget(session, before, plan)
            : new DoTarget(pointTarget.Ref, pointTarget.Type, pointTarget.Name, pointTarget.Hwnd);
        var beforeShot = await CaptureEvidenceAsync(session, before.Number, warnings, cancellationToken).ConfigureAwait(false);
        if (pointTarget is not null)
        {
            // Last step before real input: the snapshot and screenshot above take time, and the point is absolute.
            await EnsurePointTargetUnchangedAsync(session, pointTarget, cancellationToken).ConfigureAwait(false);
        }

        using var expectedExit = expectations.Any(expectation => expectation.Kind == ExpectationKind.ProcessExit)
            ? TargetValidator.OpenPinnedProcess(session)
            : null;
        var delivered = await DeliverAsync(session, plan, target.Hwnd, cancellationToken).ConfigureAwait(false);

        var waitedMs = 0;
        DoSettleResult? settle = null;
        if (delivered.Ok && expectedExit is not null)
        {
            waitedMs = await WaitForExitAsync(expectedExit, request.TimeoutMs, cancellationToken).ConfigureAwait(false);
        }
        else if (delivered.Ok && expectations.Count > 0)
        {
            waitedMs = await WaitForExpectationsAsync(session, before, expectations, request.TimeoutMs, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (delivered.Ok)
        {
            settle = await SettleAsync(session, target.Hwnd, request.TimeoutMs, cancellationToken).ConfigureAwait(false);
        }

        var after = await CaptureAfterAsync(session, before.Target, delivered.Ok ? expectedExit : null, cancellationToken)
            .ConfigureAwait(false);
        var afterShot = after.ProcessExited
            ? null
            : await CaptureEvidenceAsync(session, after.Number, warnings, cancellationToken).ConfigureAwait(false);
        var diff = SnapshotDiffer.Compute(before, after, new DiffOptions());
        var expect = expectations.Count > 0 ? Evaluate(expectations, before, after, waitedMs, warnings) : null;
        var paused = DetectConfirmationPause(diff, after);
        var exitCode = !delivered.Ok || expect is { Met: false } ? 1 : 0;

        var result = new DoResult
        {
            Action = plan.Action,
            Tier = $"T{plan.Tier}",
            Target = target,
            Point = plan.Point is { } delivery && pointTarget is not null
                ? new DoPoint(delivery.X, delivery.Y, pointTarget.Bounds!)
                : null,
            Before = Describe(before),
            Delivered = delivered,
            After = Describe(after),
            Diff = Digest(diff, request.MaxDiffRows),
            Expect = expect,
            Settle = settle,
            Paused = paused,
            Evidence = new DoEvidence(beforeShot, afterShot),
            Warnings = warnings,
            ExitCode = exitCode,
        };

        await _store.AppendLogAsync(
            session,
            new
            {
                ts = DateTimeOffset.UtcNow,
                command = "do",
                action = plan.Action,
                tier = result.Tier,
                @ref = target.Ref,
                point = plan.Point?.ToString(),
                before = before.Number,
                after = after.Number,
                deliveredOk = delivered.Ok,
                via = delivered.Via,
                expectMet = expect?.Met,
                preSatisfied = expect?.PreSatisfied.Count,
                refStale = expect?.RefStale,
                waitedMs = expect?.WaitedMs ?? settle?.WaitedMs,
                added = diff.Added.Count,
                removed = diff.Removed.Count,
                changed = diff.Changed.Count,
                windowsAdded = diff.Windows.Added.Count,
                paused,
                exitCode,
            },
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    private static DoTarget ResolveTarget(SessionDocument session, SnapshotDocument before, ActionPlan plan)
    {
        if (plan.Ref is not null && before.ElementsByRef.TryGetValue(plan.Ref, out var element))
        {
            return new DoTarget(element.Ref, element.Type, element.Name, element.Hwnd);
        }

        if (plan.Ref is not null)
        {
            return new DoTarget(plan.Ref, null, null, session.MainHwnd);
        }

        var focused = before.Focused;
        return focused is null
            ? new DoTarget("window", "Window", before.Target.WindowTitle, session.MainHwnd)
            : new DoTarget(focused.Ref, focused.Type, focused.Name, focused.Hwnd);
    }

    private async Task EnsureUpstreamOptionSupportedAsync(
        string command, string option, string action, CancellationToken cancellationToken)
    {
        var result = await _client.RunAsync(["ui", "--cli-schema"], ownerId: null, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded && TryParse(result.StandardOutput, out var document))
        {
            using (document)
            {
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("subcommands", out var subcommands)
                    && subcommands.ValueKind == JsonValueKind.Object
                    && subcommands.TryGetProperty(command, out var subcommand)
                    && subcommand.ValueKind == JsonValueKind.Object
                    && subcommand.TryGetProperty("options", out var options)
                    && options.ValueKind == JsonValueKind.Object
                    && options.TryGetProperty(option, out _))
                {
                    return;
                }
            }
        }

        var pointClick = action == "click-point";
        var minimumVersion = pointClick ? "0.8.0" : "0.7.0";
        throw new WinAppLlmException(
            "upstream_unsupported",
            $"The installed winapp has no 'ui {command} {option}' option, which {action} requires (added in winapp {minimumVersion}). "
                + (pointClick ? "No input was sent." : "No action was sent."),
            $"Upgrade Microsoft.WinAppCli to {minimumVersion} or newer, then run winapp-llm doctor.",
            2);
    }

    /// <summary>
    /// A point click bypasses upstream element targeting, so the ref must identify exactly one visible, enabled
    /// element of the before snapshot whose screen bounds contain the point. Anything else is refused, never guessed.
    /// </summary>
    private static ElementSnapshot ResolvePointTarget(SnapshotDocument before, string elementRef, ScreenPoint point)
    {
        var matches = before.Elements
            .Where(element => string.Equals(element.Ref, elementRef, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToList();
        if (matches.Count == 0)
        {
            throw new WinAppLlmException(
                "element_not_found",
                $"Element '{elementRef}' is absent from snapshot {before.Number}. No input was sent.",
                "Run find for a current ref, then retry.",
                2);
        }

        if (matches.Count > 1)
        {
            throw new WinAppLlmException(
                "ref_ambiguous",
                $"Ref '{elementRef}' identifies more than one element in snapshot {before.Number}. No input was sent.",
                "Run a narrower find and use a ref that identifies one element.",
                2);
        }

        var element = matches[0];
        var obstacle = !element.Enabled ? "disabled"
            : element.Offscreen ? "offscreen"
            : element.Bounds is not { Length: 4 } ? "without a visible bounding rectangle"
            : null;
        if (obstacle is not null)
        {
            throw new WinAppLlmException(
                "target_not_clickable",
                $"Element '{elementRef}' is {obstacle} in snapshot {before.Number}. No input was sent.",
                "Make the element visible and enabled, then retry.",
                2);
        }

        if (!point.IsInside(element.Bounds!))
        {
            throw new WinAppLlmException(
                "point_out_of_bounds",
                $"Point {point} is outside element '{elementRef}', whose BoundingRectangle is {DescribeBounds(element.Bounds!)}. No input was sent.",
                "Read BoundingRectangle for the ref and choose a point inside it.",
                2);
        }

        return element;
    }

    /// <summary>
    /// Re-reads only the target element immediately before delivery. A screen point is meaningless once the window
    /// or layout has shifted, so any change of identity, geometry, or availability since the before snapshot is refused.
    /// This narrows the movement race to the upstream call itself; it cannot remove it.
    /// </summary>
    private async Task EnsurePointTargetUnchangedAsync(
        SessionDocument session,
        ElementSnapshot expected,
        CancellationToken cancellationToken)
    {
        await _snapshots.RevalidateAsync(session, cancellationToken).ConfigureAwait(false);
        var result = await _client.RunAsync(
            ["ui", "inspect", expected.Ref, "-w", expected.Hwnd.ToString(CultureInfo.InvariantCulture), "--depth", "0", "--json"],
            session.OwnerId,
            cancellationToken).ConfigureAwait(false);

        var change = result.Succeeded
            ? DescribePointTargetChange(result.StandardOutput, expected)
            : $"no longer resolves ({ReadError(result).Message})";
        if (change is null)
        {
            return;
        }

        throw new WinAppLlmException(
            "target_moved",
            $"Element '{expected.Ref}' {change} after the before snapshot. No input was sent.",
            "Keep the window and layout stationary, read BoundingRectangle again, derive the point again, and retry.",
            2);
    }

    /// <summary>Returns what changed about the point target since the before snapshot, or null when nothing did.</summary>
    private static string? DescribePointTargetChange(string inspectJson, ElementSnapshot expected)
    {
        if (!TryParse(inspectJson, out var document))
        {
            return "could not be re-read";
        }

        using (document)
        {
            var current = new List<JsonElement>();
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("windows", out var windows)
                && windows.ValueKind == JsonValueKind.Array)
            {
                foreach (var window in windows.EnumerateArray())
                {
                    if (window.TryGetProperty("elements", out var roots) && roots.ValueKind == JsonValueKind.Array)
                    {
                        CollectBySelector(roots, expected.Ref, current);
                    }
                }
            }

            if (current.Count != 1)
            {
                return current.Count == 0 ? "no longer resolves" : "now identifies more than one element";
            }

            var element = current[0];
            if (!WinAppJson.GetBoolean(element, "isEnabled"))
            {
                return "became disabled";
            }

            if (WinAppJson.GetBoolean(element, "isOffscreen"))
            {
                return "went offscreen";
            }

            double[] bounds =
            [
                WinAppJson.GetDouble(element, "x"),
                WinAppJson.GetDouble(element, "y"),
                WinAppJson.GetDouble(element, "width"),
                WinAppJson.GetDouble(element, "height"),
            ];
            return bounds.SequenceEqual(expected.Bounds!)
                ? null
                : $"moved or resized (BoundingRectangle {DescribeBounds(expected.Bounds!)} -> {DescribeBounds(bounds)})";
        }
    }

    private static void CollectBySelector(JsonElement elements, string selector, ICollection<JsonElement> matches)
    {
        foreach (var element in elements.EnumerateArray())
        {
            if (string.Equals(WinAppJson.GetString(element, "selector"), selector, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(element);
            }

            if (element.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                CollectBySelector(children, selector, matches);
            }
        }
    }

    private static string DescribeBounds(IReadOnlyList<double> bounds) =>
        string.Join(',', bounds.Select(value => value.ToString("R", CultureInfo.InvariantCulture)));

    private async Task<DoDelivery> DeliverAsync(
        SessionDocument session,
        ActionPlan plan,
        long hwnd,
        CancellationToken cancellationToken)
    {
        var result = await _client.RunAsync(plan.BuildArguments(hwnd), session.OwnerId, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            var (code, message) = ReadError(result);
            return new DoDelivery(false, plan.ViaLabel(pattern: null), code, message, []);
        }

        string? pattern = null;
        var warnings = new List<string>();
        if (TryParse(result.StandardOutput, out var document))
        {
            using (document)
            {
                var root = document.RootElement;
                pattern = WinAppJson.GetString(root, "pattern");
                if (root.TryGetProperty("warnings", out var array) && array.ValueKind == JsonValueKind.Array)
                {
                    warnings.AddRange(array.EnumerateArray()
                        .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.GetRawText()));
                }
            }
        }

        return new DoDelivery(true, plan.ViaLabel(pattern), null, null, warnings);
    }

    private static async Task<int> WaitForExitAsync(
        Process process, int timeoutMs, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The final snapshot will leave the exit expectation unmet if the process is still running.
        }

        return (int)Math.Min(stopwatch.ElapsedMilliseconds, int.MaxValue);
    }

    private async Task<SnapshotDocument> CaptureAfterAsync(
        SessionDocument session, TargetSnapshot target, Process? expectedExit, CancellationToken cancellationToken)
    {
        if (expectedExit?.HasExited != true)
        {
            try
            {
                return await _snapshots.TakeAsync(session, scope: null, persist: true, cancellationToken).ConfigureAwait(false);
            }
            catch (WinAppLlmException exception) when (exception.Code == "target_changed" && expectedExit?.HasExited == true)
            {
                // The process exited between the check and the live snapshot attempt.
            }
        }

        return await _snapshots.RecordProcessExitAsync(session, target, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> WaitForExpectationsAsync(
        SessionDocument session,
        SnapshotDocument before,
        IReadOnlyList<Expectation> expectations,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var pending = expectations.Where(expectation => !expectation.IsMet(before)).ToList();
        if (pending.Count == 0)
        {
            return 0;
        }

        var stopwatch = Stopwatch.StartNew();
        var knownWindows = before.Windows.Select(window => window.Hwnd).ToHashSet();
        var beforeByRef = before.ElementsByRef;

        while (pending.Count > 0)
        {
            var windows = await ListWindowsAsync(session, cancellationToken).ConfigureAwait(false);
            var newWindows = windows.Select(window => window.Hwnd).Where(hwnd => !knownWindows.Contains(hwnd)).ToList();
            foreach (var expectation in pending.ToArray())
            {
                if (expectation.Kind == ExpectationKind.AppearsWindow)
                {
                    if (windows.Any(window => window.Title.Contains(expectation.Text, StringComparison.OrdinalIgnoreCase)))
                    {
                        pending.Remove(expectation);
                    }

                    continue;
                }

                var home = expectation.Ref is not null && beforeByRef.TryGetValue(expectation.Ref, out var element)
                    ? element.Hwnd
                    : session.MainHwnd;
                var candidates = expectation.Kind == ExpectationKind.Appears
                    ? newWindows.Append(home).Distinct()
                    : [home];
                foreach (var hwnd in candidates)
                {
                    if (await ProbeAsync(session, expectation, hwnd, cancellationToken).ConfigureAwait(false))
                    {
                        pending.Remove(expectation);
                        break;
                    }
                }
            }

            if (pending.Count == 0 || stopwatch.ElapsedMilliseconds >= timeoutMs)
            {
                break;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return (int)Math.Min(stopwatch.ElapsedMilliseconds, int.MaxValue);
    }

    private async Task<bool> ProbeAsync(
        SessionDocument session,
        Expectation expectation,
        long hwnd,
        CancellationToken cancellationToken)
    {
        var arguments = expectation.ProbeArguments(hwnd, ProbeTimeoutMs);
        if (arguments is null)
        {
            return false;
        }

        var result = await _client.RunAsync(arguments, session.OwnerId, cancellationToken).ConfigureAwait(false);
        if (!TryParse(result.StandardOutput, out var document))
        {
            return false;
        }

        using (document)
        {
            return WinAppJson.GetBoolean(document.RootElement, "found");
        }
    }

    /// <summary>
    /// Without expectations, poll a transient scoped snapshot of the target window (content hash) plus the window
    /// set until two consecutive polls match, or the budget ends after at least two polls. If the action closed its
    /// own window (Escape on a popup), the main window becomes the scope.
    /// </summary>
    private async Task<DoSettleResult> SettleAsync(SessionDocument session, long targetHwnd, int timeoutMs, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var budget = Math.Min(timeoutMs, MaxSettleMs);
        var scopeHwnd = targetHwnd;
        string? previous = null;
        while (true)
        {
            var windows = await ListWindowsAsync(session, cancellationToken).ConfigureAwait(false);
            SnapshotDocument scoped;
            try
            {
                scoped = await _snapshots.TakeAsync(session, new SnapshotScope(scopeHwnd), persist: false, cancellationToken).ConfigureAwait(false);
            }
            catch (WinAppLlmException exception) when (exception.Code == "scope_not_found" && scopeHwnd != session.MainHwnd)
            {
                scopeHwnd = session.MainHwnd;
                continue;
            }

            var signature = scoped.ContentHash + '|' + string.Join('|', windows
                .OrderBy(window => window.Hwnd)
                .Select(window => $"{window.Hwnd}:{window.Title}"));
            if (signature == previous)
            {
                return new DoSettleResult(true, (int)stopwatch.ElapsedMilliseconds);
            }

            if (previous is not null && stopwatch.ElapsedMilliseconds >= budget)
            {
                return new DoSettleResult(false, (int)stopwatch.ElapsedMilliseconds);
            }

            previous = signature;
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<WindowSnapshot>> ListWindowsAsync(SessionDocument session, CancellationToken cancellationToken)
    {
        var result = await _client.RunAsync(
            ["ui", "list-windows", "-a", session.ProcessId.ToString(CultureInfo.InvariantCulture), "--json"],
            session.OwnerId,
            cancellationToken).ConfigureAwait(false);
        using var document = WinAppJson.ParseSuccess(result, "window discovery");
        return WinAppJson.ReadWindows(document.RootElement, session.MainHwnd)
            .Where(window => window.ProcessId == session.ProcessId)
            .ToList();
    }

    private async Task<string?> CaptureEvidenceAsync(
        SessionDocument session,
        int snapshotNumber,
        ICollection<string> warnings,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(_store.GetEvidenceDirectory(session), $"snap-{snapshotNumber:D4}.png");
        try
        {
            var shot = await _shots.CaptureWindowAsync(session, session.MainHwnd, elementRef: null, screen: false, path, cancellationToken)
                .ConfigureAwait(false);
            return shot.Path;
        }
        catch (WinAppLlmException exception)
        {
            warnings.Add($"Evidence screenshot for snapshot {snapshotNumber} failed: {exception.Message}");
            return null;
        }
    }

    private static DoExpectResult Evaluate(
        IReadOnlyList<Expectation> expectations,
        SnapshotDocument before,
        SnapshotDocument after,
        int waitedMs,
        ICollection<string> warnings)
    {
        var unmet = new List<string>();
        var preSatisfied = new List<string>();
        var refStale = false;
        foreach (var expectation in expectations)
        {
            var outcome = expectation.Evaluate(before, after);
            if (!outcome.Met)
            {
                unmet.Add(expectation.Raw);
            }

            if (outcome.RefStale)
            {
                refStale = true;
                warnings.Add(
                    $"'{expectation.Raw}': ref '{expectation.Ref}' was re-created by the action; evaluated through its structural identity as '{outcome.ResolvedRef}'. Re-run find before reusing the ref.");
            }

            if (expectation.IsMet(before))
            {
                preSatisfied.Add(expectation.Raw);
                warnings.Add($"'{expectation.Raw}' was already true before the action and does not prove a transition.");
            }
        }

        return new DoExpectResult(unmet.Count == 0, waitedMs, unmet, preSatisfied, refStale);
    }

    private static string? DetectConfirmationPause(SnapshotDiff diff, SnapshotDocument after)
    {
        if (diff.Windows.Added.Count == 0)
        {
            return null;
        }

        var hwnds = diff.Windows.Added.Select(window => window.Hwnd).ToHashSet();
        var texts = diff.Windows.Added.Select(window => window.Title)
            .Concat(after.Elements.Where(element => hwnds.Contains(element.Hwnd)).Select(element => element.Name ?? ""));
        return texts.Any(text => DestructiveLanguage().IsMatch(text)) ? "confirmation_dialog" : null;
    }

    private static DoDiffDigest Digest(SnapshotDiff diff, int maxRows)
    {
        var rows = diff.Windows.Added
            .Select(window => new DoDiffRow("window-added", window.Hwnd.ToString(CultureInfo.InvariantCulture), "Window", window.Title, window.Hwnd, null, null, null, null))
            .Concat(diff.Changed.Select(change => new DoDiffRow("changed", change.Ref, change.Type, change.Name, null, change.Field, change.From, change.To, null)))
            .Concat(diff.Added.Select(element => new DoDiffRow("added", element.Ref, element.Type, element.Name, element.Hwnd, null, null, null, null)))
            .Concat(diff.Windows.Removed.Select(window => new DoDiffRow("window-removed", window.Hwnd.ToString(CultureInfo.InvariantCulture), "Window", window.Title, window.Hwnd, null, null, null, null)))
            .Concat(diff.Removed.Select(removed => new DoDiffRow("removed", removed.Element.Ref, removed.Element.Type, removed.Element.Name, removed.Element.Hwnd, null, null, null, removed.Unrealized ? true : null)));
        return new DoDiffDigest
        {
            Added = diff.Added.Count,
            Removed = diff.Removed.Count,
            Changed = diff.Changed.Count,
            WindowsAdded = diff.Windows.Added.Count,
            WindowsRemoved = diff.Windows.Removed.Count,
            Total = diff.Total,
            Truncated = diff.Total > maxRows,
            Top = rows.Take(Math.Max(0, maxRows)).ToList(),
        };
    }

    private static DoSnapshotRef Describe(SnapshotDocument snapshot) =>
        new(snapshot.Number, snapshot.Elements.Count, snapshot.Windows.Count);

    private static (string Code, string Message) ReadError(WinAppResult result)
    {
        foreach (var text in new[] { result.StandardError, result.StandardOutput })
        {
            if (!TryParse(text, out var document))
            {
                continue;
            }

            using (document)
            {
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("error", out var error)
                    && error.ValueKind == JsonValueKind.Object)
                {
                    return (
                        WinAppJson.GetString(error, "code") ?? "winapp_failed",
                        WinAppJson.GetString(error, "message") ?? "winapp reported an error.");
                }
            }
        }

        var detail = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        return ("winapp_failed", string.IsNullOrWhiteSpace(detail) ? "winapp failed without diagnostics." : detail.Trim());
    }

    private static bool TryParse(string text, out JsonDocument document)
    {
        document = null!;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        try
        {
            document = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"\b(?:delet(?:e[ds]?|ing|ion)|remov(?:e[ds]?|ing|al)|overwrit(?:e[sd]?|ing|ten)|overwrote|replac(?:e[ds]?|ing|ement)|permanently|discard(?:s|ed|ing)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DestructiveLanguage();

    /// <summary>Validated action, its safety tier, and the upstream argument shape.</summary>
    private sealed record ActionPlan(string Action, string? Ref, string? Value, string Via, int Tier, ScreenPoint? Point)
    {
        public static ActionPlan Create(DoRequest request)
        {
            var action = request.Action?.Trim().ToLowerInvariant() ?? "";
            if (!SupportedActions.Contains(action))
            {
                throw new WinAppLlmException(
                    "invalid_action",
                    $"Action '{request.Action}' is not supported.",
                    "Use invoke, expand, collapse, set-value, keys, click, or click-point.",
                    2);
            }

            if (action != "keys" && string.IsNullOrWhiteSpace(request.Ref))
            {
                throw Missing(action, "a target ref");
            }

            if (action is "set-value" or "keys" or "click-point" && request.Value is null)
            {
                throw Missing(action, action switch
                {
                    "keys" => "the keys to send",
                    "click-point" => "a screen point",
                    _ => "a value",
                });
            }

            ScreenPoint? point = null;
            if (action == "click-point")
            {
                if (!ScreenPoint.TryParse(request.Value, out var parsed))
                {
                    throw new WinAppLlmException(
                        "invalid_point",
                        $"Point '{request.Value}' is not a pair of integer screen pixels.",
                        "Pass x,y in physical screen pixels, for example 640,480.",
                        2);
                }

                point = parsed;
            }

            if (request.TimeoutMs <= 0)
            {
                throw new WinAppLlmException("invalid_timeout", "Timeout must be a positive number of milliseconds.", null, 2);
            }

            var via = string.IsNullOrWhiteSpace(request.Via) ? "post-message" : request.Via.Trim().ToLowerInvariant();
            if (action == "keys" && via is not ("post-message" or "send-input"))
            {
                throw new WinAppLlmException("invalid_via", $"Transport '{request.Via}' is not supported.", "Use post-message or send-input.", 2);
            }

            var tier = action is "click" or "click-point" || (action == "keys" && via == "send-input") ? 2 : 1;
            return new ActionPlan(action, string.IsNullOrWhiteSpace(request.Ref) ? null : request.Ref.Trim(), request.Value, via, tier, point);
        }

        public IReadOnlyList<string> BuildArguments(long hwnd)
        {
            var window = hwnd.ToString(CultureInfo.InvariantCulture);
            switch (Action)
            {
                case "invoke":
                    return ["ui", "invoke", Ref!, "-w", window, "--json"];
                case "expand" or "collapse":
                    return ["ui", "invoke", Ref!, "-w", window, "--action", Action, "--json"];
                case "set-value":
                    return ["ui", "set-value", Ref!, Value!, "-w", window, "--json"];
                case "click":
                    return ["ui", "click", Ref!, "-w", window, "--json"];
                case "click-point":
                    // Upstream rejects a selector together with --at; the ref only scoped the checks above.
                    return ["ui", "click", "--at", Point!.Value.ToString(), "-w", window, "--json"];
                default:
                    var arguments = new List<string> { "ui", "send-keys", Value!, "-w", window };
                    if (Ref is not null)
                    {
                        arguments.AddRange(["--target", Ref]);
                    }

                    if (Via == "send-input")
                    {
                        arguments.AddRange(["--via", "send-input"]);
                    }

                    arguments.Add("--json");
                    return arguments;
            }
        }

        public string ViaLabel(string? pattern) => Action switch
        {
            "invoke" or "expand" or "collapse" => $"uia:{pattern ?? Action}",
            "set-value" => "uia:set-value",
            "click" => "mouse:click",
            "click-point" => "mouse:click-point",
            _ => $"keys:{Via}",
        };

        private static WinAppLlmException Missing(string action, string what) =>
            new("missing_argument", $"Action '{action}' requires {what}.", null, 2);
    }
}
