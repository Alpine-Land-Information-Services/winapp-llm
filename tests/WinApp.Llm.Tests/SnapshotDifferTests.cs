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
        Assert.Contains(result.Changed, change =>
            change.Field == "ref"
            && Equals(change.From, "mnu-settings-1111")
            && Equals(change.To, "mnu-settings-2222"));
        Assert.Contains(result.Changed, change => change.Field == "value");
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
        string? value = null,
        string? toggle = null,
        double[]? bounds = null) => new()
    {
        Ref = elementRef,
        Type = "MenuItem",
        Name = "Settings",
        AutomationId = "SettingsMenu",
        Enabled = true,
        Value = value,
        ToggleState = toggle,
        Bounds = bounds,
        Hwnd = 10,
        AncestorPath = ["Window:App", "MenuBar:Main"],
        StructuralKey = "MenuItem\u001fSettingsMenu\u001fSettings\u001fWindow:App>MenuBar:Main",
    };
}
