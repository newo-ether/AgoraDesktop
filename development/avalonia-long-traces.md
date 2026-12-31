# Native long Markdown streams

## Behavior and ownership

Answer, Thought and Compact share one Avalonia Markdown presenter. At any size,
mixed CJK/English prose, code, links and references keep their original UTF-16
offsets. Explicit inline and display TeX preserve delimiters for copy. Malformed
or unfinished formulas fall back to readable source. Appearance still controls
single-dollar parsing, font, code wrapping, color and reduced motion. Existing
media permissions and horizontal scrolling remain unchanged.

Previously, a new delta during any chunk could discard the entire in-progress
publication. Every inline formula paid for a scroll template, even at tiny
widths. Tagging the control with a Markdig node could retain its entire old
document when the paragraph survived the next update.

- `MarkdownView.Update(source, streaming)` remains the sole UI-thread entry.
  Coalesce appends, parse immutable input off-thread, keep a bounded amount
  of UI work between dispatcher turns. A completed prefix may advance the
  visible stream while later content arrives. A correction, option or media
  change supersedes it. A completed event must never acknowledge a stale
  revision. `RenderCompletion` covers pending replacement and settlement.
- `MarkdownDocumentParser` owns syntax and link definitions. A late reference
  can invalidate earlier output. Preserve equivalence to a cold parse. Never
  splice raw chunks inside an unfinished fence or formula.
- `MarkdownPublication` owns the mounted block cache. Record each newly
  attached block, including its tail margin, before a dispatcher yield.
  `MarkdownStreamCadence` adapts the append interval to the preceding pass
  within the existing upper limits. Settlement, correction and preference
  changes wake the only delayed reader. Check generation, revision, options,
  citation revision and media owner again before acknowledging a result.
- `MarkdownBlockRenderer` renders structural Markdown and code. Use
  `MarkdownParagraph` for display math, images and video and `MarkdownInlines`
  for selectable text and source maps. `MarkdownLinks` owns navigation and
  pointer gestures. `MarkdownCitations` maps references and hides incomplete
  wrappers only while streaming. These components are scoped to one view.
- `MarkdownFormulaPresenter` owns per-block reuse and responsive overflow. Retain
  only the exact source and position required for selection, never a parser
  tree in a long-lived control. Use native horizontal panning and scrollbars
  on overflow, including after a resize. Keep baseline and theme inheritance.
- Selection and fade keep their established lifecycle. Restore selection
  after streaming, use source indices for masks and cancel gesture waits on
  detach. Thread follow and message virtualization remain with their owners.

## Integration constraints

Set `MarkdownMediaBinding.Epoch`, `Run` and `Parent` in the initializer when
binding a live message. Defaults support isolated fixtures. Reopening a
conversation or replacing a run must invalidate the previous callbacks.
Keep `MarkdownView.CodeCss` and `CitationRuns` as the shared style and search
entry points. Formula controls retain a small `FormulaReference` carrying
the absolute offset and exact TeX. Reuse requires both to match.

`MarkdownMathSection` groups eight top-level display equations at a time in
long paragraphs. It moves complete nodes after Markdig parsing on the private
worker. The existing display boundaries and source line breaks define layout.
Links, HTML and media retain the original paragraph path. A single enormous
inline-only paragraph, nested block, code fence or individual formula can
still require a long layout pass. Parsing still reads the complete source
for late references. The optimization targets presentation and repeated
layout, with no fixed frame-rate guarantee.

## Verification and rollback

Run the isolated Release `AgoraDesktop.UiTests` executable with
`--markdown-long-traces`, `--markdown-parity` and `--inline-preview` in a desktop session. The
former uses synthetic text only. Compare the same workload on each build:
over 100,000 UTF-16 characters, over 1,000 inline and display formulas
combined, append bursts, replacement, late references and settlement. Record
elapsed time and managed allocations as diagnostics. Assert output, control
reuse, source copy and scrolling independently of machine speed. The remaining
groups cover media, selection, formulas, gesture barriers, branch replacement
and HTML preview lifecycle.
No deployment, real accounts, model calls, schema or protocol changes are
required. Roll back the presenter and its focused tests together if layout,
selection or streaming equivalence fails.

### Windows Release observation, 2026-12-30

The isolated Avalonia window used a 760 × 420 viewport, warmed up with one
short formula message. The measured fixture contained 123,562 UTF-16 units
and 1,200 formulas. Measurements include dispatcher scheduling and layout.
Allocated bytes count process-wide managed allocation during each operation.

| Operation | Before | After |
| --- | ---: | ---: |
| Initial publication | 2,921.6 ms / 311.5 MiB | 1,678.8 ms / 162.2 MiB |
| Four sequential appends | 1,009.0 ms / 70.6 MiB | 316.9 ms / 7.8 MiB |
| Settlement with late reference | 23.3 ms / 5.1 MiB | 33.0 ms / 4.5 MiB |
| Visual descendants after settlement | 9,619 | 3,619 |
| Append during batch, retained prefix and one completion | failed | passed |

The separate single-paragraph case took 1,474.8 ms initially and 38.9 ms
to append. Copying all sections reproduced the expected visible prose and
original TeX. The isolated groups passed 16 long trace checks, 141 Markdown
parity checks and 104 preview checks. Timing varies between runs, including
settlement. Use functional assertions for admission and repeated measurements
for performance investigations.

### Drawer and composer geometry
Keep mounted Markdown and text layouts when only the composer height or an
overlay changes. Reuse the message opacity mask until its stops change. During
a wide drawer slide keep the narrower reading width, wrapping once on entry
when narrowing and once on completion when widening. Keep the shell moving,
including a reversal. Normal window resizing still uses live constraints.
For idle history preserve the reading position or the physical end through
these geometry changes. Never take over an active seek or streaming follow.
Run `--message-geometry` with the isolated UI runner for the narrow overlay,
wide capped column, real wrap changes and composer growth.

### Resize and explicit end navigation

A reader in the middle of a virtual page keeps the current row during a
width change. An explicit downward jump to the end supersedes that row
immediately, including before the next layout event. Keep the end through
delayed paragraph measurements. Moving up cancels this retention. Leave live
tail-follow, paging and branch transitions with their existing owners. Run
`--chat-history` and verify a 1,280 to 540 width change, a second reflow
at the tail, regeneration and restoration of the previous branch.
