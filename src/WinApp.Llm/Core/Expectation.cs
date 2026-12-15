using System.Globalization;

namespace WinApp.Llm.Core;

internal enum ExpectationKind
{
    Appears,
    AppearsWindow,
    Gone,
    Value,
    Toggle,
    Expand,
    ProcessExit,
}

/// <summary>
/// Final verdict for one clause. <see cref="RefStale"/> is true when the clause's ref was gone from the after
/// snapshot and the bound element was re-resolved through its unique structural identity as <see cref="ResolvedRef"/>.
/// </summary>
internal readonly record struct ExpectationOutcome(bool Met, bool RefStale, string? ResolvedRef = null);

/// <summary>
/// One <c>--expect</c> clause: <c>appears:&lt;text&gt;</c>, <c>appears:window:&lt;title&gt;</c>,
/// <c>gone:&lt;ref&gt;</c>, <c>value:&lt;ref&gt;=&lt;value&gt;</c>, <c>toggle:&lt;ref&gt;=on|off|indeterminate</c>,
/// <c>expand:&lt;ref&gt;=expanded|collapsed</c>, or <c>exits:process</c>.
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
            "expand" => ParseAssignment(clause, body, ExpectationKind.Expand),
            "exits" when string.Equals(body, "process", StringComparison.OrdinalIgnoreCase) =>
                new Expectation(ExpectationKind.ProcessExit, clause, body, null, null),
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
            case ExpectationKind.Toggle:
            case ExpectationKind.Expand:
                return snapshot.ElementsByRef.TryGetValue(Ref!, out var element) && Matches(element);
            case ExpectationKind.ProcessExit:
                return snapshot.ProcessExited;
            default:
                return false;
        }
    }

    /// <summary>
    /// Final truth against the after snapshot. <c>value:</c>, <c>toggle:</c>, and <c>expand:</c> are bound to the element the ref
    /// addressed in the before snapshot: the exact ref wins when it still exists; when the control was re-created
    /// the bound element is re-resolved by its unique (hwnd, structuralKey). An ambiguous or missing structural
    /// match stays unmet. Other kinds are never re-resolved.
    /// </summary>
    public ExpectationOutcome Evaluate(SnapshotDocument before, SnapshotDocument after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        if (Kind is not (ExpectationKind.Value or ExpectationKind.Toggle or ExpectationKind.Expand) || after.ElementsByRef.ContainsKey(Ref!))
        {
            return new ExpectationOutcome(IsMet(after), RefStale: false);
        }

        var resolved = ResolveByStructure(before, after);
        return resolved is null
            ? new ExpectationOutcome(Met: false, RefStale: false)
            : new ExpectationOutcome(Matches(resolved), RefStale: true, resolved.Ref);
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
            ExpectationKind.Expand => ["ui", "wait-for", Ref!, "-p", "ExpandCollapseState", "--value", Value!, "-w", window, "-t", timeout, "--json"],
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

        var state = (kind, value.Trim().ToLowerInvariant()) switch
        {
            (ExpectationKind.Toggle, "on") => "On",
            (ExpectationKind.Toggle, "off") => "Off",
            (ExpectationKind.Toggle, "indeterminate") => "Indeterminate",
            (ExpectationKind.Expand, "expanded") => "Expanded",
            (ExpectationKind.Expand, "collapsed") => "Collapsed",
            _ => throw Invalid(clause),
        };
        return new Expectation(kind, clause, elementRef, elementRef, state);
    }

    private ElementSnapshot? ResolveByStructure(SnapshotDocument before, SnapshotDocument after)
    {
        if (!before.ElementsByRef.TryGetValue(Ref!, out var bound))
        {
            return null;
        }

        ElementSnapshot? match = null;
        foreach (var candidate in after.Elements)
        {
            if (candidate.Hwnd != bound.Hwnd
                || !string.Equals(candidate.StructuralKey, bound.StructuralKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (match is not null)
            {
                return null;
            }

            match = candidate;
        }

        return match;
    }

    private bool Matches(ElementSnapshot element) => Kind switch
    {
        ExpectationKind.Value => string.Equals(element.Value?.Trim(), Value!.Trim(), StringComparison.Ordinal),
        ExpectationKind.Toggle => string.Equals(element.ToggleState, Value, StringComparison.OrdinalIgnoreCase),
        ExpectationKind.Expand => string.Equals(element.ExpandState, Value, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static bool Contains(string? haystack, string needle) =>
        haystack is not null && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static WinAppLlmException Invalid(string clause) =>
        new(
            "invalid_expect",
            $"Expectation '{clause}' is not recognised.",
            "Use appears:<text>, appears:window:<title>, gone:<ref>, value:<ref>=<value>, toggle:<ref>=on|off|indeterminate, expand:<ref>=expanded|collapsed, or exits:process.",
            2);
}
