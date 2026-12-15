using System.CommandLine;
using WinApp.Llm.Core;

namespace WinApp.Llm.Cli;

internal static class CliApplication
{
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var runtime = new Runtime();
        var root = BuildRoot(runtime);
        var parseResult = root.Parse(args);
        if (parseResult.Errors.Count > 0)
        {
            return CliJson.WriteError(
                args.FirstOrDefault() ?? "parse",
                new WinAppLlmException(
                    "invalid_arguments",
                    string.Join(" ", parseResult.Errors.Select(error => error.Message)),
                    "Run winapp-llm --help.",
                    2));
        }

        return await parseResult.InvokeAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static RootCommand BuildRoot(Runtime runtime)
    {
        var root = new RootCommand("Stateful, context-bounded Windows UI investigation over Microsoft winapp.");
        root.Subcommands.Add(BuildDoctor(runtime));
        root.Subcommands.Add(BuildSession(runtime));
        root.Subcommands.Add(BuildSnap(runtime));
        root.Subcommands.Add(BuildDiff(runtime));
        root.Subcommands.Add(BuildFind(runtime));
        root.Subcommands.Add(BuildRead(runtime));
        root.Subcommands.Add(BuildDo(runtime));
        root.Subcommands.Add(BuildShot(runtime));
        return root;
    }

    private static Command BuildDoctor(Runtime runtime)
    {
        var command = new Command("doctor", "Verify the installed winapp version and command schema.");
        command.SetAction(async (_, cancellationToken) => await ExecuteAsync(runtime.Store,
            "doctor",
            async () =>
            {
                var report = await runtime.Doctor.CheckAsync(cancellationToken).ConfigureAwait(false);
                return new Dictionary<string, object?>
                {
                    ["winappLlmVersion"] = report.WinappLlmVersion,
                    ["winappVersion"] = report.WinappVersion,
                    ["cliSchemaVersion"] = report.CliSchemaVersion,
                    ["requiredCommands"] = report.RequiredCommands,
                };
            }).ConfigureAwait(false));
        return command;
    }

    private static Command BuildSession(Runtime runtime)
    {
        var command = new Command("session", "Open or inspect a pinned UI investigation session.");

        var open = new Command("open", "Pin a running process and its main HWND.");
        var pid = new Option<int>("--pid") { Description = "Running process ID to pin.", Required = true };
        var titlePrefix = new Option<string?>("--title-prefix")
        {
            Description = "Require the window title to start with this text (case-insensitive).",
        };
        open.Options.Add(pid);
        open.Options.Add(titlePrefix);
        open.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(runtime.Store,
            "session.open",
            async () =>
            {
                var session = await runtime.Sessions.OpenByPidAsync(
                    parseResult.GetValue(pid), cancellationToken, parseResult.GetValue(titlePrefix)).ConfigureAwait(false);
                return SessionFields(session);
            }).ConfigureAwait(false));
        command.Subcommands.Add(open);

        var show = new Command("show", "Show the pinned target without a UI tree.");
        var showSession = SessionOption();
        show.Options.Add(showSession);
        show.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(runtime.Store,
            "session.show",
            async () =>
            {
                var session = await LoadSessionAsync(runtime.Store, parseResult.GetValue(showSession), cancellationToken).ConfigureAwait(false);
                var target = await runtime.Targets.ValidateAsync(session, cancellationToken).ConfigureAwait(false);
                var fields = SessionFields(session);
                fields["currentTitle"] = target.WindowTitle;
                fields["nextSnapshot"] = session.NextSnapshotNumber;
                return fields;
            }).ConfigureAwait(false));
        command.Subcommands.Add(show);

        var windows = new Command("windows", "List the pinned window and its owned dialogs without reading UI elements.");
        var windowsSession = SessionOption();
        windows.Options.Add(windowsSession);
        windows.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(runtime.Store,
            "session.windows",
            async () =>
            {
                var session = await LoadSessionAsync(runtime.Store, parseResult.GetValue(windowsSession), cancellationToken).ConfigureAwait(false);
                var result = await runtime.WindowInput.ListAsync(session, cancellationToken).ConfigureAwait(false);
                return new Dictionary<string, object?> { ["session"] = session.Id, ["windows"] = result.Take(16), ["total"] = result.Count };
            }).ConfigureAwait(false));
        command.Subcommands.Add(windows);

        var activate = new Command("activate", "Bring an explicit session window forward without sending input or querying UI Automation.");
        var activateSession = SessionOption();
        var activateWindow = new Option<long>("--window") { Description = "Visible session HWND to activate.", Required = true };
        activate.Options.Add(activateSession);
        activate.Options.Add(activateWindow);
        activate.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(runtime.Store,
            "session.activate",
            async () =>
            {
                var session = await LoadSessionAsync(runtime.Store, parseResult.GetValue(activateSession), cancellationToken).ConfigureAwait(false);
                var target = await runtime.WindowInput.ActivateAsync(session, parseResult.GetValue(activateWindow), cancellationToken).ConfigureAwait(false);
                return new Dictionary<string, object?> { ["session"] = session.Id, ["window"] = target };
            }).ConfigureAwait(false));
        command.Subcommands.Add(activate);

        var log = new Command("log", "Return the path to the bounded NDJSON evidence trail.");
        var logSession = SessionOption();
        log.Options.Add(logSession);
        log.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(runtime.Store,
            "session.log",
            async () =>
            {
                var session = await LoadSessionAsync(runtime.Store, parseResult.GetValue(logSession), cancellationToken).ConfigureAwait(false);
                return new Dictionary<string, object?>
                {
                    ["session"] = session.Id,
                    ["path"] = Path.Combine(session.Directory, "session.ndjson"),
                };
            }).ConfigureAwait(false));
        command.Subcommands.Add(log);
        return command;
    }

    private static Command BuildSnap(Runtime runtime)
    {
        var command = new Command("snap", "Persist a full UI snapshot and return only its digest.");
        var sessionOption = SessionOption();
        var scope = new Option<string?>("--scope") { Description = "Limit capture to an element subtree from the latest snapshot." };
        command.Options.Add(sessionOption);
        command.Options.Add(scope);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(runtime.Store,
            "snap",
            async () =>
            {
                var session = await LoadSessionAsync(runtime.Store, parseResult.GetValue(sessionOption), cancellationToken).ConfigureAwait(false);
                SnapshotScope? snapshotScope = null;
                var scopeRef = parseResult.GetValue(scope);
                if (!string.IsNullOrWhiteSpace(scopeRef))
                {
                    var latestNumber = runtime.Store.GetLatestSnapshotNumber(session)
                        ?? throw new WinAppLlmException("snapshot_required", "--scope requires an earlier snapshot.", "Run snap without --scope first.", 2);
                    var latest = await runtime.Store.LoadSnapshotAsync(session, latestNumber, cancellationToken).ConfigureAwait(false);
                    snapshotScope = runtime.Snapshots.ResolveScope(latest, scopeRef);
                }

                var snapshot = await runtime.Snapshots.TakeAsync(session, snapshotScope, persist: true, cancellationToken).ConfigureAwait(false);
                var byType = snapshot.Elements
                    .GroupBy(element => element.Type, StringComparer.Ordinal)
                    .OrderByDescending(group => group.Count())
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
                return new Dictionary<string, object?>
                {
                    ["session"] = session.Id,
                    ["snap"] = snapshot.Number,
                    ["windows"] = snapshot.Windows.Select(window => new { window.Hwnd, window.Kind, window.Title }).ToArray(),
                    ["elements"] = snapshot.Elements.Count,
                    ["byType"] = byType,
                    ["focused"] = snapshot.Focused,
                    ["hash"] = snapshot.ContentHash,
                    ["warnings"] = snapshot.Warnings,
                    ["file"] = snapshot.File,
                };
            }).ConfigureAwait(false));
        return command;
    }

    private static Command BuildDiff(Runtime runtime)
    {
        var command = new Command("diff", "Compare two disk-resident snapshots without printing either tree.");
        var sessionOption = SessionOption();
        var from = new Option<int?>("--from") { Description = "Earlier snapshot number; defaults to the previous snapshot." };
        var to = new Option<int?>("--to") { Description = "Later snapshot number; defaults to the latest snapshot." };
        var max = new Option<int>("--max") { Description = "Maximum element rows in stdout.", DefaultValueFactory = _ => 40 };
        var geometry = new Option<bool>("--geometry") { Description = "Include bounds changes." };
        command.Options.Add(sessionOption);
        command.Options.Add(from);
        command.Options.Add(to);
        command.Options.Add(max);
        command.Options.Add(geometry);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(runtime.Store,
            "diff",
            async () =>
            {
                var session = await LoadSessionAsync(runtime.Store, parseResult.GetValue(sessionOption), cancellationToken).ConfigureAwait(false);
                var latest = parseResult.GetValue(to) ?? runtime.Store.GetLatestSnapshotNumber(session)
                    ?? throw new WinAppLlmException("snapshot_required", "No snapshots exist in this session.", "Run snap twice.", 2);
                var earlier = parseResult.GetValue(from) ?? latest - 1;
                if (earlier < 1 || earlier == latest)
                {
                    throw new WinAppLlmException("invalid_arguments", "diff needs two distinct snapshot numbers.", "Run snap again or pass --from and --to.", 2);
                }

                var before = await runtime.Store.LoadSnapshotAsync(session, earlier, cancellationToken).ConfigureAwait(false);
                var after = await runtime.Store.LoadSnapshotAsync(session, latest, cancellationToken).ConfigureAwait(false);
                var diff = SnapshotDiffer.Compute(before, after, new DiffOptions(parseResult.GetValue(geometry)));
                return new Dictionary<string, object?>
                {
                    ["session"] = session.Id,
                    ["from"] = earlier,
                    ["to"] = latest,
                    ["diff"] = CliJson.Diff(diff, parseResult.GetValue(max)),
                };
            }).ConfigureAwait(false));
        return command;
    }

    private static Command BuildFind(Runtime runtime)
    {
        var command = new Command("find", "Find a small set of current elements; never prints a tree.");
        var query = new Argument<string>("text") { Description = "Text in Name, AutomationId, or control type." };
        var sessionOption = SessionOption();
        var type = new Option<string?>("--type") { Description = "Require one UIA control type." };
        var exact = new Option<bool>("--exact") { Description = "Require an exact Name or AutomationId match." };
        var inRef = new Option<string?>("--in") { Description = "Search only inside this ref from the latest snapshot." };
        var max = new Option<int>("--max") { Description = "Maximum result rows.", DefaultValueFactory = _ => 10 };
        command.Arguments.Add(query);
        command.Options.Add(sessionOption);
        command.Options.Add(type);
        command.Options.Add(exact);
        command.Options.Add(inRef);
        command.Options.Add(max);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(runtime.Store,
            "find",
            async () =>
            {
                var session = await LoadSessionAsync(runtime.Store, parseResult.GetValue(sessionOption), cancellationToken).ConfigureAwait(false);
                var result = await runtime.Find.FindAsync(
                    session,
                    parseResult.GetRequiredValue(query),
                    new FindOptions(
                        parseResult.GetValue(max),
                        parseResult.GetValue(type),
                        parseResult.GetValue(exact),
                        parseResult.GetValue(inRef)),
                    cancellationToken).ConfigureAwait(false);
                return new Dictionary<string, object?>
                {
                    ["session"] = session.Id,
                    ["matches"] = result.Matches.Select(CliJson.Element).ToArray(),
                    ["total"] = result.Total,
                    ["ambiguous"] = result.Ambiguous,
                    ["truncated"] = result.Truncated,
                };
            }).ConfigureAwait(false));
        return command;
    }

    private static Command BuildRead(Runtime runtime)
    {
        var command = new Command("read", "Read properties or text for one ref.");
        var elementRef = new Argument<string>("ref") { Description = "Selector returned by find or diff." };
        var sessionOption = SessionOption();
        var properties = new Option<string?>("--props") { Description = "Comma-separated property names." };
        var text = new Option<bool>("--text") { Description = "Read text/value through winapp get-value." };
        command.Arguments.Add(elementRef);
        command.Options.Add(sessionOption);
        command.Options.Add(properties);
        command.Options.Add(text);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteAsync(runtime.Store,
            "read",
            async () =>
            {
                var session = await LoadSessionAsync(runtime.Store, parseResult.GetValue(sessionOption), cancellationToken).ConfigureAwait(false);
                var propertyNames = (parseResult.GetValue(properties) ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var result = await runtime.Read.ReadAsync(
                    session,
                    parseResult.GetRequiredValue(elementRef),
                    propertyNames,
                    parseResult.GetValue(text),
                    cancellationToken).ConfigureAwait(false);
                var fields = new Dictionary<string, object?>
                {
                    ["session"] = session.Id,
                    ["ref"] = result.Ref,
                    ["data"] = result.Data,
                };
                if (result.ReboundFrom is not null)
                {
                    fields["reboundFrom"] = result.ReboundFrom;
                }

                if (result.UnavailableProperties is not null)
                {
                    fields["unavailableProperties"] = result.UnavailableProperties;
                }

                return fields;
            }).ConfigureAwait(false));
        return command;
    }

    private static Command BuildDo(Runtime runtime)
    {
        var command = new Command("do", "Capture before/action/after evidence and return a bounded verified diff.");
        command.Subcommands.Add(BuildDoAction(runtime, "invoke", "Invoke one UIA element.", requiresRef: true, valueName: null));
        command.Subcommands.Add(BuildDoAction(runtime, "expand", "Expand one UIA control and verify the result.", requiresRef: true, valueName: null));
        command.Subcommands.Add(BuildDoAction(runtime, "collapse", "Collapse one UIA control and verify the result.", requiresRef: true, valueName: null));
        command.Subcommands.Add(BuildDoAction(runtime, "set-value", "Set one UIA value.", requiresRef: true, valueName: "value"));
        command.Subcommands.Add(BuildDoAction(runtime, "keys", "Send keys to the focused or selected element.", requiresRef: false, valueName: "keys"));
        command.Subcommands.Add(BuildDoAction(runtime, "click", "Click one element with real mouse input.", requiresRef: true, valueName: null));
        command.Subcommands.Add(BuildDoAction(runtime, "click-point", "Click one screen point inside an element with real mouse input, e.g. on a custom-drawn canvas.", requiresRef: true, valueName: "point"));
        command.Subcommands.Add(BuildDoAction(runtime, "ctrl-hover", "Move inside an element with Ctrl held and capture a preview before release. Uses real keyboard and mouse input.", requiresRef: true, valueName: "point"));
        command.Subcommands.Add(BuildDoAction(runtime, "hover-point", "Move the pointer to a screen point inside an element.", requiresRef: true, valueName: "point"));
        command.Subcommands.Add(BuildDoAction(runtime, "hover-path", "Move across points while holding a key.", requiresRef: true, valueName: "path"));
        command.Subcommands.Add(BuildWindowInput(runtime, click: true));
        command.Subcommands.Add(BuildWindowInput(runtime, click: false));
        return command;
    }

    private static Command BuildWindowInput(Runtime runtime, bool click)
    {
        string name = click ? "window-click" : "window-keys";
        var command = new Command(name, "Use real input and capture window evidence without inspecting element properties.");
        var value = new Argument<string>(click ? "point" : "keys")
        {
            Description = click ? "Physical pixel x,y relative to the target window." : "Keys to send to the target window.",
        };
        var sessionOption = SessionOption();
        var hwnd = new Option<long?>("--window") { Description = "An owned dialog HWND. Defaults to the main window." };
        var allowInput = new Option<bool>("--allow-input") { Description = "Assert explicit user approval for real input." };
        var shift = new Option<bool>("--shift") { Description = "Hold Shift during the click." };
        var settle = new Option<int>("--settle-ms") { DefaultValueFactory = _ => 500, Description = "Delay before the after capture." };
        var expect = new Option<string?>("--expect-window") { Description = "Require a window with this exact title after delivery." };
        command.Arguments.Add(value);
        command.Options.Add(sessionOption);
        command.Options.Add(hwnd);
        command.Options.Add(allowInput);
        command.Options.Add(settle);
        command.Options.Add(expect);
        if (click)
        {
            command.Options.Add(shift);
        }

        command.SetAction(async (parseResult, cancellationToken) =>
        {
            try
            {
                var session = await LoadSessionAsync(runtime.Store, parseResult.GetValue(sessionOption), cancellationToken).ConfigureAwait(false);
                var result = await runtime.WindowInput.RunAsync(session, new WindowInputRequest(
                    parseResult.GetRequiredValue(value), parseResult.GetValue(hwnd), click,
                    click && parseResult.GetValue(shift), parseResult.GetValue(allowInput),
                    parseResult.GetValue(settle), parseResult.GetValue(expect)), cancellationToken).ConfigureAwait(false);
                CliJson.WriteResult("do", result.Ok, new Dictionary<string, object?>
                {
                    ["session"] = session.Id, ["action"] = name, ["targetHwnd"] = result.Hwnd,
                    ["beforeShot"] = result.Before, ["afterShot"] = result.After,
                    ["opened"] = result.Opened, ["closed"] = result.Closed,
                    ["expectedWindowPresent"] = result.ExpectedWindowPresent,
                });
                return result.Ok ? 0 : 1;
            }
            catch (WinAppLlmException exception)
            {
                return CliJson.WriteError("do", exception);
            }
        });
        return command;
    }

    private static Command BuildDoAction(
        Runtime runtime,
        string action,
        string description,
        bool requiresRef,
        string? valueName)
    {
        var command = new Command(action, description);
        Argument<string>? elementRef = null;
        if (requiresRef)
        {
            elementRef = new Argument<string>("ref")
            {
                Description = action == "invoke"
                    ? "Selector returned by find or diff, or an exact visible name with --window."
                    : "Selector returned by find or diff.",
            };
            command.Arguments.Add(elementRef);
        }

        Argument<string>? value = null;
        if (valueName is not null)
        {
            value = new Argument<string>(valueName)
            {
                Description = action switch
                {
                    "keys" => "Keys or text to send.",
                    "click-point" or "ctrl-hover" or "hover-point" => "Screen point x,y in physical pixels (as in BoundingRectangle); must lie inside the ref's bounds.",
                    _ => "Value to set.",
                },
            };
            command.Arguments.Add(value);
        }

        var heldKey = new Option<string?>("--hold-key") { Description = "Letter held while moving across the path." };
        if (action == "hover-path") command.Options.Add(heldKey);
        var rightClick = new Option<bool>("--right") { Description = "Send a right click at the validated point." };
        if (action == "click-point") command.Options.Add(rightClick);
        var supportsWindow = action is "invoke" or "click-point" or "ctrl-hover" or "hover-point" or "hover-path";
        var window = new Option<long?>("--window") { Description = "Resolve the ref only in this HWND from find or snap." };
        if (supportsWindow) command.Options.Add(window);
        var container = new Option<string?>("--in")
        {
            Description = "With --window, find the exact command name inside this container ref.",
        };
        if (action == "invoke") command.Options.Add(container);
        var target = new Option<string?>("--target") { Description = "Element ref that receives keys; defaults to the focused element." };
        var sessionOption = SessionOption();
        var expect = new Option<string[]>("--expect")
        {
            Description = "One clause per --expect; repeat for more, all must hold. Forms: appears:<text> | appears:window:<title> | gone:<ref> | value:<ref>=<text> | toggle:<ref>=on|off|indeterminate | expand:<ref>=expanded|collapsed | exits:process",
        };
        var timeout = new Option<int>("--timeout") { Description = "Milliseconds to wait for --expect clauses; without --expect the settle wait is min(--timeout, 1500).", DefaultValueFactory = _ => 5000 };
        var shift = new Option<bool>("--shift") { Description = "Hold Shift for the duration of the point click." };
        if (action == "click-point")
        {
            command.Options.Add(shift);
        }

        var allowInput = new Option<bool>("--allow-input") { Description = "Assert that the user approved real mouse or SendInput control." };
        var via = new Option<string>("--via") { Description = "Key transport: post-message or send-input.", DefaultValueFactory = _ => "post-message" };
        var max = new Option<int>("--max") { Description = "Maximum diff rows in stdout.", DefaultValueFactory = _ => 20 };
        if (action == "keys")
        {
            command.Options.Add(target);
            command.Options.Add(via);
        }

        command.Options.Add(sessionOption);
        command.Options.Add(expect);
        command.Options.Add(timeout);
        var realInput = action is "click" or "click-point" or "ctrl-hover" or "hover-point" or "hover-path" or "keys";
        if (realInput)
        {
            command.Options.Add(allowInput);
        }

        command.Options.Add(max);
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var refValue = elementRef is null ? parseResult.GetValue(target) : parseResult.GetRequiredValue(elementRef);
            var valueValue = value is null ? null : parseResult.GetRequiredValue(value);
            return await ExecuteDoAsync(
                runtime,
                parseResult.GetValue(sessionOption),
                new DoRequest(
                    action,
                    refValue,
                    valueValue,
                    parseResult.GetValue(expect) ?? [],
                    parseResult.GetValue(timeout),
                    realInput && parseResult.GetValue(allowInput),
                    action == "keys" ? parseResult.GetValue(via) ?? "post-message" : "post-message",
                    parseResult.GetValue(max),
                    action == "hover-path" ? parseResult.GetValue(heldKey) : null,
                    action == "click-point" && parseResult.GetValue(rightClick),
                    supportsWindow ? parseResult.GetValue(window) : null,
                    action == "invoke" ? parseResult.GetValue(container) : null,
                    HoldShift: action == "click-point" && parseResult.GetValue(shift)),
                cancellationToken).ConfigureAwait(false);
        });
        return command;
    }

    private static Command BuildShot(Runtime runtime)
    {
        var command = new Command("shot", "Capture compact visual evidence to the session directory.");
        var elementRef = new Argument<string?>("ref")
        {
            Description = "Optional element ref from the latest snapshot.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var sessionOption = SessionOption();
        var window = new Option<long?>("--window") { Description = "Capture this HWND instead of the main window." };
        var screen = new Option<bool>("--screen") { Description = "Capture the screen after foregrounding the target window." };
        var output = new Option<string?>("--out") { Description = "Explicit output PNG path." };
        var nativeWindow = new Option<bool>("--native-window") { Description = "Capture the foreground window by HWND without querying UI Automation. Requires --screen." };
        command.Arguments.Add(elementRef);
        command.Options.Add(sessionOption);
        command.Options.Add(window);
        command.Options.Add(screen);
        command.Options.Add(output);
        command.Options.Add(nativeWindow);
        command.SetAction(async (parseResult, cancellationToken) => await ExecuteShotAsync(
            runtime,
            parseResult.GetValue(sessionOption),
            new ShotRequest(
                parseResult.GetValue(elementRef),
                parseResult.GetValue(window),
                parseResult.GetValue(screen),
                parseResult.GetValue(output),
                parseResult.GetValue(nativeWindow)),
            cancellationToken).ConfigureAwait(false));
        return command;
    }

    private static Option<string?> SessionOption() => new("--session", "-s")
    {
        Description = "Session ID; defaults to WINAPP_LLM_SESSION.",
    };

    private static async Task<SessionDocument> LoadSessionAsync(
        SessionStore store,
        string? optionValue,
        CancellationToken cancellationToken)
    {
        var id = optionValue ?? Environment.GetEnvironmentVariable("WINAPP_LLM_SESSION");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new WinAppLlmException(
                "session_required",
                "Pass --session <id> or set WINAPP_LLM_SESSION.",
                "Run winapp-llm session open --pid <pid>.",
                2);
        }

        return await store.LoadAsync(id, cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, object?> SessionFields(SessionDocument session) => new()
    {
        ["session"] = session.Id,
        ["pid"] = session.ProcessId,
        ["hwnd"] = session.MainHwnd,
        ["process"] = session.ProcessName,
        ["title"] = session.InitialWindowTitle,
        ["store"] = session.Directory,
    };

    private static async Task<int> ExecuteAsync(
        SessionStore store,
        string command,
        Func<Task<IReadOnlyDictionary<string, object?>>> operation)
    {
        try
        {
            var fields = await operation().ConfigureAwait(false);
            await TryAppendLogAsync(store, command, fields).ConfigureAwait(false);
            CliJson.WriteSuccess(command, fields);
            return 0;
        }
        catch (WinAppLlmException exception)
        {
            return CliJson.WriteError(command, exception);
        }
        catch (OperationCanceledException)
        {
            return CliJson.WriteError(command, new WinAppLlmException("cancelled", "The command was cancelled.", null, 1));
        }
        catch (Exception exception)
        {
            return CliJson.WriteError(
                command,
                new WinAppLlmException("internal_error", exception.Message, "Retry with a fresh session.", 1, exception));
        }
    }

    private static async Task<int> ExecuteDoAsync(
        Runtime runtime,
        string? sessionId,
        DoRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = await LoadSessionAsync(runtime.Store, sessionId, cancellationToken).ConfigureAwait(false);
            var result = await runtime.Do.RunAsync(session, request, cancellationToken).ConfigureAwait(false);
            var fields = new Dictionary<string, object?>
            {
                ["session"] = session.Id,
                ["action"] = result.Action,
                ["tier"] = result.Tier,
                ["target"] = result.Target,
            };
            if (result.Point is not null)
            {
                fields["point"] = result.Point;
            }

            fields["before"] = result.Before;
            fields["delivered"] = result.Delivered;
            fields["after"] = result.After;
            fields["diff"] = result.Diff;
            fields["expect"] = result.Expect;
            fields["settle"] = result.Settle;
            fields["paused"] = result.Paused;
            fields["evidence"] = result.Evidence;
            fields["warnings"] = result.Warnings;
            CliJson.WriteResult("do", result.ExitCode == 0, fields);
            return result.ExitCode;
        }
        catch (WinAppLlmException exception)
        {
            return CliJson.WriteError("do", exception);
        }
        catch (OperationCanceledException)
        {
            return CliJson.WriteError("do", new WinAppLlmException("cancelled", "The command was cancelled.", null, 1));
        }
        catch (Exception exception)
        {
            return CliJson.WriteError(
                "do",
                new WinAppLlmException("internal_error", exception.Message, "Retry with a fresh session.", 1, exception));
        }
    }

    private static async Task<int> ExecuteShotAsync(
        Runtime runtime,
        string? sessionId,
        ShotRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = await LoadSessionAsync(runtime.Store, sessionId, cancellationToken).ConfigureAwait(false);
            if (request.NativeWindow)
            {
                if (!request.Screen || request.Ref is not null)
                {
                    throw new WinAppLlmException("invalid_arguments", "--native-window requires --screen without an element ref.", null, 2);
                }

                var hwnd = request.Hwnd ?? session.MainHwnd;
                var windows = await runtime.WindowInput.ListAsync(session, cancellationToken).ConfigureAwait(false);
                if (!windows.Any(window => window.Hwnd == hwnd && window.Foreground))
                {
                    throw new WinAppLlmException("foreground_not_target", "The requested window is not a foreground window in this session.", null, 2);
                }
            }

            var result = await runtime.Shots.CaptureAsync(session, request, cancellationToken).ConfigureAwait(false);
            CliJson.WriteSuccess("shot", new Dictionary<string, object?>
            {
                ["session"] = session.Id,
                ["path"] = result.Path,
                ["width"] = result.Width,
                ["height"] = result.Height,
                ["hwnd"] = result.Hwnd,
                ["ref"] = result.Ref,
                ["windowTitle"] = result.WindowTitle,
                ["foregroundChanged"] = result.ForegroundChanged,
            });
            return 0;
        }
        catch (WinAppLlmException exception)
        {
            return CliJson.WriteError("shot", exception);
        }
        catch (OperationCanceledException)
        {
            return CliJson.WriteError("shot", new WinAppLlmException("cancelled", "The command was cancelled.", null, 1));
        }
        catch (Exception exception)
        {
            return CliJson.WriteError(
                "shot",
                new WinAppLlmException("internal_error", exception.Message, "Retry with a fresh session.", 1, exception));
        }
    }

    private static async Task TryAppendLogAsync(
        SessionStore store,
        string command,
        IReadOnlyDictionary<string, object?> fields)
    {
        if (!fields.TryGetValue("session", out var sessionValue) || sessionValue is not string sessionId)
        {
            return;
        }

        try
        {
            var session = await store.LoadAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            await store.AppendLogAsync(session, new
            {
                at = DateTimeOffset.UtcNow,
                command,
                ok = true,
                result = fields,
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or WinAppLlmException)
        {
            Console.Error.WriteLine($"winapp-llm warning: session log was not updated: {exception.Message}");
        }
    }

    private sealed class Runtime
    {
        public Runtime()
        {
            Client = new WinAppClient();
            Store = new SessionStore();
            Targets = new TargetValidator(Client);
            Sessions = new SessionManager(Client, Store);
            Snapshots = new SnapshotService(Client, Store, Targets);
            Doctor = new DoctorService(Client);
            Find = new FindService(Client, Store, Snapshots);
            Read = new ReadService(Client, Targets, Store);
            Shots = new ShotService(Client, Store);
            Do = new DoService(Client, Store, Snapshots, Shots);
            WindowInput = new WindowInputService(Client, Store, Targets, Shots);
        }

        public IWinAppClient Client { get; }
        public SessionStore Store { get; }
        public TargetValidator Targets { get; }
        public SessionManager Sessions { get; }
        public SnapshotService Snapshots { get; }
        public DoctorService Doctor { get; }
        public FindService Find { get; }
        public ReadService Read { get; }
        public ShotService Shots { get; }
        public DoService Do { get; }
        public WindowInputService WindowInput { get; }
    }
}
