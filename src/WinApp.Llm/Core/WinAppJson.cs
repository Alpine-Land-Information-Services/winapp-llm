using System.Text.Json;

namespace WinApp.Llm.Core;

internal static class WinAppJson
{
    public static JsonDocument ParseSuccess(WinAppResult result, string operation)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);

        if (!result.Succeeded)
        {
            var detail = FirstNonEmpty(result.StandardError, result.StandardOutput, "No diagnostic was returned.");
            throw new WinAppLlmException(
                "winapp_failed",
                $"winapp failed during {operation}: {Trim(detail, 800)}",
                "Run winapp-llm doctor and retry.");
        }

        try
        {
            return JsonDocument.Parse(result.StandardOutput);
        }
        catch (JsonException exception)
        {
            throw new WinAppLlmException(
                "invalid_winapp_json",
                $"winapp returned invalid JSON during {operation}.",
                "Run winapp-llm doctor and verify the installed winapp version.",
                innerException: exception);
        }
    }

    public static IReadOnlyList<WindowSnapshot> ReadWindows(JsonElement root, long mainHwnd)
    {
        if (root.ValueKind != JsonValueKind.Array)
        {
            throw new WinAppLlmException("invalid_winapp_json", "winapp list-windows did not return an array.");
        }

        var windows = new List<WindowSnapshot>();
        foreach (var item in root.EnumerateArray())
        {
            var hwnd = GetInt64(item, "hwnd");
            var width = GetDouble(item, "width");
            var height = GetDouble(item, "height");
            windows.Add(new WindowSnapshot
            {
                Hwnd = hwnd,
                ProcessId = GetInt32(item, "processId"),
                Title = GetString(item, "title") ?? "",
                Kind = hwnd == mainHwnd ? "main" : GetInt64(item, "ownerHwnd") != 0 ? "owned" : "window",
                OwnerHwnd = GetInt64(item, "ownerHwnd"),
                ClassName = GetString(item, "className") ?? "",
                Bounds = width > 0 && height > 0 ? [0, 0, width, height] : null,
            });
        }

        return windows;
    }

    public static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    public static bool GetBoolean(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property)
        && property.ValueKind is JsonValueKind.True or JsonValueKind.False
        && property.GetBoolean();

    public static bool? GetNullableBoolean(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property)
        && property.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? property.GetBoolean()
            : null;

    public static int GetInt32(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.TryGetInt32(out var value) ? value : 0;

    public static long GetInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.TryGetInt64(out var value) ? value : 0;

    public static double GetDouble(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.TryGetDouble(out var value) ? value : 0;

    private static string FirstNonEmpty(params string[] values) =>
        values.First(value => !string.IsNullOrWhiteSpace(value));

    private static string Trim(string value, int maxLength) =>
        value.Length <= maxLength ? value.Trim() : string.Concat(value.AsSpan(0, maxLength), "…");
}
