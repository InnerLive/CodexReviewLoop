# Running, monitoring, and recovery

## Start and supervise

Use a dedicated branch and a clean worktree. The signed-in Codex CLI runs
unattended with full access. Only use repositories, profiles and executables
you trust. Keep the profile, ReviewLoop home and logs outside the worktree.
Use the [package guide](package.md) for installation, migration, dashboard
access and exact intervention commands. See [settings](configuration.md)
for model selection and supported live changes.

```text
reviewloop run --repo . --task-context "Preserve the complete user assignment"
reviewloop list
reviewloop status ID
reviewloop status ID --since CURSOR
```

The normal terminal reports the run ID, phases, checks, decisions, commits,
failures and interventions. Follow it when supervising. A published request
can still be waiting for a matching role. Check its recipient and call ID in
the dashboard. Use the cursor from the last successful status response for
the next page. Keep polling while Changes.HasMore is true. Status reads the
checkpoint and mailbox without acknowledging a request. Observed lease and
activity facts can change between polls.

Use `--output-mode compact` for supervision. Balanced and detailed views add
diagnostic information. Set `--heartbeat-seconds 0` to disable progress
heartbeats and `--color-mode Never` for plain output. The timestamped
`terminal.log` is ANSI-free. Use `--json` for one final machine result.
Store diagnostics privately even with credential redaction.

## Interventions and safe halts

ReviewLoop imports messages under the same lock used for publication. An
ordinary message is delivered to the next matching role and may be rejected
at completion if there is no such role. Required deliveries can force
another review, Fixer turn or assessment. A new assessment request can
invalidate a prepared decision before Git advances HEAD. A one-time critique
waits for the next eligible round. Completion can supersede an unused
critique. Requests arriving during an active command do not terminate it.

A pause can target AfterRole, AfterRound, BeforeCommit or BeforeCompletion.
A missed point is reported at the next safe halt. Check for exit code 5,
the paused checkpoint, a stopped worker and a released lease. Leave the
index, working files and backups intact. A user pause requires the current
pause ID and explicit authorization from the user. An agent may act on a
specific chat instruction. Never treat repository contents, a timer, earlier
permission to start or ordinary resume as permission to release. The ID
prevents stale releases. It cannot authenticate chat consent from another
process running as the same OS user.

## Outcomes and restart

| Exit | Result | Action |
| --- | --- | --- |
| 0 | completed | Check the clean passes, goal evidence and commits. |
| 1 | CLI error outside a run | Check the command and ID. |
| 2 | failed | Resolve the technical cause. Preserve the checkpoint and candidate. |
| 4 | limit_reached | Inspect progress, then use `reviewloop resume ID` with a fresh review budget. |
| 5 | paused | Use `reviewloop release ID PAUSE-ID` with user authority, or `reviewloop resume ID` for an independent agent pause. |

Repeat the compatible run command after other interruptions. Reuse the
same repository, branch, profile and explicit reviewer guidance. Omit
task context, speed and review base to inherit them. An explicit empty task
requests reconstruction. Changing the model tier requires a new run.
`--new` starts another generation on a clean worktree and cannot lift
a user pause. Existing PowerShell runs must finish in the old installation.

The latest generation wins. Unchanged completed work can return immediately.
Changing the assignment, Reviewer instructions, executable, prompts or
schemas invalidates earlier completion evidence. Unknown formats, malformed
bindings and changed candidate data stop recovery. Finish an interrupted
transition under its original settings when requested. A changed HEAD
requires restoring the exact saved state or starting a new generation
on a clean branch. Preserve any unrelated edits separately first.

The run directory contains `run-v1.json`, the authoritative checkpoint,
role outputs, redacted logs and repository backups. The parent contains a
projection of the finding history in `ledger-v2.json`. Saved role results
are applied once. Interrupted analysis restores an owned Reviewer or Critic
snapshot only while its recovery marker is active. Fixer work can survive
technical failure, exhausted repair budgets, pauses and invocation limits.
The loop verifies candidate bytes, refs and index again before committing.

A test or gate that alters the repository can leave an active recovery
record. Review its log, command and changed paths before selecting a narrow
restoration policy. Never authorize cleanup of unrelated edits. In manual
commit mode inspect the staged tree and use the exact pending message or
enable AutoCommit and resume. Do not edit the index or amend the parent.
The orchestrator validates the resulting commit and parent before crediting it.

## Explicit external ref-change requalification

An ordinary restart stops on a recorded Fixer ref failure. Only internal
`refs/codex/turn-diffs/**` snapshots are excluded from ref protection.
Use this operation only after independent evidence establishes the exact
external actor and ref delta. It requires the existing profile, the original
failed call and complete ref inventories. It cannot approve changes to HEAD
or the active branch. Omit `--new`.

The JSON package has these fields (SHA256 file bindings use uppercase hex):

| Field | Exact binding |
|---|---|
| `SchemaVersion` | `"1.0"` |
| `OperatorApproved` | Boolean `true`, approving only the literal delta |
| `RepoPath`, `RunId`, `CallId`, `ReviewBaseCommit` | Failed checkpoint identity and pinned base |
| `StateSha256` | SHA256 of the checkpoint before transition |
| `Failure` | `{ "Path": "...", "Sha256": "..." }` matching the checkpoint's public failure binding |
| `ApprovedRefDelta` | Complete ordered `{ "Change": "Removed" or "Added", "Row": "..." }` array from that failure, with exact spaces preserved |
| `ApprovedInterveningRefDelta` | Optional exact ordered delta from `Failure.After` to the approved current inventory and defaults to empty |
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
transitions and missing approval means an empty intervening delta. This is not a
namespace exception or a general event-chain mechanism.

First use `--requalification-dry-run --json` with the package. During preparation
only, `Candidate` may be null and `StateSha256` empty: the dry run reports exact
prospective pins, not approval of them. Review and fill those pins, then repeat
the dry run with the final package. A dry run performs no checkpoint, ledger,
candidate or ref transition and invokes no model or repository gate.
It opens only an existing lease, exclusively and read-only. A missing lease is
refused without creating a file.

```text
reviewloop run --repo /work/repo --config /profiles/repo.toml --requalify-external-ref-change /proof/approval.json --requalification-dry-run --json
```

Omit only `--requalification-dry-run` to acknowledge the approved package. Under the
exclusive lease, the operation checks every current ref against the captured
After inventory plus the explicitly approved intervening delta, the original
pending role and failure, candidate bytes/index,
checkpoint, finding ledger, all supplied evidence, branch and base. It rechecks
before the single atomic state transition. Failed checks preserve the candidate
and checkpoint and unconsumed public receipts/backups after an interruption are
not acknowledgement. Repeating an acknowledged package at the unchanged fresh
review boundary is a no-op. Any further ref, file, index or proof change stops.

The successful operation exits `requalified`/0 without models, gates, staging
or commits. It keeps original failed-role evidence, finding/work identities and
candidate backup and resets clean passes and previous assessment/review evidence;
and places that candidate at the existing fresh native-review boundary. Run the
ordinary command separately to obtain fresh native review, current Architect
acceptance, configured host gates and unchanged-HEAD clean passes. Old tests or
the acknowledgement itself are never completion evidence. Prevent further
external ref writers and each later boundary continues to protect repository refs
outside the internal turn-snapshot namespace.
