# winapp-llm v1 contract

This file is the shared implementation contract. Change it before changing a
public command or JSON shape.

## Product boundary

`winapp-llm` shells out to Microsoft `winapp >= 0.6.1`. It owns sessions,
disk-resident snapshots, element matching, diffs, bounded output, verification,
and the real-input gate. It does not implement UI Automation or input injection.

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

`session open --pid <pid>` pins the process and its main HWND. `--launch <exe>`
may launch and pin one process. Session IDs are explicit through `-s` or
`WINAPP_LLM_SESSION`. State lives under
`%LOCALAPPDATA%\winapp-llm\sessions\<session-id>\`.

Each command verifies that the pinned PID and HWND still identify the same
target. Snapshots may contain visible UI names and values; they remain local.
Password redaction is inherited from upstream `winapp`.

## Commands

### doctor

Checks `winapp >= 0.6.1` and required commands/options in `ui --cli-schema`.

### snap

Captures `list-windows`, full-depth `inspect`, and focused state to a numbered
JSON artifact. It returns a digest with snapshot number, window count, element
count, type counts, focused element, warnings, and artifact path. The default
retention is the latest 20 snapshots.

### diff

Compares two snapshots. Primary identity is `selector`; recreated peers are
re-paired by `(type, automationId, name, ancestorPath)`. Geometry is excluded
unless `--geometry` is present. Results are capped by `--max` and include the
total and truncation state.

### find and read

`find <text>` searches fresh UI state and returns at most `--max` compact rows.
Rows expose upstream selectors verbatim as `ref`. Filters include `--type`,
`--exact`, and `--in`. Scoped children/ancestor discovery uses `find --of`.
`read <ref>` reads selected properties or text without producing a tree.

### do

`do` always performs:

```text
before snap -> action -> expectation or settle -> after snap -> diff
```

Slice 1 actions are `invoke`, `set-value`, `keys`, and `click`. `click` is T2
and requires `--allow-input`. `--via post-message|send-input` applies only to
`keys`. Expectations are:

- `appears:<text>`
- `appears:window:<title-substring>`
- `gone:<ref>`
- `value:<ref>=<value>`
- `toggle:<ref>=on|off|indeterminate`

Multiple `--expect` values are ANDed. `appears` matches element names or
automation IDs present in the final snapshot case-insensitively. Values are
compared exactly after trimming. An expectation already true before the action
is met immediately with `waitedMs: 0` and a warning that it does not prove a
transition.

Pending element expectations are probed through bounded upstream `wait-for`
calls; window expectations poll `list-windows`. Final truth is always evaluated
against the after snapshot. Without expectations, `do` takes at least two
non-persisted snapshots scoped to the target window and compares a signature of
the content hash plus the ordered window set. Polling stops after two matching
signatures or `min(--timeout, 1500 ms)`; if the target window closed, the scope
falls back to the pinned main window. Scoped inspection can still be expensive,
so agents should prefer an explicit expectation.

The result contains `before`, `delivered`, `after`, a bounded diff, expectation
status, and evidence paths. A failed expectation exits nonzero but still returns
the after snapshot and diff.

### shot

Captures a window or element to the session evidence directory and returns its
path and dimensions. `--screen` uses upstream screen capture, foregrounds the
target, and reports `foregroundChanged: true`. Annotation and pixel diff are
Slice 2.

### session log

Every command appends one bounded NDJSON event to the session log. It never
embeds a full tree or image.

## Safety tiers

- T0: `doctor`, `session`, `snap`, `diff`, `find`, `read`, and ordinary `shot`.
- T1: UIA `invoke`, `set-value`, `focus`, UIA scroll, and post-message keys.
- T2: mouse actions and `send-input` keys. Refuse without `--allow-input` using
  error code `input_not_allowed`.
- T3: if an action creates a new window containing destructive confirmation
  language, return `paused: confirmation_dialog` and never answer it.

The `--allow-input` flag records that the calling agent obtained user approval;
upstream foreground and interactive-desktop guards remain authoritative.
When T2 input lacks the flag, `do` exits before taking its first snapshot.

Exit codes are reserved as follows:

- `0`: action and all expectations succeeded.
- `1`: delivery failed or at least one expectation was unmet; evidence and the
  after diff are still returned whenever delivery began.
- `2`: safety gate refusal or target identity changed; no action is delivered.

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
