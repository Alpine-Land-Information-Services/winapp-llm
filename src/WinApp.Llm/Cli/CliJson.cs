using System.Text.Json;
using WinApp.Llm.Core;

namespace WinApp.Llm.Cli;

internal static class CliJson
{
    public static void WriteSuccess(string command, IReadOnlyDictionary<string, object?> fields)
    {
        WriteResult(command, ok: true, fields);
    }

    public static void WriteResult(string command, bool ok, IReadOnlyDictionary<string, object?> fields)
    {
        var envelope = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["schema"] = "winapp-llm/v1",
            ["ok"] = ok,
            ["command"] = command,
        };
        foreach (var (key, value) in fields)
        {
            envelope[key] = value;
        }

        Console.Out.WriteLine(JsonSerializer.Serialize(envelope, JsonDefaults.Compact));
    }

    public static int WriteError(string command, WinAppLlmException exception)
    {
        var envelope = new
        {
            schema = "winapp-llm/v1",
            ok = false,
            command,
            error = new
            {
                code = exception.Code,
                message = exception.Message,
                recoveryHint = exception.RecoveryHint,
            },
        };
        Console.Out.WriteLine(JsonSerializer.Serialize(envelope, JsonDefaults.Compact));
        return exception.ExitCode;
    }

    public static object Element(ElementSnapshot element) => new
    {
        @ref = element.Ref,
        type = element.Type,
        name = element.Name,
        aid = element.AutomationId,
        enabled = element.Enabled,
        offscreen = element.Offscreen,
        states = new
        {
            value = element.Value,
            toggle = element.ToggleState,
            expand = element.ExpandState,
            scroll = element.ScrollDirection,
        },
        path = string.Join('>', element.AncestorPath),
        hwnd = element.Hwnd,
        invokeVia = element.InvokableAncestorRef,
    };

    public static object Diff(SnapshotDiff diff, int max)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
        var remaining = max;
        var added = diff.Added.Take(remaining).Select(Element).ToArray();
        remaining -= added.Length;
        var removed = diff.Removed.Take(remaining).Select(item => new
        {
            element = Element(item.Element),
            unrealized = item.Unrealized,
        }).ToArray();
        remaining -= removed.Length;
        var changed = diff.Changed.Take(remaining).ToArray();
        var emitted = added.Length + removed.Length + changed.Length;
        return new
        {
            added,
            removed,
            changed,
            windows = diff.Windows,
            total = diff.Total,
            truncated = emitted < diff.Added.Count + diff.Removed.Count + diff.Changed.Count,
        };
    }
}
