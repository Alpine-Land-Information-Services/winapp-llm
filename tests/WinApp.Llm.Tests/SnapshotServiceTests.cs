using System.Diagnostics;
using WinApp.Llm.Core;

namespace WinApp.Llm.Tests;

public sealed class SnapshotServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"winapp-llm-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task TakeAsync_ProducesStableHashAndDoesNotPersistTransientCapture()
    {
        using var current = Process.GetCurrentProcess();
        var session = new SessionDocument
        {
            Id = "s-test",
            Directory = Path.Combine(_root, "s-test"),
            OwnerId = "owner",
            ProcessId = current.Id,
            ProcessStartTimeUtcTicks = current.StartTime.ToUniversalTime().Ticks,
            MainHwnd = 123,
            ProcessName = current.ProcessName,
            InitialWindowTitle = "Demo App",
        };
        var store = new SessionStore(_root);
        var client = new FakeWinAppClient(arguments => Response(arguments, current.Id, current.ProcessName));
        var validator = new TargetValidator(client);
        var service = new SnapshotService(client, store, validator);

        var first = await service.TakeAsync(session, scope: null, persist: false, CancellationToken.None);
        var second = await service.TakeAsync(session, scope: null, persist: false, CancellationToken.None);

        Assert.Equal(first.ContentHash, second.ContentHash);
        Assert.Equal(2, first.Elements.Count);
        Assert.Equal("btn-save-1111", first.Elements[1].Ref);
        Assert.Equal(123, first.Elements[1].Hwnd);
        Assert.Null(first.File);
        Assert.Equal(1, session.NextSnapshotNumber);
    }

    [Fact]
    public async Task TakeAsync_ContentHashIgnoresRecreatedSelectorWhenStructureAndStateMatch()
    {
        using var current = Process.GetCurrentProcess();
        var session = new SessionDocument
        {
            Id = "s-test",
            Directory = Path.Combine(_root, "s-test"),
            OwnerId = "owner",
            ProcessId = current.Id,
            ProcessStartTimeUtcTicks = current.StartTime.ToUniversalTime().Ticks,
            MainHwnd = 123,
            ProcessName = current.ProcessName,
            InitialWindowTitle = "Demo App",
        };
        var inspectCount = 0;
        var client = new FakeWinAppClient(arguments =>
        {
            if (arguments.Count > 1 && arguments[1] == "inspect")
            {
                inspectCount++;
                var selector = inspectCount == 1 ? "btn-save-1111" : "btn-save-2222";
                return InspectResponse(selector);
            }

            return Response(arguments, current.Id, current.ProcessName);
        });
        var store = new SessionStore(_root);
        var service = new SnapshotService(client, store, new TargetValidator(client));

        var first = await service.TakeAsync(session, null, false, CancellationToken.None);
        var second = await service.TakeAsync(session, null, false, CancellationToken.None);

        Assert.NotEqual(first.Elements[1].Ref, second.Elements[1].Ref);
        Assert.Equal(first.ContentHash, second.ContentHash);
    }

    [Fact]
    public void BuildStructuralKey_UsesAutomationIdInsteadOfVolatileName()
    {
        var before = SnapshotService.BuildStructuralKey(
            "TreeItem",
            "Visibility",
            "Row 1, Visibility: AlwaysOn",
            ["Window:Demo", "TreeItem:Row1"]);
        var after = SnapshotService.BuildStructuralKey(
            "TreeItem",
            "Visibility",
            "Row 1, Visibility: AlwaysOff",
            ["Window:Demo", "TreeItem:Row1"]);

        Assert.Equal(before, after);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static WinAppResult Response(IReadOnlyList<string> arguments, int processId, string processName)
    {
        var command = string.Join(' ', arguments);
        if (command.StartsWith("ui status", StringComparison.Ordinal))
        {
            return Json($$"""{"processId":{{processId}},"processName":"{{processName}}","windowTitle":"Demo App","hwnd":123}""");
        }

        if (command.StartsWith("ui list-windows", StringComparison.Ordinal))
        {
            return Json($$"""[{"hwnd":123,"processId":{{processId}},"title":"Demo App","width":800,"height":600,"ownerHwnd":0,"className":"Window"}]""");
        }

        if (command.StartsWith("ui inspect", StringComparison.Ordinal))
        {
            return InspectResponse("btn-save-1111");
        }

        if (command.StartsWith("ui get-focused", StringComparison.Ordinal))
        {
            return Json("{\"hasFocus\":false}");
        }

        return new WinAppResult(1, "", $"Unexpected command: {command}");
    }

    private static WinAppResult InspectResponse(string selector) =>
        Json($$"""
                {"windows":[{"hwnd":123,"title":"Demo App","elements":[
                  {"type":"Window","name":"Demo App","selector":"win-demo-0001","isEnabled":true,"isOffscreen":false,"x":0,"y":0,"width":800,"height":600,"isInvokable":false,"children":[
                    {"type":"Button","name":"Save","automationId":"SaveButton","selector":"{{selector}}","isEnabled":true,"isOffscreen":false,"x":10,"y":10,"width":80,"height":30,"isInvokable":true}
                  ]}
                ]}]}
                """);

    private static WinAppResult Json(string value) => new(0, value, "");

    private sealed class FakeWinAppClient(Func<IReadOnlyList<string>, WinAppResult> handler) : IWinAppClient
    {
        public Task<WinAppResult> RunAsync(
            IReadOnlyList<string> arguments,
            string? ownerId,
            CancellationToken cancellationToken) =>
            Task.FromResult(handler(arguments));
    }
}
