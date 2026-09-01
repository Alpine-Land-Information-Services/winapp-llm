using System.Text;
using System.Text.Json;

namespace WinApp.Llm.Core;

internal sealed class SessionStore
{
    private const string SessionFileName = "session.json";
    private const string SnapshotDirectoryName = "snapshots";
    private const string LogFileName = "session.ndjson";

    private readonly string _root;

    public SessionStore(string? root = null)
    {
        _root = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "winapp-llm",
            "sessions");
    }

    public async Task<SessionDocument> CreateAsync(
        TargetStatus target,
        long processStartTimeUtcTicks,
        bool ownsProcess,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);

        Directory.CreateDirectory(_root);
        string id;
        string directory;
        do
        {
            id = $"s-{Guid.NewGuid():N}"[..10];
            directory = Path.Combine(_root, id);
        }
        while (Directory.Exists(directory));

        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(Path.Combine(directory, SnapshotDirectoryName));
        Directory.CreateDirectory(Path.Combine(directory, "evidence"));

        var session = new SessionDocument
        {
            Id = id,
            Directory = directory,
            OwnerId = Guid.NewGuid().ToString("N"),
            ProcessId = target.ProcessId,
            ProcessStartTimeUtcTicks = processStartTimeUtcTicks,
            MainHwnd = target.Hwnd,
            ProcessName = target.ProcessName,
            InitialWindowTitle = target.WindowTitle,
            OwnsProcess = ownsProcess,
        };

        await SaveSessionAsync(session, cancellationToken).ConfigureAwait(false);
        return session;
    }

    public async Task<SessionDocument> LoadAsync(string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var path = Path.Combine(GetSessionDirectory(id), SessionFileName);
        if (!File.Exists(path))
        {
            throw new WinAppLlmException("session_not_found", $"Session '{id}' does not exist.", "Open a new session.", 2);
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<SessionDocument>(stream, JsonDefaults.Compact, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new WinAppLlmException("session_invalid", $"Session '{id}' is empty or invalid.", "Open a new session.", 2);
    }

    public async Task SaveSessionAsync(SessionDocument session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        await WriteAtomicAsync(
            Path.Combine(GetSessionDirectory(session.Id), SessionFileName),
            session,
            JsonDefaults.Artifact,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<SnapshotDocument> SaveSnapshotAsync(
        SessionDocument session,
        SnapshotDocument snapshot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(snapshot);

        snapshot.Number = session.NextSnapshotNumber;
        session.NextSnapshotNumber++;
        var path = GetSnapshotPath(session, snapshot.Number);
        snapshot.File = path;
        await WriteAtomicAsync(path, snapshot, JsonDefaults.Artifact, cancellationToken).ConfigureAwait(false);
        await SaveSessionAsync(session, cancellationToken).ConfigureAwait(false);
        PruneSnapshots(session);
        return snapshot;
    }

    public async Task<SnapshotDocument> LoadSnapshotAsync(
        SessionDocument session,
        int number,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var path = GetSnapshotPath(session, number);
        if (!File.Exists(path))
        {
            throw new WinAppLlmException("snapshot_not_found", $"Snapshot {number} does not exist in session '{session.Id}'.", null, 2);
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<SnapshotDocument>(stream, JsonDefaults.Compact, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new WinAppLlmException("snapshot_invalid", $"Snapshot {number} is empty or invalid.", null, 2);
    }

    public int? GetLatestSnapshotNumber(SessionDocument session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.NextSnapshotNumber > 1 ? session.NextSnapshotNumber - 1 : null;
    }

    public async Task AppendLogAsync(SessionDocument session, object entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(entry);
        var line = JsonSerializer.Serialize(entry, JsonDefaults.Compact) + Environment.NewLine;
        var path = Path.Combine(GetSessionDirectory(session.Id), LogFileName);
        await File.AppendAllTextAsync(path, line, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
            .ConfigureAwait(false);
    }

    public string GetEvidenceDirectory(SessionDocument session) =>
        Path.Combine(GetSessionDirectory(session.Id), "evidence");

    private string GetSessionDirectory(string id)
    {
        if (id.Length != 10
            || !id.StartsWith("s-", StringComparison.Ordinal)
            || id.AsSpan(2).IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0)
        {
            throw new WinAppLlmException("invalid_session", "The session ID must use the form s-xxxxxxxx.", null, 2);
        }

        return Path.Combine(_root, id);
    }

    private string GetSnapshotPath(SessionDocument session, int number) =>
        Path.Combine(GetSessionDirectory(session.Id), SnapshotDirectoryName, $"snap-{number:D4}.json");

    private void PruneSnapshots(SessionDocument session)
    {
        var directory = Path.Combine(GetSessionDirectory(session.Id), SnapshotDirectoryName);
        var files = Directory
            .EnumerateFiles(directory, "snap-*.json", SearchOption.TopDirectoryOnly)
            .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Skip(session.SnapshotRetention)
            .ToArray();

        foreach (var file in files)
        {
            File.Delete(file);
        }
    }

    private static async Task WriteAtomicAsync<T>(
        string path,
        T value,
        JsonSerializerOptions options,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, value, options, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
