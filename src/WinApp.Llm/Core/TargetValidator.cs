using System.Diagnostics;
using System.Text.Json;

namespace WinApp.Llm.Core;

internal sealed class TargetValidator
{
    private readonly IWinAppClient _client;

    public TargetValidator(IWinAppClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<TargetStatus> ValidateAsync(SessionDocument session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);

        var result = await _client.RunAsync(
            ["ui", "status", "-w", session.MainHwnd.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json"],
            session.OwnerId,
            cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            throw TargetChanged(session, "The pinned window is no longer available.");
        }

        using var document = WinAppJson.ParseSuccess(result, "target validation");
        var root = document.RootElement;
        var processId = WinAppJson.GetInt32(root, "processId");
        var hwnd = WinAppJson.GetInt64(root, "hwnd");
        if (processId != session.ProcessId || hwnd != session.MainHwnd)
        {
            throw TargetChanged(session, "The pinned HWND now identifies a different target.");
        }

        using var process = OpenPinnedProcess(session);
        return new TargetStatus(
            processId,
            WinAppJson.GetString(root, "processName") ?? session.ProcessName,
            hwnd,
            WinAppJson.GetString(root, "windowTitle") ?? "");
    }

    internal static Process OpenPinnedProcess(SessionDocument session)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(session.ProcessId);
        }
        catch (ArgumentException)
        {
            throw TargetChanged(session, "The pinned process is no longer running.");
        }

        try
        {
            if (process.StartTime.ToUniversalTime().Ticks != session.ProcessStartTimeUtcTicks)
            {
                throw TargetChanged(session, "The process ID was reused by a newer process.");
            }

            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    private static WinAppLlmException TargetChanged(SessionDocument session, string detail) =>
        new(
            "target_changed",
            $"{detail} Session '{session.Id}' will not act on it.",
            "Open a new session.",
            2);
}
