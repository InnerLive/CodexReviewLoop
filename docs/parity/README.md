# ReviewLoop verification record

## Reference and scope

[5246aaa](https://github.com/InnerLive/CodexReviewLoop/tree/5246aaa992f3db78a675b9a32a482f31d80bd7f1)
is the committed PowerShell reference. The earlier Windows run of its full
suite passed 446 cases plus six working-agreement installer cases.
[0935e1a](https://github.com/InnerLive/CodexReviewLoop/tree/0935e1a14f7e9962d14427fc288f588fbd9e4b1f)
adds the packaged CLI, browser, protected user pauses and TOML profiles.
Its embedded runtime is retired. Uncommitted changes in other checkouts are
outside both baselines.

The original inventories for [roles](roles.md), [recovery](recovery.md)
and [operator actions](operator.md) describe the pinned implementation.
File and function references there are historical. The current entry points
are in the [package guide](../package.md).

## From an original case to its executable check

The [test directory](../../tests/dotnet) contains one row per reference
declaration across the seven `.map` files. Look up the letter and original
line number, then search for the C# method in the second column. For example,
`R4559` maps to `ManualCommitRequalifiesWithCurrentGatesExactlyOnce`.
Multiple assertions can share one fixture or a data-driven theory. The map
checks case identity and target existence. It cannot prove behavioral
equivalence on its own.

| Prefix | Source at 5246aaa | Cases |
| --- | --- | ---: |
| M | [Main](https://github.com/InnerLive/CodexReviewLoop/blob/5246aaa/tests/CodexReviewLoop.Tests.ps1) | 180 |
| A | [Architecture](https://github.com/InnerLive/CodexReviewLoop/blob/5246aaa/tests/ArchitectureWork.Tests.ps1) | 28 |
| O | [Operator](https://github.com/InnerLive/CodexReviewLoop/blob/5246aaa/tests/Operator.Tests.ps1) | 89 |
| R | [Reliability](https://github.com/InnerLive/CodexReviewLoop/blob/5246aaa/tests/Reliability.Tests.ps1) | 149 |
| I | [Installer](https://github.com/InnerLive/CodexReviewLoop/blob/5246aaa/tests/WorkingAgreementsInstaller.Tests.ps1) | 6 |

The version cut changes what some cases assert. Module loading and exports
are tested through the installed binary and public CLI. Missing repository
selection is a startup error (exit 2). The CLI accepts TOML, with an explicit
data-only conversion for PSD1. Old active checkpoints are never reconstructed
or used to authorize cleanup. This replaces legacy recovery expectations
M1412, M1506, M1522, M1591, M3180, A444, R4774 and R4807. Compatible finding
history can be read independently. The operator must finish existing runs
with the installation that created them.

## Evidence and reproduction

During the port the [historical comparator](https://github.com/InnerLive/CodexReviewLoop/blob/0935e1a/tests/Compare-Engines.ps1)
ran against a clean clone of 5246aaa and a published Windows executable.
It checked ambiguous classification, unusable review and retry, clean passes,
repair and a retained candidate across eight invocations per engine.
Deliberate changes to CLI results, role order, checks, status, trees and
commits had to fail comparison. [WorkflowTests](../../tests/dotnet/WorkflowTests.cs)
replays those scenarios against fixed expectations using the native
[FakeCodex](../../tests/FakeCodex). This requires no historical checkout.
Independent checks covered Git and recovery, role prompts and process
boundaries, configuration, installation and operator behavior. Regression
tests cover a corrupted prepared review, manual HEAD advancement, staged
and unstaged changes, stale context, and recovery after a failed gate.

Run `dotnet test tests/dotnet -c Release` with .NET 10 and Git. The tests
create temporary repositories. To check a distribution, set
`REVIEWLOOP_TEST_PACKAGE` and optionally `REVIEWLOOP_TEST_FAKE` to absolute
executable paths. The package check inspects the full directory for scripts
and embedded PowerShell libraries. CI runs all ordinary tests on Windows,
macOS and Linux x64 and ARM64. Both Alpine targets run package, workflow
and supervision tests offline. Check [the workflow](../../.github/workflows/reviewloop.yml)
and [PR checks](https://github.com/InnerLive/CodexReviewLoop/pull/5/checks)
for the result at a specific commit.

- Set `REVIEWLOOP_BROWSER=1` for Playwright. Windows uses Edge by default.
  Other platforms use Chromium. The supervision test exercises two workers,
  dashboard restart, mobile layout, agent visibility and release protection.
- On Windows, set `REVIEWLOOP_WSL_DISTRO` to the distribution name and
  `REVIEWLOOP_WSL_EXECUTABLE` to the Windows path of a Linux publish.
  The Windows browser authenticates against a Linux dashboard in WSL.
- The opt-in `TransportLive` test uses three authenticated local CLI calls
  in a synthetic repository. It requires `CODEX_REVIEW_LOOP_LIVE=1` outside
  CI. No production loop, automatic release or merge is part of verification.
  Model quality and Android environments remain unverified.

## Cross-cutting acceptance

| ID | Input and observable result | Counterexample and evidence |
| --- | --- | --- |
| X01 | Pausing before commit saves exactly the verified candidate and never authorizes a new patch. | A changed index on resume must fail. See Operator.ps1, Loop.ps1 and Operator.Tests.ps1. |
| X02 | A new reassessment published before HEAD advances supersedes preparation. After advancement the exact commit survives and the request remains due. | Ordinary evidence cannot invalidate sealed work. See Complete-ReviewLoopPendingCommit and Close-ReviewLoopOperatorBoundary. |
| X03 | An unsuccessful Fixer attempt that reaches the limit preserves files, new paths, index and provenance. Review the same base again. | A clean result for a retained candidate cannot bypass independent assessment or tests. See Restart-ReviewLoopReviewRound and Invoke-ReviewLoopRetainedAssessment. |
| X04 | Requalification of a proven external ref change needs an exact package. A dry run performs no transitions. | New or missing deltas, changed HEAD or evidence do not qualify. See Invoke-ReviewLoopExternalRefRequalification. |
| X05 | User pauses additionally need express release. Previously saved results survive. | Normal resume, duplicate or wrong-run consent cannot release another pause. This is a new requirement. |
| X06 | Only one execution owns the repository. UI and CLI share delivery rules and provide progress without a receipt requirement. | A stale process observation or closing a browser does not transfer ownership. See OperatorStatus.ps1. |
