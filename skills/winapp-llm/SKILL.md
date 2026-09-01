---
name: winapp-llm
description: Investigate and verify running Windows desktop application UIs with compact, stateful before/action/after evidence. Use for live issue reproduction and development-time UI checks before a permanent UI integration test is justified.
---

# Investigate Windows UI with winapp-llm

Use `winapp-llm` instead of raw `winapp` for normal investigation. It keeps full
UIA trees and screenshots on disk and returns bounded JSON digests to the model.

## Start

1. Run `winapp-llm doctor` once per environment.
2. Identify the exact application PID.
3. Run `winapp-llm session open --pid <pid>` and retain its session ID.
4. Pass `-s <id>` on later commands or set `WINAPP_LLM_SESSION`.

Start with `find`, then `read`. Use `snap` only when a baseline or broad state
inventory is useful. Never print or load a snapshot artifact into model context
unless targeted commands cannot answer the question.

## Investigation loop

- `find <text> --max 10` returns current compact matches and upstream selectors.
- `read <ref> --props Value,ToggleState` reads only the facts needed.
- `do <action> <ref> --expect <condition>` is the normal mutation path. It
  captures before and after snapshots, waits or settles, computes a field diff,
  and records evidence as one transaction.
- `shot [<ref>]` captures visual evidence when UIA cannot describe the issue.
- `diff` compares existing snapshots without recapturing the UI.
- `session log` returns the NDJSON evidence-trail path.

Prefer an explicit expectation. Supported forms include `appears:<text>`,
`appears:window:<title>`, `gone:<ref>`, `value:<ref>=<text>`, and
`toggle:<ref>=on|off|indeterminate`. Multiple expectations are ANDed.
Without an expectation, settling requires at least two extra scoped snapshots.

Treat `delivered.ok` and `expect.met` as separate facts. Never claim that an
action worked merely because input was delivered. Report an unmet expectation
with its after snapshot and diff.

## Safety

Read-only commands need no UI-input approval. UIA actions are logged. Commands
that use real mouse or `SendInput` refuse to start without `--allow-input`.
Before adding that flag:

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
