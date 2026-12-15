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

    public DoTestHost(Process? pinnedProcess = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "winapp-llm-tests", Guid.NewGuid().ToString("N"));
        Store = new SessionStore(Root);
        using var current = Process.GetCurrentProcess();
        var process = pinnedProcess ?? current;
        Session = Store.CreateAsync(
            new TargetStatus(process.Id, "test", MainHwnd, "Test Window"),
            process.StartTime.ToUniversalTime().Ticks,
            ownsProcess: false,
            CancellationToken.None).GetAwaiter().GetResult();

        Trees[MainHwnd] = DefaultTree();
        var pid = process.Id;
        Client
            .On("status", _ => ScriptedWinAppClient.Ok(
                $$"""{"processId":{{pid}},"processName":"test","windowTitle":"Test Window","hwnd":{{MainHwnd}} }"""))
            .On("list-windows", _ => ScriptedWinAppClient.Ok(WindowsJson()))
            .On("--cli-schema", _ => ScriptedWinAppClient.Ok(UpstreamSupportsClickAt
                ? """{"schemaVersion":"1.0","subcommands":{"click":{"options":{"--window":{},"--at":{}}},"invoke":{"options":{"--action":{}}},"hover":{"options":{"--window":{},"--at":{},"--path":{},"--hold-key":{}}}}}"""
                : """{"schemaVersion":"1.0","subcommands":{"click":{"options":{"--window":{}}},"invoke":{"options":{"--action":{}}}}}"""))
            .On("inspect", arguments =>
            {
                BeforeInspect?.Invoke();
                return Inspect(arguments);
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

    /// <summary>Whether the scripted <c>ui --cli-schema</c> advertises <c>click --at</c> (winapp 0.8.0 and newer).</summary>
    public bool UpstreamSupportsClickAt { get; set; } = true;

    public static string Element(
        string type,
        string name,
        string selector,
        string? automationId = null,
        string? value = null,
        string? toggleState = null,
        string children = "[]",
        int x = 1,
        int y = 1,
        int width = 10,
        int height = 10,
        bool enabled = true,
        bool offscreen = false,
        bool invokable = false,
        string? expandState = null) =>
        $$"""
        {"type":"{{type}}","name":"{{name}}","selector":"{{selector}}","automationId":{{JsonSerializer.Serialize(automationId)}},"value":{{JsonSerializer.Serialize(value)}},"toggleState":{{JsonSerializer.Serialize(toggleState)}},"expandState":{{JsonSerializer.Serialize(expandState)}},"isEnabled":{{JsonSerializer.Serialize(enabled)}},"isOffscreen":{{JsonSerializer.Serialize(offscreen)}},"isInvokable":{{JsonSerializer.Serialize(invokable)}},"x":{{x}},"y":{{y}},"width":{{width}},"height":{{height}},"children":{{children}}}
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
        var pid = Session.ProcessId;
        return "[" + string.Join(',', Windows.Select(window =>
            $$"""{"hwnd":{{window.Hwnd}},"processId":{{pid}},"title":{{JsonSerializer.Serialize(window.Title)}},"className":"W","width":800,"height":600,"ownerHwnd":0,"isForeground":true}""")) + "]";
    }

    /// <summary>Whole-window inspect, or (like upstream <c>ui inspect &lt;selector&gt;</c>) only the matching elements.</summary>
    private WinAppResult Inspect(IReadOnlyList<string> arguments)
    {
        var hwnd = ScriptedWinAppClient.HwndOf(arguments);
        var tree = Trees.GetValueOrDefault(hwnd, "[]");
        var selector = arguments[2];
        if (selector.StartsWith('-'))
        {
            return ScriptedWinAppClient.Ok(InspectJson(hwnd, tree));
        }

        using var document = JsonDocument.Parse(tree);
        var matches = new List<string>();
        CollectBySelector(document.RootElement, selector, matches);
        return matches.Count == 0
            ? ScriptedWinAppClient.Error("element_not_found", $"No element matches {selector}.")
            : ScriptedWinAppClient.Ok(InspectJson(hwnd, "[" + string.Join(',', matches) + "]"));
    }

    private static void CollectBySelector(JsonElement elements, string selector, ICollection<string> matches)
    {
        foreach (var element in elements.EnumerateArray())
        {
            if (element.GetProperty("selector").GetString() == selector)
            {
                matches.Add(element.GetRawText());
            }

            CollectBySelector(element.GetProperty("children"), selector, matches);
        }
    }

    private static string InspectJson(long hwnd, string elements) =>
        $$"""{"windows":[{"hwnd":{{hwnd}},"elements":{{elements}} }]}""";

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
