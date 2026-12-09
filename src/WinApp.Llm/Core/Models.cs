using System.Text.Json.Serialization;

namespace WinApp.Llm.Core;

internal sealed class SessionDocument
{
    public int SchemaVersion { get; set; } = 1;

    public required string Id { get; set; }

    public required string Directory { get; set; }

    public required string OwnerId { get; set; }

    public int ProcessId { get; set; }

    public long ProcessStartTimeUtcTicks { get; set; }

    public long MainHwnd { get; set; }

    public required string ProcessName { get; set; }

    public required string InitialWindowTitle { get; set; }

    public int NextSnapshotNumber { get; set; } = 1;

    public int SnapshotRetention { get; set; } = 20;

    public bool OwnsProcess { get; set; }
}

internal sealed record SnapshotScope(long Hwnd, string? Ref = null);

internal sealed class SnapshotDocument
{
    public int SchemaVersion { get; set; } = 1;

    public int Number { get; set; }

    public DateTimeOffset CapturedAt { get; set; }

    public required TargetSnapshot Target { get; set; }

    public List<WindowSnapshot> Windows { get; set; } = [];

    public List<ElementSnapshot> Elements { get; set; } = [];

    public FocusedElementSnapshot? Focused { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProcessExited { get; set; }

    public List<string> Warnings { get; set; } = [];

    public required string ContentHash { get; set; }

    public string? File { get; set; }

    [JsonIgnore]
    public IReadOnlyDictionary<string, ElementSnapshot> ElementsByRef =>
        Elements
            .GroupBy(element => element.Ref, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
}

internal sealed record TargetSnapshot(
    int ProcessId,
    string ProcessName,
    long MainHwnd,
    string WindowTitle);

internal sealed class WindowSnapshot
{
    public long Hwnd { get; set; }

    public int ProcessId { get; set; }

    public required string Title { get; set; }

    public required string Kind { get; set; }

    public long OwnerHwnd { get; set; }

    public required string ClassName { get; set; }

    public double[]? Bounds { get; set; }
}

internal sealed class ElementSnapshot
{
    public required string Ref { get; set; }

    public required string Type { get; set; }

    public string? Name { get; set; }

    public string? AutomationId { get; set; }

    public string? ClassName { get; set; }

    public bool Enabled { get; set; }

    public bool Offscreen { get; set; }

    public string? Value { get; set; }

    public string? ToggleState { get; set; }

    public string? ExpandState { get; set; }

    public string? ScrollDirection { get; set; }

    public bool Invokable { get; set; }

    public bool? HasMoreChildren { get; set; }

    public double[]? Bounds { get; set; }

    public long Hwnd { get; set; }

    public string[] AncestorPath { get; set; } = [];

    public required string StructuralKey { get; set; }

    public string? ParentType { get; set; }

    public string? InvokableAncestorRef { get; set; }
}

internal sealed record FocusedElementSnapshot(
    string Ref,
    string Type,
    string? Name,
    string? AutomationId,
    long Hwnd);

internal sealed class SnapshotDiff
{
    public List<ElementSnapshot> Added { get; set; } = [];

    public List<RemovedElement> Removed { get; set; } = [];

    public List<ElementFieldChange> Changed { get; set; } = [];

    public required WindowDiff Windows { get; set; }

    public int Total => Added.Count + Removed.Count + Changed.Count + Windows.Added.Count + Windows.Removed.Count;
}

internal sealed record RemovedElement(ElementSnapshot Element, bool Unrealized);

internal sealed record ElementFieldChange(
    string Ref,
    string Type,
    string? Name,
    string Field,
    object? From,
    object? To);

internal sealed record WindowDiff(
    IReadOnlyList<WindowSnapshot> Added,
    IReadOnlyList<WindowSnapshot> Removed);

internal sealed record DiffOptions(bool IncludeGeometry = false);

internal sealed record TargetStatus(
    int ProcessId,
    string ProcessName,
    long Hwnd,
    string WindowTitle);
