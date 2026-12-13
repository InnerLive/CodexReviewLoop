# Behavioral reference

The sole baseline is [5246aaa](https://github.com/InnerLive/CodexReviewLoop/tree/5246aaa992f3db78a675b9a32a482f31d80bd7f1). A new run format and CLI spelling are intentional changes. Existing runs finish with the original tool. Profiles require an explicit one-time import. Unexplained behavior is preserved. Any correction needs evidence and a regression test.

## Reading the inventory

- [Review, work orders and role contracts](roles.md)
- [Process, repository safety and recovery](recovery.md)
- [Configuration, supervision and operator actions](operator.md)

## Verification record

The reference and candidate use separate repositories, profiles and fake
processes. The baseline was checked out without local edits. On Windows x64
it passed all 446 partitioned cases and six working-agreement installer tests.
The branch uses the same module for the source tests and the .NET host.
Module tests alone do not prove packaged behavior.

| Rules | Implementation owners | Additional executable evidence |
| --- | --- | --- |
| R01–R32, X02–X03 | `src/ReviewCycle.cs`, Loop, State, Roles, prompts and schemas | `tests/dotnet/Contracts.cs` and `tests/Compare-Engines.ps1` check decisions, native calls, tests, trees and commit history |
| G01–G28, X01, X04 | Common, Cli, Console, Loop and State | `tests/Test-RepositoryBoundaries.ps1` checks literal Git names, untracked data, configuration and casing. `tests/Test-Package.ps1` checks probe descendants and invalid recovery arguments. Full reliability tests cover the recovery transactions. |
| O01–O17, X05–X06 | Operator, OperatorStatus, Runs, Engine, Dashboard and www | `tests/Test-Supervision.ps1` exercises the executable with a verified dirty candidate, explicit consent, wrong and repeated releases, late evidence, gate and commit. Add `-Browser` for two simultaneous runs, session replay, invalid origin, mobile layout and agent observation. |
| O18–O33 | Program, Profiles, Common, Console, installers and skills | `tests/Test-Package.ps1` covers profile binding, one-time conversion, wrong boolean types, CLI guards, installation and completion. Source suites cover profile policies, output selection and installers. |

Use the test references in the individual inventories for the underlying
contracts and edge cases. A source comparison or covered rule group does
not imply every combination has run on every platform.

### Reproduce

From a clean checkout, build the [package](../package.md). Use a separate
clean clone at the pinned revision as REFERENCE and an absolute package
executable as EXE. The source suites use PowerShell 7 and Pester 3.4.0.
Fake CLI launchers use PowerShell even where a native CLI would not.

```text
dotnet test tests/dotnet -c Release
pwsh -NoProfile -File tests/Invoke-TestSuites.ps1 -Mode Full
pwsh -NoProfile -Command "Invoke-Pester -Script tests/WorkingAgreementsInstaller.Tests.ps1 -EnableExit"
pwsh -NoProfile -File tests/Test-RepositoryBoundaries.ps1
pwsh -NoProfile -File tests/Test-Package.ps1 -PackagePath PACKAGE
pwsh -NoProfile -File tests/Compare-Engines.ps1 -ReferenceRoot REFERENCE -Executable EXE
pwsh -NoProfile -File tests/Test-Supervision.ps1 -Executable EXE -Browser
```

The browser check additionally needs Node, Playwright and Edge on Windows
or Playwright Chromium on macOS and Linux. The comparator checks automatic
parent selection with an ambiguous review, clean completion, ordinary repair,
failed/resumed and retained-candidate scenarios
with deliberate negative controls. Run tests on immutable sources. Changing
files while a fixture is paused invalidates its execution fingerprint.

For a Windows browser and a WSL server, run
`node tests/wsl-dashboard.cjs app/out/linux-x64/reviewloop Ubuntu` on Windows
with the actual Linux executable and distribution name. This checks the
private launcher, authentication and empty dashboard across the OS boundary.

The optional `pwsh -NoProfile -File tests/Test-LiveTransport.ps1 -Live`
uses the local authenticated Codex CLI and consumes model quota. It checks
a native review and a structured exec/resume pair against synthetic text
in a temporary repository. CI never invokes it.

### Review status

Three independent source reviews revisited operator authority, workflow and
configuration against the baseline. Corrections include rejecting a string
commit policy, preserving literal Git paths, detecting untracked files hidden
by user preferences, guarding fresh starts during user pauses, validating
requalification before profile creation and redacting quoted secrets.

The [build matrix](../../.github/workflows/reviewloop.yml) runs package and
supervision fixtures on Windows, macOS, Linux and Alpine for x64 and ARM64.
It exercises a separate browser session after a dashboard restart on
Windows x64, Linux x64 and macOS ARM64. See the PR checks for results.
The targets follow the
[Codex launcher targets](https://github.com/openai/codex/blob/main/codex-cli/bin/codex.js#L15-L58).
Android environments remain unverified. The live transport check does not
assess model quality. No production loop, release or merge is part of these tests.

Follow the source and test references at the pinned revision. These describe expected outcomes, not successful test executions. The four original suites declare 180 main, 149 reliability, 28 architecture and 89 operator cases. Six additional cases cover the working agreements installer.

## Cross-cutting acceptance

| ID | Input and observable result | Counterexample and evidence |
| --- | --- | --- |
| X01 | Pausing before commit saves exactly the verified candidate and never authorizes a new patch. | A changed index on resume must fail. See Operator.ps1, Loop.ps1 and Operator.Tests.ps1. |
| X02 | A new reassessment published before HEAD advances supersedes preparation. After advancement the exact commit survives and the request remains due. | Ordinary evidence cannot invalidate sealed work. See Complete-ReviewLoopPendingCommit and Close-ReviewLoopOperatorBoundary. |
| X03 | An unsuccessful Fixer attempt that reaches the limit preserves files, new paths, index and provenance. Review the same base again. | A clean result for a retained candidate cannot bypass independent assessment or tests. See Restart-ReviewLoopReviewRound and Invoke-ReviewLoopRetainedAssessment. |
| X04 | Requalification of a proven external ref change needs an exact package. A dry run performs no transitions. | New or missing deltas, changed HEAD or evidence do not qualify. See Invoke-ReviewLoopExternalRefRequalification. |
| X05 | User pauses additionally need express release. Previously saved results survive. | Normal resume, duplicate or wrong-run consent cannot release another pause. This is a new requirement. |
| X06 | Only one execution owns the repository. UI and CLI share delivery rules and provide progress without a receipt requirement. | A stale process observation or closing a browser does not transfer ownership. See OperatorStatus.ps1. |
