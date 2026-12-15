# winapp-llm

`winapp-llm` is a stateful, context-bounded CLI for investigating live Windows
desktop applications with coding agents such as Codex and Claude.

It runs on top of Microsoft's [`winapp`](https://github.com/microsoft/winappCli)
CLI. `winapp` supplies UI Automation, screenshots, targeting, and safe input
delivery. `winapp-llm` adds the workflow an LLM needs during development:

- a session pinned to one PID and main HWND;
- full UI snapshots kept on disk instead of copied into model context;
- small `find` and `read` results;
- selector-first, field-level UI diffs that suppress RuntimeId-only churn;
- one atomic `do` transaction: snapshot, action, wait, snapshot, diff;
- explicit safety gates for real mouse and keyboard input;
- an NDJSON evidence trail that can be attached to an issue.

For agent-driven investigation, `winapp` is an implementation dependency, not
a fallback interface. If `winapp-llm` lacks an operation, report or add that
capability rather than bypassing the session, evidence, and safety contract.

This is for live issue reproduction and verification before a permanent UI test
is justified. It does not replace FlaUI, WinAppDriver, or another repeatable test
framework when a regression belongs in the suite.

## Why it exists

On a large real-world desktop window, raw `winapp ui inspect --depth 25 --json`
returned 983 elements and about 875 KB of JSON—roughly 250,000 tokens. The same state through
`winapp-llm snap` returns a digest of about 190 tokens and stores the complete
tree in the session directory.

The primary value is not formatting. `do` keeps the critical sequence inside
one process:

```text
before snapshot -> action -> expectation/settle -> after snapshot -> diff
```

The model receives the verified change, while transient menus and dialogs are
captured before another reasoning round can dismiss them.

## Install winapp-llm

On Windows 10 19041 or newer, install the pinned v0.3.0 release from PowerShell:

```powershell
irm https://raw.githubusercontent.com/Alpine-Land-Information-Services/winapp-llm/v0.3.0/install.ps1 | iex
```

The installer downloads and verifies the self-contained `win-x64` release,
installs `winapp-llm.exe` and its license under
`%LOCALAPPDATA%\Programs\winapp-llm`, adds that directory to the user and
current-process `PATH`, and runs `winapp-llm doctor`. If Microsoft `winapp` is
missing or older than 0.8.0, the installer installs or upgrades it through
WinGet. The installer requires no administrator access, npm, or .NET installation.
Optional gestures may require a custom upstream build.

For a manual installation, download `winapp-llm-v0.3.0-win-x64.zip` from the
[latest GitHub release](https://github.com/Alpine-Land-Information-Services/winapp-llm/releases/latest),
extract it, put the directory on `PATH`, and install Microsoft `winapp` 0.6.1
or newer if needed (`do click-point` needs 0.8.0 or newer):

```powershell
winget install --id Microsoft.WinAppCli --exact
winapp-llm doctor
```

To build from source instead, install the .NET 10 SDK and run:

```powershell
git clone https://github.com/Alpine-Land-Information-Services/winapp-llm.git
Set-Location .\winapp-llm
dotnet build .\winapp-llm.slnx -c Debug
```

## Build

```powershell
dotnet build .\winapp-llm.slnx -c Debug
dotnet test .\winapp-llm.slnx -c Debug
```

Run from the build output:

```powershell
$cli = '.\src\WinApp.Llm\bin\Debug\net10.0-windows10.0.19041.0\winapp-llm.exe'
& $cli doctor
```

Publish a self-contained executable:

```powershell
dotnet publish .\src\WinApp.Llm\WinApp.Llm.csproj `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -o .\artifacts\publish
```

## Quick start

Open the target application, find its PID, and create a pinned session:

```powershell
$opened = winapp-llm session open --pid 57644 | ConvertFrom-Json
$session = $opened.session
```

Read-only discovery stays small:

```powershell
winapp-llm snap -s $session
winapp-llm find File -s $session --type MenuItem --exact --max 5
winapp-llm read x85DC5159F260AF0CEEFAF2D98EB7151A `
    -s $session --props ExpandCollapseState,IsEnabled
```

Once a snapshot exists, `find` searches that disk-resident state locally,
including element values such as value-backed grid cells. This avoids another
UIA walk and makes controls with empty or synthetic names discoverable. Run
`snap` first when the application may have changed outside `winapp-llm`; before
the first snapshot, `find` falls back to a fresh upstream search. An empty
search is a successful result with `matches: []`.

If a selector was re-created between `find` and `read`, `read` makes one
bounded attempt to rebind it through the latest saved snapshot and a fresh
search. A successful retry returns the new `ref` plus `reboundFrom`; ambiguous
matches are never guessed.

Perform an action with a verifiable outcome:

```powershell
winapp-llm do set-value <selector> 'Draft' -s $session `
    --expect 'value:<selector>=Draft'
winapp-llm do invoke <button-selector> -s $session --expect 'appears:Saved'
winapp-llm do expand <combo-selector> -s $session --expect 'appears:Choice'
winapp-llm do collapse <combo-selector> -s $session
winapp-llm do invoke <close-selector> -s $session --expect 'exits:process'
```

Expand and collapse verify the control state and require winapp 0.7.0 or
newer. Use `exits:process` when the intended outcome is for the pinned
application to quit.

Prefer `--expect` whenever the intended result is known. Without it, `do` must
take at least two additional scoped snapshots to detect a stable UI state.
`value:<ref>=...` verifies the value itself, not framework-specific side
effects: UIA ValuePattern may not raise the same KeyDown/TextChanged path as a
user. For search, filtering, or validation scenarios, also expect the resulting
UI state and use `keys` when actual text-input events are required.

Use an explicit Windows virtual-key code for application shortcuts that
listen for key-down or key-up events. A bare letter is parsed as text and may
be sent as a Unicode character, depending on the keyboard layout. With the
user's approval for real input, send C with:

```powershell
winapp-llm do keys 'vk=0x43' --via send-input -s $session --allow-input
```

Use `vk=0x59` for Y. Verify the shortcut's effect in the application.

Click a chosen point inside a custom-drawn surface, such as a map or drawing
canvas that UI Automation exposes as a single pane:

```powershell
winapp-llm read <canvas-selector> -s $session --props BoundingRectangle
winapp-llm do click-point <canvas-selector> 640,480 -s $session `
    --allow-input --expect 'appears:1 feature selected'
```

The point is in physical screen pixels, the same space as `BoundingRectangle`
(`x,y,width,height`); it is not a map or document coordinate, so derive it from
the current view. `click-point` sends real mouse input and therefore needs
`--allow-input`. It refuses, without sending input, when the selector is
missing or ambiguous, the element is disabled or offscreen, the point lies
outside the element, or the element moved or changed between the before
snapshot and delivery. Keep the window and layout stationary, and always verify
the resulting application state: bounds cannot prove which control received the
click, and a window that moved after you read the rectangle shifts where the
point lands. The result's `point.targetBounds` reports the rectangle the point
was checked against.

Pass `--shift` for a Shift-click with a build supporting `ui click --shift`.
This option requires a left click and cannot be combined with `--right`.

Pass `--right` to open a context menu at the chosen point:

```powershell
winapp-llm do click-point <canvas-selector> 640,480 -s $session --right --allow-input `
    --expect 'appears:Context menu'
```

Right clicks use the same target and approval checks as left clicks and require
the upstream `click --right` option.

If an owned popup and its parent expose the same ref, pass `--window <hwnd>`
with the popup HWND from `find` or `snap` to a point action. The ref must be
unique inside that window. For example:

```powershell
winapp-llm do click-point <popup-ref> 640,480 --window 5151 -s $session --allow-input
```

For an invokable menu command, `do invoke Save --window 5151 -s $session`
resolves a unique exact accessible name inside the popup and uses UI
Automation without focusing the popup. This needs upstream `invoke --action`.

For a command whose toolbar IDs change when the panel is rebuilt, scope the
invocation to a stable container:

```powershell
winapp-llm do invoke Save --window 4242 --in DocumentEditor -s $session
```

Use the command's exact accessible name and the container ref from `find`.
The container needs a unique AutomationId. The command is invoked through its
current UI Automation selector. This form needs upstream `search --root` and
`invoke --root --action`.

To move the pointer without clicking, use `do hover-point <canvas-selector> 640,480 -s $session --allow-input`. It uses the same target, bounds, foreground, and input-approval checks as `click-point`, and requires upstream `hover --at`. It does not hold a key during pointer movement. Verify the application state after the move.

To hold a letter while moving through multiple points, use `do hover-path <canvas-selector> "100,200 300,200" --hold-key h -s $session --allow-input`. This requires a WinApp build supporting `hover --path` and `--hold-key`. The key is released after the gesture; if release fails, release it manually.

Use `winapp-llm do ctrl-hover <ref> 640,480 -s <session> --allow-input` with
explicit approval for mouse and keyboard control. It moves once without a click.
Inspect `evidence.preview` for the visible window while Ctrl was held. Keep the
window unobscured. This optional action requires a local WinApp CLI build with
`ui hover --ctrl-preview`. Standard 0.8.0 lacks this option and the wrapper
refuses before input.

For window-relative input without inspecting elements, see
[window-based input](docs/contract.md#window-based-input). Both `window-click`
and `window-keys` require explicit approval and a compatible WinApp build.

`click-point` requires Microsoft `winapp` 0.8.0 or newer and reports
`upstream_unsupported` on older versions; upgrade with
`winget upgrade --id Microsoft.WinAppCli --exact`.

Compare stored snapshots or locate the evidence log:

```powershell
winapp-llm diff -s $session --from 1 --to 2 --max 20
winapp-llm session log -s $session
```

Every successful command writes one compact JSON value to stdout. Operational
errors also use JSON and stable error codes. Full snapshot and image artifacts
remain under `%LOCALAPPDATA%\winapp-llm\sessions\<session-id>\`.

Diff output spends its `--max` budget on field changes before added or removed
peers. Re-created selectors are treated as identity metadata, not as visible UI
changes; a position-stable sibling fallback pairs unnamed controls only when it
can do so without guessing.

## Safety

Read-only operations do not synthesize input. UIA state changes are logged.
Real mouse input and `SendInput` are refused unless `--allow-input` is present.
The calling agent must obtain explicit user confirmation before adding that
flag. The upstream foreground and interactive-desktop guards still apply.
`shot --screen` also foregrounds the target window and reports that fact as
`foregroundChanged: true`; ordinary window and element shots do not.

`winapp-llm` never automatically answers a newly opened destructive confirmation
dialog. Snapshot artifacts may contain visible UI names and values; they remain
local unless a developer deliberately shares them.

## Agent skill

The portable companion skill is in [`skills/winapp-llm/SKILL.md`](skills/winapp-llm/SKILL.md).
It teaches Codex or Claude to prefer `find`, `read`, `do`, and `shot`, keep trees
out of context, distinguish delivery from verification, and respect input
confirmation boundaries.

For Codex, ask it to install the skill directly:

```text
Use skill-installer to install the winapp-llm skill from
https://github.com/Alpine-Land-Information-Services/winapp-llm/tree/main/skills/winapp-llm
```

For Claude Code, clone or download this repository and copy
`skills/winapp-llm` to `.claude/skills/winapp-llm` in one project or to
`~/.claude/skills/winapp-llm` for all projects. Keep the destination folder
named `winapp-llm`. If the top-level skills directory did not exist when Claude
started, restart it once; otherwise changes are detected in the current
session. Verify with `/skills`, then invoke `/winapp-llm`.

## Evaluation guidance

Automated tests use synthetic, application-neutral UIA responses. For manual
evaluation, choose any disposable desktop application and exercise a varied set
of observable scenarios: a transient popup, a toggled state, a modal dialog, a
visual repaint, and a repeated window transition.

Record UI-tool output tokens, tool calls, wall time, whether a
before/action/after record was produced, and any claim about UI state that was
not actually observed. The initial acceptance target is under 15,000 UI-tool
tokens per confirmed reproduction with zero full-tree dumps.

## Design contract

Command semantics, JSON envelopes, identity rules, safety tiers, and shared core
entry points are defined in [`docs/contract.md`](docs/contract.md). Update that
contract before changing a public shape.
