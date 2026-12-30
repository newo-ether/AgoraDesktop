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

The first pass reduced the checked partial declaration count from 336 to 76.
Subsequent passes reduced it to 39, then 14. Four sites support App, ClientWindowFrame,
TrayMenuWindow and ChatGptResponsesAdapter generation. The other ten sites
belong to the main window. The checker aggregates all parts of each owner. A move
between files cannot raise its allowance.

| Owner | Partial sites | Lines in owner | Fields | Next review |
| --- | ---: | ---: | ---: | --- |
| MainWindow | 10 | 2,988 | 83 | [Drawer, voice and navigation](voice-drawer-lifetimes.md) own their event lifetimes. Keep selection, paging and close ordered. |
| DesktopRuntime | 0 | 765 | check separately | Migrate consumers to [service roles](runtime-ownership.md) while preserving existing public contracts. |
| SqliteConversationStore | 0 | 315 | 16 | Test each [writer operation](storage-boundaries.md) for rollback and post-commit visibility. |
| ConversationRuntime | 0 | 407 | 8 | Exercise [admission and completion](conversation-ownership.md) with late, repeated and cancelled submissions. |

Cross-part field writes decreased from 25 to 8. These are all attributed to
the window initialization file. The two loop subscriptions moved with composer
initialization. The close path removes them. No new subscription allowance
was added to the window total. Re-run the analyzer, compare the identities
of all exceptions and lower both ledgers after each extraction. Do not treat
the current ceilings as a size target for new types.
