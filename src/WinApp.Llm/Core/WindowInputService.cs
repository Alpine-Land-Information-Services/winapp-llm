using System.Globalization;
using System.Text.Json;

namespace WinApp.Llm.Core;

internal sealed record WindowInputRequest(
    string Value,
    long? Hwnd,
    bool Click,
    bool Shift,
    bool AllowInput,
    int SettleMs,
    string? ExpectedWindow);

internal sealed record VisualWindow(long Hwnd, long OwnerHwnd, string Title, bool Foreground);

internal sealed record WindowInputResult(
    bool Ok,
    long Hwnd,
    string Before,
    string After,
    IReadOnlyList<VisualWindow> Opened,
    IReadOnlyList<VisualWindow> Closed,
    bool? ExpectedWindowPresent);

internal sealed class WindowInputService(
    IWinAppClient client,
    SessionStore store,
    TargetValidator targets,
    ShotService shots)
{
    public async Task<IReadOnlyList<VisualWindow>> ListAsync(SessionDocument session, CancellationToken cancellationToken)
    {
        await targets.ValidateAsync(session, cancellationToken).ConfigureAwait(false);
        var result = await client.RunAsync(
            ["ui", "list-windows", "-a", Format(session.ProcessId), "--json"],
            session.OwnerId, cancellationToken).ConfigureAwait(false);
        using var document = WinAppJson.ParseSuccess(result, "list target windows");
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new WinAppLlmException("invalid_winapp_json", "The target window list is not an array.");
        }

        var windows = document.RootElement.EnumerateArray()
            .Where(item => WinAppJson.GetInt32(item, "processId") == session.ProcessId)
            .Select(item => new VisualWindow(
                WinAppJson.GetInt64(item, "hwnd"),
                WinAppJson.GetInt64(item, "ownerHwnd"),
                WinAppJson.GetString(item, "title") ?? "",
                WinAppJson.GetBoolean(item, "isForeground")))
            .Where(item => item.Hwnd != 0).ToArray();
        if (!windows.Any(window => window.Hwnd == session.MainHwnd))
        {
            throw new WinAppLlmException("target_changed", "The pinned main window is missing from the window list.", "Open a new session.", 2);
        }

        return windows.Where(window => BelongsToSession(windows, window, session.MainHwnd)).ToArray();
    }

    public async Task<VisualWindow> ActivateAsync(SessionDocument session, long hwnd, CancellationToken cancellationToken)
    {
        var windows = await ListAsync(session, cancellationToken).ConfigureAwait(false);
        var target = windows.SingleOrDefault(window => window.Hwnd == hwnd) ?? throw UnownedWindow();
        if (target.Foreground)
        {
            return target;
        }

        windows = await ActivateWindowAsync(session, hwnd, cancellationToken).ConfigureAwait(false);
        return windows.Single(window => window.Hwnd == hwnd);
    }

    private async Task<IReadOnlyList<VisualWindow>> ActivateWindowAsync(
        SessionDocument session, long hwnd, CancellationToken cancellationToken)
    {
        var focus = await client.RunAsync(["ui", "focus", "-w", Format(hwnd), "--json"],
            session.OwnerId, cancellationToken).ConfigureAwait(false);
        using var activation = WinAppJson.ParseSuccess(focus, "foreground the pinned window");
        var windows = await ListAsync(session, cancellationToken).ConfigureAwait(false);
        if (!windows.Any(window => window.Hwnd == hwnd && window.Foreground))
        {
            throw new WinAppLlmException("foreground_not_target", "Windows did not activate the requested window. No input was sent.", null, 2);
        }

        return windows;
    }

    public async Task<WindowInputResult> RunAsync(SessionDocument session, WindowInputRequest request, CancellationToken cancellationToken)
    {
        if (!request.AllowInput)
        {
            throw new WinAppLlmException("input_confirmation_required", "Real input requires explicit approval.", "Obtain the user's approval, then pass --allow-input.", 2);
        }

        if (request.SettleMs is < 0 or > 10000)
        {
            throw new WinAppLlmException("invalid_arguments", "--settle-ms must be between 0 and 10000.", null, 2);
        }

        var hwnd = request.Hwnd ?? session.MainHwnd;
        var before = await ListAsync(session, cancellationToken).ConfigureAwait(false);
        var target = before.SingleOrDefault(window => window.Hwnd == hwnd) ?? throw UnownedWindow();
        if (!target.Foreground)
        {
            if (before.Count != 1)
            {
                throw new WinAppLlmException("foreground_not_target", "Another window is in front of the requested dialog. No input was sent.", null, 2);
            }

            before = await ActivateWindowAsync(session, hwnd, cancellationToken).ConfigureAwait(false);
        }

        string prefix = Path.Combine(store.GetEvidenceDirectory(session), $"window-input-{Guid.NewGuid():N}");
        var beforePath = await CaptureAsync(session, hwnd, before, prefix + "-before", cancellationToken).ConfigureAwait(false);
        var current = await ListAsync(session, cancellationToken).ConfigureAwait(false);
        if (!current.Any(window => window.Hwnd == hwnd && window.Foreground))
        {
            throw new WinAppLlmException("foreground_not_target", "The expected window is no longer in the foreground. No input was sent.", null, 2);
        }

        var arguments = BuildInputArguments(request, hwnd);
        cancellationToken.ThrowIfCancellationRequested();
        // Let the upstream click release Shift even if the caller cancels during delivery.
        var deliveryToken = request.Shift ? CancellationToken.None : cancellationToken;
        var receipt = await client.RunAsync(arguments, session.OwnerId, deliveryToken).ConfigureAwait(false);
        await store.AppendLogAsync(session, new
        {
            ts = DateTimeOffset.UtcNow,
            command = request.Click ? "window-click" : "window-keys",
            hwnd,
            delivered = receipt.Succeeded,
            before = beforePath,
            point = request.Click ? request.Value : null,
        }, cancellationToken).ConfigureAwait(false);
        using var delivery = WinAppJson.ParseSuccess(receipt, request.Click ? "click the target window" : "send keys to the target window");

        await Task.Delay(request.SettleMs, cancellationToken).ConfigureAwait(false);
        var after = await ListAsync(session, cancellationToken).ConfigureAwait(false);
        var foreground = after.FirstOrDefault(window => window.Foreground)
            ?? throw new WinAppLlmException("foreground_not_target", "Input was delivered, but the foreground window is no longer in this session.");
        var afterPath = await CaptureAsync(session, foreground.Hwnd, after, prefix + "-after", cancellationToken).ConfigureAwait(false);
        bool? matched = request.ExpectedWindow is null
            ? null
            : after.Any(window => string.Equals(window.Title, request.ExpectedWindow, StringComparison.OrdinalIgnoreCase));

        return new WindowInputResult(matched is not false, hwnd, beforePath, afterPath,
            after.Where(window => !before.Any(previous => previous.Hwnd == window.Hwnd)).Take(12).ToArray(),
            before.Where(window => !after.Any(current => current.Hwnd == window.Hwnd)).Take(12).ToArray(),
            matched);
    }

    private async Task<string> CaptureAsync(SessionDocument session, long hwnd, IReadOnlyList<VisualWindow> windows,
        string path, CancellationToken cancellationToken)
    {
        var capture = await shots.CaptureWindowAsync(session, hwnd, null, screen: true, path + ".png", cancellationToken, nativeWindow: true)
            .ConfigureAwait(false);
        await File.WriteAllTextAsync(path + ".json", JsonSerializer.Serialize(windows), cancellationToken).ConfigureAwait(false);
        return capture.Path;
    }

    private static List<string> BuildInputArguments(WindowInputRequest request, long hwnd)
    {
        if (!request.Click)
        {
            return ["ui", "send-keys", request.Value, "-w", Format(hwnd), "--via", "send-input", "--json"];
        }

        var arguments = new List<string> { "ui", "click", "--at", request.Value, "--window-relative", "-w", Format(hwnd), "--json" };
        if (request.Shift)
        {
            arguments.Add("--shift");
        }
        return arguments;
    }

    private static bool BelongsToSession(IReadOnlyList<VisualWindow> windows, VisualWindow window, long main)
    {
        for (int remaining = windows.Count; remaining > 0; remaining--)
        {
            if (window.Hwnd == main)
            {
                return true;
            }

            var owner = windows.FirstOrDefault(candidate => candidate.Hwnd == window.OwnerHwnd);
            if (owner is null)
            {
                return false;
            }
            window = owner;
        }
        return false;
    }

    private static WinAppLlmException UnownedWindow() =>
        new("window_not_owned", "The requested window does not belong to this session. No input was sent.", null, 2);

    private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
}
