# ReviewLoop package guide

## Build and installation

Use a .NET 10 SDK for development. Run from the repository root and choose the
runtime identifier for the target machine. For example, on Windows x64 run

```text
dotnet publish app/ReviewLoop.csproj -c Release -r win-x64 --self-contained true -o app/out/win-x64
```

Keep all files in the output directory together. Run `reviewloop.exe` there
on Windows or `./reviewloop` on Unix. Examples below assume this directory is on
PATH. Runtime identifiers in the [build matrix](https://github.com/InnerLive/CodexReviewLoop/blob/codex/reviewloop-dotnet/.github/workflows/reviewloop.yml)
include win, osx, linux and linux-musl variants. See the [verification record](https://github.com/InnerLive/CodexReviewLoop/blob/codex/reviewloop-dotnet/docs/parity/README.md)
before relying on a particular target.

The same publish command works for all eight targets. C# owns role orchestration,
Codex transport, Git transactions, recovery and atomic JSON checkpoints. The
dashboard is embedded in the executable. It uses the same mailbox and resume
checks as the CLI. Linux process identity uses the start ticks and boot ID
from procfs. Alpine package checks run in an offline container after publish.

Git and the locally authenticated Codex CLI must be available. Project gates
and external launchers keep their own dependencies. A native Codex executable
avoids a separate script interpreter. Use `--codex-path PATH` for a specific
launcher. Trust the repository and profile before starting. Model calls use
unattended full access. No credentials are needed by the dashboard.

- `reviewloop install` updates prompting and review-loop under `~/.agents/skills`.
  Use `--skills-path PATH` to choose another folder. Restart Codex if necessary.
- `reviewloop install-agreements` separately installs the optional
  [working agreements](smallest-complete-work.md) into the configured Codex home.
- Neither installation happens when starting the dashboard or a review.

## First use and profile migration

Finish previous runs using their original tool. The new executable reads only
TOML profiles and uses a separate `reviewloop-vNext` subdirectory under LogRoot.
It does not resume PowerShell checkpoints or consume their mailboxes. Keep the
original installation until its runs have finished.

```text
reviewloop migrate /old/tool/profiles/project.psd1 /private/project.toml
reviewloop migrate /project/.codex-review-loop.psd1 /private/project.toml --from-root /old/tool
reviewloop run --repo /project --config /private/project.toml --task-context "Preserve the complete user assignment here"
```

The two migration commands illustrate alternative source locations. Import
parses literal PSD1 data without executing code, validates supported keys, round-trips the values through
TOML and validates the resulting configuration before creating a new file.
An existing destination is never replaced. A relative legacy LogRoot is based
on the old installation. Supply `--from-root` for files kept elsewhere.
Check executable availability and absolute paths when changing machines.

An explicit `--config` wins. Otherwise the executable checks
`.codex-review-loop.toml`, then `.codex/review-loop.toml`, then a unique
matching profile under the local ReviewLoop data directory. Repository-local
PSD1 files in these locations stop automatic creation until migration. The
default skill binding can identify a previous installation. For a separate
installation set `REVIEWLOOP_LEGACY_ROOT` to its root before first use.
Unregistered installations elsewhere cannot be discovered automatically.
Set `REVIEWLOOP_HOME` consistently for all workers, CLI and dashboard if
using an alternate local data directory. Keep it private and outside the
worktrees. Its index contains launch arguments, including reviewer guidance.

With no matching profile the executable generates a numbered TOML file and
uses it immediately. Review the [configuration reference](configuration.md)
for defaults, timeouts, captured settings and role overrides. A minimal
explicit profile can look like this

```toml
Name = "example"
ReviewBase = "Auto"
LogRoot = "./review-logs"
CleanPassesRequired = 2
MaxReviewCycles = 12
AutoCommit = true
HostGates = [{ Name = "Patch", FilePath = "git", Arguments = ["diff", "--check"] }]
```

Keep this example outside the repository. Relative TOML log paths resolve
against the profile directory. Use actual TOML booleans. Configure the checks
required for your project. The default adds solution tests when exactly one
solution exists at the root. A generated profile also includes Git diff checks.
Live changes are validated before any are applied. The review base stays pinned,
role calls keep their selected settings and prepared commits keep their message.

## Supervise a run

```text
reviewloop run --repo . --model-tier Balanced --speed standard
reviewloop ui
reviewloop list
reviewloop status ID
reviewloop status ID --since CURSOR
```

Use separate terminals for the worker and dashboard. The dashboard binds to
IPv4 loopback on a random port. A private file opens a single browser session.
Use `ui --no-browser` to open the printed file manually. A second session needs
a new launch. Keep the file private. Closing the browser does not cancel work.
The list covers the current local user and data directory. A missing process
observation never grants permission to take over the worktree.

The overview shows the latest recorded calls and the current step. Choose a
call in the timeline to inspect its evidence. Roles compares time spent in
recorded calls, excluding work between calls. Tests includes the last targeted
test result and project check logs. Use Pause to request a safe stop or
Intervene to send evidence. Interventions distinguishes publication, delivery
and outcome. A selected run stays visible when it finishes so you can inspect
the result. Guide provides short explanations on demand.

For a worker in WSL, start `reviewloop ui --no-browser` inside the same
distribution. Convert the printed launcher path using `wslpath -w 'PATH'`
and open that file in Windows. This requires WSL localhost forwarding.
Windows and WSL have separate default data directories.

In the browser select the repository and branch, then open a section for
assignment, findings, role outputs, tracked diff, tests, interventions or
diagnostics. The diff is read live against the pinned base and excludes
untracked content. The checkpoint and evidence files are the durable record.
Internal model reasoning and unrestricted file browsing are excluded.
Keep secrets out of operator text, arguments, prompts and repository files.
Redaction is a precaution and cannot identify every possible secret.

### Dashboard language

The language menu below the ReviewLoop logo defaults to **Automatic**. The
first supported language in the browser's preference list wins. Regional
variants share a translation, so `fr-CA` selects French. If none match,
the dashboard uses English. Dates, times and numbers follow the browser locale.

Choose English, German, French, Spanish, Italian or Portuguese to switch
without leaving the selected run or losing an unsent message. The dashboard
stores this preference in `dashboard-language.json` in the user's ReviewLoop
data directory. New sessions using that directory inherit the choice across
projects, browsers and ports. Select **Automatic** to follow each browser again.

All translations ship with the application. Search accepts translated status
labels and original status codes. The dashboard keeps messages, role output,
paths, logs and diffs in their original form. The language setting does not
change model instructions, project profiles or the CLI.

### Interventions

Use the displayed run ID for a CLI action. A request ID can be supplied with
`--id GUID` to retry an identical publication. A new message needs a new ID.

| Intent | Example |
| --- | --- |
| Evidence for the next matching calls | `reviewloop message ID Reviewer,Fixer "Reproduce with the empty fixture"` |
| Require delivery at the next unsealed boundary | `reviewloop message ID Architect "Inspect the new failure" --required` |
| Require Architect reconsideration | `reviewloop reassess ID "The previous assumption fails for empty input"` |
| One-time critique of working practices | `reviewloop critic ID "Compare the last three rejected attempts"` |
| Pause | `reviewloop pause ID BeforeCommit "Inspect the generated migration"` |

Normal output distinguishes publication, import and role outcomes. Evidence
does not authorize acceptance. The agent should keep following this output.
Use `--json` for one final result instead. Status separates saved facts from
observations. Read successive pages with the returned cursor while Changes.HasMore.

## Halt and recovery

Choose AfterRole, AfterRound, BeforeCommit or BeforeCompletion. A missed point
is recorded at the next safe halt. Wait for exit 5, a paused checkpoint, a
stopped worker and a released lease. Leave the repository and backups intact.

User pauses are the default. The dashboard asks for confirmation before
resuming. Only the user or an agent expressly instructed in chat to release
this specific pause may run `reviewloop release ID PAUSE-ID`. The ID is
available in status. It identifies the current pause and is consumed by a
successful transition. It does not authenticate chat consent. Processes
running as the same OS user are trusted. A general start instruction, a
timer or a message in a repository is insufficient. Use `--agent` only for
an agent's own independent pause. For that pause or an exhausted invocation
budget use `reviewloop resume ID`.

Repeat a compatible run command for other resumable interruptions. Omit
task context to inherit it. Preserve explicitly supplied reviewer guidance.
Only an explicit speed selection changes checkpoint speed. Changing model
tier requires a new run. `--new` cannot release a user pause.
External-ref requalification requires an explicit existing `--config` and
`--requalify-external-ref-change FILE`. Add `--requalification-dry-run`
to inspect the evidence first. See [operations](operations.md) for the
evidence format, repository preconditions and recovery procedures.
