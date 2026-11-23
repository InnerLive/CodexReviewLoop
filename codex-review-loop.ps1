<#
.SYNOPSIS
Starts the unattended Codex Review Loop for a Git repository.

.DESCRIPTION
All model interactions run exclusively through the locally installed Codex CLI.
The loop reviews the branch, applies verified fixes, and only completes after
the number of clean passes configured in the profile.

CriticStartAfterReviews defaults to 5 completed native reviews across the durable
run. The Critic then advises Reviewer, Architect, and Fixer after every finished
review/fix round. Resume finishes interrupted work before new criticism.
Zero disables new critiques. Old enabled profiles adopt the new default.

ConfigPath is optional. Without an explicit path, profiles are resolved in this
order:
1. <RepoPath>\.codex-review-loop.psd1
2. <RepoPath>\.codex\review-loop.psd1
3. A profile under <tool directory>\profiles whose RepositoryPath exactly
   matches the canonical Git root.

If no profile is found, the tool creates a commented profile using the next
available number under <tool directory>\profiles, for example
MyProject-001.psd1 or MyProject-002.psd1, and continues the run.

Use operator-message.ps1 with the observed RunRoot to send one-time role evidence
or request -ReassessArchitect, -RequestCritic, or
-PauseAt AfterRole|AfterRound|BeforeCommit|BeforeCompletion. A reached
halt returns paused (exit 5); publication alone does not confirm process exit.
Address the reason before explicitly resuming the same compatible command.
Use operator-status.ps1 <RunRoot> [-Since <Cursor>] for read-only re-entry status;
saved state and available observations are separate, and missing facts are omitted.

.PARAMETER RepoPath
Path to the Git repository to review and, when needed, fix.

.PARAMETER ConfigPath
Optional path to a PSD1 profile. If the explicitly requested path does not
exist, a commented profile bound to the canonical RepositoryPath is created
there automatically.

.PARAMETER ReviewBase
Optional Git revision against which the branch is reviewed. It overrides the
profile for this invocation. Auto conservatively detects an evidenced parent
branch and otherwise uses the normal main/master fallback. When omitted while
resuming, the checkpoint keeps its recorded review base.

.PARAMETER TaskContext
Optional original assignment shared with all working roles. Without one, the
Architect reconstructs it from repository evidence. Resume inherits the saved
value; an explicit replacement, including an empty string, reclarifies the task
and invalidates dependent acceptance and review evidence.

.PARAMETER ReviewerInstructions
Optional supplemental developer instructions for the native Reviewer. An
explicit command-line value wins over the profile, including an empty string
that disables the profile value. The effective value is fixed for this invocation.

.PARAMETER Speed
Service tier for Codex role calls. Accepted values are standard and fast.
New runs default to standard. A resumed checkpoint keeps its recorded speed
when this parameter is omitted; an explicit value changes the speed for
subsequent role and thread-resume calls in that checkpoint.

.PARAMETER ModelTier
Model and reasoning preset for a new run: Auto, Economy, Balanced, or Quality.
An explicit value overrides the profile and CODEX_REVIEW_LOOP_MODEL_TIER.
Auto selects a preset from the active ChatGPT plan. Resume uses the checkpoint.

.PARAMETER CodexPath
Optional path to a specific Codex CLI executable. When omitted, the installed
Codex CLI is resolved automatically.

.PARAMETER NewRun
Starts a new run instead of using the most recent resumable checkpoint.

.PARAMETER OutputMode
Controls the level of terminal detail:
compact shows phases, decisions, findings, and role or loop failures while hiding
internal agent-command diagnostics (default);
balanced adds internal agent-command starts and failures;
detailed also adds successful completions and no-result searches.
Internal reasoning is never displayed.

.PARAMETER HeartbeatSeconds
Refresh interval for the in-place progress status shown for long-running Codex
roles and host gates. The default is 30 seconds. Set to 0 to disable heartbeats.

.PARAMETER ColorMode
Controls color output:
Host uses native PowerShell host colors (default);
Ansi and Always emit ANSI color codes;
Auto uses ANSI only in a suitable interactive terminal;
Never disables colors.
The terminal.log file never contains color codes.

.PARAMETER Json
Suppresses human terminal rendering and writes exactly one JSON result document
to stdout. OutputMode still controls which messages are written to terminal.log.

.PARAMETER Help
Shows this help without creating a profile or starting the review loop.

.EXAMPLE
C:\Tools\CodexReviewLoop\codex-review-loop.ps1 -RepoPath C:\dev\MyProject

Creates a commented profile when needed and uses standard speed.

.EXAMPLE
C:\dev\CodexReviewLoop\codex-review-loop.ps1 `
    -RepoPath C:\dev\Project `
    -ConfigPath C:\Configs\Project.psd1 `
    -Speed fast `
    -NewRun

Uses an explicit profile and enables fast mode for every role.

.EXAMPLE
C:\dev\CodexReviewLoop\codex-review-loop.ps1 C:\dev\Project `
    -ReviewBase origin/feature-parent

Overrides the profile review base for this run.

.EXAMPLE
C:\dev\CodexReviewLoop\codex-review-loop.ps1 C:\dev\Project -ReviewBase Auto

Uses conservative parent-branch detection for this run.

.EXAMPLE
C:\dev\CodexReviewLoop\codex-review-loop.ps1 C:\dev\Project `
    -OutputMode balanced `
    -HeartbeatSeconds 15 `
    -ColorMode Host

Adds concise CLI activity and reports progress every 15 seconds.

.EXAMPLE
C:\dev\CodexReviewLoop\codex-review-loop.ps1 C:\dev\Project `
    -ReviewerInstructions 'Pay particular attention to concurrency defects.'

Uses supplemental native Reviewer instructions for this invocation.

.EXAMPLE
C:\dev\CodexReviewLoop\codex-review-loop.ps1 C:\dev\Project -Json

Writes one machine-readable JSON result and no human terminal dashboard.

.EXAMPLE
C:\dev\CodexReviewLoop\codex-review-loop.ps1 -Help

Shows the full command help.

.NOTES
The ledger, checkpoints, and role logs are stored under the profile's LogRoot.
AutoCommit and HostGates are controlled by the profile as well.

.PARAMETER RequalifyExternalRefChange
Path to an operator-approved exact external-ref-change evidence package.
Acknowledges only that delta and preserves the failed candidate for a fresh
review. This operation exits without running models or repository gates.

.PARAMETER RequalificationDryRun
Validate the evidence and report the exact candidate and checkpoint pins without
writing a transition. Requires RequalifyExternalRefChange. See docs/operations.md.
#>
[CmdletBinding()]
param(
    [string]$RepoPath = "",

    [string]$ConfigPath = "",

    [string]$ReviewBase = "",

    [AllowEmptyString()]
    [string]$ReviewerInstructions = "",

    [AllowEmptyString()][string]$TaskContext = "",

    [ValidateSet("standard", "fast")]
    [string]$Speed = "standard",

    [string]$CodexPath = "",

    [switch]$NewRun,

    [string]$RequalifyExternalRefChange = "",

    [switch]$RequalificationDryRun,

    [ValidateSet("compact", "balanced", "detailed")]
    [string]$OutputMode = "compact",

    [ValidateRange(0, 3600)]
    [int]$HeartbeatSeconds = 30,

    [ValidateSet("Host", "Ansi", "Always", "Auto", "Never")]
    [string]$ColorMode = "Host",

    [switch]$Json,

    [Alias("h")]
    [switch]$Help,

    [ValidateSet('Auto', 'Economy', 'Balanced', 'Quality')]
    [string]$ModelTier
)

$ErrorActionPreference = "Stop"

if ($Help) {
    Get-Help $PSCommandPath -Detailed
    exit 0
}
if ([string]::IsNullOrWhiteSpace($RepoPath)) {
    $missingPathResult = [pscustomobject][ordered]@{
        Status = "failed"
        ExitCode = 1
        Reason = "A repository path is required."
        NextSteps = @(
            "Pass the repository as the first argument or with -RepoPath."
            "Run .\codex-review-loop.ps1 -Help for examples and all options."
        )
        RunRoot = ""
        StatePath = ""
        LedgerPath = ""
        ReviewCycles = 0
        CleanPasses = 0
    }
    if ($Json) {
        $missingPathResult | ConvertTo-Json -Depth 20
    }
    else {
        Write-Host "[X] A repository path is required." -ForegroundColor Red
        Write-Host "[!] Recommended:" -ForegroundColor Yellow
        Write-Host "    Pass the repository as the first argument or with -RepoPath."
        Write-Host "[i] Alternative:"
        Write-Host "    Run .\codex-review-loop.ps1 -Help for examples and all options."
    }
    exit 1
}

$modulePath = Join-Path $PSScriptRoot "CodexReviewLoop.psd1"
Import-Module $modulePath -Force

$arguments = @{
    RepoPath = $RepoPath
    NewRun = $NewRun
    RequalifyExternalRefChange = $RequalifyExternalRefChange
    RequalificationDryRun = $RequalificationDryRun
    OutputMode = $OutputMode
    HeartbeatSeconds = $HeartbeatSeconds
    ColorMode = $ColorMode
    Json = $Json
}
if ($PSBoundParameters.ContainsKey("Speed")) {
    $arguments.Speed = $Speed
}
if ($PSBoundParameters.ContainsKey('ModelTier')) {
    $arguments.ModelTier = $ModelTier
}
if (-not [string]::IsNullOrWhiteSpace($ConfigPath)) {
    $arguments.ConfigPath = $ConfigPath
}
if ($PSBoundParameters.ContainsKey("ReviewBase")) {
    $arguments.ReviewBase = $ReviewBase
}
if ($PSBoundParameters.ContainsKey("ReviewerInstructions")) {
    $arguments.ReviewerInstructions = $ReviewerInstructions
}
if ($PSBoundParameters.ContainsKey("TaskContext")) {
    $arguments.TaskContext = $TaskContext
}
if (-not [string]::IsNullOrWhiteSpace($CodexPath)) {
    $arguments.CodexPath = $CodexPath
}

$result = Invoke-CodexReviewLoop @arguments
if ($Json) {
    $result | ConvertTo-Json -Depth 20
}
exit ([int]$result.ExitCode)
