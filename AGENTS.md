# winapp-llm contributor instructions

`winapp-llm` is a stateful, context-bounded CLI over Microsoft `winapp`. It is
for live Windows desktop investigation before a permanent UI test is justified.

- Read `docs/contract.md` before changing commands, JSON, snapshots, or safety.
- Keep the CLI and its automated tests application-agnostic. Real applications
  may be used only as external manual investigation targets.
- Never print a UI tree. Persist large evidence and return a bounded digest.
- Preserve the atomic `snap -> act -> wait/settle -> snap -> diff` contract.
- Do not reimplement UIA, input injection, targeting, or screenshots from
  upstream `winapp`; invoke its JSON commands and preserve its safety checks.
- Real input is refused unless `--allow-input` is explicit. The calling agent
  must obtain user confirmation before adding that flag.
- Keep stdout to one compact JSON value. Put diagnostics on stderr.
- Use CRLF for text files. Build the solution and run all tests after changes.
