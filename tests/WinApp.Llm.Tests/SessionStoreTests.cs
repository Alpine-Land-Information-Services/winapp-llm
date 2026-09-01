using WinApp.Llm.Core;

namespace WinApp.Llm.Tests;

public sealed class SessionStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"winapp-llm-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task SaveAndLoadSnapshot_PreservesCompleteArtifact()
    {
        var store = new SessionStore(_root);
        var session = await store.CreateAsync(
            new TargetStatus(42, "DemoApp", 123, "Demo App"),
            processStartTimeUtcTicks: 99,
            ownsProcess: false,
            CancellationToken.None);
        var snapshot = new SnapshotDocument
        {
            CapturedAt = DateTimeOffset.UnixEpoch,
            Target = new TargetSnapshot(42, "DemoApp", 123, "Demo App"),
            ContentHash = "abc",
            Elements =
            [
                new ElementSnapshot
                {
                    Ref = "btn-ok-1111",
                    Type = "Button",
                    Name = "OK",
                    StructuralKey = "Button\u001f\u001fOK\u001f",
                    Hwnd = 123,
                },
            ],
        };

        var saved = await store.SaveSnapshotAsync(session, snapshot, CancellationToken.None);
        var loaded = await store.LoadSnapshotAsync(session, saved.Number, CancellationToken.None);

        Assert.Equal(1, saved.Number);
        Assert.NotNull(saved.File);
        Assert.True(File.Exists(saved.File));
        Assert.Equal("btn-ok-1111", Assert.Single(loaded.Elements).Ref);
        Assert.Equal(2, session.NextSnapshotNumber);
    }

    [Fact]
    public async Task SaveSnapshot_PrunesOnlyArtifactsBeyondRetention()
    {
        var store = new SessionStore(_root);
        var session = await store.CreateAsync(
            new TargetStatus(42, "DemoApp", 123, "Demo App"),
            99,
            false,
            CancellationToken.None);
        session.SnapshotRetention = 2;

        for (var index = 0; index < 3; index++)
        {
            await store.SaveSnapshotAsync(session, new SnapshotDocument
            {
                CapturedAt = DateTimeOffset.UnixEpoch,
                Target = new TargetSnapshot(42, "DemoApp", 123, "Demo App"),
                ContentHash = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }, CancellationToken.None);
        }

        var snapshotFiles = Directory.GetFiles(Path.Combine(session.Directory, "snapshots"), "snap-*.json");
        Assert.Equal(2, snapshotFiles.Length);
        Assert.DoesNotContain(snapshotFiles, path => path.EndsWith("snap-0001.json", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
