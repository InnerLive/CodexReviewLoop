# Running, monitoring, and recovery

[Back to the README](../README.md)

For the .NET executable use the [package commands and pause rules](package.md).
The PowerShell examples below describe the source harness and shared behavior.

Loop-owned process starts are checked against the [Windows command-line limit](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-createprocessw):
32,767 UTF-16 characters, including the quoted executable, Windows argument
quoting and final NUL. An overlong command fails before starting. This check does
not intercept shell commands started internally by Codex. All six roles receive
the same short instruction to keep each shell call concise. Structured roles
receive it on stdin, including resume; native review appends it to the original
Reviewer guidance. This is guidance, without an artificial 200- or 500-character
limit. Native review receives the complete saved assignment, clarified goal,
compact open work, its latest Critic feedback and pending Operator evidence
through supplemental developer instructions, alongside Reviewer-specific guidance.
Full checkpoints, ref inventories and history are not serialized into those
instructions. Structured roles receive their instructions once through stdin,
including resume, without technical snapshots.
The adapter uses equivalent short flags and paths, retaining model, reasoning,
service tier, authentication, repository scope, schema and result identity.
Artifact basenames use a deterministic CallId digest and role; durable calls retain
the complete CallId and actual file paths, including paths saved before this change.
Changing Reviewer guidance on ordinary resume requalifies the existing run;
it does not turn previous failure or an old clean pass into review success.

## Explicit external ref-change requalification

Ordinary resume stops on a persisted Fixer repository-identity failure before
recovery or initialization writes. Repository identity checks and automatic ref
restoration exclude only `refs/codex/turn-diffs/**`, the Codex desktop's internal
turn snapshots. Branches, tags, and all other refs remain protected. Saved
identity failures remain failures; this exception does not acknowledge an old
failure or authorize rewriting its captured evidence.

An inactive retained candidate captured before this exclusion can resume normally.
The comparison first validates its complete captured ref inventory against its
original fingerprint, then compares the protected refs under the current policy.
The captured snapshot remains unchanged. An old hash without its inventory is
not reinterpreted. Changed protected refs, files, HEAD or index still stop continuation; existing recorded identity
failures still require their explicit recovery path.

When an operator has independently established and approved one exact external
ref delta, `-RequalifyExternalRefChange <package.json>` provides an explicit
requalification boundary. It supports only State 2.0 failed pending Fixers with
complete original Before/After inventories. It cannot reconstruct legacy rows,
acknowledge HEAD/HeadRef changes, restore refs, or make an old role successful.
Use an existing explicit `-ConfigPath`; `-NewRun` is incompatible.

The JSON package has these fields (SHA256 file bindings use uppercase hex):

| Field | Exact binding |
|---|---|
| `SchemaVersion` | `"1.0"` |
| `OperatorApproved` | Boolean `true`, approving only the literal delta |
| `RepoPath`, `RunId`, `CallId`, `ReviewBaseCommit` | Failed checkpoint identity and pinned base |
| `StateSha256` | SHA256 of the checkpoint before transition |
| `Failure` | `{ "Path": "...", "Sha256": "..." }` matching the checkpoint's public failure binding |
| `ApprovedRefDelta` | Complete ordered `{ "Change": "Removed" or "Added", "Row": "..." }` array from that failure, with exact spaces preserved |
| `ApprovedInterveningRefDelta` | Optional exact ordered delta from `Failure.After` to the approved current inventory; defaults to empty |
| `InterveningActorEvidence` | Nonempty independent file bindings required when approving an intervening delta |
| `ExternalActorEvidence` | Nonempty array of independently established actor/approval evidence file bindings |
| `RoleEvidence` | Nonempty array of closed role trace/result/raw-proof file bindings |
| `Ledger` | File binding for the run's shared `ledger-v2.json` |
| `Candidate` | Complete current snapshot: `Head`, `Fingerprint`, `Branch`, `HeadRef`, `RefsFingerprint`, `IndexFingerprint`, `Refs` |

The explicit operation is the operator's acknowledgement of those bound files
and rows. It does not infer causation from their names or automatically verify
a particular vendor's metadata format. The operator must review actual actor,
process-closure, role and candidate evidence before invoking it.

An intervening delta uses the same operation and requires its own independent
actor bindings and literal-row approval. The original failure and original
approved delta remain unchanged. Every current ref must match those two exact
transitions; missing approval means an empty intervening delta. This is not a
namespace exception or a general event-chain mechanism.

First use `-RequalificationDryRun -Json` with the package. During preparation
only, `Candidate` may be null and `StateSha256` empty: the dry run reports exact
prospective pins, not approval of them. Review and fill those pins, then repeat
the dry run with the final package. A dry run performs no checkpoint, ledger,
candidate or ref transition and invokes no model or repository gate.
It opens only an existing lease, exclusively and read-only. A missing lease is
refused without creating a file.

```powershell
pwsh -NoProfile -File .\codex-review-loop.ps1 -RepoPath C:\dev\Project `
    -ConfigPath C:\profiles\Project.psd1 -RequalifyExternalRefChange C:\proof\package.json `
    -RequalificationDryRun -Json
```

Omit only `-RequalificationDryRun` to acknowledge the approved package. Under the
exclusive lease, the operation checks every current ref against the captured
After inventory plus the explicitly approved intervening delta, the original
pending role and failure, candidate bytes/index,
checkpoint, finding ledger, all supplied evidence, branch and base. It rechecks
before the single atomic state transition. Failed checks preserve the candidate
and checkpoint; unconsumed public receipts/backups after an interruption are
not acknowledgement. Repeating an acknowledged package at the unchanged fresh
review boundary is a no-op. Any further ref, file, index or proof change stops.

The successful operation exits `requalified`/0 without models, gates, staging
or commits. It keeps original failed-role evidence, finding/work identities and
candidate backup; resets clean passes and previous assessment/review evidence;
and places that candidate at the existing fresh native-review boundary. Run the
ordinary command separately to obtain fresh native review, current Architect
acceptance, configured host gates and unchanged-HEAD clean passes. Old tests or
the acknowledgement itself are never completion evidence. Prevent further
external ref writers; each later boundary continues to protect repository refs
outside the internal turn-snapshot namespace.

## Before starting

Use a dedicated branch and verify that:

- the target is a Git repository with a clean worktree;
- its configured `ReviewBase` exists;
- the Codex CLI is installed and authenticated;
- every configured host-gate executable is available.

Only one review loop can own a repository at a time.

## Command reference

```powershell
pwsh -File C:\Tools\CodexReviewLoop\codex-review-loop.ps1 `
    -RepoPath C:\dev\MyProject
```

| Option | Values and default | Purpose |
|---|---|---|
| `-RepoPath` | Required | Repository to review and fix; may be positional |
| `-ConfigPath` | Auto-discovered | Select or create a specific profile |
| `-ReviewBase` | Profile or checkpoint value | Override with a Git revision or use conservative `Auto` detection |
| `-TaskContext` | Optional; inherited on resume | Shared original assignment; without one, the Architect reconstructs it from repository evidence |
| `-ReviewerInstructions` | Profile value or empty | Override supplemental native Reviewer developer instructions; an explicit empty string disables the profile value |
| `-Speed` | `standard` (default), `fast` | Global Codex service tier |
| `-ModelTier` | Profile, user environment, or `Auto` | Choose `Auto`, `Economy`, `Balanced`, or `Quality` for a new run |
| `-CodexPath` | Auto-detected | Use a specific Codex CLI executable |
| `-NewRun` | Off | Start a new run while retaining the finding ledger |
| `-OutputMode` | `compact` (default), `balanced`, `detailed` | Terminal detail |
| `-HeartbeatSeconds` | `30`; `0` disables | Progress refresh interval |
| `-ColorMode` | `Host` (default), `Ansi`, `Always`, `Auto`, `Never` | Terminal colors |
| `-Json` | Off | Emit one JSON result document and no human dashboard |
| `-Help`, `-h` | Off | Show help without creating a profile or run |

`standard` is cost-conscious. `fast` changes the service tier without changing
the configured model or reasoning effort. A resumed checkpoint inherits its
recorded speed when `-Speed` is omitted, so there is no silent fallback. Passing
`-Speed` explicitly changes the same checkpoint for subsequent role and
thread-resume calls.

## Unattended access

All model calls use the locally installed Codex CLI. They run with personal
Codex configuration and command rules ignored, and with approvals and sandbox
checks bypassed. Repository instructions such as `AGENTS.md` still apply.

The fixer may edit the worktree. Analysis roles receive the same command
freedom but are required to leave repository state unchanged; the orchestrator
enforces that postcondition. The orchestrator alone runs authoritative tests,
stages files, and commits.

## Terminal output

| Mode | Shows |
|---|---|
| `compact` | One-line start, relevant progress, and one actionable completion or failure summary |
| `balanced` | Compact output plus repository/run metadata and concise internal failures |
| `detailed` | Full run metadata, diagnostic paths, successful commands, and no-result searches |

Raw model reasoning is never printed. Long-running roles and host gates update
one in-place heartbeat line instead of flooding the terminal.
When the clean gate is reached, compact and balanced output also state whether
the retrospective was triggered or skipped, how many guidance changes were
returned, and whether they entered the normal implementation workflow.

Normal invocations do not append a JSON copy of the result. For automation:

```powershell
$result = pwsh -File C:\Tools\CodexReviewLoop\codex-review-loop.ps1 `
    -RepoPath C:\dev\MyProject `
    -Json | ConvertFrom-Json
```

`-Json` suppresses host rendering and writes exactly one JSON document to
stdout. `-OutputMode` still controls the contents of `terminal.log`.

`terminal.log` contains the selected terminal messages with timestamps and no
color codes. Role JSONL, stderr, structured results, targeted-test logs, and
host-gate logs remain available in the run directory for diagnosis. Common
credential patterns are redacted before persistence, but arbitrary secrets
should never be placed in model-visible command output.

## Resume and `-NewRun`

Resume finishes an interrupted review/fix round, including assessment, gates,
and commit recovery, before starting a new critique. At a completed cycle
boundary, overdue criticism precedes the next review. Old profiles and runs
need no manual conversion: a ready run with 41 completed native reviews and no
prior critique receives one critique of the whole run, then another at 42.
Missed critiques are not replayed individually, and immediately resuming again
does not repeat successful criticism.

An interrupted Fixer with a resumable thread keeps its unfinished patch after a
tool update. Its resumed result must pass the current Architect assessment,
tests, and commit gates before it can be accepted.
Before resuming that thread, its recorded HEAD, symbolic HEAD ref, and complete
ref fingerprint must still match. A known unresolved Fixer identity violation
stops again without changing the candidate, even after a tool update. The
public `*-repository-identity-failure.json` records the changed identity fields,
exact captured ref inventories, and their added/removed rows; the checkpoint
binds this evidence by SHA256. Older calls without captured inventory rows
report that inventory as unavailable rather than reconstructing it. Changing
the execution fingerprint does not authorize rebasing an unknown old ref state.

Use the same resume command and existing Reviewer-instruction override as
before. No special Critic switch or `-NewRun` is needed. An already interrupted
Critic call is recovered independently, even if a legacy checkpoint holds
unfinished Fixer work alongside it. That patch remains incomplete evidence and
is preserved. A tool update requalifies the pending critique under the current
three-recipient contract. Unknown changes and violated repository invariants still prevent unsafe
resume outside the Critic transaction. Critic changes are discarded before
feedback is consumed, including index-only changes. Interrupted calls restore
their saved repository state before the normal resume checks and continue in
the same Critic thread. Critic failures retain both checkpoints and never discard Fixer work;
after the existing technical retries, the run stops with diagnostics rather
than silently skipping the due critique.

Running the same command resumes the latest compatible checkpoint by default.
Checkpoint generations are selected before their status is considered. A newer
completed run supersedes older interrupted calls, including a stale recovery
locator. On its unchanged `HEAD`, the completed checkpoint remains selected;
changed Reviewer instructions or execution settings requalify its clean-pass
evidence in the same run. An unchanged invocation retains completion. A completed
run whose `HEAD` has moved does not revive an older generation.
Resume requires the same repository, branch, recorded symbolic review base,
and `HEAD`. When `-ReviewBase` is omitted, the newest resumable checkpoint for
that repository, profile, and branch supplies its saved base even if the
profile currently contains another value. An explicit `-ReviewBase` resumes
only a checkpoint with that same setting; `-NewRun` always resolves a fresh
base. The base commit recorded at run start remains pinned and must still
exist. The recorded speed is inherited unless an explicit `-Speed
standard|fast` selects a new speed for subsequent calls in the same checkpoint.
The recorded model tier and role defaults are inherited on resume. Use
`-NewRun -ModelTier <tier>` to start with a different tier. A new run stops
in preflight if the CLI cannot list models or a required model or reasoning
level is unavailable. Check the CLI version and the account's model access,
then choose a compatible tier or a role override as needed.
If the invocation used `-ReviewerInstructions`, pass the same value again
when resuming. Changing or omitting it requalifies existing review and
clean-pass evidence before the loop can complete.

Architect, Fixer, ReviewClassifier, and LessonsLearned each keep a separate
durable Codex thread across invocations of the same run. Architect advice and
assessment share the Architect thread. Older
checkpoints without the role-session map reconstruct it from the latest
successful recorded call for each role. The native Reviewer always starts a
fresh review and is excluded from this migration.
Resume prompts carry only the new findings, result, or feedback needed for the
next decision. When no valid role session exists, the role receives complete
standalone context instead.
The stable role, goal, workflow, and safety contract is not a session delta:
it is supplied as developer instructions on every role call. Prompts carry the
current phase and evidence, while schemas constrain only the result shape.

Interrupted fixer work resumes from its recorded thread when possible. If a
Fixer changed files before a resumable thread ID was available, the loop first
preserves that complete Git diff and gives one fresh Fixer the same semantic
attempt. If that recovery also fails, the latest diff is retained as evidence,
the owned candidate is retained, and native review starts again. A changed
tool or execution-affecting profile fingerprint resets
clean-pass evidence and starts a fresh native review when the repository is
clean. `MaxReviewCycles`, `MaxFixAttempts`, role settings, targeted-test
repository policy, host gates, and commit settings are reloaded at safe
boundaries. If interrupted commit preparation left the exact recorded fixer
patch staged, requalification first restores a clean index without changing
the verified worktree. An interrupted
lessons-learned analysis uses the same role-call checkpoint and repository
postconditions. A changed execution fingerprint requalifies unfinished
analysis, while a successfully completed lessons-learned phase remains
complete. The captured `ReviewAfterLessonsLearnedCommit` value also survives
resume, so an interruption after the final commit cannot change whether
post-commit native reviews are required.

An interrupted host gate is recovered before the normal resume checks. Its
checkpoint records the gate command, `HEAD`, refs, clean index, exact verified
patch, path classifications, hashes, and regular non-ignored untracked files.
If the gate changed files under the default `Fail` policy, the failure output
lists every path, the absolute active-profile path, and copyable
`RestoreMatching` and `RestoreAll` blocks. After the profile owner selects a
policy and runs the same command again, the saved checkpoint performs the
cleanup and the host gates run again. Cleanup is idempotent across interruption
and refuses concurrent worktree, index, ref, submodule, symlink, reparse-point,
or other non-regular changes. `RestoreAll` requires exclusive repository use
for the gate window.

Targeted tests use the same durable recovery before normal resume checks.
Their profile-wide policy supports only `Fail` and `RestoreAll`. Under `Fail`,
the output gives the absolute profile path and a complete copyable
`TargetedTestRepositoryChanges` block. After changing the profile and rerunning
the same command, cleanup completes and the targeted test is run again. A
configured `RestoreAll` cleans regular file side effects before either a pass
or failure is handled and likewise requires exclusive repository use for the
targeted-test window.

An interrupted native Reviewer is recovered before normal branch, `HEAD`, and
worktree resume checks. Its durable checkpoint restores the branch or detached
`HEAD`, commit, index, tracked files, and non-ignored untracked paths, then a
fresh native review starts. A small locator in the repository's Git directory
allows this checkpoint to be found even if the Reviewer switched branches.
Successful cleanup is intentionally absent from terminal output. A cleanup
that cannot reproduce the exact checkpoint stops safely and remains
idempotently resumable. Other local refs, ignored files, and modified submodule
worktrees are not cleaned automatically.

Critic calls use the same recovery locator, including when a Critic switches
branches. Their additional backup restores local refs, the original index,
and unfinished Fixer files. Older Critic checkpoints without a file backup
can restore a clean worktree or an index-only change while preserving matching
Fixer file contents. Without a backup, `HEAD`, its symbolic ref, and the complete
ref fingerprint must match before any repository cleanup. Dirty file contents
must also match. Index reconstruction is verified in a temporary index before
the real index is changed. If these checks fail, recovery stops without changing
repository refs, the index, or files because the missing original state cannot be
reconstructed safely.
Ignored files and modified submodule worktrees remain outside automatic cleanup.

Use `-NewRun` when you deliberately want a new run checkpoint. It still
requires a clean worktree, respects the repository lock, and keeps compatible
finding history. It is not needed to refresh an exhausted Fixer round because
that happens automatically.

## State upgrade and coordinated tool updates

State version 2.0 keeps the existing `run-v1.json` filename and run references.
A version 1.0 run can upgrade only at a clean, inactive cycle boundary, after
the previous process has actually exited. No active role, Critic, gate recovery,
partial recovery, cleanup, or commit transaction may remain. The old state is
backed up as `run-v1.json.before-work-state-2.0.json`; run identity, review base,
findings, history, and sessions survive. Initial goal clarification runs again
and old completion evidence is invalidated. Older tools cannot read version 2.0.

For a running productive loop, let its operator limit the live review budget and
finish the entire active round with the old tool. Confirm process exit, exit
code, repository cleanliness, locks, and transaction state before changing the
tool checkout. Requalify wrapper bindings while preserving the profile, base,
Reviewer instructions, role settings, and service tier, then resume the same run.
Archived patches are evidence, not automatically accepted work. A completed and
integrated task must not be reopened for the upgrade.

## Operator status

Continue following the normal loop output. For re-entry after context loss or
unclear outstanding interventions, read the exact observed RunRoot:

```powershell
$status = .\operator-status.ps1 $runRoot | ConvertFrom-Json
.\operator-status.ps1 $runRoot -Since $status.Cursor
```

The public `Get-ReviewLoopOperatorStatus` function returns the same object;
the script emits one compact JSON document, or a JSON error with exit code 1.
`Saved` contains checkpoint facts: run identity, phase, model tier when
recorded, active role, HEAD,
review cycle, invocation review count, candidate/commit/recovery summaries and
an actually saved pause. Unrecorded facts are omitted, including the invocation
budget limit and remaining budget. No profile or transcript reconstruction fills
those gaps. A previous reached pause is not presented as a current halt after resume.

`Observed` records the query time, available repository-lease evidence and the
last terminal file write time (falling back to checkpoint UpdatedAt), with its
source and age in seconds. A saved running status, saved role or recent output
does not prove a live process or productive progress. A held repository lease
identifies neither its owner nor its run; an unavailable probe is omitted.
This is a point-in-time read, not an atomic snapshot of checkpoint, mailbox,
terminal and process activity.

`Requests` merges open checkpoint requests and published mailbox requests by ID.
Publication is distinct from imported/pending handling. Invalid mailbox entries
show their validation reason without importing or rejecting them on the loop's
behalf. Finalized requests are not repeated; the normal terminal records their
outcomes. Reasons are redacted and shortened to 240 characters; full evidence
remains in the existing request/role artifacts.

`Cursor` is bound to the canonical run identity and a complete-line byte boundary
in terminal.log. `-Since` adds `Changes.Lines` (at most 50 redacted lines) and
`Changes.HasMore`; use the returned cursor for subsequent pages or queries.
Incomplete last lines wait until complete. A cursor for another run, a shortened
log or a mismatching nearby byte signature fails explicitly; request a fresh
status deliberately. This small signature is not an audit hash of the whole log.
Without a terminal log, status still works and returns an empty-position cursor.
No status history, event stream, model summary or polling service is created.
Status does not import requests, acquire the mailbox writer lock, write files,
reload configuration, start roles or recover/resume a run.

## Operator messages

Use `operator-message.ps1 <RunRoot> -To Architect -Message 'New evidence'` to
publish a one-time message to the exact observed run. `-To` accepts Reviewer,
Architect and Fixer, individually or together. `-Id <GUID>` retries an identical
publication; a reused ID with different content is rejected. Publication returns
only the ID, not a delivery receipt. The loop reports delivery or rejection with
the ID and a short reason. The checkpoint remains exclusively loop-owned.

Messages normally wait for the next matching role call, including resume. Add
`-RequireDelivery` deliberately to force the addressed roles before the next
unsealed commit or completion; this may repeat review, fixing or assessment.
Current roles are not interrupted and existing budgets and gates still apply.
Messages are evidence within the existing assignment, not acceptance or a task
replacement. The native Reviewer still uses `codex review --base`.

The mailbox is under `%LOCALAPPDATA%\CodexReviewLoop\operator\<run-key>`, outside
the reviewed worktree. Requests publish atomically and are bound to the exact
checkpoint and run identity. The loop durably records each recipient's logical
role-call binding and successful delivery with its role result. Interrupted
transport may be retried as part of the same logical call; it is not a second
application or a new permanent history entry.

Before commit gates and final assessment, the loop imports published requests
and seals their transaction boundary. Later commit-window requests wait for the
next phase; they never retroactively change that transaction, including recovery.
Sealed completion rejects new ordinary messages. Pending ordinary recipients without a
further matching call are rejected at completion. Do not forward stale messages
to another run automatically or edit checkpoints/mailboxes to repair a request.

See the bundled `skills/review-loop/SKILL.md` for operator examples and selection.

### Targeted Architect reassessment

Use `operator-message.ps1 <RunRoot> -ReassessArchitect -Message 'Reason: the
counter-check contradicts assumption X. Evidence: counter-check.log.'` when new
evidence must be evaluated before further fixing, commit or completion. This
parameter set accepts `-Id` but not `-To`, `-RequireDelivery` or `-PauseAt`.
The existing Architect reuses its session and normal advice/assessment contracts.
Several pending requests share a suitable call; evidence arriving during it
requires a subsequent decision. Orientation alone does not consume reassessment.
The loop reports the ID as evaluated only after applying the validated result.

Unlike ordinary messages, these requests remain effective during sealed gates
and commit preparation. Publication and HEAD advancement share the mailbox lock:
a request published first returns the preserved candidate for reassessment.
An abandoned prepared transaction is saved under `superseded-commit-*.json` in
the run directory, with its path attached to the request. Matching targeted-test
evidence remains reusable under the existing rules; gates run again before commit.
If HEAD already advanced, recovery finishes that exact commit and the request
applies before subsequent fixing or final completion. The final completion write
uses the same publication boundary. Roles and gates are never run under the
mailbox lock, and running roles are not interrupted.

Give a concise reason, observation and evidence. The request does not authorize
a new task, resolve findings or waive tests. Use `-TaskContext` on resume only
for a user-authorized assignment change; omission inherits it and explicit empty
text requests reconstruction. The existing work revision and execution
requalification remain the only task authority. Inspect the normal Architect
result rather than requesting a separate acknowledgment or approval.

### One-time Critic request

```powershell
& .\operator-message.ps1 $runRoot -RequestCritic -Message 'Repeated repairs still assume X. Evidence: assessment-3.json, test-4.log.'
```

Use this for evidenced working-process problems; direct product counter-evidence
to the Architect, using `-ReassessArchitect` when its decision must be revisited.
Check existing criticism and subsequent decisions before sending another request.
Do not repeat a request without new evidence or infer poor work from runtime alone.

The command reports publication only. The existing Critic handles the selected
requests once at the next cycle boundary before native review, even when automatic
critiques are disabled. A regularly due Critic handles them in the same call.
Nothing interrupts a Fixer, assessment, test, gate or commit. Late arrivals wait;
pending requests survive a pause or exhausted invocation budget. Interrupted
Critic calls retain their selected requests and normal repository recovery.
`handled by Critic` follows valid feedback and verified repository restoration.
Completion takes precedence: remaining requests report `superseded: run completed`.
New requests after completion are rejected; retrying an identical published ID
is idempotent. This mode excludes `-To`, `-RequireDelivery`, `-PauseAt` and
`-ReassessArchitect`. Reasons use the existing 1–4000 character message limit.
The mailbox remains outside the reviewed worktree.

## Controlled operator pauses

Publish a run-scoped request with `operator-message.ps1 <RunRoot> -PauseAt
AfterRole|AfterRound|BeforeCommit|BeforeCompletion -Message '<reason>'`.
Do not combine it with `-To` or `-RequireDelivery`. Publication returns the ID
and requested boundary, not a reached-pause receipt. Identical retries use `-Id`.

`AfterRole` stops after the active role result is saved and before further work.
Without an active role it stops at the next safe transition. `AfterRound` waits
for the current native review and full repair round, including targeted tests,
assessment, gates and accepted commit; exhausted attempts preserve the complete
`RetainedCandidate` before stopping. Outside an active round it stops immediately.
`BeforeCommit` precedes the commit request seal and HostGates, including accepted
no-ops. `BeforeCompletion` follows final assessment and gates and precedes the
durable completed state. See [workflow](how-it-works.md) for the existing stages.

Lessons-learned analysis and final goal assessment are outside the native round.
An `AfterRound` request there finishes the current role and saves its result before
new work starts. A lessons-learned repair already underway finishes as a repair
round.

Running tests, gates and Git operations finish their repository checks/recovery.
A begun commit may stop with `PendingCommit` intact at an existing recovery
checkpoint. A missed boundary is explicitly reported and stops at the next safe
point instead of waiting silently for another transaction. Technical failures
remain failures. Pause requests remain observable during sealed transactions;
the sealed role-message set stays unchanged. Completion and publication share
one atomic mailbox boundary; requests after completion are rejected.

The halt stores the exact continuation stage, completed results and a verified
backup of dirty candidate files and index. Resume does not repeat completed
roles or targeted tests solely because of the pause. Reached request IDs cannot
trigger again; other pending requests remain active. Existing identity and
execution requalification rules still apply.

Operator state versions 1–3 upgrade additively to version 4 on the next checkpoint
write, preserving run identity, requests, deliveries and sealed boundaries.
Unknown newer versions are rejected. Message envelopes remain version 1, pause
envelopes version 2, Architect reassessments version 3 and Critic requests version 4.

Wait for process exit and release of the repository lease before taking over;
the persisted state alone is not evidence of resource release. Preserve HEAD,
refs, index, candidate and recovery artifacts. After addressing the reason,
explicitly repeat the same compatible command. Do not edit checkpoints, adopt
external patches, or automatically resume while the reason persists.

## Outcomes

| Status | Exit code | Meaning |
|---|---:|---|
| `completed` | `0` | The clean gate was reached and any eligible lessons-learned phase completed; configured post-commit reviews also passed when required |
| Invocation error | `1` | The CLI invocation is missing required input |
| `failed` | `2` | Preflight or subsequent execution failed. If a checkpoint exists, it is preserved |
| `limit_reached` | `4` | The configured per-invocation review budget was used; run the same command to continue |
| `paused` | `5` | An Operator-requested safe halt was reached; address its reason and explicitly resume the saved continuation |

Rejected solutions and exhausted Fixer rounds are not terminal outcomes. After
`MaxFixAttempts` unsuccessful Fixer calls, the loop saves file contents, new files,
the complete index and provenance in a repository backup with a manifest.
It retains the full owned candidate, verifies its file, index, and ref fingerprints, and starts
another native review against the same base. A changed `HEAD`, unexpected paths or contents,
damaged artifacts, submodules, or reparse points are genuine technical failures
and stop the run without deleting uncertain state.

`MaxReviewCycles` is deliberately different: it lets a user cap one unattended
script invocation for token or time control. Every new invocation resets only
that cycle counter and retains the checkpoint. Reaching the limit leaves the
checkpoint resumable, does not mark any finding blocked, and the same command
continues with a fresh budget.

The lessons-learned phase does not consume `MaxReviewCycles`. If its Fixer
round reaches `MaxFixAttempts`, the candidate is preserved for review,
the phase stays open, and native review
continues. By default, an accepted lessons-learned solution is the final cycle.
With `ReviewAfterLessonsLearnedCommit = $true`, a real lessons-learned commit
resets clean passes and requires the configured native clean reviews again.
An accepted no-op completes immediately in either mode.

`InactivityTimeoutMinutes` defaults to 30. Codex roles, targeted tests, and host
gates may run for any total duration while they continue producing real output.
Heartbeats do not reset the inactivity clock. When the limit is reached, the
loop terminates the owned Windows process tree, uses the normal technical
recovery, and eventually returns to a new native review round instead of
stopping on a finding. Short Git control operations retain separate technical
deadlines.

While the repository lock is held, Windows receives a process-scoped
system-awake signal. It does not keep the display on, change update policy, or
cancel shutdown. The signal is released when the loop exits.

Pressing Ctrl+C writes a final interruption entry to `terminal.log` before the
console process exits whenever Windows delivers the console cancellation
event. The current checkpoint remains available for the next invocation.
Forced process termination and machine crashes cannot guarantee this final log
entry.

## Where to look when a run stops

1. Read the reported problem, `Recommended` action, and safe `Alternative`.
2. Open the single reported detail path when more diagnosis is needed.
3. Fix external prerequisites or repository state without editing the
   checkpoint.
4. Run the same command to resume after repairing the technical problem.

Old dirty `cluster_blocked` checkpoints are not cleaned automatically because
they cannot prove which changes belong to the Fixer. This is legacy recovery,
not an outcome produced by the current workflow.
