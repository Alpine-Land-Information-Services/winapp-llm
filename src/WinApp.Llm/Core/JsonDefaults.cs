using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinApp.Llm.Core;

internal static class JsonDefaults
{
    public static JsonSerializerOptions Compact { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static JsonSerializerOptions Artifact { get; } = new(Compact)
    {
        WriteIndented = true,
    };
}
