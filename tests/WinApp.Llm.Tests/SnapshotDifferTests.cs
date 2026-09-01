using WinApp.Llm.Core;

namespace WinApp.Llm.Tests;

public sealed class SnapshotDifferTests
{
    [Fact]
    public void Compute_ReportsFieldChangeForStableSelector()
    {
        var before = Snapshot(Element("chk-feature-a1b2", toggle: "on"));
        var after = Snapshot(Element("chk-feature-a1b2", toggle: "off"));

        var result = SnapshotDiffer.Compute(before, after, new DiffOptions());

        var change = Assert.Single(result.Changed);
        Assert.Equal("toggleState", change.Field);
        Assert.Equal("on", change.From);
        Assert.Equal("off", change.To);
        Assert.Empty(result.Added);
        Assert.Empty(result.Removed);
    }

    [Fact]
    public void Compute_RepairsRecreatedPeerByUniqueStructuralKey()
    {
        var before = Snapshot(Element("mnu-settings-1111", value: "old"));
        var after = Snapshot(Element("mnu-settings-2222", value: "new"));

        var result = SnapshotDiffer.Compute(before, after, new DiffOptions());

        Assert.Empty(result.Added);
        Assert.Empty(result.Removed);
        Assert.Equal("value", Assert.Single(result.Changed).Field);
    }

    [Fact]
    public void Compute_RepairsRecreatedPeerWhenAutomationIdIsStableAndNameChanges()
    {
        var beforeElement = Element("chk-autosave-1111", name: "Autosave: On", automationId: "Autosave", toggle: "on");
        var afterElement = Element("chk-autosave-2222", name: "Autosave: Off", automationId: "Autosave", toggle: "off");

        var result = SnapshotDiffer.Compute(Snapshot(beforeElement), Snapshot(afterElement), new DiffOptions());

        Assert.Empty(result.Added);
        Assert.Empty(result.Removed);
        Assert.Equal(["name", "toggleState"], result.Changed.Select(change => change.Field).Order().ToArray());
    }

    [Fact]
    public void Compute_RepairsUnnamedRecreatedSiblingsByOrdinalWhenCountsMatch()
    {
        var before = Snapshot(
            Element("txt-memory-1111", name: "700 MB", automationId: null, bounds: [10, 10, 80, 20]),
            Element("txt-status-1111", name: "Ready", automationId: null, bounds: [10, 40, 80, 20]));
        var after = Snapshot(
            Element("txt-memory-2222", name: "701 MB", automationId: null, bounds: [10, 10, 80, 20]),
            Element("txt-status-2222", name: "Busy", automationId: null, bounds: [10, 40, 80, 20]));

        var result = SnapshotDiffer.Compute(before, after, new DiffOptions());

        Assert.Empty(result.Added);
        Assert.Empty(result.Removed);
        Assert.Equal(2, result.Changed.Count(change => change.Field == "name"));
        Assert.DoesNotContain(result.Changed, change => change.Field == "ref");
    }

    [Fact]
    public void Compute_DoesNotOrdinalPairWhenSiblingCountsDiffer()
    {
        var before = Snapshot(Element("txt-memory-1111", name: "700 MB", automationId: null));
        var after = Snapshot(
            Element("txt-memory-2222", name: "701 MB", automationId: null),
            Element("txt-status-2222", name: "Busy", automationId: null));

        var result = SnapshotDiffer.Compute(before, after, new DiffOptions());

        Assert.Single(result.Removed);
        Assert.Equal(2, result.Added.Count);
        Assert.Empty(result.Changed);
    }

    [Fact]
    public void Compute_PrioritizesValuesAndStatesBeforeNames()
    {
        var before = Snapshot(
            Element("aaa-name", name: "Ready"),
            Element("zzz-value", value: "Draft"));
        var after = Snapshot(
            Element("aaa-name", name: "Busy"),
            Element("zzz-value", value: "Final"));

        var result = SnapshotDiffer.Compute(before, after, new DiffOptions());

        Assert.Equal(["value", "name"], result.Changed.Select(change => change.Field).ToArray());
    }

    [Fact]
    public void Compute_DoesNotGuessWhenStructuralKeyIsAmbiguous()
    {
        var before = Snapshot(
            Element("row-1111"),
            Element("row-2222"));
        var after = Snapshot(
            Element("row-3333"),
            Element("row-4444"));

        var result = SnapshotDiffer.Compute(before, after, new DiffOptions());

        Assert.Equal(2, result.Added.Count);
        Assert.Equal(2, result.Removed.Count);
        Assert.Empty(result.Changed);
    }

    [Fact]
    public void Compute_IgnoresGeometryUnlessRequested()
    {
        var before = Snapshot(Element("btn-ok-1111", bounds: [10, 10, 40, 20]));
        var after = Snapshot(Element("btn-ok-1111", bounds: [20, 10, 40, 20]));

        var defaultResult = SnapshotDiffer.Compute(before, after, new DiffOptions());
        var geometryResult = SnapshotDiffer.Compute(before, after, new DiffOptions(IncludeGeometry: true));

        Assert.Empty(defaultResult.Changed);
        Assert.Equal("bounds", Assert.Single(geometryResult.Changed).Field);
    }

    [Fact]
    public void Compute_LabelsMissingVirtualizedRowAsUnrealized()
    {
        var row = Element("row-entry-1111");
        row.Type = "TreeItem";
        row.ParentType = "Tree";
        var result = SnapshotDiffer.Compute(Snapshot(row), Snapshot(), new DiffOptions());

        Assert.True(Assert.Single(result.Removed).Unrealized);
    }

    private static SnapshotDocument Snapshot(params ElementSnapshot[] elements) => new()
    {
        CapturedAt = DateTimeOffset.UnixEpoch,
        Target = new TargetSnapshot(1, "App", 10, "App"),
        Elements = [.. elements],
        ContentHash = "hash",
    };

    private static ElementSnapshot Element(
        string elementRef,
        string? name = "Settings",
        string? automationId = "SettingsMenu",
        string? value = null,
        string? toggle = null,
        double[]? bounds = null) => new()
        {
            Ref = elementRef,
            Type = "MenuItem",
            Name = name,
            AutomationId = automationId,
            Enabled = true,
            Value = value,
            ToggleState = toggle,
            Bounds = bounds,
            Hwnd = 10,
            AncestorPath = ["Window:App", "MenuBar:Main"],
            StructuralKey = SnapshotService.BuildStructuralKey(
                "MenuItem",
                automationId,
                name,
                ["Window:App", "MenuBar:Main"]),
        };
}
