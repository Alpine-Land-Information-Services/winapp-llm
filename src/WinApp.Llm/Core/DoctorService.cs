using System.Text.Json;

namespace WinApp.Llm.Core;

internal sealed class DoctorService
{
    private static readonly Version MinimumVersion = new(0, 6, 1);

    private static readonly string[] RequiredUiCommands =
    [
        "get-focused",
        "get-property",
        "get-value",
        "inspect",
        "invoke",
        "list-windows",
        "screenshot",
        "search",
        "send-keys",
        "set-value",
        "status",
        "wait-for",
    ];

    private readonly IWinAppClient _client;

    public DoctorService(IWinAppClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<DoctorReport> CheckAsync(CancellationToken cancellationToken)
    {
        var versionResult = await _client.RunAsync(["--version"], ownerId: null, cancellationToken).ConfigureAwait(false);
        var versionText = versionResult.StandardOutput.Trim();
        var versionCore = versionText.Split('+', 2)[0];
        if (!versionResult.Succeeded || !Version.TryParse(versionCore, out var version))
        {
            throw new WinAppLlmException(
                "winapp_not_found",
                "Microsoft winapp is missing or did not return a valid version.",
                "Install Microsoft.WinAppCli with winget.",
                2);
        }

        if (version < MinimumVersion)
        {
            throw new WinAppLlmException(
                "winapp_too_old",
                $"winapp {version} is installed; winapp-llm requires {MinimumVersion} or newer.",
                "Upgrade Microsoft.WinAppCli.",
                2);
        }

        var schemaResult = await _client.RunAsync(["ui", "--cli-schema"], ownerId: null, cancellationToken).ConfigureAwait(false);
        using var schema = WinAppJson.ParseSuccess(schemaResult, "schema validation");
        if (!schema.RootElement.TryGetProperty("subcommands", out var subcommands)
            || subcommands.ValueKind != JsonValueKind.Object)
        {
            throw new WinAppLlmException(
                "incompatible_winapp_schema",
                "winapp ui --cli-schema has no subcommands object.",
                "Upgrade Microsoft.WinAppCli.",
                2);
        }

        var available = subcommands.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        var missing = RequiredUiCommands.Where(command => !available.Contains(command)).ToArray();
        if (missing.Length > 0)
        {
            throw new WinAppLlmException(
                "incompatible_winapp_schema",
                $"winapp is missing required UI commands: {string.Join(", ", missing)}.",
                "Upgrade Microsoft.WinAppCli.",
                2);
        }

        var schemaVersion = schema.RootElement.TryGetProperty("schemaVersion", out var schemaVersionElement)
            ? schemaVersionElement.ToString()
            : "unknown";
        var appVersion = typeof(DoctorService).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        return new DoctorReport(appVersion, version.ToString(), schemaVersion, RequiredUiCommands);
    }
}

internal sealed record DoctorReport(
    string WinappLlmVersion,
    string WinappVersion,
    string CliSchemaVersion,
    IReadOnlyList<string> RequiredCommands);
