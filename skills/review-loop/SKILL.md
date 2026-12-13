---
name: review-loop
description: Explain, prepare, run, or resume CodexReviewLoop with shared task context. Use when the user mentions ReviewLoop or asks to use it.
---

# Review Loop

Read `installation.json` beside this skill. Use its `repositoryPath` as
`$reviewLoopRoot` and its `executablePath`, when present, for every command. Infer the target
repository from the conversation. Resolve paths and routine configuration yourself.

Start or resume only when asked. The loop can edit and auto-commit; new runs
require a clean dedicated branch. Preserve unrelated changes.

## Installed .NET package

When `executablePath` is set, invoke that exact binary. The command examples
below for source checkouts describe the same operations. Use these spellings
for the package and never invoke the source scripts or open an old checkpoint.

```text
reviewloop run --repo PATH --task-context TEXT
reviewloop list
reviewloop status ID [--since CURSOR]
reviewloop message ID Reviewer,Fixer TEXT [--required] [--id GUID]
reviewloop reassess ID TEXT
reviewloop critic ID TEXT
reviewloop pause ID AfterRole TEXT --agent
reviewloop resume ID
reviewloop release ID PAUSE-ID
```

Use the printed run ID. Monitor normal output including Operator events.
Avoid JSON-only final output when supervising. A user pause is protected by
default in both terminal and dashboard. Reserve `--agent` for a pause you
initiate independently. Only the user or an agent expressly instructed in chat
to release this specific pause may use `release`. Check the reason, run ID and
current pause ID in status. A prior instruction to start or monitor a run,
operator messages, gate results and elapsed time never grant that permission.
Never use a fresh run or another profile to bypass a halt.

Use `--reviewer-instructions`, `--model-tier`, `--speed`, `--new` and
`--config` for the corresponding source options. Profiles use TOML. Convert an
existing profile once with `reviewloop migrate OLD.psd1 NEW.toml`. See
`docs/package.md` and `reviewloop --help` for package-specific details.
For a source installation without executablePath, use PowerShell 7.

## Shared task and resume

For a new run, preserve the user's full assignment, acceptance criteria,
constraints and explicit exceptions in `-TaskContext`, applying
[prompting](../prompting/SKILL.md). This saved assignment reaches every working role
on each call. Keep the derived goal focused on the desired outcome; evolving defect,
repair and acceptance status belongs in work orders and assessments. Implementation
choices and previous checks are evidence. Without a supplied task the Architect
reconstructs the goal from the branch and project sources.

```powershell
& (Join-Path $reviewLoopRoot 'codex-review-loop.ps1') -RepoPath $repoPath
```

Add `-TaskContext $taskContext` for a new supplied task. Profiles and review bases
are discovered automatically. Repeating the compatible command resumes its checkpoint;
`-NewRun` starts another run and is unnecessary to refresh an exhausted repair round.

Let new runs use the configured model tier. Pass `-ModelTier` with the requested
value (Auto, Economy, Balanced, or Quality) when the user chooses one. Resume
inherits the checkpoint's tier. A tier change requires an explicitly requested
new run. If support is unclear, check local `-Help`. See `docs/configuration.md`
in the tool checkout for tier settings.

On resume, omit TaskContext to inherit the saved assignment. Replace it only for a
user-authorized assignment change; an explicit empty value requests reconstruction.
Use ReviewerInstructions for guidance needed on every native review. An explicit
CLI value replaces profile guidance, so preserve any still-applicable text.
Retain the exact supplied text on resume; only its fingerprint is checkpointed.
It is fixed for the invocation. To change it during a run, pause safely and resume
with the intended guidance; existing review/acceptance evidence is requalified.

MaxFixAttempts returns the preserved candidate to native review. MaxReviewCycles
bounds one invocation and resets on resume. Assess progress at `limit_reached`;
repeated defects or growing scope need causal diagnosis before continuing.
Architect acceptance, current tests and configured gates remain required.

## Supervise the normal output

Continue following the normal loop output. Send only new evidence or a specific
intervention; do not repeatedly transfer the task, summarize the run, or request
separate acknowledgment or evaluation summaries.

Use the exact reported RunRoot containing `run-v1.json` for every intervention:

| Need | Action |
| --- | --- |
| A hint for one matching call per role | Message with explicit recipients |
| New product evidence requires revisiting a decision before more fixing or acceptance | Architect reassessment |
| Evidenced recurring working-process problems | One-time Critic request |
| A necessary investigation or handover | Controlled pause |
| Re-entry after context loss or unclear pending interventions | Read-only status |

Already live-changeable profile settings use the existing profile/configuration
reload path in `docs/configuration.md`; do not send them as operator requests.
Resolve this and `docs/operations.md` (boundaries/recovery) and
`docs/how-it-works.md` (workflow) from `$reviewLoopRoot`.

## Messages and reassessment

```powershell
& (Join-Path $reviewLoopRoot 'operator-message.ps1') $runRoot -To Architect -Message 'Check the new evidence: check.log.'
& (Join-Path $reviewLoopRoot 'operator-message.ps1') $runRoot -To Reviewer,Fixer -Message 'Recheck cancellation recovery.' -RequireDelivery
& (Join-Path $reviewLoopRoot 'operator-message.ps1') $runRoot -ReassessArchitect -Message 'Reason: assumption X failed. Evidence: check.log.'
```

Choose Reviewer for native review evidence, Architect for advice/assessment and
Fixer for implementation evidence. A message is delivered once per recipient:
a Reviewer hint applies to one native review, not subsequent review cycles.
Pending delivery survives resume; transport retries belong to the same logical
call. Running calls are never interrupted. RequireDelivery can force addressed
roles before the next unsealed commit or completion, within existing budgets;
it does not make the message permanent. Otherwise, recipients with no further
matching call are rejected at completion.

ReassessArchitect uses the existing Architect session and normal decision contract.
It remains effective during commit/completion gates before atomic HEAD advancement
or completion. It preserves the candidate and still-matching test evidence.
It has no To, RequireDelivery or PauseAt.

Publication returns an ID. Retry an uncertain publication with identical arguments
and `-Id $messageId`; this does not redeliver a consumed message. Changed content
needs a new ID. Normal output reports delivery, evaluation, rejection or a reached
halt. Delivery is not agreement or resolution: inspect the normal role result.
Requests never replace the assignment or grant acceptance.
Never edit checkpoints/mailboxes or silently forward requests to a different run.

## One-time Critic

```powershell
& (Join-Path $reviewLoopRoot 'operator-message.ps1') $runRoot -RequestCritic -Message 'Repeated repairs assume X. Evidence: assessment-3.json.'
```

Check what participants received, existing criticism and their response. Do not
repeat requests without new evidence or infer poor work from elapsed time alone.
The advisory Critic handles selected requests at the next legal cycle boundary,
even with automatic critiques disabled; a due automatic call handles them too.
It interrupts no work. A due Critic can follow a clean review while more reviews
are required. Pending requests survive pause, budget exhaustion and resume.
Completion takes precedence and supersedes remaining requests.
This mode excludes To, RequireDelivery, PauseAt and ReassessArchitect.

## Controlled pause and handover

```powershell
& (Join-Path $reviewLoopRoot 'operator-message.ps1') $runRoot -PauseAt AfterRole -Message 'Inspect the current result.'
& (Join-Path $reviewLoopRoot 'operator-message.ps1') $runRoot -PauseAt AfterRound -Message 'Investigate repeated repairs.'
& (Join-Path $reviewLoopRoot 'operator-message.ps1') $runRoot -PauseAt BeforeCommit -Message 'Check an external prerequisite.'
& (Join-Path $reviewLoopRoot 'operator-message.ps1') $runRoot -PauseAt BeforeCompletion -Message 'Check final operational evidence.'
```

AfterRole selects the earliest safe transition after the current call. AfterRound
finishes the current review/repair round, including its commit or candidate
preservation. BeforeCommit stops before gates/preparation, including no-ops;
BeforeCompletion stops after final assessment/gates. A missed boundary stops at
the next safe point and is reported explicitly. Active tests, gates and transactions
finish their required checks/recovery; no model process is cancelled.

Wait for `paused` (exit 5), the requested/reached boundary, and confirmation that
the loop process has exited and released its repository lease before takeover.
A saved status or published request alone is insufficient. Preserve HEAD, refs,
index, candidate and recovery artifacts. Address the cause, then explicitly repeat
the compatible start command. Do not restart automatically while the cause remains.
Reached requests are consumed; other pending requests survive resume.

## Status only when needed

```powershell
$status = & (Join-Path $reviewLoopRoot 'operator-status.ps1') $runRoot | ConvertFrom-Json
& (Join-Path $reviewLoopRoot 'operator-status.ps1') $runRoot -Since $status.Cursor
```

Saved contains checkpoint facts; Observed contains separately sourced observations.
Neither a saved active role nor recent terminal output proves a running process.
A held repository lease identifies no process or run. Status reads pending
requests without importing them or changing the run.

Since returns up to 50 complete new terminal.log lines and a new Cursor. Continue
with that cursor while Changes.HasMore. After a foreign/reset cursor rejection,
obtain a fresh status.
