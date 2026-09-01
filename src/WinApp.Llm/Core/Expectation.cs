using System.Globalization;

namespace WinApp.Llm.Core;

internal enum ExpectationKind
{
    Appears,
    AppearsWindow,
    Gone,
    Value,
    Toggle,
}

/// <summary>
/// One <c>--expect</c> clause: <c>appears:&lt;text&gt;</c>, <c>appears:window:&lt;title&gt;</c>,
/// <c>gone:&lt;ref&gt;</c>, <c>value:&lt;ref&gt;=&lt;value&gt;</c>, <c>toggle:&lt;ref&gt;=on|off|indeterminate</c>.
/// Final truth is always evaluated against a snapshot; <see cref="ProbeArguments"/> only drives waiting.
/// </summary>
internal sealed record Expectation(ExpectationKind Kind, string Raw, string Text, string? Ref, string? Value)
{
    private const string WindowPrefix = "window:";

    public static Expectation Parse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw Invalid(raw ?? "");
        }

        var clause = raw.Trim();
        var colon = clause.IndexOf(':');
        if (colon <= 0 || colon == clause.Length - 1)
        {
            throw Invalid(clause);
        }

        var kind = clause[..colon].ToLowerInvariant();
        var body = clause[(colon + 1)..];
        return kind switch
        {
            "appears" => ParseAppears(clause, body),
            "gone" => new Expectation(ExpectationKind.Gone, clause, body, body, null),
            "value" => ParseAssignment(clause, body, ExpectationKind.Value),
            "toggle" => ParseAssignment(clause, body, ExpectationKind.Toggle),
            _ => throw Invalid(clause),
        };
    }

    public bool IsMet(SnapshotDocument snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        switch (Kind)
        {
            case ExpectationKind.Appears:
                return snapshot.Elements.Any(element => Contains(element.Name, Text) || Contains(element.AutomationId, Text));
            case ExpectationKind.AppearsWindow:
                return snapshot.Windows.Any(window => Contains(window.Title, Text));
            case ExpectationKind.Gone:
                return !snapshot.ElementsByRef.ContainsKey(Ref!);
            case ExpectationKind.Value:
                return snapshot.ElementsByRef.TryGetValue(Ref!, out var valued)
                    && string.Equals(valued.Value?.Trim(), Value!.Trim(), StringComparison.Ordinal);
            case ExpectationKind.Toggle:
                return snapshot.ElementsByRef.TryGetValue(Ref!, out var toggled)
                    && string.Equals(toggled.ToggleState, Value, StringComparison.OrdinalIgnoreCase);
            default:
                return false;
        }
    }

    /// <summary>Upstream <c>wait-for</c> arguments that poll this clause in-process, or null when only window discovery can answer it.</summary>
    public IReadOnlyList<string>? ProbeArguments(long hwnd, int timeoutMs)
    {
        var window = hwnd.ToString(CultureInfo.InvariantCulture);
        var timeout = timeoutMs.ToString(CultureInfo.InvariantCulture);
        return Kind switch
        {
            ExpectationKind.Appears => ["ui", "wait-for", Text, "-w", window, "-t", timeout, "--json"],
            ExpectationKind.Gone => ["ui", "wait-for", Ref!, "--gone", "-w", window, "-t", timeout, "--json"],
            ExpectationKind.Value => ["ui", "wait-for", Ref!, "--value", Value!, "-w", window, "-t", timeout, "--json"],
            ExpectationKind.Toggle => ["ui", "wait-for", Ref!, "-p", "ToggleState", "--value", Value!, "-w", window, "-t", timeout, "--json"],
            _ => null,
        };
    }

    private static Expectation ParseAppears(string clause, string body)
    {
        if (!body.StartsWith(WindowPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new Expectation(ExpectationKind.Appears, clause, body, null, null);
        }

        var title = body[WindowPrefix.Length..];
        return string.IsNullOrWhiteSpace(title)
            ? throw Invalid(clause)
            : new Expectation(ExpectationKind.AppearsWindow, clause, title, null, null);
    }

    private static Expectation ParseAssignment(string clause, string body, ExpectationKind kind)
    {
        var equals = body.IndexOf('=');
        if (equals <= 0)
        {
            throw Invalid(clause);
        }

        var elementRef = body[..equals];
        var value = body[(equals + 1)..];
        if (kind == ExpectationKind.Value)
        {
            return new Expectation(kind, clause, elementRef, elementRef, value);
        }

        var toggle = value.Trim().ToLowerInvariant() switch
        {
            "on" => "On",
            "off" => "Off",
            "indeterminate" => "Indeterminate",
            _ => throw Invalid(clause),
        };
        return new Expectation(kind, clause, elementRef, elementRef, toggle);
    }

    private static bool Contains(string? haystack, string needle) =>
        haystack is not null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static WinAppLlmException Invalid(string clause) =>
        new(
            "invalid_expect",
            $"Expectation '{clause}' is not recognised.",
            "Use appears:<text>, appears:window:<title>, gone:<ref>, value:<ref>=<value>, or toggle:<ref>=on|off|indeterminate.",
            2);
}
