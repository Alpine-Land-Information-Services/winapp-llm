---
name: winapp-llm
description: Investigate and verify a running Windows desktop application's UI (UIA) through the winapp-llm CLI with compact, stateful before/action/after evidence. Use when asked to reproduce or verify a UI bug live, find or read controls, invoke/click/set a value and prove the result, or capture UI screenshots in a running Windows app before a permanent FlaUI/WinAppDriver test is justified. Not for web pages or for writing the permanent test itself.
---

# Investigate Windows UI with winapp-llm

Use only `winapp-llm` for agent-driven investigation. Do not call raw `winapp`
as a fallback: it bypasses the pinned session, bounded output, evidence trail,
and input-safety contract. If the wrapper lacks an operation, report that
limitation so the wrapper can be improved. It keeps full UIA trees and
screenshots on disk and returns bounded JSON digests to the model.

## Start

1. Run `winapp-llm doctor` once per environment. If the command is not on PATH
   in the current shell, use `%LOCALAPPDATA%\Programs\winapp-llm\winapp-llm.exe`.
2. Identify the exact application PID.
3. Run `winapp-llm session open --pid <pid>` and retain its session ID.
4. Pass `-s <id>` on later commands or set `WINAPP_LLM_SESSION`.

Start with `find`, then `read`. Use `snap` only when a baseline or broad state
inventory is useful. Never print or load a snapshot artifact into model context
unless targeted commands cannot answer the question.

## Investigation loop

- `find <text>` returns compact matches and selectors. After `snap` or
  `do`, it searches the latest disk-resident snapshot (including element
  values); run `snap` first if the UI may have changed outside the tool.
- `read <ref> --props Value,ToggleState` reads only the facts needed.
- `do <action> <ref> --expect <condition>` is the normal mutation path. It
  captures before and after snapshots, waits or settles, computes a field diff,
  and records evidence as one transaction.
- `do click-point <ref> <x,y> --allow-input` clicks one screen point inside a
  custom-drawn element (a map or drawing canvas) that UIA exposes as a single
  pane. First `read <ref> --props BoundingRectangle` (`x,y,width,height` in
  physical screen pixels) and derive the point from it; these are not map or
  document coordinates. Keep the window and layout stationary. It refuses
  without input when the ref is missing or ambiguous, the point is outside the
  element, or the element moved (`target_moved`); re-read the rectangle and
  retry. `upstream_unsupported` means Microsoft `winapp` is older than 0.8.0.
  A delivered click proves nothing about which control received it: pass
  `--expect` or verify afterwards, and compare the result's
  `point.targetBounds` with the rectangle the point was derived from.
- `shot [<ref>]` captures visual evidence when UIA cannot describe the issue.
- `diff` compares existing snapshots without recapturing the UI.
- `session log` returns the NDJSON evidence-trail path.

If `read` returns `reboundFrom`, use its returned `ref` for the next command: it
resolved a re-created peer through a unique fresh match. On
`stale_ref_not_found` or `stale_ref_ambiguous`, run a narrower `find`; never
guess among peers. In a bounded diff, field changes are intentionally emitted
before added or removed peers.

Prefer an explicit expectation. Supported forms include `appears:<text>`,
`appears:window:<title>`, `gone:<ref>`, `value:<ref>=<text>`, and
`toggle:<ref>=on|off|indeterminate`. Pass one clause per `--expect`; multiple
expectations are ANDed.
Without an expectation, settling requires at least two extra scoped snapshots.

Treat `delivered.ok` and `expect.met` as separate facts. Never claim that an
action worked merely because input was delivered. Report an unmet expectation
with its after snapshot and diff. A non-empty `expect.preSatisfied` lists
clauses that were already true before the action and prove no transition.
`expect.refStale: true` means the verdict used a re-resolved ref because the
control was re-created; run `find` again before reusing that ref.

A `value:<ref>=...` expectation proves only the control value. Some frameworks
do not raise their user-input events when UIA ValuePattern sets a value. If the
issue depends on search, filtering, validation, or another side effect, also
expect that resulting UI state; use `keys` with the appropriate transport when
real key or text-change events are required.

## Safety

Read-only commands need no UI-input approval. UIA actions are logged. Commands
that use real mouse or `SendInput` refuse to start without `--allow-input`;
only `do click`, `do click-point`, and `do keys --via send-input` are such
commands, and `invoke`, `set-value`, and post-message `keys` never need the
flag. Before adding it:

1. Tell the user the exact interactive scope.
2. Warn that mouse or keyboard control is temporary.
3. Wait for explicit confirmation for this run.
4. Report immediately when interactive control ends.

Never auto-answer a destructive confirmation dialog. If `do` reports
`paused: confirmation_dialog`, show its text and buttons and wait for direction.
`paused` is a field on the normal result envelope, not an operational error; do
not treat an exit code of zero as permission to answer the dialog.

Snapshots may contain visible UI text and values and remain in the local session
directory. Share only the evidence paths relevant to the issue.
