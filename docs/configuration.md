# Profiles and configuration

[Back to the README](../README.md)

The [.NET package](package.md) uses TOML. This reference describes settings
shared with the PowerShell source harness and uses its PSD1 notation. A profile binds
the review base, logs, quality gates, and Codex roles to a repository.

## Profile discovery

Without `-ConfigPath`, the loop checks:

1. `<repository>\.codex-review-loop.psd1`
2. `<repository>\.codex\review-loop.psd1`
3. The tool's `profiles\` directory for a profile whose `RepositoryPath`
   matches the canonical Git root

If no profile matches, the loop creates and immediately uses a commented
profile such as `profiles\MyProject-001.psd1`. Repositories with the same folder
name receive separate numbered profiles.

An explicit missing `-ConfigPath` is also created automatically. A profile with
a `RepositoryPath` cannot be used for another repository.

## Important settings

| Setting | Generated value | Purpose |
|---|---:|---|
| `Name` | Repository name | Profile and run-directory name |
| `RepositoryPath` | Canonical Git root | Prevents profile collisions |
| `ReviewBase` | `Auto` | Revision or conservative automatic parent-branch selection |
| `ReviewerInstructions` | Empty string | Optional supplemental native Reviewer developer instructions |
| `LogRoot` | `.\runs` | Ledger, checkpoints, and logs |
| `CleanPassesRequired` | `2` | Live-reloaded completion gate |
| `MaxReviewCycles` | `12` | Native review calls allowed per script invocation |
| `CriticStartAfterReviews` | `5` | Start automatic critiques at this many completed native reviews, then after every finished review/fix round; `0` disables automatic critiques |
| `LessonsLearnedCommitThreshold` | `6` | Verified loop commits required for the conditional completion analysis; `0` disables it |
| `ReviewAfterLessonsLearnedCommit` | `$false` | Require normal clean native reviews after a real lessons-learned commit |
| `MaxFixAttempts` | `2` | Live-reloaded Fixer calls before returning to native review |
| `InactivityTimeoutMinutes` | `30` | Live-reloaded child-process inactivity limit; zero or less disables it |
| `TargetedTestRepositoryChanges` | `Fail` | Live-reloaded policy for repository changes made by model-selected targeted tests |
| `AutoCommit` | `$true` | Live-reloaded commit behavior |
| `CommitMessagePrefix` | `Review-Loop` | Live-reloaded prefix for future verified commits |
| `HostGates` | Detected checks | Required checks before every commit |
| `ModelTier` | User setting or `Auto` | Model and reasoning preset for new runs |
| `RoleOverrides` | Empty | Explicit model and reasoning per role, live-reloaded at role boundaries |

Relative `LogRoot` paths are resolved against the Codex Review Loop
installation, not the current shell directory or reviewed repository.

Generated numeric values are recommendations, not enforced policy. Useful
starting points are:

- `CleanPassesRequired`: 2-3
- `MaxReviewCycles`: 6-30
- `LessonsLearnedCommitThreshold`: 6 (`0` disables the phase)
- `MaxFixAttempts`: 2-5
- `InactivityTimeoutMinutes`: 15-120

The loop accepts integer values outside these ranges. The profile owner chooses
the tradeoff appropriate for the repository and run.

`MaxReviewCycles` is a user-controlled token and time budget for one script
invocation. Every new invocation resets this counter to zero while retaining
the existing checkpoint. Reaching the limit returns `limit_reached` without
blocking findings; running the same command continues with a fresh budget.

With `AutoCommit = $true`, the loop commits the exact verified tree after all
host gates pass. With `AutoCommit = $false`, it stages that verified tree and
stops at a resumable checkpoint. The user may create the prepared commit
manually, or enable `AutoCommit` and resume the same run.

The Architect assessment proposes a solution-oriented subject, rationale, and list of
changes for an accepted patch. The orchestrator redacts and normalizes that
content, prepends `CommitMessagePrefix`, and adds only the targeted-test and
host-gate evidence that it actually observed passing. Multiple findings are
listed when one accepted patch resolves them together. The complete message is
sealed in the pending-commit checkpoint before Git creates the commit.

## Changes during an active run

The loop reloads these settings from the active profile at safe role, review,
fix, and commit boundaries:

- `CleanPassesRequired`
- `MaxReviewCycles` applies before the next native review call.
- `CriticStartAfterReviews` applies at the next cycle boundary. It must be a
  non-negative integer and does not invalidate execution evidence. Old profiles
  are normalized in memory without rewriting the file: an explicit new setting
  wins; otherwise legacy `CriticInterval = 0` stays disabled and any positive or
  missing legacy interval adopts `5`. Invalid legacy values remain errors.
  The old interval is no longer a scheduling setting. New profiles emit only
  `CriticStartAfterReviews`. The Critic uses the selected tier or its role
  override and inherits the run speed.
- `LessonsLearnedCommitThreshold` applies when the clean-pass completion gate
  is reached.
- `ReviewAfterLessonsLearnedCommit` is captured when an eligible
  lessons-learned analysis starts. The default `$false` makes an accepted
  lessons-learned solution the final cycle. `$true` requires normal clean
  native reviews after a real commit; accepted no-op solutions still complete
  directly.
- `MaxFixAttempts` applies before the next Fixer call. Reaching it preserves the
  candidate and starts another native review; it never blocks a finding.
- `InactivityTimeoutMinutes` applies when the next role, targeted test, or host
  gate starts. It is not changed underneath an already running process.
- `TargetedTestRepositoryChanges` applies to the next targeted test and to
  recovery from an interrupted targeted test.
- `AutoCommit`
- `CommitMessagePrefix` applies to the next commit that has not yet entered
  commit preparation. A pending commit keeps its complete sealed subject and
  body.
- `HostGates` applies to future accepted patches.
- `RoleOverrides` and explicit legacy role settings apply to future role calls.

These settings are excluded from the execution fingerprint because changing
them does not invalidate review, test, or verification evidence.

Critic feedback is durable run context, not a replacement for
`ReviewerInstructions`. Each Reviewer or Architect call records the critique
it received, preventing reuse of a cached decision predating new feedback.
Critiques do not consume `MaxReviewCycles` or reset clean passes.

Operator `-RequestCritic` requests are independent of `CriticStartAfterReviews`,
including zero. They share a call with an automatic critique due at the same
boundary and never rewrite this setting or bypass the invocation review budget.

Other settings remain fixed for an active invocation. In particular, changing
`Name`, `RepositoryPath`, `ReviewBase`, or `LogRoot` changes new-run identity.
An existing checkpoint retains its recorded review-base setting and resolved
revision when `-ReviewBase` is omitted; use `-NewRun` to apply a changed profile
base immediately.

`ReviewerInstructions` is also fixed for the invocation and participates in
the execution fingerprint. `-ReviewerInstructions <text>` overrides the profile
when explicitly bound; an explicitly empty value disables the profile value.
The same override must be passed again when resuming. A shadowed profile value
does not affect the fingerprint. The instruction text is not written to the
terminal or checkpoint; only its effect on the execution fingerprint is kept.

## Shared task context

`-TaskContext <text>` optionally supplies the original assignment to all working
roles. It is a CLI input, not a profile setting. A new run without it asks the
Architect to reconstruct the goal from repository evidence. The raw text and
clarified goal are persisted with architecture work in the run checkpoint.
Every Reviewer, Architect, Fixer, Critic and Lessons Learned call receives the
complete saved assignment, the goal with sources and uncertainties, and compact
open work. Fixers receive only selected work; the mechanical ReviewClassifier
receives no task context. This also applies after orientation and on resume.
The goal states the desired outcome; defects, repairs and acceptance status
remain in work orders and assessments rather than changing the assignment.

Resume without the parameter inherits the saved text. An explicit replacement,
including an empty string, requires new orientation and invalidates dependent
review and acceptance evidence. Existing orders, including previously closed ones,
are reevaluated explicitly and never silently deleted.
`ReviewerInstructions` remains Reviewer-specific and keeps its existing override
and fingerprint behavior.

## Targeted tests

Model-selected targeted tests fail safely when they change the repository by
default. Repositories whose test tooling has disposable file side effects may
opt into restoring every regular change made during the targeted-test window:

```powershell
TargetedTestRepositoryChanges = @{
    Mode = 'RestoreAll'
}
```

Only `Fail` and `RestoreAll` are supported here, so no path pattern has to be
guessed for a command selected dynamically by the Fixer. Existing profiles use
`Fail` implicitly. `RestoreAll` assumes the loop has exclusive use of the
repository while the targeted test runs. It restores the exact saved Fixer
worktree before the test result is evaluated; a successful test may continue,
while a failed test remains a normal targeted-test failure after cleanup.

Changes to Git identity, refs, the index, or special filesystem entries are
never restored automatically. When `Fail` detects a regular file mutation, the
message names every changed path and the absolute profile path and provides the
complete top-level `TargetedTestRepositoryChanges` block to copy. After changing
the profile, run the same command again; the saved checkpoint performs cleanup
before rerunning the targeted test.

## Host gates

Every gate has a display name, an executable, and an argument array:

```powershell
HostGates = @(
    @{
        Name = 'Unit tests'
        FilePath = 'dotnet'
        Arguments = @('test', '.\tests\Project.Tests.csproj', '--no-restore')
    }
    @{
        Name = 'Git diff check'
        FilePath = 'git'
        Arguments = @('diff', '--check')
    }
)
```

Executables may be normal commands or repository wrappers. Relative executable
paths resolve from the reviewed repository root. Gates are validated before the
first Reviewer starts and use the configured inactivity timeout.

Repository changes made by a gate fail safely by default. A gate may opt into
restoring known disposable side effects without changing the reviewed
repository:

```powershell
@{
    Name = 'Generator tests'
    FilePath = 'dotnet'
    Arguments = @('test', '.\tests\Generator.Tests.csproj')
    RepositoryChanges = @{
        Mode = 'RestoreMatching'
        PathRegex = @(
            '^Source/Framework/PrimeFact5\.SourceGenerator/packages\.lock\.json$'
        )
    }
}
```

`RepositoryChanges` supports three modes:

- `Fail` is the default for existing and new gate entries. Any repository
  change stops the loop and leaves every path untouched.
- `RestoreMatching` requires at least one `PathRegex`. Every path changed by
  the gate must match at least one expression; otherwise nothing is restored.
- `RestoreAll` restores every regular tracked or non-ignored untracked file
  change observed during the gate. This is substantially riskier: it assumes
  the loop has exclusive use of the repository for the complete gate window.

Paths are repository-relative and use `/`. Matching is case-insensitive and
culture-invariant on Windows and has a finite timeout. Expressions should be
exactly anchored whenever possible. `Fail` and `RestoreAll` do not accept
`PathRegex`. Invalid modes, value types, empty lists, and invalid expressions
are rejected when the profile loads.

Before each host gate, the loop durably saves the exact verified patch and its
regular non-ignored untracked files. An allowed side effect is restored to that
snapshot and can never enter the commit. Changes to `HEAD`, branches, refs, or
the index, and submodules, symlinks, reparse points, or other non-regular paths
are never restored automatically.

The generated profile always includes `git diff --check`. When exactly one
`.sln` or `.slnx` exists at the repository root, it also includes `dotnet test`
for that solution. Add every project-specific check needed to trust a commit.

The loop creates commits through Git plumbing, so normal porcelain commit hooks
do not run. Required unattended checks belong in `HostGates`.

## Review base

New profiles use `ReviewBase = 'Auto'`. Auto first accepts a still-resolvable
parent branch recorded by the current branch's creation reflog. Without that
evidence, it accepts a unique nearest branch tip on the current `HEAD` ancestry;
a local branch and its configured remote-tracking branch count as one branch.
The graph candidate must belong to the normal integration history. Deleted,
divergent, or equally near candidates are not guessed.

When Auto cannot choose conservatively, it uses the previous default order:
`origin/HEAD`, `origin/main`, `origin/master`, `main`, `master`, `HEAD^`, then
`HEAD`. Missing reflogs are normal, for example in a fresh clone, and do not
cause a failure. The selected symbolic revision is resolved to a commit when a
new run starts and remains pinned in that run's checkpoint.

Set a concrete Git revision to disable automatic detection:

```powershell
ReviewBase = 'origin/feature-parent'
```

The command line can override either form without editing the profile:

```powershell
.\codex-review-loop.ps1 C:\dev\Project -ReviewBase origin/feature-parent
.\codex-review-loop.ps1 C:\dev\Project -ReviewBase Auto
```

`Auto` is case-insensitive and reserved. A branch literally named `Auto` can
still be selected as `refs/heads/Auto`.

Change `ReviewBase` when the branch should be compared with a different
integration point.

## Model tiers and speed

A new run uses the first configured selector in this order.

1. `-ModelTier Auto|Economy|Balanced|Quality`
2. The profile's `ModelTier` setting
3. `CODEX_REVIEW_LOOP_MODEL_TIER` in the process or Windows user environment
4. `Auto`

`Auto` uses Balanced for ChatGPT `prolite`, `pro`, and `promax` and Economy
for Plus, Team, and Business. For an unspecified or unrecognized plan it reports
the reason and uses Economy. Quality is an explicit choice.

| Role | Economy | Balanced | Quality |
|---|---|---|---|
| Reviewer | GPT-6.2 Sol / high | GPT-6.2 Sol / high | GPT-6.2 Astra / high |
| Architect | GPT-6.2 Sol / medium | GPT-6.2 Sol / high | GPT-6.2 Astra / high |
| Fixer | GPT-6.1 Sol / medium | GPT-6.1 Sol / high | GPT-6.1 Sol / high |
| Critic | GPT-6 Luna / medium | GPT-6.2 Sol / medium | GPT-6.2 Sol / medium |
| LessonsLearned | GPT-6.2 Sol / medium | GPT-6.2 Sol / medium | GPT-6.2 Sol / medium |
| ReviewClassifier | GPT-6 Luna / low | GPT-6 Luna / low | GPT-6 Luna / low |

New profiles inherit the selected tier. To pin an individual role, set its
`Model` ID and `Thinking` level in `RoleOverrides`.

```powershell
RoleOverrides = @{
    Fixer = @{ Model = 'gpt-6.1-sol'; Thinking = 'high' }
}
```

On new runs, matching former defaults in a legacy `Roles` block inherit the
tier. Customized pairs remain effective. Use `RoleOverrides` to pin a pair
that matches a former default. The profile file remains unchanged.

A new run checks model and reasoning availability through the local Codex CLI
and logs the effective settings. The checkpoint keeps the resolved tier and
its role defaults across resume. A different tier requires `-NewRun`. Existing
checkpoints without a tier keep their legacy profile behavior. Explicit role
overrides are live for future calls. Interrupted calls retain their saved
model and reasoning.

`-Speed standard|fast` controls the service tier without changing models or
reasoning levels. When resuming, omitting the parameter inherits the speed from
the checkpoint. Passing it explicitly changes the speed for subsequent role
and thread-resume calls while retaining the same checkpoint and ledger.

Existing profiles remain usable during the transition: `PointFixer` supplies
the `Fixer` configuration when `Fixer` is absent. Old `Verifier` and
`FindingVerifier` entries are ignored alongside removed judge, confirmation,
veto, and tie-break entries. The periodic advisory `Critic` is an active role.

Tool, prompt, schema, and execution-affecting profile settings are
fingerprinted. If they change between invocations, completed model work is
requalified before any commit. The live settings described above are excluded.
