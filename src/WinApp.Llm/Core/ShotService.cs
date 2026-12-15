using System.Globalization;
using System.Text.Json;

namespace WinApp.Llm.Core;

internal sealed record ShotRequest(
    string? Ref = null,
    long? Hwnd = null,
    bool Screen = false,
    string? Output = null,
    bool NativeWindow = false);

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

        var element = await ResolveElementAsync(session, request, cancellationToken).ConfigureAwait(false);
        var hwnd = request.Hwnd ?? element?.Hwnd ?? session.MainHwnd;
        var elementType = element is { Type: not "Unknown" }
            && string.Equals(element.Ref, element.AutomationId, StringComparison.OrdinalIgnoreCase)
            && await SupportsTypedCaptureAsync(cancellationToken).ConfigureAwait(false)
            ? element.Type
            : null;
        var output = request.Output ?? System.IO.Path.Combine(
            _store.GetEvidenceDirectory(session),
            $"shot-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}.png");
        var result = await CaptureWindowAsync(
                session, hwnd, request.Ref, request.Screen, output, cancellationToken, elementType, request.NativeWindow)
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
                nativeWindow = request.NativeWindow,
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
        CancellationToken cancellationToken,
        string? elementType = null,
        bool nativeWindow = false)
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
        if (elementType is not null)
        {
            arguments.AddRange(["--type", elementType]);
        }

        if (screen)
        {
            arguments.Add("--capture-screen");
        }

        if (nativeWindow)
        {
            arguments.Add("--native-window");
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
            ForegroundChanged = screen && !nativeWindow,
        };
    }

    private async Task<ElementSnapshot?> ResolveElementAsync(
        SessionDocument session,
        ShotRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Ref) || _store.GetLatestSnapshotNumber(session) is not { } latest)
        {
            return null;
        }

        var snapshot = await _store.LoadSnapshotAsync(session, latest, cancellationToken).ConfigureAwait(false);
        return snapshot.Elements.FirstOrDefault(element =>
            (request.Hwnd is null || request.Hwnd == element.Hwnd)
            && string.Equals(request.Ref, element.Ref, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> SupportsTypedCaptureAsync(CancellationToken cancellationToken)
    {
        var result = await _client.RunAsync(["ui", "--cli-schema"], ownerId: null, cancellationToken).ConfigureAwait(false);
        using var document = WinAppJson.ParseSuccess(result, "screenshot schema");
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("subcommands", out var subcommands)
            && subcommands.ValueKind == JsonValueKind.Object
            && subcommands.TryGetProperty("screenshot", out var screenshot)
            && screenshot.ValueKind == JsonValueKind.Object
            && screenshot.TryGetProperty("options", out var options)
            && options.ValueKind == JsonValueKind.Object
            && options.TryGetProperty("--type", out _);
    }
}
