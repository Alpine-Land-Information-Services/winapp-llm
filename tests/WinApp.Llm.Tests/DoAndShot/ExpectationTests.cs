using WinApp.Llm.Core;
using Xunit;

namespace WinApp.Llm.Tests.DoAndShot;

public sealed class ExpectationTests
{
    [Theory]
    [InlineData("appears:Preferences", "Appears", "Preferences", null, null)]
    [InlineData("appears:window:Options", "AppearsWindow", "Options", null, null)]
    [InlineData("gone:dlg-progress-1a2f", "Gone", "dlg-progress-1a2f", "dlg-progress-1a2f", null)]
    [InlineData("value:edt-docname-cccc=Draft=2", "Value", "edt-docname-cccc", "edt-docname-cccc", "Draft=2")]
    [InlineData("toggle:chk-autosave-dddd=ON", "Toggle", "chk-autosave-dddd", "chk-autosave-dddd", "On")]
    [InlineData("  TOGGLE:chk-autosave-dddd=indeterminate ", "Toggle", "chk-autosave-dddd", "chk-autosave-dddd", "Indeterminate")]
    public void Parse_AcceptsEveryClauseForm(string raw, string kind, string text, string? elementRef, string? value)
    {
        var expectation = Expectation.Parse(raw);

        Assert.Equal(Enum.Parse<ExpectationKind>(kind), expectation.Kind);
        Assert.Equal(text, expectation.Text);
        Assert.Equal(elementRef, expectation.Ref);
        Assert.Equal(value, expectation.Value);
        Assert.Equal(raw.Trim(), expectation.Raw);
    }

    [Theory]
    [InlineData("")]
    [InlineData("appears")]
    [InlineData("appears:")]
    [InlineData("appears:window:")]
    [InlineData("vanishes:btn-save")]
    [InlineData("value:edt-docname-cccc")]
    [InlineData("toggle:chk-autosave-dddd=maybe")]
    public void Parse_RejectsMalformedClausesWithGateExitCode(string raw)
    {
        var exception = Assert.Throws<WinAppLlmException>(() => Expectation.Parse(raw));

        Assert.Equal("invalid_expect", exception.Code);
        Assert.Equal(2, exception.ExitCode);
    }

    [Fact]
    public void IsMet_EvaluatesAgainstSnapshotContent()
    {
        var snapshot = Snapshot(
            [Window(10, "Main"), Window(11, "Options")],
            [
                Element("btn-save", "Button", "Save"),
                Element("edt-name", "Edit", "Name", value: " Draft "),
                Element("chk-auto", "CheckBox", "Autosave", toggleState: "On"),
                Element("x-aid", "Text", null, automationId: "PreferencesRoot"),
            ]);

        Assert.True(Expectation.Parse("appears:save").IsMet(snapshot));
        Assert.True(Expectation.Parse("appears:preferences").IsMet(snapshot));
        Assert.False(Expectation.Parse("appears:Cancel").IsMet(snapshot));
        Assert.True(Expectation.Parse("appears:window:option").IsMet(snapshot));
        Assert.False(Expectation.Parse("appears:window:About").IsMet(snapshot));
        Assert.True(Expectation.Parse("gone:btn-cancel").IsMet(snapshot));
        Assert.False(Expectation.Parse("gone:btn-save").IsMet(snapshot));
        Assert.True(Expectation.Parse("value:edt-name=Draft").IsMet(snapshot));
        Assert.False(Expectation.Parse("value:edt-name=draft").IsMet(snapshot));
        Assert.False(Expectation.Parse("value:missing=Draft").IsMet(snapshot));
        Assert.True(Expectation.Parse("toggle:chk-auto=on").IsMet(snapshot));
        Assert.False(Expectation.Parse("toggle:chk-auto=off").IsMet(snapshot));
    }

    [Fact]
    public void ProbeArguments_UseUpstreamWaitForAndPinTheWindow()
    {
        Assert.Equal(
            ["ui", "wait-for", "Preferences", "-w", "77", "-t", "200", "--json"],
            Expectation.Parse("appears:Preferences").ProbeArguments(77, 200));
        Assert.Equal(
            ["ui", "wait-for", "dlg-x", "--gone", "-w", "77", "-t", "200", "--json"],
            Expectation.Parse("gone:dlg-x").ProbeArguments(77, 200));
        Assert.Equal(
            ["ui", "wait-for", "edt-x", "--value", "Draft", "-w", "77", "-t", "200", "--json"],
            Expectation.Parse("value:edt-x=Draft").ProbeArguments(77, 200));
        Assert.Equal(
            ["ui", "wait-for", "chk-x", "-p", "ToggleState", "--value", "Off", "-w", "77", "-t", "200", "--json"],
            Expectation.Parse("toggle:chk-x=off").ProbeArguments(77, 200));
        Assert.Null(Expectation.Parse("appears:window:About").ProbeArguments(77, 200));
    }

    [Fact]
    public void Evaluate_ReResolvesRecreatedRefByUniqueStructuralIdentity()
    {
        var before = Snapshot(
            [Window(10, "Main")],
            [Element("chk-auto-1111", "CheckBox", "Autosave", toggleState: "Off"), Element("edt-name-1111", "Edit", "Name", value: "")]);
        var after = Snapshot(
            [Window(10, "Main")],
            [Element("chk-auto-2222", "CheckBox", "Autosave", toggleState: "On"), Element("edt-name-2222", "Edit", "Name", value: " Draft ")]);

        Assert.Equal(new ExpectationOutcome(true, true, "chk-auto-2222"), Expectation.Parse("toggle:chk-auto-1111=on").Evaluate(before, after));
        Assert.Equal(new ExpectationOutcome(false, true, "chk-auto-2222"), Expectation.Parse("toggle:chk-auto-1111=off").Evaluate(before, after));
        Assert.Equal(new ExpectationOutcome(true, true, "edt-name-2222"), Expectation.Parse("value:edt-name-1111=Draft").Evaluate(before, after));
    }

    [Fact]
    public void Evaluate_PrefersTheExactRef_AndReportsRefStaleFalse()
    {
        var before = Snapshot([Window(10, "Main")], [Element("chk-auto-1111", "CheckBox", "Autosave", toggleState: "Off")]);
        var after = Snapshot(
            [Window(10, "Main")],
            [Element("chk-auto-1111", "CheckBox", "Autosave", toggleState: "On"), Element("chk-auto-2222", "CheckBox", "Autosave", toggleState: "Off")]);

        Assert.Equal(new ExpectationOutcome(true, false), Expectation.Parse("toggle:chk-auto-1111=on").Evaluate(before, after));
        Assert.Equal(new ExpectationOutcome(false, false), Expectation.Parse("toggle:chk-auto-1111=off").Evaluate(before, after));
    }

    [Fact]
    public void Evaluate_StaysUnmet_WhenStructuralIdentityIsAmbiguousMissingOrUnbound()
    {
        var before = Snapshot([Window(10, "Main")], [Element("chk-auto-1111", "CheckBox", "Autosave", toggleState: "Off")]);
        var toggle = Expectation.Parse("toggle:chk-auto-1111=on");
        var ambiguous = Snapshot(
            [Window(10, "Main")],
            [Element("chk-auto-2222", "CheckBox", "Autosave", toggleState: "On"), Element("chk-auto-3333", "CheckBox", "Autosave", toggleState: "On")]);
        var missing = Snapshot([Window(10, "Main")], [Element("btn-save", "Button", "Save")]);
        var otherWindow = Snapshot([Window(10, "Main"), Window(11, "Dialog")], [Element("chk-auto-2222", "CheckBox", "Autosave", toggleState: "On", hwnd: 11)]);
        var recreated = Snapshot([Window(10, "Main")], [Element("chk-auto-2222", "CheckBox", "Autosave", toggleState: "On")]);

        Assert.Equal(new ExpectationOutcome(false, false), toggle.Evaluate(before, ambiguous));
        Assert.Equal(new ExpectationOutcome(false, false), toggle.Evaluate(before, missing));
        Assert.Equal(new ExpectationOutcome(false, false), toggle.Evaluate(before, otherWindow));
        Assert.Equal(new ExpectationOutcome(false, false), Expectation.Parse("toggle:chk-unknown=on").Evaluate(before, recreated));
    }

    [Fact]
    public void Evaluate_NeverReResolvesGoneOrAppears()
    {
        var before = Snapshot([Window(10, "Main")], [Element("chk-auto-1111", "CheckBox", "Autosave", toggleState: "Off")]);
        var recreated = Snapshot([Window(10, "Main")], [Element("chk-auto-2222", "CheckBox", "Autosave", toggleState: "On")]);

        Assert.Equal(new ExpectationOutcome(true, false), Expectation.Parse("gone:chk-auto-1111").Evaluate(before, recreated));
        Assert.Equal(new ExpectationOutcome(true, false), Expectation.Parse("appears:Autosave").Evaluate(before, recreated));
        Assert.Equal(new ExpectationOutcome(false, false), Expectation.Parse("appears:window:Dialog").Evaluate(before, recreated));
    }

    private static SnapshotDocument Snapshot(IEnumerable<WindowSnapshot> windows, IEnumerable<ElementSnapshot> elements) =>
        new()
        {
            Target = new TargetSnapshot(1, "test", 10, "Main"),
            Windows = [.. windows],
            Elements = [.. elements],
            ContentHash = "hash",
        };

    private static WindowSnapshot Window(long hwnd, string title) =>
        new() { Hwnd = hwnd, Title = title, Kind = "window", ClassName = "W" };

    private static ElementSnapshot Element(
        string elementRef,
        string type,
        string? name,
        string? automationId = null,
        string? value = null,
        string? toggleState = null,
        long hwnd = 10) =>
        new()
        {
            Ref = elementRef,
            Type = type,
            Name = name,
            AutomationId = automationId,
            Value = value,
            ToggleState = toggleState,
            Hwnd = hwnd,
            StructuralKey = $"{type}|{automationId}|{name}",
        };
}
