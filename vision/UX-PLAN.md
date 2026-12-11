# UX plan

Tracks which of `vision/ux-design/`'s mockup screens (`Console.dc.html`,
`Main.dc.html`, `Classic.dc.html`, `Developer.dc.html`) map to which
phase of actual implementation, and the scope decisions behind the
split - a forward-looking note, not an implementation itself.

## UX-1 (`feature/console-tab`, done)

`Console.dc.html` only. Environment detail becomes a `TabControl`:
**Summary** (General + Hardware cards, running-stats tiles), **Monitor**
(GDB box, Performance graph), **Console** (the tab this phase is named
for - toolbar with last-run info/Copy/Clear/Pop out, read-only last-run
output when Stopped, live terminal when Running). No Settings tab -
`Edit` stays a header button opening today's `EnvironmentEditWindow`
dialog, unchanged.

## UX-2 (not started)

`Main.dc.html`/`Classic.dc.html`/`Developer.dc.html` - adds a fourth
**Settings** tab to the same `TabControl`, with an inline editor
replacing `EnvironmentEditWindow`'s own modal dialog entirely (today's
dialog's fields move into the tab's own content area, edited in place
rather than in a popup). Scope, field layout, and save/cancel/dirty-
state behavior not yet designed - this entry exists only to record that
the dialog's eventual replacement is already planned, so UX-1 is not
mistaken for a dead end that still needs Settings bolted on later.
