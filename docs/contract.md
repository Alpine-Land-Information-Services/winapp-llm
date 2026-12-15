# winapp-llm v1 contract

This file is the shared implementation contract. Change it before changing a
public command or JSON shape.

## Product boundary

`winapp-llm` shells out to Microsoft `winapp >= 0.6.1`. It owns sessions,
disk-resident snapshots, element matching, diffs, bounded output, verification,
and the real-input gate. It does not implement UI Automation or input injection.
`do click-point` and `do hover-point` need `winapp >= 0.8.0`; `do expand` and `do collapse` need
`winapp >= 0.7.0`. Support is detected at run time without raising the general
minimum.

No command prints a UI tree. Output is one compact JSON value on stdout. A
bounded digest is returned when evidence is larger than the requested `--max`;
the complete artifact remains in the session directory.

## Common envelope

Every response contains `schema`, `ok`, and `command`:

```json
{"schema":"winapp-llm/v1","ok":true,"command":"snap"}
```

`ok` describes the command's end-to-end outcome, not merely whether input was
delivered. In particular, `do` returns `ok: false` when delivery fails or an
expectation is unmet, alongside its normal after snapshot and diff.

Errors are stable and actionable:

```json
{"schema":"winapp-llm/v1","ok":false,"command":"snap","error":{"code":"target_changed","message":"The pinned window is no longer owned by the original process.","recoveryHint":"Open a new session."}}
```

## Sessions

`session open --pid <pid>` pins the process and its main HWND. Session IDs are
explicit through `-s` or `WINAPP_LLM_SESSION`. State lives under
`%LOCALAPPDATA%\winapp-llm\sessions\<session-id>\`.

Use `session open --pid <pid> --title-prefix <prefix>` when the process can
show transient startup windows. Only titles with the given case-insensitive
prefix are eligible. If none matches, the command returns `window_not_found`
and creates no session. Retry once the expected window is ready.

Each command verifies that the pinned PID and HWND still identify the same
target. Snapshots may contain visible UI names and values; they remain local.
Password redaction is inherited from upstream `winapp`.

## Commands

### doctor

Checks `winapp >= 0.6.1` and required commands/options in `ui --cli-schema`.
The report includes both `winappLlmVersion` and `winappVersion` so a local
installation can be verified without inspecting executable metadata.

### snap

Captures `list-windows`, full-depth `inspect`, and focused state to a numbered
JSON artifact. It returns a digest with snapshot number, window count, element
count, type counts, focused element, warnings, and artifact path. The default
retention is the latest 20 snapshots.

### diff

Compares two snapshots. Primary identity is `selector`. Re-created peers are
first re-paired by structural identity: when `automationId` is present the
volatile name is excluded; otherwise the name is retained. Remaining unique or
position-stable sibling groups may be paired by traversal ordinal, but
multi-element groups without stable `x/y` positions are left unmatched rather
than guessed. A selector/RuntimeId change alone is not a visible field change.
Geometry is excluded unless `--geometry` is present. Results are capped by
`--max`, with field changes receiving the output budget before additions and
removals, and include the total and truncation state.

### find and read

`find <text>` searches the latest retained snapshot when one exists and returns
at most `--max` compact rows. It matches names, automation IDs, types, and
values, so value-backed DevExpress cells remain discoverable. Before the first
snapshot it falls back to a fresh upstream search. A valid empty upstream
result is success even when upstream exits nonzero. Run `snap` first when UI
state may have changed outside `do`. Rows expose selectors verbatim as `ref`.
Filters include `--type`, `--exact`, and `--in <ref>`, which limits the search
to one subtree of the latest snapshot.
`read <ref>` reads selected properties or text without producing a tree.
An explicit property list returns the available fields in `data` and lists any
missing names in `unavailableProperties` when at least one was unavailable.
When upstream rejects a stale ref, `read` makes one bounded rebind attempt using
the newest retained snapshot that contains it plus a fresh search. A unique
match returns the new `ref` and `reboundFrom`; missing and ambiguous matches
fail as `stale_ref_not_found` or `stale_ref_ambiguous` and are never guessed.

### Window-based input

Use `do window-click 80,40 -s s-example --allow-input` when reading UI
Automation would change the behavior under investigation. Coordinates are
physical pixels from the chosen window's top-left corner. Use `--window` for
a visible dialog owned by the pinned process and window. Use `--shift` for a
Shift-click. A covered point or moving window blocks the click. This command
requires a winapp build that supports `ui click --window-relative` and
`ui screenshot --native-window`. `shot --screen --native-window` captures the
current foreground window in the session without activating it or querying UI Automation.

`do window-keys "alt+e" -s s-example --allow-input` sends real keys to the same
pinned window. `session windows -s s-example` lists the pinned window and its
owned dialogs without reading element properties. `session activate --window HWND`
requests foreground for an explicit session window and verifies that it became
active. It does not send keyboard or mouse input.

Both actions save a PNG and a window list before and after delivery. The
response includes the evidence paths and a bounded list of opened and closed
windows. Verification can use a visible window title with `--expect-window`
or independent application data. A successful action without an expectation
confirms delivery and evidence capture. It does not validate the application's
response. Use `--settle-ms` to set the delay before the after capture.

### do

`do` always performs:

```text
before snap -> action -> expectation or settle -> after snap -> diff
```

Actions are `invoke`, `expand`, `collapse`, `set-value`, `keys`, `click`,
`click-point`, `hover-point`, `ctrl-hover`, and `hover-path`. `expand` and `collapse` use the exact upstream ExpandCollapsePattern
action on the supplied control. They verify the resulting expansion state even
when the caller also passes `--expect`.
`click`, `click-point`, `hover-point`, `ctrl-hover`, and `hover-path` are T2 and require `--allow-input`; the window input actions also require it.
`keys` requires approval when using `send-input`.

For an owned popup that disappears when activated for a click, use
`do invoke <ref-or-name> --window <hwnd>`. It requires a unique ref or, if
there is no ref match, a unique exact accessible name in that HWND. The element
must be visible, enabled, and expose InvokePattern. The wrapper passes the
snapshot's selector and type to upstream with the explicit `--action invoke`
option, which requires a supporting WinApp build and disables pattern and
ancestor fallback. No mouse input is sent. Other forms of `do invoke` retain
their existing behavior.

Add `--in <container-ref>` to a window-scoped invocation to look up a command
by its exact accessible name inside that container. The container must have a
unique AutomationId in the requested window. The wrapper checks the container
and command again before delivery. If the command's ancestor labels change, the
control-type path and bounds must still match. The wrapper searches within the
container for the current runtime-ID selector and sends that selector to the
strict upstream invocation with the same root. An ambiguous or stale command
fails before dispatch. This form requires upstream support for `search --root`
and `invoke --root --action`.

`--via post-message|send-input` applies only to `keys`. Each `--expect` option
carries exactly one clause; repeat it for more. Expectations are:

- `appears:<text>`
- `appears:window:<title-substring>`
- `gone:<ref>`
- `value:<ref>=<value>`
- `toggle:<ref>=on|off|indeterminate`
- `expand:<ref>=expanded|collapsed`
- `exits:process`

Multiple `--expect` values are ANDed. `appears` matches element names or
automation IDs present in the final snapshot case-insensitively. Values are
compared exactly after trimming.

`value:` proves only the final UIA value. It does not imply that ValuePattern
raised the same framework-specific KeyDown or TextChanged events as user input;
callers must add an expectation for any required search, filtering, validation,
or other behavioral side effect.

Expectation status is `expect: {met, waitedMs, unmet, preSatisfied, refStale}`;
`unmet` and `preSatisfied` list raw clauses. A clause already true in the before
snapshot is pre-satisfied: it is met immediately, listed in `preSatisfied`, and
warned about because it does not prove a transition. When every clause is
pre-satisfied, `waitedMs` is exactly `0` and no `wait-for` probe is issued.

`value:`, `toggle:`, and `expand:` clauses are bound to the element their ref addressed in
the before snapshot. Final evaluation prefers the exact ref in the after
snapshot; when that ref is gone because the control was re-created, the bound
element is re-resolved by its unique `(hwnd, structuralKey)`, `refStale` is
`true`, and a warning names the new ref. An ambiguous or missing structural
match leaves the clause unmet. `gone:` and `appears:` are never re-resolved.

Pending element expectations are probed through bounded upstream `wait-for`
calls; window expectations poll `list-windows`. The wait phase probes the
original ref, so a re-created control can consume the timeout before the final
evaluation re-resolves it. Final truth is always evaluated against the after
snapshot. Without expectations, `do` takes at least two
non-persisted snapshots scoped to the target window and compares a signature of
the content hash plus the ordered window set. Polling stops after two matching
signatures or `min(--timeout, 1500 ms)`; if the target window closed, the scope
falls back to the pinned main window. Scoped inspection can still be expensive,
so agents should prefer an explicit expectation.

The result contains `before`, `delivered`, `after`, a bounded diff, expectation
status, and evidence paths. A failed expectation exits nonzero but still returns
the after snapshot and diff.

#### click-point and hover-point

`do hover-path <ref> "x1,y1 x2,y2" --hold-key h` visits up to 32 points while holding one letter. It requires upstream `hover --path` and `--hold-key`, checks every point against the same unique target, and applies the same approval and revalidation checks as `click-point`. The upstream gesture checks the foreground and window bounds during movement and attempts to release the key on failure or cancellation. If release fails, stop and release the key manually. The session log records the path and held key. Once delivery starts, request cancellation waits for the bounded upstream gesture to finish so its key-release cleanup can run.

`do hover-point <ref> <x,y>` moves the pointer without pressing a mouse button via upstream `ui hover --at`. It uses the same point validation, target-window identity and bounds checks, input approval, snapshots, and evidence as `click-point`; the upstream schema must advertise `hover --at`. It does not hold keyboard keys across actions.

`do click-point <ref> <x,y>` clicks one point given in physical screen pixels,
the coordinate space of `BoundingRectangle` and of upstream `ui inspect`. It
exists for custom-drawn surfaces that UI Automation exposes as one element,
where `click <ref>` cannot choose a position inside it. Use `--window <hwnd>`
with point actions to resolve the ref only in that window when UI Automation
projects the same selector into several window trees. The HWND comes from
`find` or `snap`. A missing or ambiguous ref in the requested window is refused
without falling back to another window. It is T2 and requires
`--allow-input`. It sends a left click by default. Pass `--right` to open a
context menu or perform another right-click action. The installed upstream must
also advertise `click --right`. An unsupported right click is refused before
the first snapshot.

The last pre-delivery check inspects the target window and requires the same unique ref, structural identity, availability and bounds; a selector-scoped inspect can resolve a different element when a name matches the ref.

Combining `--shift` with `--right` is refused. Once a Shift-click starts,
cancellation waits for upstream to release the key.
Add `--shift` to hold Shift during the click, for example
`do click-point <ref> 640,480 --shift --allow-input`. This requires an upstream
build that advertises `--shift` for `ui click`. The delivery and session log
record `via: "mouse:click-point:shift"`.

The point is passed to upstream `ui click --at x,y -w <hwnd>`, where `<hwnd>`
is the window that contains the ref. The wrapper forwards `--right` when set
and records that delivery as `mouse:click-point:right`. Upstream rejects a selector combined with
`--at`, and it clicks a point outside the target window with only a warning, so
the ref serves solely as `winapp-llm`'s own guard. Before any input is sent, in
this order:

1. The point must be two integers, else `invalid_point`.
2. Without `--allow-input` the action fails as `input_not_allowed` before any
   upstream call.
3. `ui --cli-schema` must list `--at` under `click`, plus `--shift` or `--right` when
   requested, else `upstream_unsupported` before the first snapshot.
4. In the before snapshot the ref must identify exactly one element across the
   session, or within the requested `--window` (`element_not_found`,
   `ref_ambiguous`). The element must be enabled and onscreen, with a bounding
   rectangle (`target_not_clickable`) containing the point
   (`point_out_of_bounds`). The left and top edges are inside; the right and
   bottom edges are outside.
5. Immediately before delivery the pinned target is revalidated and the target window
   is re-inspected for the exact unique element and its identity. If it no longer resolves to one element, became disabled
   or offscreen, or its bounding rectangle differs in any way from the before
   snapshot, the action fails as `target_moved`.

Every refusal exits `2` and states that no input was sent. Refusals from step 4
onward leave the before snapshot in the session.

The result adds `point: {x, y, targetBounds}`, where `targetBounds` is the
`[x, y, width, height]` the point was validated against. The session log event
records `point` as `"x,y"` and `hwnd` as the resolved target window.

These checks bound the risk; they do not remove it. The caller derives the
point from an earlier view, so a window that moved before the before snapshot
can leave the point inside the element but at a different place within it;
compare `targetBounds` with the rectangle the point was derived from. Step 5
narrows the movement race to the upstream call and cannot close it. Bounds do
not prove which element received the click: an overlapping popup or child may
take it. Callers must keep the window and layout stationary and verify the
resulting application state with `--expect` or follow-up evidence.

An explicit `exits:process` expectation checks the pinned process instance
after successful delivery. A verified exit produces a terminal after snapshot
with `processExited: true`, no windows or elements, and no after screenshot.
The timeout still applies, and any other clauses are evaluated against the final
snapshot. Loss of the main HWND by itself does not prove that the process exited.

#### ctrl-hover

`do ctrl-hover <ref> <x,y> --allow-input` moves the pointer once while holding
Ctrl, without a click. It uses the same point guards and T2 approval as
`click-point`. The upstream schema must advertise both `--at` and
`--ctrl-preview` for `ui hover`. Otherwise the action returns
`upstream_unsupported` before the first snapshot. There is no key-only fallback.

The upstream action captures the visible window after an 800 ms dwell and
releases Ctrl before returning. Keep the window unobscured. The image may
include overlaps. Inspect `evidence.preview` for the transient state. The
after snapshot and expectations describe the state after release. A missing
preview fails delivery even if the pointer already moved. Never retry input
automatically.

### shot

Captures a window or element to the session evidence directory and returns its
path and dimensions. For a ref backed by a snapshot AutomationId, the wrapper
passes the snapshot's control type when upstream supports typed screenshots.
This keeps a text match on a different type from cropping the wrong control.
Older versions retain their selector behavior. `--screen` uses upstream screen
capture, foregrounds the target, and reports `foregroundChanged: true`.
Annotation and pixel diff are Slice 2.

### session log

Every command appends one bounded NDJSON event to the session log. It never
embeds a full tree or image.

## Safety tiers

- T0: `doctor`, `session`, `snap`, `diff`, `find`, `read`, and ordinary `shot`.
- T1: UIA `invoke`, `expand`, `collapse`, `set-value`, and post-message `keys`.
- T2: mouse actions and `send-input` keys. Refuse without `--allow-input` using
  error code `input_not_allowed` for element input and `input_confirmation_required`
  for window input.
- T3: if an action creates a new window containing destructive confirmation
  language, return `paused: confirmation_dialog` and never answer it. An untitled
  popup whose accessible tree consists only of a root Menu, menu items, and
  separators is a command menu. Its menu labels alone do not trigger a
  confirmation pause. A matching title or language in another new window
  still triggers a pause. A qualified implementation type name exposed by a
  DataItem within an editable control is metadata. Real button labels and
  human-readable messages continue to be checked.
  Match whole words to avoid embedded verbs in class names.

The `--allow-input` flag records that the calling agent obtained user approval;
upstream foreground and interactive-desktop guards remain authoritative.
When T2 input lacks the flag, `do` exits before taking its first snapshot.

Exit codes are reserved as follows:

- `0`: action and all expectations succeeded.
- `1`: delivery failed or at least one expectation was unmet; evidence and the
  after diff are still returned whenever delivery began.
- `2`: safety gate refusal, target identity changed, or a refused point-action
  target; no action is delivered.

## Shared implementation seams

- `IWinAppClient`: the single process boundary for invoking upstream `winapp`.
- `SessionStore`: atomic session, snapshot, and log persistence.
- `SnapshotService`: target validation and snapshot capture.
- `SnapshotDiffer`: selector-first, structural-fallback field diff.

One shared snapshot/diff implementation is required so `snap`, `diff`, and `do`
cannot disagree about what changed.

`SnapshotService.TakeAsync` supports an optional window/element scope, returns
the in-memory element list plus a deterministic content hash, and can skip
persistence. `SnapshotDiffer.Compute` returns added/removed/field-changed
elements and windows; callers also retain the raw after-snapshot lookup by
`ref`.
