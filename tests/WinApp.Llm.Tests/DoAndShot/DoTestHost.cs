using System.Diagnostics;
using System.Text.Json;
using WinApp.Llm.Core;

namespace WinApp.Llm.Tests.DoAndShot;

/// <summary>
/// Real SessionStore/SnapshotService/TargetValidator over a scripted winapp. The pinned process is the test
/// process itself so target validation passes. <see cref="Windows"/> and <see cref="Trees"/> are read at call
/// time, so a test can mutate them from an action rule to simulate UI change.
/// </summary>
internal sealed class DoTestHost : IDisposable
{
    public const long MainHwnd = 4242;
    public const long PopupHwnd = 5151;

    public DoTestHost()
    {
        Root = Path.Combine(Path.GetTempPath(), "winapp-llm-tests", Guid.NewGuid().ToString("N"));
        Store = new SessionStore(Root);
        using var process = Process.GetCurrentProcess();
        Session = Store.CreateAsync(
            new TargetStatus(Environment.ProcessId, "test", MainHwnd, "Test Window"),
            process.StartTime.ToUniversalTime().Ticks,
            ownsProcess: false,
            CancellationToken.None).GetAwaiter().GetResult();

        Trees[MainHwnd] = DefaultTree();
        var pid = Environment.ProcessId;
        Client
            .On("status", _ => ScriptedWinAppClient.Ok(
                $$"""{"processId":{{pid}},"processName":"test","windowTitle":"Test Window","hwnd":{{MainHwnd}} }"""))
            .On("list-windows", _ => ScriptedWinAppClient.Ok(WindowsJson()))
            .On("inspect", arguments =>
            {
                BeforeInspect?.Invoke();
                return ScriptedWinAppClient.Ok(InspectJson(ScriptedWinAppClient.HwndOf(arguments)));
            })
            .On("get-focused", _ => ScriptedWinAppClient.Ok("""{"hasFocus":false}"""))
            .On("screenshot", arguments => ScriptedWinAppClient.Ok(
                $$"""{"filePath":{{JsonSerializer.Serialize(ScriptedWinAppClient.OptionValue(arguments, "-o"))}},"width":800,"height":600,"processId":{{pid}},"hwnd":{{ScriptedWinAppClient.HwndOf(arguments)}} }"""))
            .On("wait-for", WaitFor);

        Snapshots = new SnapshotService(Client, Store, new TargetValidator(Client));
        Shots = new ShotService(Client, Store);
        Do = new DoService(Client, Store, Snapshots, Shots);
    }

    public string Root { get; }

    public SessionStore Store { get; }

    public ScriptedWinAppClient Client { get; } = new();

    public SessionDocument Session { get; }

    public SnapshotService Snapshots { get; }

    public ShotService Shots { get; }

    public DoService Do { get; }

    public List<(long Hwnd, string Title)> Windows { get; } = [(MainHwnd, "Test Window")];

    /// <summary>Runs before every scripted inspect so a test can simulate UI that is still changing.</summary>
    public Action? BeforeInspect { get; set; }

    /// <summary>JSON arrays of upstream element objects, keyed by window handle.</summary>
    public Dictionary<long, string> Trees { get; } = [];

    public static string Element(
        string type,
        string name,
        string selector,
        string? automationId = null,
        string? value = null,
        string? toggleState = null,
        string children = "[]") =>
        $$"""
        {"type":"{{type}}","name":"{{name}}","selector":"{{selector}}","automationId":{{JsonSerializer.Serialize(automationId)}},"value":{{JsonSerializer.Serialize(value)}},"toggleState":{{JsonSerializer.Serialize(toggleState)}},"isEnabled":true,"isOffscreen":false,"x":1,"y":1,"width":10,"height":10,"children":{{children}}}
        """;

    public static string DefaultTree() =>
        "[" + string.Join(',',
            Element("MenuItem", "Settings", "mnu-settings-aaaa", automationId: "SettingsId"),
            Element("Button", "Save", "btn-save-bbbb"),
            Element("Edit", "Document name", "edt-docname-cccc", value: ""),
            Element("CheckBox", "Autosave", "chk-autosave-dddd", toggleState: "Off")) + "]";

    public void OpenPopup(string title = "Popup", string? tree = null)
    {
        Windows.Add((PopupHwnd, title));
        Trees[PopupHwnd] = tree ?? "[" + Element("MenuItem", "Preferences", "mnu-prefs-eeee") + "]";
    }

    public Task<SnapshotDocument> SnapAsync() =>
        Snapshots.TakeAsync(Session, scope: null, persist: true, CancellationToken.None);

    public string[] LogLines()
    {
        var path = Path.Combine(Session.Directory, "session.ndjson");
        return File.Exists(path) ? File.ReadAllLines(path) : [];
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string WindowsJson()
    {
        var pid = Environment.ProcessId;
        return "[" + string.Join(',', Windows.Select(window =>
            $$"""{"hwnd":{{window.Hwnd}},"processId":{{pid}},"title":{{JsonSerializer.Serialize(window.Title)}},"className":"W","width":800,"height":600,"ownerHwnd":0,"isForeground":true}""")) + "]";
    }

    private string InspectJson(long hwnd) =>
        $$"""{"windows":[{"hwnd":{{hwnd}},"elements":{{Trees.GetValueOrDefault(hwnd, "[]")}} }]}""";

    private WinAppResult WaitFor(IReadOnlyList<string> arguments)
    {
        var selector = arguments[2];
        var tree = Trees.GetValueOrDefault(ScriptedWinAppClient.HwndOf(arguments), "[]");
        var present = tree.Contains(selector, StringComparison.OrdinalIgnoreCase);
        if (arguments.Contains("--value"))
        {
            present &= tree.Contains(ScriptedWinAppClient.OptionValue(arguments, "--value"), StringComparison.OrdinalIgnoreCase);
        }

        var found = arguments.Contains("--gone") ? !present : present;
        return found
            ? ScriptedWinAppClient.Ok("""{"found":true,"waitedMs":5}""")
            : new WinAppResult(1, """{"found":false,"waitedMs":200,"timedOut":true}""", "");
    }
}
