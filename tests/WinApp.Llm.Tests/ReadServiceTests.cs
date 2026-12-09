using System.Diagnostics;
using WinApp.Llm.Core;

namespace WinApp.Llm.Tests;

public sealed class ReadServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"winapp-llm-read-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task ReadAsync_UsesTheRequestedRefWithoutSearchingWhenItIsFresh()
    {
        var host = await CreateHostAsync(searchMatches: []);

        var result = await host.Service.ReadAsync(
            host.Session,
            "btn-save-new",
            ["IsEnabled"],
            text: false,
            CancellationToken.None);

        Assert.Equal("btn-save-new", result.Ref);
        Assert.Null(result.ReboundFrom);
        Assert.Equal("True", result.Data.GetProperty("IsEnabled").GetString());
        Assert.DoesNotContain(host.Client.Calls, arguments => arguments[1] == "search");
    }

    [Fact]
    public async Task ReadAsync_ReturnsAvailablePropertiesWhenOthersAreAbsent()
    {
        var host = await CreateHostAsync(searchMatches: []);

        var result = await host.Service.ReadAsync(
            host.Session, "btn-save-new", ["IsInvokePatternAvailable", "isenabled"], text: false, CancellationToken.None);

        Assert.Equal("True", result.Data.GetProperty("IsEnabled").GetString());
        Assert.Equal(["IsInvokePatternAvailable"], result.UnavailableProperties);
        Assert.DoesNotContain(host.Client.Calls, arguments => arguments[1] == "search");
    }

    [Fact]
    public async Task ReadAsync_RebindsOneStaleRefThroughTheLatestSnapshotAndFreshSearch()
    {
        var host = await CreateHostAsync(searchMatches: [Match("btn-save-new")]);

        var result = await host.Service.ReadAsync(
            host.Session,
            "btn-save-old",
            ["IsEnabled"],
            text: false,
            CancellationToken.None);

        Assert.Equal("btn-save-new", result.Ref);
        Assert.Equal("btn-save-old", result.ReboundFrom);
        Assert.Equal("True", result.Data.GetProperty("IsEnabled").GetString());
        Assert.Single(host.Client.Calls, arguments => arguments[1] == "search");
        Assert.Single(host.Client.Calls, arguments => arguments[1] == "get-property" && arguments[2] == "btn-save-new");
    }

    [Fact]
    public async Task ReadAsync_DoesNotGuessWhenFreshSearchIsAmbiguous()
    {
        var host = await CreateHostAsync(searchMatches: [Match("btn-save-new"), Match("btn-save-other")]);

        var exception = await Assert.ThrowsAsync<WinAppLlmException>(() => host.Service.ReadAsync(
            host.Session,
            "btn-save-old",
            [],
            text: false,
            CancellationToken.None));

        Assert.Equal("stale_ref_ambiguous", exception.Code);
        Assert.DoesNotContain(
            host.Client.Calls,
            arguments => arguments[1] == "get-property" && arguments[2] is "btn-save-new" or "btn-save-other");
    }

    [Fact]
    public async Task ReadAsync_ReportsWhenTheBoundElementDisappeared()
    {
        var host = await CreateHostAsync(searchMatches: []);

        var exception = await Assert.ThrowsAsync<WinAppLlmException>(() => host.Service.ReadAsync(
            host.Session,
            "btn-save-old",
            [],
            text: false,
            CancellationToken.None));

        Assert.Equal("stale_ref_not_found", exception.Code);
        Assert.Contains("Run find", exception.RecoveryHint, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private async Task<TestHost> CreateHostAsync(string[] searchMatches)
    {
        using var current = Process.GetCurrentProcess();
        var store = new SessionStore(_root);
        var client = new FakeWinAppClient(current.Id, current.ProcessName, searchMatches);
        var session = await store.CreateAsync(
            new TargetStatus(current.Id, current.ProcessName, 123, "Demo App"),
            current.StartTime.ToUniversalTime().Ticks,
            ownsProcess: false,
            CancellationToken.None);
        await store.SaveSnapshotAsync(
            session,
            new SnapshotDocument
            {
                CapturedAt = DateTimeOffset.UnixEpoch,
                Target = new TargetSnapshot(current.Id, current.ProcessName, 123, "Demo App"),
                Windows = [new WindowSnapshot { Hwnd = 123, ProcessId = current.Id, Title = "Demo App", Kind = "main", ClassName = "Window" }],
                Elements = [Element("btn-save-old")],
                ContentHash = "hash",
            },
            CancellationToken.None);
        return new TestHost(session, client, new ReadService(client, new TargetValidator(client), store));
    }

    private static ElementSnapshot Element(string elementRef) => new()
    {
        Ref = elementRef,
        Type = "Button",
        Name = "Save",
        AutomationId = "SaveButton",
        ClassName = "Button",
        Enabled = true,
        Hwnd = 123,
        AncestorPath = ["Window:Demo App"],
        StructuralKey = SnapshotService.BuildStructuralKey("Button", "SaveButton", "Save", ["Window:Demo App"]),
    };

    private static string Match(string elementRef) =>
        $$"""{"type":"Button","name":"Save","automationId":"SaveButton","className":"Button","selector":"{{elementRef}}","isEnabled":true,"isOffscreen":false}""";

    private sealed record TestHost(SessionDocument Session, FakeWinAppClient Client, ReadService Service);

    private sealed class FakeWinAppClient(int processId, string processName, string[] searchMatches) : IWinAppClient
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
                "status" => Json($$"""{"processId":{{processId}},"processName":"{{processName}}","windowTitle":"Demo App","hwnd":123}"""),
                "search" => Json($$"""{"matchCount":{{searchMatches.Length}},"hasMore":false,"matches":[{{string.Join(',', searchMatches)}}]}"""),
                "get-property" when arguments[2] == "btn-save-old" => new WinAppResult(1, "", "stale selector"),
                "get-property" => Json("""{"properties":{"IsEnabled":"True"}}"""),
                _ => new WinAppResult(1, "", $"Unexpected command: {string.Join(' ', arguments)}"),
            });
        }

        private static WinAppResult Json(string value) => new(0, value, "");
    }
}
