using System.Diagnostics;
using WinApp.Llm.Core;

namespace WinApp.Llm.Tests;

public sealed class FindServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"winapp-llm-find-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task FindAsync_SearchesTheLatestSnapshotAndMatchesElementValues()
    {
        var host = await CreateHostAsync(withSnapshot: true, searchExitCode: 0);

        var result = await host.Service.FindAsync(
            host.Session,
            "Document A",
            new FindOptions(Exact: true),
            CancellationToken.None);

        var match = Assert.Single(result.Matches);
        Assert.Equal("edt-document-1111", match.Ref);
        Assert.Equal("Document A", match.Value);
        Assert.DoesNotContain(host.Client.Calls, arguments => arguments[1] == "search");
    }

    [Fact]
    public async Task FindAsync_ReturnsNoMatchesWhenUpstreamUsesANonzeroExitCodeForAnEmptyResult()
    {
        var host = await CreateHostAsync(withSnapshot: false, searchExitCode: 1);

        var result = await host.Service.FindAsync(
            host.Session,
            "Missing",
            new FindOptions(),
            CancellationToken.None);

        Assert.Empty(result.Matches);
        Assert.Equal(0, result.Total);
        Assert.False(result.Ambiguous);
        Assert.False(result.Truncated);
        Assert.Single(host.Client.Calls, arguments => arguments[1] == "search");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task<TestHost> CreateHostAsync(bool withSnapshot, int searchExitCode)
    {
        using var current = Process.GetCurrentProcess();
        var store = new SessionStore(_root);
        var client = new FakeWinAppClient(current.Id, current.ProcessName, searchExitCode);
        var session = await store.CreateAsync(
            new TargetStatus(current.Id, current.ProcessName, 123, "Demo App"),
            current.StartTime.ToUniversalTime().Ticks,
            ownsProcess: false,
            CancellationToken.None);
        if (withSnapshot)
        {
            await store.SaveSnapshotAsync(
                session,
                new SnapshotDocument
                {
                    CapturedAt = DateTimeOffset.UnixEpoch,
                    Target = new TargetSnapshot(current.Id, current.ProcessName, 123, "Demo App"),
                    Windows =
                    [
                        new WindowSnapshot
                        {
                            Hwnd = 123,
                            ProcessId = current.Id,
                            Title = "Demo App",
                            Kind = "main",
                            ClassName = "Window",
                        },
                    ],
                    Elements =
                    [
                        new ElementSnapshot
                        {
                            Ref = "edt-document-1111",
                            Type = "Edit",
                            Name = "Document name",
                            AutomationId = "DocumentName",
                            Value = "Document A",
                            Enabled = true,
                            Hwnd = 123,
                            AncestorPath = ["Window:Demo App"],
                            StructuralKey = SnapshotService.BuildStructuralKey(
                                "Edit",
                                "DocumentName",
                                "Document name",
                                ["Window:Demo App"]),
                        },
                    ],
                    ContentHash = "hash",
                },
                CancellationToken.None);
        }

        var snapshots = new SnapshotService(client, store, new TargetValidator(client));
        return new TestHost(session, client, new FindService(client, store, snapshots));
    }

    private sealed record TestHost(SessionDocument Session, FakeWinAppClient Client, FindService Service);

    private sealed class FakeWinAppClient(int processId, string processName, int searchExitCode) : IWinAppClient
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public Task<WinAppResult> RunAsync(
            IReadOnlyList<string> arguments,
            string? ownerId,
            CancellationToken cancellationToken)
        {
            Calls.Add(arguments);
            return Task.FromResult(arguments[1] switch
            {
                "status" => new WinAppResult(
                    0,
                    $$"""{"processId":{{processId}},"processName":"{{processName}}","windowTitle":"Demo App","hwnd":123}""",
                    ""),
                "search" => new WinAppResult(
                    searchExitCode,
                    """{"matchCount":0,"hasMore":false,"matches":[]}""",
                    ""),
                _ => new WinAppResult(1, "", $"Unexpected command: {string.Join(' ', arguments)}"),
            });
        }
    }
}
