#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$PackagePath)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$package = (Resolve-Path -LiteralPath $PackagePath).ProviderPath
$cli = Join-Path $package $(if ($IsWindows) { 'reviewloop.exe' } else { 'reviewloop' })
$runtime = Get-Content -Raw -LiteralPath (Join-Path $package 'reviewloop.runtimeconfig.json') | ConvertFrom-Json
if (-not $runtime.runtimeOptions.includedFrameworks) { throw 'Expected a self-contained publish.' }

$case = [IO.Directory]::CreateTempSubdirectory('reviewloop-package-')
$repo = Join-Path $case.FullName 'test repo ü'
$log = Join-Path $case.FullName 'calls.jsonl'
$childRecord = Join-Path $case.FullName 'child.json'
$launcher = Join-Path $case.FullName 'fake launcher.ps1'
$legacy = Join-Path $case.FullName 'from.psd1'
$profilePath = Join-Path $case.FullName 'to.toml'

function Invoke-PackageCommand {
    param([string[]]$Arguments, [int]$Expected = 0)
    $info = [Diagnostics.ProcessStartInfo]::new($cli)
    $info.WorkingDirectory = $case.FullName
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    foreach ($key in @($info.Environment.Keys)) {
        if ($key -like 'CODEX_REVIEW_LOOP_FAKE_*' -or $key -in 'OPENAI_API_KEY', 'CODEX_API_KEY') {
            [void]$info.Environment.Remove($key)
        }
    }
    $info.Environment['CODEX_HOME'] = Join-Path $case.FullName 'empty-codex-home'
    $info.Environment['REVIEWLOOP_HOME'] = Join-Path $case.FullName 'reviewloop-home'
    $info.Environment['REVIEWLOOP_LEGACY_ROOT'] = Join-Path $case.FullName 'previous'
    $info.Environment['XDG_DATA_HOME'] = $case.FullName
    $info.Environment['CODEX_REVIEW_LOOP_FAKE_LOG'] = $log
    $info.Environment['PACKAGE_FAKE'] = Join-Path $PSScriptRoot 'FakeCodex.ps1'
    $info.Environment['PACKAGE_CHILD'] = $childRecord
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(90000)) { throw "Package test timed out running $($Arguments[0])." }
        if ($process.ExitCode -ne $Expected) { throw "Package exit $($process.ExitCode): $($stderr.Result) $($stdout.Result)" }
        return $stdout.Result
    }
    finally {
        if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

try {
    if ((Invoke-PackageCommand @('--help')) -notmatch 'reviewloop') { throw 'Missing CLI help.' }
    $skills = Join-Path $case.FullName 'test skills'
    Invoke-PackageCommand @('install','--skills-path',$skills) | Out-Null
    Invoke-PackageCommand @('install','--skills-path',$skills) | Out-Null
    $binding = Get-Content -Raw -LiteralPath (Join-Path $skills 'review-loop/installation.json') | ConvertFrom-Json
    if ($binding.executablePath -ne $cli -or !(Test-Path -LiteralPath (Join-Path $skills 'prompting/SKILL.md'))) {
        throw 'Package skill installation did not bind the executable.'
    }
    Invoke-PackageCommand @('install-agreements') | Out-Null
    if (!(Test-Path -LiteralPath (Join-Path $case.FullName 'empty-codex-home/AGENTS.md'))) { throw 'Missing agreements.' }
    $invalid = Invoke-PackageCommand @('run','--json','--codex-path',$launcher) 2 | ConvertFrom-Json
    if (!$invalid.NextSteps -or $invalid.Reason -notmatch '--repo') { throw 'Missing explicit repository guard.' }
    if (!(Invoke-PackageCommand @('status','invalid') 1 | ConvertFrom-Json).Error) { throw 'Missing status error.' }
    git init -q -b main $repo
    Set-Content -LiteralPath (Join-Path $repo 'README.txt') -Value 'package fixture'
    git -C $repo add README.txt
    git -C $repo -c user.name=Fixture -c user.email=fixture@example.invalid -c commit.gpgSign=false commit -qm initial
    $head = git -C $repo rev-parse HEAD
    $recovery = @('run','--repo',$repo,'--json','--codex-path',$launcher)
    Invoke-PackageCommand ($recovery + '--requalification-dry-run') 2 | Out-Null
    Invoke-PackageCommand ($recovery + @('--requalify-external-ref-change',' ')) 2 | Out-Null
    $profiles = Join-Path $case.FullName 'reviewloop-home/profiles'
    if (Test-Path -LiteralPath $profiles) { throw 'Recovery validation must precede profile creation.' }

    Set-Content -LiteralPath $legacy -Value @"
@{
    Name = 'Package'
    RepositoryPath = '$($repo.Replace("'", "''"))/'
    LogRoot = '$($case.FullName.Replace("'", "''"))/runs'
    ReviewBase = '$head'
    CleanPassesRequired = 1
    MaxReviewCycles = 1
    AutoCommit = `$false
    HostGates = @(@{ Name = 'Patch'; FilePath = 'git'; Arguments = @('diff', '--check') })
}
"@
    $broken = Join-Path $case.FullName 'broken.psd1'
    ((Get-Content -Raw -LiteralPath $legacy).Replace('AutoCommit = $false', "AutoCommit = 'false'")) |
        Set-Content -LiteralPath $broken
    Invoke-PackageCommand @('migrate',$broken,$profilePath) 1 | Out-Null
    if (Test-Path -LiteralPath $profilePath) { throw 'String false accepted as an automatic commit policy.' }
    $inputHash = (Get-FileHash -LiteralPath $legacy).Hash
    Invoke-PackageCommand @('migrate', $legacy, $profilePath) | Out-Null
    $outputHash = (Get-FileHash -LiteralPath $profilePath).Hash
    Invoke-PackageCommand @('migrate', $legacy, $profilePath) 1 | Out-Null
    if ((Get-FileHash -LiteralPath $profilePath).Hash -ne $outputHash -or
        (Get-FileHash -LiteralPath $legacy).Hash -ne $inputHash) { throw 'Migration overwrote a file.' }
    [void][IO.Directory]::CreateDirectory($profiles)
    $previous = Join-Path $case.FullName 'previous/profiles'
    [void][IO.Directory]::CreateDirectory($previous)
    Copy-Item -LiteralPath $legacy -Destination $previous
    $denied = Invoke-PackageCommand $recovery 2 | ConvertFrom-Json
    if ($denied.Reason -notmatch 'needs conversion' -or @(Get-ChildItem -LiteralPath $profiles).Count) {
        throw 'Installation-local legacy profile was silently replaced.'
    }
    Copy-Item -LiteralPath $profilePath -Destination $profiles
    if ((Get-Content -Raw -LiteralPath $profilePath) -notmatch '--check') { throw 'Migration lost the nested gate.' }

    # The probe replies normally but its launcher stays alive with a descendant
    # after EOF. The packaged preflight must terminate the tree before review.
    Set-Content -LiteralPath $launcher -Value @'
$ErrorActionPreference = 'Stop'
if ($args[0] -eq 'app-server') {
    $info = [Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($arg in '-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 120') {
        $info.ArgumentList.Add($arg)
    }
    $child = [Diagnostics.Process]::Start($info)
    @{ Id = $child.Id; Started = $child.StartTime.ToUniversalTime().Ticks } |
        ConvertTo-Json | Set-Content -LiteralPath $env:PACKAGE_CHILD
}
& $env:PACKAGE_FAKE @args
if ($args[0] -eq 'app-server') { $child.WaitForExit() }
exit $LASTEXITCODE
'@
    $result = Invoke-PackageCommand @(
        'run', '--repo', $repo, '--codex-path', $launcher,
        '--json', '--heartbeat-seconds', '0', '--model-tier', 'Balanced'
    ) | ConvertFrom-Json
    if ($result.Status -ne 'completed') { throw "Expected a clean completion, received $($result.Status)." }
    if (@(Get-ChildItem -LiteralPath $profiles -Filter '*.toml').Count -ne 1) {
        throw 'A repository alias caused a second profile to be generated.'
    }
    $calls = Get-Content -LiteralPath $log | ForEach-Object { ConvertFrom-Json -InputObject $_ }
    $reviews = @($calls | Where-Object callKind -EQ review)
    if ($reviews.Count -ne 1 -or ($reviews[0].arguments[-3..-1] -join ' ') -cne "review --base $head" -or
        $calls.phase -notcontains 'orientation' -or $calls.phase -notcontains 'completion') {
        throw 'Missing orientation, native review against the pinned base or final goal assessment.'
    }
    if ((git -C $repo rev-parse HEAD) -cne $head -or (git -C $repo status --porcelain)) {
        throw 'Clean review changed the fixture.'
    }
    if (-not (Test-Path -LiteralPath $childRecord)) { throw 'Missing model probe descendant.' }
}
finally {
    $leak = $false
    if (Test-Path -LiteralPath $childRecord) {
        $record = Get-Content -Raw -LiteralPath $childRecord | ConvertFrom-Json
        $child = Get-Process -Id $record.Id -ErrorAction SilentlyContinue
        if ($child -and $child.StartTime.ToUniversalTime().Ticks -eq $record.Started) {
            $leak = $true
            $child.Kill($true)
            $child.WaitForExit()
        }
    }
    if ($case.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -or
        -not $case.Name.StartsWith('reviewloop-package-')) { throw 'Unexpected fixture directory.' }
    Remove-Item -LiteralPath $case.FullName -Recurse -Force
    if ($leak) { throw 'Model preflight left a live descendant.' }
}
Write-Output 'Package passed migration, probe cleanup, native review and completion with FakeCodex.'
