#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Executable, [switch]$Browser)

# Black-box approval test. All intervention, resume and observation go through the public CLI.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$Executable = (Resolve-Path -LiteralPath $Executable).Path
$git = (Get-Command git -CommandType Application | Select-Object -First 1).Source
$pwsh = (Get-Command pwsh -CommandType Application | Select-Object -First 1).Source
$fake = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot 'FakeCodex.ps1')).Path
$fixture = [IO.Directory]::CreateTempSubdirectory('reviewloop-supervision-').FullName
$repo = Join-Path $fixture 'test repo'
$profile = Join-Path $fixture 'profile.psd1'
$config = Join-Path $fixture 'profile.toml'
$plans = Join-Path $fixture 'plan.json'
$calls = Join-Path $fixture 'calls.jsonl'
$marker = Join-Path $fixture 'tests.txt'

function Invoke-FixtureCommand {
    param([string[]]$Arguments, [string]$Program = $Executable, [int[]]$Expected = 0, [scriptblock]$AtTest,
        [string]$SignalPath = $marker)
    $info = [Diagnostics.ProcessStartInfo]::new($Program)
    $info.WorkingDirectory = $fixture
    $info.CreateNoWindow = $true
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    foreach ($name in @($info.Environment.Keys)) {
        if ($name -match '^(GIT_|CODEX_REVIEW_LOOP_|REVIEWLOOP_)' -or $name -in 'OPENAI_API_KEY','CODEX_API_KEY') {
            [void]$info.Environment.Remove($name)
        }
    }
    # Even a release that loses the saved --codex-path must never discover a real Codex installation.
    $paths = @((Split-Path $git), (Split-Path $pwsh))
    if ($IsWindows) { $paths += "$env:SystemRoot\System32" }
    $info.Environment['PATH'] = $paths -join [IO.Path]::PathSeparator
    $info.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
    $info.Environment['GIT_CONFIG_GLOBAL'] = Join-Path $fixture 'empty.gitconfig'
    $info.Environment['REVIEWLOOP_HOME'] = Join-Path $fixture 'home'
    $info.Environment['CODEX_HOME'] = Join-Path $fixture 'codex'
    $info.Environment['CODEX_REVIEW_LOOP_FAKE_LOG'] = $calls
    $info.Environment['CODEX_REVIEW_LOOP_FAKE_INVOCATION_SEQUENCE'] = $plans
    $child = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        if ($AtTest) {
            $timer = [Diagnostics.Stopwatch]::StartNew()
            while (-not [IO.File]::Exists($SignalPath) -and -not $child.WaitForExit(100)) {
                if ($timer.Elapsed.TotalSeconds -gt 90) { throw 'Targeted test did not start.' }
            }
            if (-not $child.HasExited) { & $AtTest }
        }
        if (-not $child.WaitForExit(90000)) { throw "$($Arguments[0]) timed out." }
        $code = $child.ExitCode
        if ($code -notin $Expected) {
            $detail = ($stderr.Result + ' ' + $stdout.Result).Trim()
            throw "$($Arguments[0]) exited $code. $($detail.Substring(0, [Math]::Min(500, $detail.Length)))"
        }
        return $stdout.Result.Trim()
    }
    finally {
        if (-not $child.HasExited) { $child.Kill($true); $child.WaitForExit() }
        $child.Dispose()
    }
}

function Invoke-FixtureGit {
    Invoke-FixtureCommand -Program $git -Arguments (@('-C', $repo) + $args)
}

function Test-ParallelSupervision {
    # Keep A in its own gate while B is waiting for its targeted test. Only B
    # receives a request. Separate fake plans and logs make cross-talk visible.
    $control = Join-Path $fixture 'control repo'
    $controlConfig = Join-Path $fixture 'control.toml'
    $calls = Join-Path $fixture 'control-calls.jsonl'
    $plans = Join-Path $fixture 'control-plan.json'
    $controlGate = Join-Path $fixture 'control-gate.ps1'
    $signal = Join-Path $fixture 'control-started'
    $controlDone = Join-Path $fixture 'control-done'
    Invoke-FixtureCommand @('clone','-q','--no-local',$repo,$control) -Program $git | Out-Null
    (Get-Content -Raw -LiteralPath $test).Replace('tests.txt','control-started').Replace("'continue'","'control-done'") |
        Set-Content -LiteralPath $controlGate
    '[{"result":"No findings."}]' | Set-Content -LiteralPath $plans
    $data = (Get-Content -Raw -LiteralPath $profile).Replace($repo,$control).Replace($gate,$controlGate)
    $controlProfile = Join-Path $fixture 'control.psd1'
    $data | Set-Content -LiteralPath $controlProfile
    Invoke-FixtureCommand @('migrate',$controlProfile,$controlConfig) | Out-Null
    $options = @('run','--repo',$control,'--config',$controlConfig,'--codex-path',$fake,
        '--json','--heartbeat-seconds','0','--model-tier','Balanced')
    $result = Invoke-FixtureCommand $options -SignalPath $signal -AtTest {
        node (Join-Path $PSScriptRoot 'dashboard.cjs') $Executable (Join-Path $fixture 'home')
        if ($LASTEXITCODE) { throw 'Browser supervision failed.' }
        Set-Content -LiteralPath $controlDone -Value ready
    } | ConvertFrom-Json
    $checkpoint = Get-Content -Raw -LiteralPath $result.StatePath | ConvertFrom-Json
    if ($result.Status -ne 'completed' -or $checkpoint.Operator.Requests.Count -ne 0 -or
        $checkpoint.RepoPath -ne [IO.Path]::GetFullPath((Invoke-FixtureCommand @('-C',$control,'rev-parse','--show-toplevel') -Program $git)) -or
        !(Test-Path -LiteralPath $signal)) {
        throw 'Control run received an intervention or did not complete its own gate.'
    }
}

function Get-FixtureRun {
    $items = Invoke-FixtureCommand list | ConvertFrom-Json -NoEnumerate
    if ($items -isnot [array] -or $items.Count -ne 1 -or $items[0].repo -ne $canonicalRepo -or
        $items[0].id -isnot [string] -or -not $items[0].id -or -not $items[0].root) {
        throw 'Expected exactly one registered run for the isolated repository.'
    }
    return $items[0]
}

try {
    [void][IO.Directory]::CreateDirectory($repo)
    Invoke-FixtureGit init -q -b supervision | Out-Null
    # macOS temp paths may start with /var, while Git resolves /private/var.
    $canonicalRepo = [IO.Path]::GetFullPath((Invoke-FixtureGit rev-parse --show-toplevel))
    Invoke-FixtureGit config user.email supervision@example.invalid | Out-Null
    Invoke-FixtureGit config user.name Supervision | Out-Null
    Set-Content -LiteralPath (Join-Path $repo 'README.txt') -Value original
    Invoke-FixtureGit add README.txt | Out-Null
    Invoke-FixtureGit commit -q -m initial | Out-Null
    $before = Invoke-FixtureGit rev-parse HEAD

    # Keep the test process in a known phase while another CLI process publishes requests.
    $test = Join-Path $fixture 'targeted.ps1'
    @'
Add-Content -LiteralPath (Join-Path $PSScriptRoot 'tests.txt') -Value started
$timer = [Diagnostics.Stopwatch]::StartNew()
while (-not [IO.File]::Exists((Join-Path $PSScriptRoot 'continue'))) {
    if ($timer.Elapsed.TotalSeconds -gt 90) { throw 'No intervention received.' }
    Start-Sleep -Milliseconds 100
}
'@ | Set-Content -LiteralPath $test
    $gate = Join-Path $fixture 'gate.ps1'
    'Add-Content -LiteralPath (Join-Path $PSScriptRoot "gates.txt") -Value checked' | Set-Content -LiteralPath $gate
    @"
@{
    Name = 'Supervision'
    RepositoryPath = '$($repo.Replace("'","''"))'
    LogRoot = '$((Join-Path $fixture 'logs').Replace("'","''"))'
    ReviewBase = '$before'
    CleanPassesRequired = 1
    MaxReviewCycles = 2
    CriticStartAfterReviews = 0
    LessonsLearnedCommitThreshold = 0
    AutoCommit = `$true
    HostGates = @(@{Name='Fixture gate'; FilePath='pwsh'; Arguments=@('-NoProfile','-File','$($gate.Replace("'","''"))')})
}
"@ | Set-Content -LiteralPath $profile
    Invoke-FixtureCommand @('migrate', $profile, $config) | Out-Null

    $fixer = @{
        schemaVersion = '3.0'
        summary = 'Correct the fixture.'
        targetedTest = @{ available = $true; executable = 'pwsh'; arguments = @('-NoProfile','-File',$test) }
    } | ConvertTo-Json -Depth 6 -Compress
    $accept = '{"schemaVersion":"2.0","accept":true,"summary":"Accepted.","feedback":[],"commitMessage":{"subject":"Correct the fixture","rationale":"Address the finding.","changes":["Update README.txt."]},"newOrders":[],"workOutcomes":[],"goalComplete":true}'
    @(
        @{result='- [P1] Correct the fixture at README.txt:1'}
        @{} # Architect advice
        @{result=$fixer; mutations=@(@{path='README.txt'; content='corrected'})}
        @{result=$accept}
        @{} # Explicit Critic
        @{result='No findings.'}
    ) | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $plans

    $run = @('run','--repo',$repo,'--config',$config,'--codex-path',$fake,'--json',
        '--heartbeat-seconds','0','--model-tier','Balanced')
    $started = @{}
    $supervised = if ($Browser) { @($run | Where-Object { $_ -ne '--json' }) } else { $run }
    $output = Invoke-FixtureCommand $supervised -Expected 5 -AtTest {
        $started.Run = Get-FixtureRun
        if (!$started.Run.processAlive) { throw 'Another process failed to recognize the running worker.' }
        $id = $started.Run.id
        Invoke-FixtureCommand @('message',$id,'Reviewer','REVIEWER_OBSERVATION') | Out-Null
        Invoke-FixtureCommand @('reassess',$id,'ARCHITECT_OBSERVATION') | Out-Null
        Invoke-FixtureCommand @('critic',$id,'CRITIC_OBSERVATION') | Out-Null
        if ($Browser) {
            Test-ParallelSupervision
        } else {
            Invoke-FixtureCommand @('pause',$id,'BeforeCommit','Inspect the accepted patch','--user') | Out-Null
        }
        $live = Invoke-FixtureCommand @('status',$id) | ConvertFrom-Json
        if ($live.Observed.RepositoryLease -ne 'held' -or $live.Requests.Count -ne 4) {
            throw 'Live status did not show all four interventions under the active lease.'
        }
        Set-Content -LiteralPath (Join-Path $fixture 'continue') -Value ready
    }
    if ($Browser) {
        if ($output -notmatch 'Operator: .*published.*REVIEWER_OBSERVATION' -or
            $output -notmatch 'Operator: .*dashboard pause reached.*Inspect the accepted patch') {
            throw 'The supervising agent did not see publication and the browser intervention in normal output.'
        }
    } else { $halt = $output | ConvertFrom-Json }

    $id = $started.Run.id
    $paused = Get-FixtureRun
    $pauseId = $paused.pauseId
    $snapshot = Invoke-FixtureCommand @('status',$id) | ConvertFrom-Json
    if ((!$Browser -and ($halt.Status -ne 'paused' -or $halt.RunRoot -ne $started.Run.root)) -or
        $snapshot.Saved.Status -ne 'paused' -or $snapshot.Saved.Pause.UserPauseId -ne $pauseId -or
        $paused.id -cne $id -or $paused.processAlive -or -not $pauseId -or $paused.status -ne 'paused' -or $paused.stage -ne 'verified' -or
        $snapshot.Saved.Pause.At -ne 'BeforeCommit' -or $snapshot.Observed.RepositoryLease -ne 'free' -or
        (Invoke-FixtureGit rev-parse HEAD) -ne $before -or (Invoke-FixtureGit diff --name-only) -ne 'README.txt' -or
        (Test-Path -LiteralPath (Join-Path $fixture 'gates.txt'))) {
        throw 'The verified candidate must pause before any gate, staging or commit, then release the lease.'
    }

    $callHash = (Get-FileHash -LiteralPath $calls).Hash
    Invoke-FixtureCommand @('resume',$id) -Expected 1,2 | Out-Null
    Invoke-FixtureCommand $run -Expected 1,2 | Out-Null
    Invoke-FixtureCommand ($run + '--new') -Expected 1,2 | Out-Null
    Invoke-FixtureCommand @('release',$id,[guid]::NewGuid().ToString()) -Expected 1,2 | Out-Null
    $still = Get-FixtureRun
    if ($still.id -cne $id -or $still.status -ne 'paused' -or $still.pauseId -cne $pauseId -or
        (Get-FileHash -LiteralPath $calls).Hash -ne $callHash -or (Invoke-FixtureGit rev-parse HEAD) -ne $before -or
        (Invoke-FixtureGit diff --name-only) -cne 'README.txt' -or (Invoke-FixtureGit diff --cached --name-only) -or
        (Test-Path -LiteralPath (Join-Path $fixture 'gates.txt'))) {
        throw 'An ordinary resume or wrong pause identifier advanced the protected run.'
    }

    if ($Browser) {
        # Reopen an independent server and browser. The resumed worker must use
        # the original fixture's plan and executable, even after the UI exits.
        $node = (Get-Command node -CommandType Application | Select-Object -First 1).Source
        $browserTest = Join-Path $PSScriptRoot 'dashboard.cjs'
        $browserArgs = @($browserTest,$Executable,(Join-Path $fixture 'home'),'release',$id)
        Invoke-FixtureCommand $browserArgs -Program $node | Out-Null
        if (!(Select-String -Quiet -SimpleMatch "Explicit release of user pause $pauseId" -LiteralPath (Join-Path $paused.root 'terminal.log'))) {
            throw 'No matching release recorded.'
        }
    } else { $released = Invoke-FixtureCommand @('release',$id,$pauseId) | ConvertFrom-Json }
    Invoke-FixtureCommand @('release',$id,$pauseId) -Expected 1,2 | Out-Null
    $done = Invoke-FixtureCommand @('status',$id) | ConvertFrom-Json
    if ((!$Browser -and ($released.Status -ne 'completed' -or $released.RunRoot -ne $halt.RunRoot)) -or
        $done.Saved.Status -ne 'completed' -or $done.Saved.Run.RunId -cne $snapshot.Saved.Run.RunId -or
        $done.Requests.Count -or (Invoke-FixtureGit rev-list --count "$before..HEAD") -ne '1' -or
        (Invoke-FixtureGit show HEAD:README.txt) -cne 'corrected' -or (Invoke-FixtureGit status --porcelain) -or
        -not (Test-Path -LiteralPath (Join-Path $fixture 'gates.txt')) -or @(Get-Content -LiteralPath $marker).Count -ne 1) {
        throw 'Expected exactly one tested, gated, clean commit in the released run.'
    }
    $work = @(Get-Content -LiteralPath $calls | ConvertFrom-Json | Where-Object phase -NotIn @('orientation','completion'))
    if ($work.Count -ne 6 -or $work[0].callKind -ne 'review' -or $work[1].schemaPath -notmatch 'architecture-advice' -or
        $work[2].schemaPath -notmatch 'fixer-result' -or $work[3].schemaPath -notmatch 'architecture-assessment' -or
        $work[3].prompt -notmatch 'ARCHITECT_OBSERVATION' -or $work[4].schemaPath -notmatch 'critic-v2' -or
        $work[4].prompt -notmatch 'CRITIC_OBSERVATION' -or $work[5].callKind -ne 'review' -or
        ($work[5].arguments -join ' ') -notmatch 'REVIEWER_OBSERVATION') {
        throw 'Evidence reached the wrong role or the run skipped or replayed work across the pause.'
    }
    Write-Output 'Supervision passed (user pause, protected resume, single release, role delivery and commit).'
}
finally {
    if ([IO.Path]::GetDirectoryName($fixture) -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -or
        [IO.Path]::GetFileName($fixture) -notlike 'reviewloop-supervision-*') { throw 'Unexpected fixture location.' }
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
