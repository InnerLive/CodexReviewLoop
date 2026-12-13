#Requires -Version 7.3
<#
.SYNOPSIS
Compare public CLI runs against a clean local clone at 5246aaa. All reviewed
repositories, profiles and fake responses are generated afresh for each engine.
.EXAMPLE
./tests/Compare-Engines.ps1 -ReferenceRoot C:\temp\baseline -Executable .\app\bin\Release\net10.0\reviewloop.exe
.EXAMPLE
./tests/Compare-Engines.ps1 -ReferenceRoot C:\temp\baseline -ReferenceOnly
#>
[CmdletBinding(DefaultParameterSetName='Compare')]
param(
    [Parameter(Mandatory)][string]$ReferenceRoot,
    [Parameter(Mandatory, ParameterSetName='Compare')][string]$Executable,
    [Parameter(Mandatory, ParameterSetName='Baseline')][switch]$ReferenceOnly
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$ReferenceRoot = (Resolve-Path -LiteralPath $ReferenceRoot).Path
if (-not $ReferenceOnly) { $Executable = (Resolve-Path -LiteralPath $Executable).Path }
$fake = Join-Path $ReferenceRoot 'tests/FakeCodex.ps1'
$revision = '5246aaa992f3db78a675b9a32a482f31d80bd7f1'

function Invoke-FixtureGit([string]$Repository, [Parameter(ValueFromRemainingArguments)][string[]]$Arguments) {
    $out = & git --no-optional-locks -C $Repository @Arguments
    if ($LASTEXITCODE) { throw "Git failed in $Repository ($Arguments)." }
    $out
}

function Assert-Equivalent([string]$Name, $Expected, $Observed) {
    $a = ConvertTo-Json -InputObject $Expected -Depth 20 -Compress
    $b = ConvertTo-Json -InputObject $Observed -Depth 20 -Compress
    if ($a -cne $b) { throw "$Name differs. Expected $a. Observed $b." }
}

function Assert-Invocation([string]$Name, $Expected, $Observed) {
    foreach ($field in $Expected.Keys) {
        Assert-Equivalent "$Name $field" $Expected[$field] $Observed[$field]
    }
}

# Compare semantic arguments and evidence, excluding invocation IDs, timestamps,
# OS paths, command quoting and dynamic log filenames.
function Get-RoleTrace([string]$Log) {
    foreach ($line in Get-Content -LiteralPath $Log) {
        $call = $line | ConvertFrom-Json
        $argv = [string[]]$call.arguments
        $modelIndex = [Array]::IndexOf($argv, '-m')
        $baseIndex = [Array]::IndexOf($argv, '--base')
        $native = $call.callKind -eq 'review'
        if ($modelIndex -lt 0 -or $argv -cnotcontains '--yolo' -or $argv -cnotcontains '-C') {
            throw 'Missing model, unattended mode or repository argument.'
        }
        if ($native) {
            if ($baseIndex -lt 0 -or $baseIndex -ne $argv.Length - 2 -or $call.prompt -or
                $call.schemaPath -or $call.resultPath -or $argv -contains '--json') {
                throw 'Invalid native review invocation.'
            }
        } elseif (-not ($call.schemaPath -and $call.resultPath -and $call.prompt) -or
            $argv -notcontains '--json' -or $argv -notcontains '--ignore-rules' -or
            $argv -notcontains '--ignore-user-config') {
            throw 'Incomplete structured invocation.'
        }
        $instructions = $call.prompt + (($argv -match '^developer_instructions=') -join '')
        [ordered]@{
            Kind = $call.callKind
            Phase = $call.phase
            Thread = $call.resumeThreadId
            Schema = [IO.Path]::GetFileName($call.schemaPath)
            Model = $argv[$modelIndex + 1]
            Settings = @($argv -match '^(model_reasoning_effort|service_tier|review_model)=' |
                ForEach-Object { $_ -replace "['`"]", '' } | Sort-Object)
            Base = if ($native) { $argv[$baseIndex + 1] }
            Evidence = @('fixture-guidance','fixture-defect','fixture-approach','fixture-fix','W-1' |
                Where-Object { $instructions.Contains($_) })
        }
    }
}

function New-ComparisonCase([string]$Directory, [string]$Scenario) {
    $repo = Join-Path $Directory 'sample repo'
    [void][IO.Directory]::CreateDirectory($repo)
    Invoke-FixtureGit $repo init -q -b main
    Invoke-FixtureGit $repo config user.name 'Parity Tests'
    Invoke-FixtureGit $repo config user.email 'parity@example.invalid'
    Invoke-FixtureGit $repo config core.autocrlf false
    Set-Content -LiteralPath (Join-Path $repo 'README.txt') -Value 'initial' -NoNewline
    @'
$ErrorActionPreference = 'Stop'
if ($args[0] -eq 'test' -and ((Get-Content -Raw README.txt) -cne 'fixed' -or
    (Get-Content -Raw added.txt) -cne 'retained')) { exit 7 }
Add-Content -LiteralPath (Join-Path $PSScriptRoot '../checks.log') -Value $args[0]
'@ | Set-Content -LiteralPath (Join-Path $repo 'check.ps1')
    Invoke-FixtureGit $repo add -- README.txt check.ps1
    Invoke-FixtureGit $repo commit -qm 'Initial fixture'
    $reviewBase = 'main'
    if ($Scenario -eq 'ambiguous') {
        $reviewBase = 'Auto'
        Invoke-FixtureGit $repo switch -qc parent
        Invoke-FixtureGit $repo commit --allow-empty -qm 'Parent work'
        Invoke-FixtureGit $repo switch -qc feature parent
    } else { Invoke-FixtureGit $repo switch -qc feature }
    Set-Content -LiteralPath (Join-Path $repo 'README.txt') -Value 'candidate' -NoNewline
    Invoke-FixtureGit $repo commit -qam 'Change contract'

    $logRoot = (Join-Path $Directory 'runs').Replace("'", "''")
    $maxReviews = if ($Scenario -eq 'retained') { 1 } else { 4 }
    $cleanPasses = if ($Scenario -eq 'clean') { 2 } else { 1 }
    @"
@{
    Name = 'Comparison'
    ReviewBase = '$reviewBase'
    ReviewerInstructions = 'fixture-guidance'
    LogRoot = '$logRoot'
    CleanPassesRequired = $cleanPasses
    MaxReviewCycles = $maxReviews
    MaxFixAttempts = 1
    CriticStartAfterReviews = 0
    LessonsLearnedCommitThreshold = 0
    TargetedTestRepositoryChanges = @{ Mode = 'Fail' }
    AutoCommit = `$true
    HostGates = @(@{ Name = 'Fixture gate'; FilePath = 'pwsh'; Arguments = @('-NoProfile','-File','check.ps1','gate') })
}
"@ | Set-Content -LiteralPath (Join-Path $Directory 'profile.psd1')

    $clean = @{ result = 'No findings.' }
    $plans = switch ($Scenario) {
        ambiguous {
            @{ result = 'The patch appears internally consistent with its surrounding implementation.' }
            @{ result = '{"schemaVersion":"1.0","hasFindings":false}' }
        }
        clean { $clean; $clean }
        failure { @{ result = 'Reviewer failed to output a response.' }; $clean }
        default {
            @{ result = '- [P1] fixture-defect in README.txt:1' }
            @{ result = '{"schemaVersion":"3.0","summary":"Repair export","approach":"fixture-approach","steps":[],"considerations":[],"orders":[{"id":"W-1","objective":"Preserve export","rationale":"Consumer contract","doneWhen":"Both files agree","evidence":["README.txt"]}],"selectedWorkIds":["W-1"]}' }
            @{
                threadId = 'fixture-fixer'
                result = '{"schemaVersion":"3.0","summary":"fixture-fix","targetedTest":{"available":true,"executable":"pwsh","arguments":["-NoProfile","-File","check.ps1","test"]}}'
                mutations = @(@{path='README.txt';content='fixed'}, @{path='added.txt';content='retained'})
            }
            if ($Scenario -eq 'retained') {
                @{ result = '{"schemaVersion":"2.0","accept":false,"summary":"Recheck","feedback":["Recheck export"],"commitMessage":{"subject":"","rationale":"","changes":[]},"newOrders":[],"workOutcomes":[],"goalComplete":false}' }
                $clean
            }
            @{ result = '{"schemaVersion":"2.0","accept":true,"summary":"Accepted","feedback":[],"commitMessage":{"subject":"Repair export","rationale":"Restore consumer contract","changes":["Align both files"]},"newOrders":[],"workOutcomes":[{"id":"W-1","status":"accepted","evidence":"Export matches"}],"goalComplete":true}' }
            $clean
        }
    }
    ConvertTo-Json -InputObject $plans -Depth 10 | Set-Content -LiteralPath (Join-Path $Directory 'plans.json')
    return $repo
}

function Invoke-ComparisonCase([string]$Scenario, [string]$Engine) {
    $directory = Join-Path $sandbox "$Scenario-$Engine"
    $env:REVIEWLOOP_HOME = Join-Path $directory 'home'
    $repo = New-ComparisonCase $directory $Scenario
    $initial = Invoke-FixtureGit $repo rev-parse HEAD
    $config = Join-Path $directory 'profile.psd1'
    $env:CODEX_REVIEW_LOOP_FAKE_LOG = Join-Path $directory 'calls.jsonl'
    $env:CODEX_REVIEW_LOOP_FAKE_INVOCATION_SEQUENCE = Join-Path $directory 'plans.json'
    if ($Engine -eq 'reference') {
        $program = Join-Path $PSHOME 'pwsh.exe'
        $parameters = @('-NoProfile','-NonInteractive','-File',(Join-Path $ReferenceRoot 'codex-review-loop.ps1'),
            '-RepoPath',$repo,'-ConfigPath',$config,'-CodexPath',$fake,'-Json','-HeartbeatSeconds','0','-ModelTier','Balanced')
    } else {
        $toml = Join-Path $directory 'profile.toml'
        & $Executable migrate $config $toml | Out-Null
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $toml)) { throw 'Profile migration failed.' }
        $program = $Executable
        $parameters = @('run','--repo',$repo,'--config',$toml,'--codex-path',$fake,
            '--json','--heartbeat-seconds','0','--model-tier','Balanced')
    }
    $expected = switch ($Scenario) {
        ambiguous { 'completed:0:1:1' }
        clean    { 'completed:0:2:2' }
        repair   { 'completed:0:2:1' }
        failure  { 'failed:2:1:0'; 'completed:0:1:1' }
        retained { 'limit_reached:4:1:0'; 'limit_reached:4:2:0'; 'completed:0:3:1' }
    }
    $runRoot = $null
    foreach ($step in $expected) {
        $label = "$Scenario/$Engine $step"
        $stdout = (& $program @parameters) -join "`n"
        $exitCode = $LASTEXITCODE
        $result = ConvertFrom-Json -InputObject $stdout -NoEnumerate
        if ($result -isnot [pscustomobject] -or $result.ExitCode -ne $exitCode -or
            "$($result.Status):$exitCode`:$($result.ReviewCycles):$($result.CleanPasses)" -cne $step) {
            throw "$label returned exit $exitCode and $stdout"
        }
        if (-not $result.RunRoot -or -not (Test-Path -LiteralPath $result.RunRoot -PathType Container) -or
            ($runRoot -and $runRoot -ne $result.RunRoot)) {
            throw "$label did not preserve the run directory '$runRoot' (reported '$($result.RunRoot)')."
        }
        $runRoot = $result.RunRoot
        if ($exitCode -ne 0 -and -not $result.Reason) { throw "$label omitted the reason." }
        $status = @(Invoke-FixtureGit $repo status --porcelain=v1 --untracked-files=all)
        $dirty = $step -eq 'limit_reached:4:1:0'
        if ($dirty) { Assert-Equivalent "$label retained files" @(' M README.txt','?? added.txt') $status }
        elseif ($status.Count) { throw "$label left unexpected changes: $status" }
        $calls = @(Get-RoleTrace $env:CODEX_REVIEW_LOOP_FAKE_LOG)
        if ($Scenario -eq 'ambiguous') {
            Assert-Equivalent "$label sequence" 'exec,review,exec,resume' ($calls.Kind -join ',')
            Assert-Equivalent "$label parent" 'parent' $calls[1].Base
            Assert-Equivalent "$label helper" 'review-classification-v1.schema.json' $calls[2].Schema
        }
        $checks = Join-Path $directory 'checks.log'
        $snapshot = [ordered]@{
            CLI = @($result.Status, $exitCode, $result.ReviewCycles, $result.CleanPasses)
            Roles = $calls
            Checks = @(if (Test-Path -LiteralPath $checks) { Get-Content -LiteralPath $checks })
            Branch = Invoke-FixtureGit $repo branch --show-current
            Status = $status
            Tree = Invoke-FixtureGit $repo rev-parse 'HEAD^{tree}'
            Index = @(Invoke-FixtureGit $repo ls-files --stage)
            Files = @(Get-ChildItem -LiteralPath $repo -File | Sort-Object Name |
                ForEach-Object { "$($_.Name) $((Get-FileHash -LiteralPath $_.FullName).Hash)" })
            Commits = @(Invoke-FixtureGit $repo log --reverse '--format=%T%n%B' "$initial..HEAD")
        }
        $snapshot
    }
    # FakeCodex writes JSON null when it consumes its last plan.
    $remaining = Get-Content -Raw -LiteralPath $env:CODEX_REVIEW_LOOP_FAKE_INVOCATION_SEQUENCE | ConvertFrom-Json
    if ($null -ne $remaining) {
        throw "$label did not consume the fixture."
    }
    $repairs = $Scenario -in @('repair','retained')
    $commitCount = Invoke-FixtureGit $repo rev-list --count "$initial..HEAD"
    Assert-Equivalent "$label commits" ([int]$repairs) ([int]$commitCount)
    Assert-Equivalent "$label authoritative checks" $(if ($repairs) { 'test,gate' } else { 'gate' }) ($snapshot.Checks -join ',')
    if ($repairs -and ($snapshot.Commits -notcontains '- Fixture gate' -or
        $snapshot.Commits -notcontains '- Targeted regression test')) { throw "$label omitted verification in the commit." }
}

# Child processes inherit fixture controls and Git configuration. Restore the caller
# even on a failed assertion. Never inherit a Git redirect or another fake's plan.
$affected = '^(REVIEWLOOP_HOME|CODEX_REVIEW_LOOP_FAKE_.*|GIT_(DIR|WORK_TREE|INDEX_FILE|COMMON_DIR|OBJECT_DIRECTORY|ALTERNATE_OBJECT_DIRECTORIES|CONFIG_.*|AUTHOR_.*|COMMITTER_.*))$'
$original = @(Get-ChildItem Env: | Where-Object Name -Match $affected)
$sandbox = [IO.Directory]::CreateTempSubdirectory('rl-compare-').FullName
try {
    foreach ($item in $original) { [Environment]::SetEnvironmentVariable($item.Name, $null) }
    Assert-Equivalent 'Reference HEAD' $revision (Invoke-FixtureGit $ReferenceRoot rev-parse HEAD)
    if (Invoke-FixtureGit $ReferenceRoot status --porcelain) { throw 'Use a clean reference clone.' }
    $module = Import-Module (Join-Path $ReferenceRoot 'CodexReviewLoop.psd1') -PassThru -DisableNameChecking
    $env:GIT_CONFIG_NOSYSTEM = '1'
    $env:GIT_CONFIG_GLOBAL = 'NUL'
    $env:GIT_AUTHOR_DATE = $env:GIT_COMMITTER_DATE = '2025-01-01T00:00:00Z'

    foreach ($scenario in 'ambiguous','failure','clean','repair','retained') {
        $baseline = @(Invoke-ComparisonCase $scenario reference)
        if (-not $ReferenceOnly) {
            $candidate = @(Invoke-ComparisonCase $scenario candidate)
            Assert-Equivalent "$scenario invocation count" $baseline.Count $candidate.Count
            for ($i = 0; $i -lt $baseline.Count; $i++) {
                Assert-Invocation "$scenario invocation $($i+1)" $baseline[$i] $candidate[$i]
            }
        }
        Write-Output "$scenario passed ($($baseline.Count) invocation(s) per engine)."
    }
    foreach ($field in 'CLI','Roles','Checks','Status','Tree','Commits') {
        $altered = [ordered]@{}
        foreach ($key in $baseline[0].Keys) { $altered[$key] = $baseline[0][$key] }
        $altered[$field] = 'deliberately different'
        try { Assert-Invocation 'Control' $baseline[0] $altered }
        catch { if ($_.Exception.Message.StartsWith("Control $field differs.")) { continue }; throw }
        throw "Comparator failed to detect a changed $field."
    }
    Write-Output 'Comparator negative controls passed.'
} finally {
    foreach ($item in Get-ChildItem Env: | Where-Object Name -Match $affected) {
        [Environment]::SetEnvironmentVariable($item.Name, $null)
    }
    foreach ($item in $original) { [Environment]::SetEnvironmentVariable($item.Name, $item.Value) }
    $owned = (Resolve-Path -LiteralPath $sandbox).Path
    if ([IO.Path]::GetDirectoryName($owned) -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -or
        [IO.Path]::GetFileName($owned) -notlike 'rl-compare-*') { throw "Unsafe cleanup path $owned." }
    # Each engine creates a separate per-run mailbox under LocalAppData.
    foreach ($checkpoint in Get-ChildItem -LiteralPath $owned -Recurse -Filter run-v1.json -File) {
        $state = Get-Content -Raw -LiteralPath $checkpoint.FullName | ConvertFrom-Json
        if ($state.RunRoot -ne $checkpoint.DirectoryName -or !$state.RepoPath.StartsWith($owned,[StringComparison]::OrdinalIgnoreCase)) { continue }
        $mailbox = & $module { param($State) Get-ReviewLoopOperatorMailbox $State } $state
        if ((Test-Path -LiteralPath $mailbox) -and $mailbox -match '\\codexreviewloop\\operator\\[0-9a-f]{64}$') {
            [IO.File]::Delete((Join-Path $mailbox 'mailbox.lock'))
            [IO.Directory]::Delete($mailbox)
        }
    }
    Remove-Item -LiteralPath $owned -Force -Recurse
}
