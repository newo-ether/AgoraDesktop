# Retiring handwritten partial declarations

## Scope and compatibility

The user-visible contracts and public signatures of native controls, settings,
platform adapters, transports and protocol models must survive this refactor.
Use one declaration for one small coherent type. For larger types extract a
decision, lifecycle, formatter, parser, transaction or test scenario with an
independent responsibility. Preserve platform selection, initialization order,
generated bindings, serialized identifiers, resource names and cancellation.
A move must not expose writable fields or pass a whole window to a helper.

## Boundaries

- Keep required AXAML and generated regex declarations. A generated declaration
  only justifies the integration surface. The application shell retains navigation
  and control lifetime. A feature owns its own state or decision.
- Group each platform implementation inside its original platform directory.
  Keep a single contract for a capability. Avoid spreading an implementation
  into the interface definition.
- The storage writer owns its transaction and connection lifetime. Readers,
  recovery and projection rules take narrowly scoped data. Keep the process
  registry separate from SQL. See [explicit open](open-recovery.md).
- Use independent test scenarios and fixtures. Avoid changing the invocation
  order or removing window assertions during the move.

## Evidence

Review member identity and initializers before consolidating. Check focused
tests, both platform source sets, application tests and native UI. Measure
partial declaration sites, aggregate type sizes and field writes together.
Regenerate proposals separately and accept only justified moves or reductions.
Any remaining oversized aggregate needs further responsibility extraction.

## Review on 2026-12-30

The declaration check decreased from 336 to 76 sites. The sites below are
existing ceilings. A smaller next change must lower its corresponding ceiling.
Never introduce another partial to satisfy a per-file size check.

| Owner | Parts | Lines | Fields | Next extraction boundary |
| --- | ---: | ---: | ---: | --- |
| MainWindow | 26 | 6,207 | 112 | Navigation and dialog state per page, with window lifetime held by the shell |
| DesktopRuntime | 27 | 4,056 | 30 | Tool admission and provider lifetimes with narrow process dependencies |
| SqliteConversationStore | 15 | 4,471 | 13 | Transaction operations sharing the writer-owned connection |
| ConversationRuntime | 4 | 972 | 18 | Turn, queue and completion transitions under one admission lock |

The remaining four sites support App, ClientWindowFrame, TrayMenuWindow and
ChatGptResponsesAdapter generated code. Keep AXAML and regex generation intact.
MarkdownView has no partial declaration. Cross-part field writes fell from 40
to 25. Each outstanding write needs an owning lifecycle before further moves.
See [native UI](ui-components.md), [storage](storage-boundaries.md) and
[provider assembly](provider-boundaries.md) before changing an owner.
