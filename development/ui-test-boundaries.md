# Desktop test boundaries

## Behavior

The native UI harness keeps its command-line selectors, desktop lifetime, private
profiles, synthetic providers, test order, timeouts, window widths and assertion
labels. Each feature has a named scenario owner. Earlier versions extended one
WindowTests type across many files and let unrelated scenarios call any private
member. New tests must select a feature owner or introduce a separate fixture.

## Integration

- [TestApplication](../AgoraDesktop.UiTests/TestApplication.cs) selects the
  relevant scenarios. Only the scenario opening a window, runtime or temporary
  directory owns closing it. Keep dependent steps sequential within a window.
- [WindowFixture](../AgoraDesktop.UiTests/WindowFixture.cs) supplies read-only
  references to the existing window and fake provider, and common interactions
  for finding controls, waiting, invoking actions and reading the visible UI.
  It has no virtual lifecycle, new global state or scenario selection logic.
  Helpers using only explicit input stay static. Cross-feature entry points
  name the invoked scenario explicitly. Never access production profiles.
- [ShellToolFixture](../Agora.Runtime.Tests/Tools/ShellToolFixture.cs) owns
  common synthetic shell request construction and result assertions. Credential
  and tool lifecycle tests have separate test classes and use isolated paths.
- Add a feature case in its owning file, reuse only the required capabilities
  and exercise both widths where applicable. Keep stateful fakes local to their
  scenario. Avoid new partial declarations for tests.

## Verification

Build the UI test project. Compare original and final invocation order and
assertions, run both shell classes and run the full isolated desktop window
suite. Check that the narrow and wide cases still execute in order. Verify
the declaration inventory contains no retired type parts.
