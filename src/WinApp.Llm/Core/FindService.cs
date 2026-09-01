using System.Text.Json;

namespace WinApp.Llm.Core;

internal sealed class FindService
{
    private readonly IWinAppClient _client;
    private readonly SessionStore _store;
    private readonly SnapshotService _snapshots;

    public FindService(IWinAppClient client, SessionStore store, SnapshotService snapshots)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _snapshots = snapshots ?? throw new ArgumentNullException(nameof(snapshots));
    }

    public async Task<FindResult> FindAsync(
        SessionDocument session,
        string query,
        FindOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxResults, 1);

        await _snapshots.RevalidateAsync(session, cancellationToken).ConfigureAwait(false);
        List<ElementSnapshot> candidates;
        var upstreamHasMore = false;
        if (!string.IsNullOrWhiteSpace(options.InRef))
        {
            var latest = await LoadLatestSnapshotAsync(session, cancellationToken).ConfigureAwait(false);
            var scope = _snapshots.ResolveScope(latest, options.InRef);
            var scoped = await _snapshots.TakeAsync(session, scope, persist: false, cancellationToken).ConfigureAwait(false);
            candidates = scoped.Elements;
        }
        else if (_store.GetLatestSnapshotNumber(session) is { } latestNumber)
        {
            var latest = await _store.LoadSnapshotAsync(session, latestNumber, cancellationToken).ConfigureAwait(false);
            candidates = latest.Elements;
        }
        else
        {
            var scanLimit = Math.Min(Math.Max(options.MaxResults * 10, options.MaxResults + 1), 200);
            var result = await _client.RunAsync(
                [
                    "ui",
                    "search",
                    query,
                    "-a",
                    session.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--max",
                    scanLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--json",
                ],
                session.OwnerId,
                cancellationToken).ConfigureAwait(false);
            using var document = ParseSearchResult(result);
            candidates = ReadSearchMatches(document.RootElement, session.MainHwnd);
            upstreamHasMore = WinAppJson.GetBoolean(document.RootElement, "hasMore");
        }

        var filtered = candidates
            .Where(element => Matches(element, query, options.Exact))
            .Where(element => options.Type is null || string.Equals(element.Type, options.Type, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(element => Score(element, query))
            .ThenBy(element => element.Offscreen)
            .ThenBy(element => element.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var selected = filtered.Take(options.MaxResults).ToArray();
        var ambiguous = selected
            .GroupBy(element => element.Ref, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Count() > 1);

        return new FindResult(
            selected,
            filtered.Length,
            ambiguous,
            upstreamHasMore || filtered.Length > selected.Length);
    }

    private async Task<SnapshotDocument> LoadLatestSnapshotAsync(
        SessionDocument session,
        CancellationToken cancellationToken)
    {
        var latestNumber = _store.GetLatestSnapshotNumber(session)
            ?? throw new WinAppLlmException(
                "snapshot_required",
                "This scoped operation needs an existing snapshot.",
                "Run winapp-llm snap first.",
                2);
        return await _store.LoadSnapshotAsync(session, latestNumber, cancellationToken).ConfigureAwait(false);
    }

    private static JsonDocument ParseSearchResult(WinAppResult result)
    {
        if (result.Succeeded)
        {
            return WinAppJson.ParseSuccess(result, "find");
        }

        try
        {
            var document = JsonDocument.Parse(result.StandardOutput);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("matches", out var matches)
                && matches.ValueKind == JsonValueKind.Array)
            {
                return document;
            }

            document.Dispose();
        }
        catch (JsonException)
        {
            // ParseSuccess below reports the upstream diagnostic in the standard envelope.
        }

        return WinAppJson.ParseSuccess(result, "find");
    }

    internal static List<ElementSnapshot> ReadSearchMatches(JsonElement root, long defaultHwnd)
    {
        if (!root.TryGetProperty("matches", out var matches) || matches.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return matches.EnumerateArray().Select(element => ReadSearchMatch(element, defaultHwnd)).ToList();
    }

    private static ElementSnapshot ReadSearchMatch(JsonElement source, long defaultHwnd)
    {
        var type = WinAppJson.GetString(source, "type") ?? "Unknown";
        var name = WinAppJson.GetString(source, "name");
        var automationId = WinAppJson.GetString(source, "automationId");
        var refName = WinAppJson.GetString(source, "selector") ?? "";
        var width = WinAppJson.GetDouble(source, "width");
        var height = WinAppJson.GetDouble(source, "height");
        var path = source.TryGetProperty("ancestorPath", out var ancestors) && ancestors.ValueKind == JsonValueKind.Array
            ? ancestors.EnumerateArray().Select(item => item.GetString() ?? "").ToArray()
            : [];
        return new ElementSnapshot
        {
            Ref = refName,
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
            Bounds = width > 0 && height > 0
                ? [WinAppJson.GetDouble(source, "x"), WinAppJson.GetDouble(source, "y"), width, height]
                : null,
            Hwnd = defaultHwnd,
            AncestorPath = path,
            StructuralKey = SnapshotService.BuildStructuralKey(type, automationId, name, path),
            InvokableAncestorRef = source.TryGetProperty("invokableAncestor", out var ancestor)
                ? WinAppJson.GetString(ancestor, "selector")
                : null,
        };
    }

    private static bool Matches(ElementSnapshot element, string query, bool exact)
    {
        return exact
            ? string.Equals(element.Name, query, StringComparison.OrdinalIgnoreCase)
              || string.Equals(element.AutomationId, query, StringComparison.OrdinalIgnoreCase)
              || string.Equals(element.Value, query, StringComparison.OrdinalIgnoreCase)
            : element.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
              || element.AutomationId?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
              || element.Value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
              || element.Type.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static int Score(ElementSnapshot element, string query)
    {
        var score = 0;
        if (string.Equals(element.Name, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(element.AutomationId, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(element.Value, query, StringComparison.OrdinalIgnoreCase))
        {
            score += 100;
        }
        else if (element.Name?.StartsWith(query, StringComparison.OrdinalIgnoreCase) == true
                 || element.AutomationId?.StartsWith(query, StringComparison.OrdinalIgnoreCase) == true
                 || element.Value?.StartsWith(query, StringComparison.OrdinalIgnoreCase) == true)
        {
            score += 40;
        }

        if (!element.Offscreen) score += 20;
        if (element.Enabled) score += 10;
        if (element.Invokable || element.InvokableAncestorRef is not null) score += 10;
        if (!string.IsNullOrWhiteSpace(element.AutomationId)) score += 5;
        return score;
    }
}

internal sealed record FindOptions(
    int MaxResults = 10,
    string? Type = null,
    bool Exact = false,
    string? InRef = null);

internal sealed record FindResult(
    IReadOnlyList<ElementSnapshot> Matches,
    int Total,
    bool Ambiguous,
    bool Truncated);
