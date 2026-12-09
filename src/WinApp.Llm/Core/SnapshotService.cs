using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinApp.Llm.Core;

internal sealed class SnapshotService
{
    private const int FullDepth = 25;

    private readonly IWinAppClient _client;
    private readonly SessionStore _store;
    private readonly TargetValidator _targetValidator;

    public SnapshotService(IWinAppClient client, SessionStore store, TargetValidator targetValidator)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _targetValidator = targetValidator ?? throw new ArgumentNullException(nameof(targetValidator));
    }

    public Task<TargetStatus> RevalidateAsync(SessionDocument session, CancellationToken cancellationToken) =>
        _targetValidator.ValidateAsync(session, cancellationToken);

    public async Task<SnapshotDocument> TakeAsync(
        SessionDocument session,
        SnapshotScope? scope,
        bool persist,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var target = await _targetValidator.ValidateAsync(session, cancellationToken).ConfigureAwait(false);
        var allWindows = await ListWindowsAsync(session, cancellationToken).ConfigureAwait(false);
        if (allWindows.All(window => window.Hwnd != session.MainHwnd))
        {
            throw new WinAppLlmException(
                "target_changed",
                "The pinned main window is missing from the target process.",
                "Open a new session.",
                2);
        }

        var selectedWindows = scope is null
            ? allWindows.OrderBy(window => window.Hwnd == session.MainHwnd).ToArray()
            : allWindows.Where(window => window.Hwnd == scope.Hwnd).ToArray();
        if (selectedWindows.Length == 0)
        {
            throw new WinAppLlmException(
                "scope_not_found",
                $"Window {scope?.Hwnd} is not associated with session '{session.Id}'.",
                "Take a fresh full snapshot and resolve the element again.",
                2);
        }

        var elements = new List<ElementSnapshot>();
        var warnings = new List<string>();
        foreach (var window in selectedWindows)
        {
            try
            {
                var inspected = await InspectWindowAsync(session, window, scope?.Ref, cancellationToken).ConfigureAwait(false);
                elements.AddRange(inspected.Elements);
                warnings.AddRange(inspected.Warnings);
            }
            catch (WinAppLlmException) when (window.Hwnd != session.MainHwnd && scope is null)
            {
                warnings.Add($"Window {window.Hwnd} disappeared before it could be inspected.");
            }
        }

        var focused = scope is null
            ? await ReadFocusedAsync(session, elements, cancellationToken).ConfigureAwait(false)
            : null;
        var snapshot = new SnapshotDocument
        {
            CapturedAt = DateTimeOffset.UtcNow,
            Target = new TargetSnapshot(target.ProcessId, target.ProcessName, target.Hwnd, target.WindowTitle),
            Windows = [.. selectedWindows],
            Elements = elements,
            Focused = focused,
            Warnings = warnings,
            ContentHash = ComputeContentHash(selectedWindows, elements, focused),
        };

        return persist
            ? await _store.SaveSnapshotAsync(session, snapshot, cancellationToken).ConfigureAwait(false)
            : snapshot;
    }

    internal Task<SnapshotDocument> RecordProcessExitAsync(
        SessionDocument session, TargetSnapshot target, CancellationToken cancellationToken) =>
        _store.SaveSnapshotAsync(session, new SnapshotDocument
        {
            CapturedAt = DateTimeOffset.UtcNow,
            Target = target,
            ProcessExited = true,
            ContentHash = ComputeContentHash([], [], null),
        }, cancellationToken);

    public SnapshotScope ResolveScope(SnapshotDocument snapshot, string elementRef)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(elementRef);
        if (!snapshot.ElementsByRef.TryGetValue(elementRef, out var element))
        {
            throw new WinAppLlmException(
                "element_not_found",
                $"Element '{elementRef}' is absent from snapshot {snapshot.Number}.",
                "Run find or take a fresh snapshot.",
                2);
        }

        return new SnapshotScope(element.Hwnd, element.Ref);
    }

    private async Task<List<WindowSnapshot>> ListWindowsAsync(
        SessionDocument session,
        CancellationToken cancellationToken)
    {
        var result = await _client.RunAsync(
            ["ui", "list-windows", "-a", session.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json"],
            session.OwnerId,
            cancellationToken).ConfigureAwait(false);
        using var document = WinAppJson.ParseSuccess(result, "window discovery");
        return WinAppJson.ReadWindows(document.RootElement, session.MainHwnd)
            .Where(window => window.ProcessId == session.ProcessId)
            .ToList();
    }

    private async Task<InspectResult> InspectWindowAsync(
        SessionDocument session,
        WindowSnapshot window,
        string? elementRef,
        CancellationToken cancellationToken)
    {
        var arguments = new List<string> { "ui", "inspect" };
        if (!string.IsNullOrWhiteSpace(elementRef))
        {
            arguments.Add(elementRef);
        }

        arguments.AddRange([
            "-w",
            window.Hwnd.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--depth",
            FullDepth.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--json",
        ]);

        var result = await _client.RunAsync(arguments, session.OwnerId, cancellationToken).ConfigureAwait(false);
        using var document = WinAppJson.ParseSuccess(result, $"inspect window {window.Hwnd}");
        var elements = new List<ElementSnapshot>();
        var warnings = new List<string>();
        var ordinal = 0;
        var root = document.RootElement;
        if (root.TryGetProperty("windows", out var windows))
        {
            foreach (var inspectedWindow in windows.EnumerateArray())
            {
                if (!inspectedWindow.TryGetProperty("elements", out var roots))
                {
                    continue;
                }

                foreach (var element in roots.EnumerateArray())
                {
                    Flatten(element, window.Hwnd, [], parentType: null, elements, ref ordinal);
                }
            }
        }

        if (root.TryGetProperty("warnings", out var warningArray) && warningArray.ValueKind == JsonValueKind.Array)
        {
            warnings.AddRange(warningArray.EnumerateArray().Select(ReadWarning));
        }

        return new InspectResult(elements, warnings);
    }

    private async Task<FocusedElementSnapshot?> ReadFocusedAsync(
        SessionDocument session,
        IReadOnlyList<ElementSnapshot> elements,
        CancellationToken cancellationToken)
    {
        var result = await _client.RunAsync(
            ["ui", "get-focused", "-a", session.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json"],
            session.OwnerId,
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return null;
        }

        using var document = WinAppJson.ParseSuccess(result, "focused element");
        var root = document.RootElement;
        if (!WinAppJson.GetBoolean(root, "hasFocus") || !root.TryGetProperty("element", out var element))
        {
            return null;
        }

        var elementRef = WinAppJson.GetString(element, "selector") ?? "";
        var hwnd = elements.FirstOrDefault(candidate =>
            string.Equals(candidate.Ref, elementRef, StringComparison.OrdinalIgnoreCase))?.Hwnd ?? session.MainHwnd;
        return new FocusedElementSnapshot(
            elementRef,
            WinAppJson.GetString(element, "type") ?? "Unknown",
            WinAppJson.GetString(element, "name"),
            WinAppJson.GetString(element, "automationId"),
            hwnd);
    }

    private static void Flatten(
        JsonElement source,
        long hwnd,
        IReadOnlyList<string> ancestors,
        string? parentType,
        ICollection<ElementSnapshot> destination,
        ref int ordinal)
    {
        var type = WinAppJson.GetString(source, "type") ?? "Unknown";
        var name = WinAppJson.GetString(source, "name");
        var automationId = WinAppJson.GetString(source, "automationId");
        var selector = WinAppJson.GetString(source, "selector") ?? $"unaddressable:{hwnd}:{ordinal}";
        ordinal++;
        var width = WinAppJson.GetDouble(source, "width");
        var height = WinAppJson.GetDouble(source, "height");
        var ancestorPath = ancestors.ToArray();
        var element = new ElementSnapshot
        {
            Ref = selector,
            Type = type,
            Name = name,
            AutomationId = automationId,
            ClassName = WinAppJson.GetString(source, "className"),
            Enabled = WinAppJson.GetBoolean(source, "isEnabled"),
            Offscreen = WinAppJson.GetBoolean(source, "isOffscreen"),
            Value = WinAppJson.GetString(source, "value"),
            ToggleState = WinAppJson.GetString(source, "toggleState"),
            ExpandState = WinAppJson.GetString(source, "expandState"),
            ScrollDirection = WinAppJson.GetString(source, "scrollDir"),
            Invokable = WinAppJson.GetBoolean(source, "isInvokable"),
            HasMoreChildren = WinAppJson.GetNullableBoolean(source, "hasMoreChildren"),
            Bounds = width > 0 && height > 0
                ? [
                    WinAppJson.GetDouble(source, "x"),
                    WinAppJson.GetDouble(source, "y"),
                    width,
                    height,
                ]
                : null,
            Hwnd = hwnd,
            AncestorPath = ancestorPath,
            StructuralKey = BuildStructuralKey(type, automationId, name, ancestorPath),
            ParentType = parentType,
            InvokableAncestorRef = source.TryGetProperty("invokableAncestor", out var ancestor)
                ? WinAppJson.GetString(ancestor, "selector")
                : null,
        };
        destination.Add(element);

        if (!source.TryGetProperty("children", out var children) || children.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var nextAncestors = ancestors.Append(BuildPathSegment(element)).ToArray();
        foreach (var child in children.EnumerateArray())
        {
            Flatten(child, hwnd, nextAncestors, type, destination, ref ordinal);
        }
    }

    internal static string BuildStructuralKey(
        string type,
        string? automationId,
        string? name,
        IReadOnlyList<string> ancestorPath)
    {
        var stableName = string.IsNullOrWhiteSpace(automationId) ? name : null;
        return string.Join('\u001f', [type, automationId ?? "", stableName ?? "", string.Join('>', ancestorPath)]);
    }

    private static string BuildPathSegment(ElementSnapshot element) =>
        $"{element.Type}:{element.AutomationId ?? element.Name ?? "?"}";

    private static string ComputeContentHash(
        IReadOnlyCollection<WindowSnapshot> windows,
        IReadOnlyCollection<ElementSnapshot> elements,
        FocusedElementSnapshot? focused)
    {
        var canonical = new
        {
            Windows = windows
                .OrderBy(window => window.Hwnd)
                .Select(window => new
                {
                    window.Hwnd,
                    window.ProcessId,
                    window.Title,
                    window.Kind,
                    window.OwnerHwnd,
                    window.ClassName,
                    window.Bounds,
                }),
            Elements = elements
                .OrderBy(element => element.Hwnd)
                .ThenBy(element => element.StructuralKey, StringComparer.Ordinal)
                .Select(element => new
                {
                    element.Type,
                    element.Name,
                    element.AutomationId,
                    element.ClassName,
                    element.Enabled,
                    element.Offscreen,
                    element.Value,
                    element.ToggleState,
                    element.ExpandState,
                    element.ScrollDirection,
                    element.Invokable,
                    element.HasMoreChildren,
                    element.Bounds,
                    element.Hwnd,
                    element.AncestorPath,
                    element.StructuralKey,
                    element.ParentType,
                }),
            Focused = focused is null ? null : new
            {
                focused.Type,
                focused.Name,
                focused.AutomationId,
                focused.Hwnd,
            },
        };
        var json = JsonSerializer.Serialize(canonical, JsonDefaults.Compact);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
    }

    private static string ReadWarning(JsonElement warning) =>
        warning.ValueKind == JsonValueKind.String ? warning.GetString() ?? "" : warning.GetRawText();

    private sealed record InspectResult(List<ElementSnapshot> Elements, List<string> Warnings);
}
