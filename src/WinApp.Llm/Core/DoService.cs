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
    int MaxDiffRows = 20,
    string? HeldKey = null,
    bool RightClick = false,
    long? WindowHwnd = null,
    string? InRef = null,
    bool HoldShift = false);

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

/// <summary>A delivered point action: the screen point and the target bounds it was validated against.</summary>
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

internal sealed record DoEvidence(string? Before, string? After, string? Preview = null);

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
    private static readonly string[] SupportedActions = ["invoke", "expand", "collapse", "set-value", "keys", "click", "click-point", "ctrl-hover", "hover-point", "hover-path"];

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
                $"Action '{plan.Action}' synthesizes real {(plan.Action switch { "keys" => "keyboard", "ctrl-hover" or "hover-path" => "keyboard and mouse", _ => "mouse" })} input and was refused.",
                "Obtain the user's approval, then rerun with --allow-input.",
                2);
        }

        if (plan.Point is not null || plan.Action is "expand" or "collapse")
        {
            await EnsureUpstreamOptionsAsync(plan, cancellationToken).ConfigureAwait(false);
        }

        var warnings = new List<string>();
        var before = await _snapshots.TakeAsync(session, scope: null, persist: true, cancellationToken).ConfigureAwait(false);
        var pointTarget = plan.Point is { } point
            ? ResolvePointTarget(before, plan.Ref!, request.WindowHwnd, point, plan.Path)
            : null;
        var container = request.InRef is { } containerRef
            ? ResolveInvokeContainer(before, containerRef, request.WindowHwnd!.Value)
            : null;
        var scopedInvoke = plan.Action == "invoke" && request.WindowHwnd is { } window
            ? ResolveScopedInvokeTarget(before, plan.Ref!, window, container)
            : null;
        var targetElement = pointTarget ?? scopedInvoke;
        var target = targetElement is null
            ? ResolveTarget(session, before, plan)
            : new DoTarget(targetElement.Ref, targetElement.Type, targetElement.Name, targetElement.Hwnd);
        var beforeShot = await CaptureEvidenceAsync(session, before.Number, warnings, cancellationToken).ConfigureAwait(false);
        if (pointTarget is not null)
        {
            // Last step before real input: the snapshot and screenshot above take time, and the point is absolute.
            await EnsurePointTargetUnchangedAsync(session, pointTarget, cancellationToken).ConfigureAwait(false);
        }

        if (scopedInvoke is not null)
        {
            var current = await _snapshots.TakeAsync(
                session, new SnapshotScope(scopedInvoke.Hwnd), persist: false, cancellationToken).ConfigureAwait(false);
            var currentContainer = container is null
                ? null
                : ResolveInvokeContainer(current, request.InRef!, scopedInvoke.Hwnd);
            if (container is not null && (currentContainer!.StructuralKey != container.StructuralKey
                || currentContainer.ClassName != container.ClassName))
            {
                throw new WinAppLlmException("target_changed",
                    $"Container '{request.InRef}' changed identity. No action was delivered.", "Run find again.", 2);
            }

            var candidate = ResolveScopedInvokeTarget(current, plan.Ref!, scopedInvoke.Hwnd, currentContainer);
            if (candidate.Name != scopedInvoke.Name || candidate.Type != scopedInvoke.Type
                || candidate.ClassName != scopedInvoke.ClassName
                || !HasSameInvokeLocation(scopedInvoke, candidate, container is not null))
            {
                throw new WinAppLlmException(
                    "target_changed",
                    $"Element '{plan.Ref}' changed identity in window {scopedInvoke.Hwnd}. No action was delivered.",
                    "Run find in the requested window and verify the target again.",
                    2);
            }

            scopedInvoke = container is null
                ? candidate
                : await ResolveInvokeSelectorAsync(session, candidate, container.AutomationId!, cancellationToken).ConfigureAwait(false);
            target = target with { Ref = scopedInvoke.Ref };
        }

        using var expectedExit = expectations.Any(expectation => expectation.Kind == ExpectationKind.ProcessExit)
            ? TargetValidator.OpenPinnedProcess(session)
            : null;
        var preview = plan.Action == "ctrl-hover"
            ? Path.Combine(_store.GetEvidenceDirectory(session), $"preview-{before.Number}-{Guid.NewGuid():N}.png")
            : null;
        cancellationToken.ThrowIfCancellationRequested();
        var delivered = await DeliverAsync(session, plan, target, scopedInvoke, container?.AutomationId, preview, cancellationToken).ConfigureAwait(false);
        if (preview is not null && (!File.Exists(preview) || new FileInfo(preview).Length == 0))
        {
            preview = null;
            if (delivered.Ok)
            {
                delivered = delivered with { Ok = false, Code = "preview_missing", Message = "The pointer may have moved but the preview is missing." };
            }
        }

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
            Evidence = new DoEvidence(beforeShot, afterShot, preview),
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
                hwnd = target.Hwnd,
                point = plan.Point?.ToString(),
                path = plan.Path is null ? null : string.Join(" ", plan.Path),
                heldKey = plan.HeldKey,
                preview,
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

    private async Task EnsureUpstreamOptionsAsync(ActionPlan plan, CancellationToken cancellationToken)
    {
        (string command, string[] required) = plan.Action switch
        {
            "expand" or "collapse" => ("invoke", new[] { "--action" }),
            "hover-path" => ("hover", new[] { "--path", "--hold-key" }),
            "ctrl-hover" => ("hover", new[] { "--at", "--ctrl-preview" }),
            "click-point" when plan.HoldShift => ("click", new[] { "--at", "--shift" }),
            "hover-point" => ("hover", new[] { "--at" }),
            "click-point" when plan.RightClick => ("click", new[] { "--at", "--right" }),
            _ => ("click", new[] { "--at" }),
        };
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
                    && required.All(option => options.TryGetProperty(option, out _)))
                {
                    return;
                }
            }
        }

        throw new WinAppLlmException(
            "upstream_unsupported",
            $"The installed winapp does not support ui {command} {string.Join(" ", required)} for {plan.Action}. No input was sent.",
            plan.Action switch
            {
                "expand" or "collapse" => "Upgrade Microsoft.WinAppCli to 0.7.0 or newer, then run winapp-llm doctor.",
                "click-point" when !plan.HoldShift && !plan.RightClick => "Upgrade Microsoft.WinAppCli to 0.8.0 or newer, then run winapp-llm doctor.",
                _ => $"Install a winapp build supporting ui {command} {string.Join(" ", required)}, then run winapp-llm doctor.",
            },
            2);
    }

    private static ElementSnapshot ResolveUniqueTarget(
        SnapshotDocument before, string elementRef, long? hwnd, bool allowExactName = false)
    {
        var elements = before.Elements.Where(element => hwnd is null || element.Hwnd == hwnd);
        var matches = elements
            .Where(element => string.Equals(element.Ref, elementRef, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToArray();
        if (matches.Length == 0 && allowExactName)
        {
            matches = elements
                .Where(element => string.Equals(element.Name, elementRef, StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToArray();
        }

        var scope = hwnd is { } window ? $" in window {window}" : "";
        if (matches.Length == 0)
        {
            throw new WinAppLlmException(
                "element_not_found",
                $"Element '{elementRef}' is absent from snapshot {before.Number}{scope}. No input was sent.",
                "Run find for the current ref and HWND, then retry.",
                2);
        }

        if (matches.Length > 1)
        {
            throw new WinAppLlmException(
                "ref_ambiguous",
                $"Ref '{elementRef}' identifies more than one element in snapshot {before.Number}{scope}. No input was sent.",
                hwnd is null ? "Use --window with the intended HWND from find, or use a unique ref."
                    : "Use a ref that identifies exactly one element in the requested window.",
                2);
        }

        return matches[0];
    }

    private static ElementSnapshot ResolveInvokeContainer(SnapshotDocument snapshot, string elementRef, long hwnd)
    {
        var container = ResolveUniqueTarget(snapshot, elementRef, hwnd);
        if (string.IsNullOrWhiteSpace(container.AutomationId)
            || snapshot.Elements.Count(element => element.Hwnd == hwnd
                && element.AutomationId == container.AutomationId) != 1)
        {
            throw new WinAppLlmException("container_not_unique",
                $"Container '{elementRef}' must have a unique AutomationId in window {hwnd}. No action was delivered.",
                "Use find to identify an addressable container in the requested window.", 2);
        }

        return container;
    }

    private static ElementSnapshot ResolveScopedInvokeTarget(
        SnapshotDocument before, string elementRef, long hwnd, ElementSnapshot? container)
    {
        var element = container is null
            ? ResolveUniqueTarget(before, elementRef, hwnd, allowExactName: true)
            : ResolveNamedDescendant(before, elementRef, container);
        if (!element.Enabled || element.Offscreen || !element.Invokable || element.Ref.StartsWith("unaddressable:", StringComparison.Ordinal))
        {
            throw new WinAppLlmException(
                "target_not_invokable",
                $"Element '{elementRef}' in window {hwnd} must be enabled, onscreen, and expose InvokePattern with an addressable ref. No action was delivered.",
                "Use find to confirm the element's state and ref.",
                2);
        }

        return element;
    }

    private static ElementSnapshot ResolveNamedDescendant(
        SnapshotDocument snapshot, string name, ElementSnapshot container)
    {
        var path = container.AncestorPath.Append($"{container.Type}:{container.AutomationId}").ToArray();
        var matches = snapshot.Elements
            .Where(element => element.Hwnd == container.Hwnd && element.Invokable
                && string.Equals(element.Name, name, StringComparison.OrdinalIgnoreCase)
                && element.AncestorPath.Take(path.Length).SequenceEqual(path))
            .Take(2)
            .ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new WinAppLlmException("element_not_found",
                $"No invokable command named '{name}' was found inside '{container.Ref}'. No action was delivered.",
                "Run find with --in and verify the command name.", 2),
            _ => throw new WinAppLlmException("ref_ambiguous",
                $"More than one invokable command named '{name}' was found inside '{container.Ref}'. No action was delivered.",
                "Use a narrower container.", 2),
        };
    }

    private static bool HasSameInvokeLocation(ElementSnapshot before, ElementSnapshot after, bool insideContainer) =>
        before.AncestorPath.SequenceEqual(after.AncestorPath)
        || insideContainer && before.Bounds is not null && after.Bounds is not null
            && before.Bounds.SequenceEqual(after.Bounds)
            && before.AncestorPath.Select(segment => segment.Split(':', 2)[0])
                .SequenceEqual(after.AncestorPath.Select(segment => segment.Split(':', 2)[0]));

    private async Task<ElementSnapshot> ResolveInvokeSelectorAsync(
        SessionDocument session, ElementSnapshot candidate, string containerId, CancellationToken cancellationToken)
    {
        var arguments = new List<string> { "ui", "search", candidate.Name!, "-w",
            candidate.Hwnd.ToString(CultureInfo.InvariantCulture), "--root", containerId, "--type", candidate.Type,
            "--max", "32", "--json" };
        if (!string.IsNullOrWhiteSpace(candidate.ClassName))
        {
            arguments.AddRange(["--class-name", candidate.ClassName]);
        }

        var result = await _client.RunAsync(arguments, session.OwnerId, cancellationToken).ConfigureAwait(false);
        using var document = WinAppJson.ParseSuccess(result, "search scoped command");
        var matches = FindService.ReadSearchMatches(document.RootElement, candidate.Hwnd)
            .Where(element => string.Equals(element.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)
                && element.Type == candidate.Type && element.ClassName == candidate.ClassName)
            .Take(2)
            .ToArray();
        if (WinAppJson.GetBoolean(document.RootElement, "hasMore") || matches.Length != 1
            || !matches[0].Enabled || matches[0].Offscreen || !matches[0].Invokable
            || matches[0].Bounds is null || candidate.Bounds is null || !matches[0].Bounds!.SequenceEqual(candidate.Bounds)
            || !RuntimeSelector().IsMatch(matches[0].Ref) || matches[0].Ref == matches[0].AutomationId)
        {
            throw new WinAppLlmException("target_changed",
                $"Could not verify the current selector for '{candidate.Name}' inside '{containerId}'. No action was delivered.",
                "Run find and inspect the command again.", 2);
        }

        return matches[0];
    }

    /// <summary>Point input requires a unique visible element whose bounds contain the entire gesture.</summary>
    private static ElementSnapshot ResolvePointTarget(
        SnapshotDocument before,
        string elementRef,
        long? hwnd,
        ScreenPoint point,
        IReadOnlyList<ScreenPoint>? path)
    {
        var element = ResolveUniqueTarget(before, elementRef, hwnd);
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

        foreach (var candidate in path ?? [point])
        {
            if (!candidate.IsInside(element.Bounds!))
            {
                throw new WinAppLlmException(
                    "point_out_of_bounds",
                    $"Point {candidate} is outside element '{elementRef}', whose BoundingRectangle is {DescribeBounds(element.Bounds!)}. No input was sent.",
                    "Read BoundingRectangle for the ref and choose a point inside it.",
                    2);
            }
        }

        return element;
    }

    /// <summary>
    /// Re-inspects the target window immediately before delivery. A screen point is meaningless once the window
    /// or layout has shifted, so any change of identity, geometry, or availability since the before snapshot is refused.
    /// This narrows the movement race to the upstream call itself; it cannot remove it.
    /// </summary>
    private async Task EnsurePointTargetUnchangedAsync(
        SessionDocument session,
        ElementSnapshot expected,
        CancellationToken cancellationToken)
    {
        var current = await _snapshots.TakeAsync(
            session, new SnapshotScope(expected.Hwnd), persist: false, cancellationToken).ConfigureAwait(false);
        var matches = current.Elements
            .Where(element => string.Equals(element.Ref, expected.Ref, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        string? change = matches.Length switch
        {
            0 => "no longer resolves",
            > 1 => "now identifies more than one element",
            _ when matches[0].StructuralKey != expected.StructuralKey || matches[0].ClassName != expected.ClassName => "changed identity",
            _ when !matches[0].Enabled => "became disabled",
            _ when matches[0].Offscreen => "went offscreen",
            _ when matches[0].Bounds is not { Length: 4 } => "lost its bounding rectangle",
            _ when !matches[0].Bounds!.SequenceEqual(expected.Bounds!) =>
                $"moved or resized (BoundingRectangle {DescribeBounds(expected.Bounds!)} -> {DescribeBounds(matches[0].Bounds!)})",
            _ => null,
        };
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

    private static string DescribeBounds(IReadOnlyList<double> bounds) =>
        string.Join(',', bounds.Select(value => value.ToString("R", CultureInfo.InvariantCulture)));

    private async Task<DoDelivery> DeliverAsync(
        SessionDocument session,
        ActionPlan plan,
        DoTarget target,
        ElementSnapshot? scopedInvoke,
        string? containerId,
        string? preview,
        CancellationToken cancellationToken)
    {
        // A held-key gesture must finish in the child process even if this request is
        // cancelled: WinAppClient otherwise kills the child and skips its key-up cleanup.
        var deliveryToken = plan.HoldShift || plan.Action is "hover-path" or "ctrl-hover"
            ? CancellationToken.None
            : cancellationToken;
        IReadOnlyList<string> arguments = scopedInvoke is null
            ? plan.BuildArguments(target.Hwnd, preview)
            : ["ui", "invoke", scopedInvoke.Ref, "-w", target.Hwnd.ToString(CultureInfo.InvariantCulture),
                "--type", scopedInvoke.Type, "--action", "invoke", "--json"];
        if (containerId is not null)
        {
            arguments = [.. arguments, "--root", containerId];
        }

        var result = await _client.RunAsync(arguments, session.OwnerId, deliveryToken).ConfigureAwait(false);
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

        var elementsByWindow = after.Elements.ToLookup(element => element.Hwnd);
        foreach (var window in diff.Windows.Added)
        {
            if (DestructiveLanguage().IsMatch(window.Title))
            {
                return "confirmation_dialog";
            }

            var elements = elementsByWindow[window.Hwnd];
            var commandMenu = string.IsNullOrWhiteSpace(window.Title)
                && elements.Any(element => element is { Type: "Menu", AncestorPath.Length: 0 })
                && elements.All(element => element.Type is "Menu" or "MenuItem" or "Separator");
            if (!commandMenu && elements.Any(HasDestructiveLabel))
            {
                return "confirmation_dialog";
            }
        }

        return null;
    }

    private static bool HasDestructiveLabel(ElementSnapshot element)
    {
        if (element.Name is not { } name || !DestructiveLanguage().IsMatch(name))
        {
            return false;
        }

        // Some editors expose their internal button descriptors as qualified type names.
        return !(element.Type == "DataItem"
            && element.AncestorPath.Any(ancestor => ancestor.StartsWith("Edit:", StringComparison.Ordinal))
            && QualifiedTypeName().IsMatch(name));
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

    [GeneratedRegex(@"^(?:[A-Za-z_][A-Za-z0-9_]*\.)+[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedTypeName();

    [GeneratedRegex(@"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*-[0-9a-f]{4}$", RegexOptions.CultureInvariant)]
    private static partial Regex RuntimeSelector();

    /// <summary>Validated action, its safety tier, and the upstream argument shape.</summary>
    private sealed record ActionPlan(string Action, string? Ref, string? Value, string Via, int Tier, ScreenPoint? Point, IReadOnlyList<ScreenPoint>? Path, string? HeldKey, bool RightClick, bool HoldShift)
    {
        public static ActionPlan Create(DoRequest request)
        {
            var action = request.Action?.Trim().ToLowerInvariant() ?? "";
            if (!SupportedActions.Contains(action))
            {
                throw new WinAppLlmException(
                    "invalid_action",
                    $"Action '{request.Action}' is not supported.",
                    "Use invoke, expand, collapse, set-value, keys, click, click-point, ctrl-hover, hover-point, or hover-path.",
                    2);
            }

            if (request.WindowHwnd is { } hwnd && (hwnd <= 0 || action is not ("invoke" or "click-point" or "ctrl-hover" or "hover-point" or "hover-path")))
            {
                throw new WinAppLlmException(
                    "invalid_option",
                    "--window requires a positive HWND and invoke or a point action.",
                    null,
                    2);
            }

            if (request.InRef is not null && (action != "invoke" || request.WindowHwnd is null || string.IsNullOrWhiteSpace(request.InRef)))
            {
                throw new WinAppLlmException("invalid_option", "--in requires a container ref and invoke --window.", null, 2);
            }

            if (request.RightClick && action != "click-point")
            {
                throw new WinAppLlmException("invalid_option", "--right applies only to click-point.", null, 2);
            }

            if (action != "keys" && string.IsNullOrWhiteSpace(request.Ref))
            {
                throw Missing(action, "a target ref");
            }

            if (action is "set-value" or "keys" or "click-point" or "ctrl-hover" or "hover-point" or "hover-path" && request.Value is null)
            {
                throw Missing(action, action switch
                {
                    "keys" => "the keys to send",
                    "click-point" or "ctrl-hover" or "hover-point" => "a screen point",
                    "hover-path" => "a path",
                    _ => "a value",
                });
            }

            if (request.HoldShift && request.RightClick)
            {
                throw new WinAppLlmException("invalid_option", "--shift requires a left click. Remove --right.", null, 2);
            }

            if (request.HoldShift && action != "click-point")
            {
                throw new WinAppLlmException("invalid_option", "--shift applies only to click-point.", null, 2);
            }

            ScreenPoint? point = null;
            if (action is "click-point" or "ctrl-hover" or "hover-point")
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

            List<ScreenPoint>? path = null;
            if (action == "hover-path")
            {
                var tokens = request.Value!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length is < 1 or > 32 || request.HeldKey is not { Length: 1 }
                    || !char.IsAsciiLetter(request.HeldKey[0]))
                    throw new WinAppLlmException("invalid_path", "Pass 1 to 32 points and a single letter with --hold-key.", null, 2);
                path = [];
                foreach (var token in tokens)
                {
                    if (!ScreenPoint.TryParse(token, out var parsed))
                        throw new WinAppLlmException("invalid_path", "Every path point must be integer screen coordinates x,y.", null, 2);
                    path.Add(parsed);
                }
                point = path[0];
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

            var tier = action is "click" or "click-point" or "ctrl-hover" or "hover-point" or "hover-path" || (action == "keys" && via == "send-input") ? 2 : 1;
            return new ActionPlan(action, string.IsNullOrWhiteSpace(request.Ref) ? null : request.Ref.Trim(), request.Value, via, tier, point, path, request.HeldKey, request.RightClick, request.HoldShift);
        }

        public IReadOnlyList<string> BuildArguments(long hwnd, string? preview)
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
                    return HoldShift
                        ? ["ui", "click", "--at", Point!.Value.ToString(), "--shift", "-w", window, "--json"]
                        : RightClick
                            ? ["ui", "click", "--at", Point!.Value.ToString(), "--right", "-w", window, "--json"]
                            : ["ui", "click", "--at", Point!.Value.ToString(), "-w", window, "--json"];
                case "ctrl-hover":
                    return ["ui", "hover", "--at", Point!.Value.ToString(), "-w", window, "--ctrl-preview", preview!, "--json"];
                case "hover-point":
                    return ["ui", "hover", "--at", Point!.Value.ToString(), "-w", window, "--json"];
                case "hover-path":
                    return ["ui", "hover", "--path", string.Join(" ", Path!), "--hold-key", HeldKey!, "-w", window, "--json"];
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
            "click-point" when HoldShift => "mouse:click-point:shift",
            "click-point" => RightClick ? "mouse:click-point:right" : "mouse:click-point",
            "ctrl-hover" => "mouse:ctrl-hover",
            "hover-point" => "mouse:hover-point",
            "hover-path" => "mouse:hover-path",
            _ => $"keys:{Via}",
        };

        private static WinAppLlmException Missing(string action, string what) =>
            new("missing_argument", $"Action '{action}' requires {what}.", null, 2);
    }
}
