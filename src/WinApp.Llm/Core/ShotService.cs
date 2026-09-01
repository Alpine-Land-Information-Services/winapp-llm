using System.Globalization;

namespace WinApp.Llm.Core;

internal sealed record ShotRequest(
    string? Ref = null,
    long? Hwnd = null,
    bool Screen = false,
    string? Output = null);

internal sealed class ShotResult
{
    public required string Path { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public long Hwnd { get; init; }

    public string? Ref { get; init; }

    public string? WindowTitle { get; init; }

    /// <summary>True when upstream <c>--capture-screen</c> was used; it brings the target to the foreground.</summary>
    public bool ForegroundChanged { get; init; }
}

/// <summary>Captures a window or element through upstream <c>screenshot</c> into the session evidence directory.</summary>
internal sealed class ShotService
{
    private readonly IWinAppClient _client;
    private readonly SessionStore _store;

    public ShotService(IWinAppClient client, SessionStore store)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public async Task<ShotResult> CaptureAsync(
        SessionDocument session,
        ShotRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);

        var hwnd = await ResolveHwndAsync(session, request, cancellationToken).ConfigureAwait(false);
        var output = request.Output ?? System.IO.Path.Combine(
            _store.GetEvidenceDirectory(session),
            $"shot-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}.png");
        var result = await CaptureWindowAsync(session, hwnd, request.Ref, request.Screen, output, cancellationToken)
            .ConfigureAwait(false);

        await _store.AppendLogAsync(
            session,
            new
            {
                ts = DateTimeOffset.UtcNow,
                command = "shot",
                hwnd,
                @ref = request.Ref,
                path = result.Path,
                width = result.Width,
                height = result.Height,
                screen = request.Screen,
            },
            cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>Raw capture without log or ref resolution; <c>do</c> uses it for before/after evidence.</summary>
    public async Task<ShotResult> CaptureWindowAsync(
        SessionDocument session,
        long hwnd,
        string? elementRef,
        bool screen,
        string outputPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var directory = System.IO.Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var arguments = new List<string> { "ui", "screenshot" };
        if (!string.IsNullOrWhiteSpace(elementRef))
        {
            arguments.Add(elementRef);
        }

        arguments.AddRange(["-w", hwnd.ToString(CultureInfo.InvariantCulture), "-o", outputPath]);
        if (screen)
        {
            arguments.Add("--capture-screen");
        }

        arguments.Add("--json");

        var result = await _client.RunAsync(arguments, session.OwnerId, cancellationToken).ConfigureAwait(false);
        using var document = WinAppJson.ParseSuccess(result, "screenshot");
        var root = document.RootElement;
        var reportedHwnd = WinAppJson.GetInt64(root, "hwnd");
        return new ShotResult
        {
            Path = WinAppJson.GetString(root, "filePath") ?? outputPath,
            Width = WinAppJson.GetInt32(root, "width"),
            Height = WinAppJson.GetInt32(root, "height"),
            Hwnd = reportedHwnd == 0 ? hwnd : reportedHwnd,
            Ref = elementRef,
            WindowTitle = WinAppJson.GetString(root, "windowTitle"),
            ForegroundChanged = screen,
        };
    }

    private async Task<long> ResolveHwndAsync(
        SessionDocument session,
        ShotRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Hwnd is { } explicitHwnd)
        {
            return explicitHwnd;
        }

        if (string.IsNullOrWhiteSpace(request.Ref))
        {
            return session.MainHwnd;
        }

        var latest = _store.GetLatestSnapshotNumber(session);
        if (latest is null)
        {
            return session.MainHwnd;
        }

        var snapshot = await _store.LoadSnapshotAsync(session, latest.Value, cancellationToken).ConfigureAwait(false);
        return snapshot.ElementsByRef.TryGetValue(request.Ref, out var element)
            ? element.Hwnd
            : session.MainHwnd;
    }
}
