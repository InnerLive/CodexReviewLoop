# Codex Review Loop repository guidance

Use this file for repository-wide rules that must apply to every change. Keep
it practical and concise. Put detailed product behavior in the linked docs and
add new guidance here only for recurring mistakes or review feedback.

## Repository overview

Codex Review Loop is a cross-platform C# and .NET 10 CLI that reviews a branch,
fixes findings, verifies the exact worktree, runs repository-owned gates, and
commits only accepted work. Its primary requirement is reliable unattended
operation: a developer should be able to start a run and walk away.

Optimize in this order:

1. Correctness and trustworthy completion.
2. Reliable unattended operation on real Windows repositories.
3. Simplicity and maintainability.
4. Model-decision quality.
5. Cost, elapsed time, and local compute.
6. Useful diagnostics without noisy default output.

## Repository layout

| Path | Purpose |
|---|---|
| `app/Program.cs` | CLI and command dispatch |
| `app/Profiles.cs`, `app/Configuration*.cs` | TOML, migration and live configuration |
| `app/CodexClient.cs`, `app/Process*.cs` | Authenticated local CLI adapter and process ownership |
| `app/Engine.cs`, `app/Checkpoint.cs`, `app/FindingLedger.cs` | Durable state and invocation lifecycle |
| `app/Workflow.cs`, `app/Roles.cs`, `app/Architecture.cs`, `app/Retrospective.cs` | Review cycle and role contracts |
| `app/Repository*.cs`, `app/TransactionCommit.cs`, `app/Verification.cs`, `app/HostGateRunner.cs` | Recovery, verification and Git transactions |
| `app/Operator.cs`, `app/Runs.cs`, `app/Dashboard.cs`, `app/www/` | Shared control plane and local browser UI |
| `app/ConsoleRenderer.cs`, `app/Terminal.cs` | Terminal and transcript cursor |
| `src/*.cs` | Git transport, base selection, classification and cycle decisions |
| `prompts/` | Versioned role prompts |
| `schemas/` | Closed JSON schemas for structured roles |
| `tests/dotnet/` | xUnit behavior, process and integration suites |
| `tests/FakeCodex/` | Standalone deterministic peer |
| `docs/how-it-works.md` | Canonical workflow explanation |
| `docs/configuration.md` | Profiles and live configuration |
| `docs/operations.md` | Operation, resume, and failure handling |
| `archive/` | Read-only historical implementation evidence |

## Read before editing

- Workflow, role, state, or completion changes: read
  `docs/how-it-works.md`, the owning source file, related prompt/schema, and
  matching tests.
- Profile or public-option changes: also read `docs/configuration.md`,
  `app/Program.cs`, and profile tests.
- Terminal, timeout, recovery, or process-lifecycle changes: also read
  `docs/operations.md` and the matching transport and recovery tests.
- When a reliability issue resembles behavior in `archive/`, inspect the
  archived implementation and tests, then reuse the invariant rather than the
  old monolith.

## Development commands

Use the .NET 10 SDK and Git. Run from the repository root.

```text
dotnet build tests/dotnet -c Release
dotnet test tests/dotnet -c Release --filter FullyQualifiedName~Contracts
dotnet test tests/dotnet -c Release
dotnet run --project app -- --help
git diff --check
```

Use only disposable repositories and FakeCodex during development. For browser,
WSL and explicitly enabled live tests see [the validation record](docs/parity/README.md).

## Non-negotiable constraints

- All model interactions go through the locally installed and authenticated
  Codex CLI. Never add direct OpenAI HTTP/API access, credentials, or fallback.
- Keep the tool repository-agnostic. Reviewed repositories and their product
  knowledge must not become runtime dependencies.
- The C# CLI is the only active implementation. Do not add a second
  execution path or legacy compatibility shim.
- Public repository content is English.
- Never start or resume a productive review loop unless the user explicitly
  asks you to run it. Otherwise, provide the shortest command line that starts
  or resumes the requested loop.
- Do not require interactive architecture approval, routine command approval,
  manual finding classification, or manual profile creation.
- Never silently change speed, model, reasoning effort, service tier, or CLI
  transport.
- Never weaken a failing invariant to keep the loop moving.
- Preserve unrelated user changes and never include them in a loop commit.

## Architecture and role contracts

Use one central CLI adapter for every structured `exec` and `resume` call. Pass
`--ignore-user-config`, `--ignore-rules`, unattended full access, and explicit
model, reasoning, and service-tier values on every call. The native Reviewer
uses `codex review --base`; it receives no positional prompt, schema, JSONL
switch, or output-file switch. Supplemental Reviewer guidance may only use its
supported developer-instructions setting.

Resolve role models and reasoning through the central preset configuration in
`app/ConfigurationModels.cs`. See [model tiers](docs/configuration.md#model-tiers-and-speed)
for selection, profile overrides, and checkpoint behavior.

- Analysis roles must leave HEAD, index, tracked files, and untracked files
  unchanged.
- Fixers own worktree edits but never commits or Git refs.
- The orchestrator owns authoritative tests, verification, staging, and
  commits. Every accepted commit must represent the exact verified tree.
- Architect and Fixer make their existing decisions directly. The periodic
  Critic advises Reviewer, Architect, and Fixer on their working practices at
  cycle boundaries. It is not an additional code reviewer.
  Do not add approval, judge, veto, tie-break, or fallback roles.
- Prompts and schemas remain versioned resources, not large inline strings.
- Structured output is mandatory where a schema exists. A process failure,
  `turn.failed`, invalid structured result, or unsafe mutation is technical
  failure, not advisory output.

## Workflow invariants

- The current native review is authoritative. History supplies context only
  and never suppresses current findings.
- Findings remain active until the Architect accepts a solution after the Fixer or a later
  native review reports clean. An edit or commit alone never resolves them.
- Architect rejection returns to the Fixer. Exhausting `MaxFixAttempts`
  preserves and fingerprints the complete owned candidate for a new native
  review against the same base; it neither discards progress nor blocks findings.
- The Architect owns the evidenced shared goal and durable architecture orders.
  Omission never closes an order. Completion requires their explicit assessment
  and an overall judgment bound to the current tree and context revision.
- Configured host gates run after verification and before every commit. Recheck
  the patch, stage the exact tree, and advance HEAD with an old-value check.
- Completion normally requires the configured clean passes on unchanged HEAD.
  Every ordinary fix commit resets them.
- Lessons learned runs once at an eligible clean gate. Its retrospective uses
  the full evidenced loop and sends only justified guidance changes through the
  normal Architect-advice/Fixer/assessment/gate/commit path. An accepted result is
  final unless the captured `ReviewAfterLessonsLearnedCommit` setting requires
  clean reviews after a real lessons commit. Accepted no-ops finish directly.
- `MaxReviewCycles` limits native reviews per invocation, not the durable run.
  A new invocation resumes with a fresh budget.
- Durable transitions are atomic and idempotent. Resume must validate the
  repository, branch, review base, HEAD, and execution fingerprint. It inherits
  checkpoint speed unless the user explicitly changes it.

## Process and terminal rules

- Stream and flush stdout/stderr; capture a thread ID as soon as it appears.
- Bound inactivity, not total productive runtime. On cancellation or timeout,
  terminate the complete owned Windows process tree and keep the last valid
  checkpoint.
- Do not leave test, fake-Codex, or descendant processes running.
- `compact` is a supervisory dashboard. Show phases, findings, decisions,
  authoritative tests, commits, actionable failures, and completion. Hide
  internal command chatter, exploratory failures, and model reasoning.
- Keep full redacted JSONL/stderr diagnostics and a timestamped, ANSI-free
  `terminal.log`. Never expose secrets or internal reasoning.

## Engineering conventions

- Use portable .NET and exercise native Windows paths as well as Unix paths.
- Use `rg`/`rg --files` for discovery and `apply_patch` for hand-written edits.
- Put future directory-specific guidance in the closest nested `AGENTS.md`
  instead of expanding this root file with local rules.
- Change the existing responsibility owner instead of adding another layer.
- Prefer deleting or consolidating obsolete logic over adding special cases.
- Do not build a shell parser, command allowlist, or per-role sandbox matrix.
- Use structured values at boundaries and migrate only explicitly supported
  durable data; do not add a generic migration framework.
- Add profile flags only for genuine policy choices, not behavior that should
  be a reliable default.

## Code Review Rules

- Flag any direct API/model call outside `app/CodexClient.cs`; the safe path is the
  central authenticated Codex CLI adapter.
- Flag reviewer positional prompts or schemas; the safe path is native
  `codex review --base` plus optional supported developer instructions.
- Flag resolution without current Architect assessment or clean-review evidence.
- Flag commits that can include concurrent/unrelated changes or a tree that was
  not independently gated and identity-checked.
- Flag mutating retries without a durable recovery checkpoint and complete
  patch preservation.
- Flag fixed wall-clock limits for productive roles, incomplete Windows process
  cleanup, compact-mode transcript noise, or unredacted diagnostics.
- Reserve formatting checks for automated tooling; review semantic invariants
  and safe recovery behavior.

## Definition of done

Before handing off a change:

1. Run focused tests for the changed responsibility.
2. Run the entire C# suite for orchestration, persistence, process, profile or adapter changes.
3. Build the target package with the .NET 10 SDK.
4. Run positive and negative role schema tests.
5. Check the CLI-only boundary and run `git diff --check`.
6. Verify `--help` when public behavior or options change.
7. Confirm the worktree contains only intended changes and no test/Codex child
   process or repository lock remains.
8. State exactly what was tested and what was deliberately not run.

Do not archive, commit, push, publish, or run against a real product repository
unless the user requested that action.
