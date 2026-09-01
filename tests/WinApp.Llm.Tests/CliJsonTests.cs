using System.Text.Json;
using WinApp.Llm.Cli;
using WinApp.Llm.Core;

namespace WinApp.Llm.Tests;

public sealed class CliJsonTests
{
    [Fact]
    public void Diff_PrioritizesFieldChangesWithinTheOutputLimit()
    {
        var element = Element("btn-save-1111");
        var diff = new SnapshotDiff
        {
            Added = [Element("btn-added-1111")],
            Removed = [new RemovedElement(Element("btn-removed-1111"), Unrealized: false)],
            Changed =
            [
                new ElementFieldChange(element.Ref, element.Type, element.Name, "enabled", true, false),
                new ElementFieldChange(element.Ref, element.Type, element.Name, "value", "Draft", "Final"),
            ],
            Windows = new WindowDiff([], []),
        };

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(CliJson.Diff(diff, max: 2)));
        var root = document.RootElement;

        Assert.Equal(2, root.GetProperty("changed").GetArrayLength());
        Assert.Empty(root.GetProperty("added").EnumerateArray());
        Assert.Empty(root.GetProperty("removed").EnumerateArray());
        Assert.True(root.GetProperty("truncated").GetBoolean());
    }

    private static ElementSnapshot Element(string elementRef) => new()
    {
        Ref = elementRef,
        Type = "Button",
        Name = "Save",
        Enabled = true,
        Hwnd = 10,
        StructuralKey = elementRef,
    };
}
