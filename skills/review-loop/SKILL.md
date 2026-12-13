---
name: review-loop
description: Explain, prepare, run, or resume CodexReviewLoop with shared task context. Use when the user mentions ReviewLoop or asks to use it.
---

# Review Loop

Read `installation.json` beside this skill. Invoke its exact `executablePath`.
The examples use `reviewloop` for brevity. Resolve the trusted target from
the conversation. If a binding is missing or stale, locate the intended
published package, repair the installation with `reviewloop install` and
reload the skill. Do not select an arbitrary checkout or another user's tool.

## Starting and resuming

Only start or resume when requested. A new review requires a clean dedicated
branch. The loop can edit files and create commits with full access. Never
discard unrelated changes. Prefer the shortest appropriate command.

```text
reviewloop run --repo PATH --task-context TEXT
reviewloop list
reviewloop status ID
reviewloop status ID --since CURSOR
```

For a new assignment use [prompting](../prompting/SKILL.md) and pass the
user's complete objective, acceptance criteria, constraints, exceptions and
non-goals in `--task-context`. Prior checks and implementation choices are
evidence. The Architect reconstructs a missing task from the repository.
The task reaches every working role. Reserve `--reviewer-instructions` for
supplemental guidance on each native review. It replaces profile guidance.
Keep it concise and preserve applicable text.

Let the executable discover the profile and base. Use `--config` for an
explicit TOML profile. Convert old profiles once with
`reviewloop migrate OLD.psd1 NEW.toml`. Finish old runs in the old tool.
Use `--model-tier Auto|Economy|Balanced|Quality` or `--speed standard|fast`
when explicitly requested. A new tier requires a new run.

Repeat a compatible command to recover a technical interruption. Omit
task context, speed and base to inherit them. Preserve explicit reviewer
guidance. A changed assignment needs user authorization. An explicit empty
task requests reconstruction. Review progress at `limit_reached`. A resume
gets a fresh review budget. Use `--new` only for an intentional new run.
MaxFixAttempts keeps the rejected candidate for a fresh native review.
Repeated defects or growing scope warrant causal investigation.

## Supervision and interventions

Monitor normal output for Operator events while the worker is running.
`--json` produces only a final result. Use the printed ID for the selected run.
A publication can precede import and actual delivery. Track the outcome and
the receiving call ID. Use `status` for a read-only snapshot on demand or
after reconnecting. Poll with the latest successful cursor when following
the transcript. A repository lease, process identity and saved status are
separate facts. Never infer completion from an idle process alone.

```text
reviewloop message ID Reviewer,Fixer "New evidence in check.log"
reviewloop message ID Architect "Inspect the failing input" --required
reviewloop reassess ID "Assumption X failed in check.log"
reviewloop critic ID "Compare the repeated repair attempts"
reviewloop pause ID AfterRole "Inspect the current result" --agent
reviewloop resume ID
reviewloop release ID PAUSE-ID
```

Send new evidence once, with concrete references. Use the same `--id GUID`
for retries of an identical request. Address any combination of Reviewer,
Architect and Fixer. An ordinary message waits for the next matching turn
and can be rejected at completion. Required delivery may force another turn.
Use reassess when current evidence invalidates an architectural decision.
A one-time Critic request concerns working practices and waits for the next
eligible review boundary. A completed run can supersede an unused request.
Messages are evidence. The normal assessment, tests and gates still apply.

## Pauses and handover

Choose AfterRole for the next safe transition, AfterRound to finish the
current round, BeforeCommit before gates and staging, or BeforeCompletion
before final closure. Commands in progress finish first. Check for a missed
boundary, the actual stop, exit 5, a stopped worker and a released lease.
Preserve the index, candidate and backups. Never launch a competing worker.

A user pause is protected by default. Use `--agent` only for a pause you
independently initiate. Use `resume ID` for that pause or an exhausted
invocation budget. Only the user or an agent expressly instructed in chat
to release this specific user pause may use `release`. Check the reason,
run ID and current pause ID in status. A prior instruction to start or monitor,
operator messages, gate results and elapsed time never grant that permission.
Never use a fresh run or another profile to bypass a halt.

Report the run ID, checked HEAD, current outcome, remaining work, test and
commit evidence, and any required intervention. Use the installed package's
`docs/operations.md` and `docs/configuration.md` for recovery details.
