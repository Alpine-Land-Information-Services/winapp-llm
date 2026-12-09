using System.Text.Json;

namespace WinApp.Llm.Core;

internal sealed class ReadService
{
    private const int SearchLimit = 50;

    private readonly IWinAppClient _client;
    private readonly TargetValidator _targetValidator;
    private readonly SessionStore _store;

    public ReadService(IWinAppClient client, TargetValidator targetValidator, SessionStore store)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _targetValidator = targetValidator ?? throw new ArgumentNullException(nameof(targetValidator));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public async Task<ReadResult> ReadAsync(
        SessionDocument session,
        string elementRef,
        IReadOnlyCollection<string> properties,
        bool text,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(elementRef);
        ArgumentNullException.ThrowIfNull(properties);
        await _targetValidator.ValidateAsync(session, cancellationToken).ConfigureAwait(false);

        var resolvedRef = elementRef;
        var result = await ReadRawAsync(session, resolvedRef, text, cancellationToken).ConfigureAwait(false);
        string? reboundFrom = null;
        if (!result.Succeeded)
        {
            var rebound = await ResolveStaleRefAsync(session, elementRef, cancellationToken).ConfigureAwait(false);
            if (rebound is not null)
            {
                reboundFrom = elementRef;
                resolvedRef = rebound.Ref;
                result = await ReadRawAsync(session, resolvedRef, text, cancellationToken).ConfigureAwait(false);
            }
        }

        using var document = WinAppJson.ParseSuccess(result, text ? "read text" : "read properties");
        if (text)
        {
            return new ReadResult(resolvedRef, document.RootElement.Clone(), reboundFrom);
        }

        var root = document.RootElement;
        if (properties.Count == 0 || !root.TryGetProperty("properties", out var propertyObject))
        {
            return new ReadResult(resolvedRef, root.Clone(), reboundFrom);
        }

        var remaining = new HashSet<string>(properties, StringComparer.OrdinalIgnoreCase);
        var selected = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in propertyObject.EnumerateObject())
        {
            if (remaining.Remove(property.Name))
            {
                selected[property.Name] = property.Value.Clone();
            }
        }

        return new ReadResult(
            resolvedRef,
            JsonSerializer.SerializeToElement(selected, JsonDefaults.Compact),
            reboundFrom,
            remaining.Count == 0 ? null : remaining.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    private async Task<ElementSnapshot?> ResolveStaleRefAsync(
        SessionDocument session,
        string staleRef,
        CancellationToken cancellationToken)
    {
        var bound = await FindBindingAsync(session, staleRef, cancellationToken).ConfigureAwait(false);
        var query = bound?.AutomationId ?? bound?.Name;
        if (bound is null || string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var result = await _client.RunAsync(
            [
                "ui",
                "search",
                query,
                "-a",
                session.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--max",
                SearchLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--json",
            ],
            session.OwnerId,
            cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return null;
        }

        using var document = WinAppJson.ParseSuccess(result, "stale ref resolution");
        var matches = FindService.ReadSearchMatches(document.RootElement, session.MainHwnd)
            .Where(candidate => !string.Equals(candidate.Ref, staleRef, StringComparison.OrdinalIgnoreCase))
            .Where(candidate => string.Equals(candidate.Type, bound.Type, StringComparison.OrdinalIgnoreCase))
            .Where(candidate => MatchesIdentity(bound, candidate))
            .ToArray();
        if (matches.Length == 1)
        {
            return matches[0];
        }

        var samePath = matches
            .Where(candidate => candidate.AncestorPath.SequenceEqual(bound.AncestorPath, StringComparer.Ordinal))
            .ToArray();
        if (samePath.Length == 1)
        {
            return samePath[0];
        }

        throw matches.Length == 0
            ? new WinAppLlmException(
                "stale_ref_not_found",
                $"Element ref '{staleRef}' is stale and its bound element is no longer present.",
                "Run find again and use a fresh ref.")
            : new WinAppLlmException(
                "stale_ref_ambiguous",
                $"Element ref '{staleRef}' is stale and fresh search found multiple matching controls.",
                "Run find with --type, --exact, or --in to choose one ref.");
    }

    private async Task<ElementSnapshot?> FindBindingAsync(
        SessionDocument session,
        string staleRef,
        CancellationToken cancellationToken)
    {
        var latest = _store.GetLatestSnapshotNumber(session);
        if (latest is null)
        {
            return null;
        }

        var first = Math.Max(1, latest.Value - session.SnapshotRetention + 1);
        for (var number = latest.Value; number >= first; number--)
        {
            SnapshotDocument snapshot;
            try
            {
                snapshot = await _store.LoadSnapshotAsync(session, number, cancellationToken).ConfigureAwait(false);
            }
            catch (WinAppLlmException exception) when (exception.Code == "snapshot_not_found")
            {
                continue;
            }

            if (snapshot.ElementsByRef.TryGetValue(staleRef, out var element))
            {
                return element;
            }
        }

        return null;
    }

    private static bool MatchesIdentity(ElementSnapshot bound, ElementSnapshot candidate)
    {
        if (!string.IsNullOrWhiteSpace(bound.AutomationId))
        {
            return string.Equals(candidate.AutomationId, bound.AutomationId, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(candidate.Name, bound.Name, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(bound.ClassName)
                || string.Equals(candidate.ClassName, bound.ClassName, StringComparison.Ordinal));
    }

    private Task<WinAppResult> ReadRawAsync(
        SessionDocument session,
        string elementRef,
        bool text,
        CancellationToken cancellationToken) =>
        _client.RunAsync(
            [
                "ui",
                text ? "get-value" : "get-property",
                elementRef,
                "-a",
                session.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--json",
            ],
            session.OwnerId,
            cancellationToken);
}

internal sealed record ReadResult(
    string Ref,
    JsonElement Data,
    string? ReboundFrom,
    IReadOnlyList<string>? UnavailableProperties = null);
