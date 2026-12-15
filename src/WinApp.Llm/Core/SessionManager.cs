using System.Diagnostics;
using System.Text.Json;

namespace WinApp.Llm.Core;

internal sealed class SessionManager
{
    private readonly IWinAppClient _client;
    private readonly SessionStore _store;

    public SessionManager(IWinAppClient client, SessionStore store)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public async Task<SessionDocument> OpenByPidAsync(
        int processId, CancellationToken cancellationToken, string? titlePrefix = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(processId, 1);

        Process process;
        try
        {
            process = Process.GetProcessById(processId);
        }
        catch (ArgumentException exception)
        {
            throw new WinAppLlmException(
                "process_not_found",
                $"Process {processId} is not running.",
                "Start the application and retry.",
                2,
                exception);
        }

        using (process)
        {
            var result = await _client.RunAsync(
                ["ui", "list-windows", "-a", processId.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json"],
                ownerId: null,
                cancellationToken).ConfigureAwait(false);
            using var document = WinAppJson.ParseSuccess(result, "session open");
            var main = ChooseMainWindow(document.RootElement, processId, titlePrefix);
            var target = new TargetStatus(
                processId,
                process.ProcessName,
                main.Hwnd,
                main.Title);
            return await _store.CreateAsync(
                target,
                process.StartTime.ToUniversalTime().Ticks,
                ownsProcess: false,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static WindowCandidate ChooseMainWindow(JsonElement root, int processId, string? titlePrefix)
    {
        if (root.ValueKind != JsonValueKind.Array)
        {
            throw new WinAppLlmException("invalid_winapp_json", "winapp list-windows did not return an array.");
        }

        var candidates = root
            .EnumerateArray()
            .Where(item => WinAppJson.GetInt32(item, "processId") == processId)
            .Select(item => new WindowCandidate(
                WinAppJson.GetInt64(item, "hwnd"),
                WinAppJson.GetString(item, "title") ?? "",
                WinAppJson.GetInt64(item, "ownerHwnd"),
                WinAppJson.GetBoolean(item, "isForeground"),
                WinAppJson.GetDouble(item, "width") * WinAppJson.GetDouble(item, "height")))
            .Where(candidate => candidate.Hwnd != 0 && candidate.Area > 0
                && (string.IsNullOrEmpty(titlePrefix)
                    || candidate.Title.StartsWith(titlePrefix, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(candidate => candidate.OwnerHwnd != 0)
            .ThenByDescending(candidate => candidate.IsForeground)
            .ThenByDescending(candidate => candidate.Area)
            .ToArray();

        return candidates.FirstOrDefault()
            ?? throw new WinAppLlmException(
                "window_not_found",
                string.IsNullOrEmpty(titlePrefix)
                    ? $"Process {processId} has no visible top-level window."
                    : $"Process {processId} has no visible top-level window with a title starting with '{titlePrefix}'.",
                "Wait for the application window to appear and retry.",
                2);
    }

    private sealed record WindowCandidate(
        long Hwnd,
        string Title,
        long OwnerHwnd,
        bool IsForeground,
        double Area);
}
