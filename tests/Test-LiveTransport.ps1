#requires -Version 7.4
# Optional authenticated transport check. Never called by CI or the Pester suites.
[CmdletBinding()]
param([switch]$Live)
if (!$Live) { throw 'Opt in with -Live to make three real Codex CLI requests on synthetic data.' }
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$module = Import-Module (Join-Path $PSScriptRoot '../CodexReviewLoop.psd1') -Force -PassThru
$preset = & $module { Get-ReviewLoopPresetRoles Balanced }
$fixture = [IO.Directory]::CreateTempSubdirectory('reviewloop-live-')
$repo = Join-Path $fixture.FullName 'example'
function Assert-FixtureUnchanged {
    if ((git -C $repo rev-parse HEAD) -cne $head -or (git -C $repo status --porcelain --untracked-files=all) -or
        (git -C $repo show-ref) -cne $refs) { throw 'An analysis call changed the test repository.' }
}
try {
    git init -q -b fixture $repo
    foreach ($line in 'An example.','A small example.') {
        Set-Content -LiteralPath (Join-Path $repo 'README.md') -Value $line
        git -C $repo add README.md
        git -C $repo -c user.name=Fixture -c user.email=fixture@example.invalid -c commit.gpgSign=false commit -qm description
    }
    $head = git -C $repo rev-parse HEAD
    $refs = git -C $repo show-ref
    $options = @{
        RepoPath = $repo
        LogRoot = Join-Path $fixture.FullName 'logs'
        MaxAttempts = 1
        InactivityTimeoutSeconds = 120
        Speed = 'standard'
    }
    $review = Invoke-CodexCliRole @options -Role Reviewer -Mode Review -Prompt '' `
        -Model $preset.Reviewer.Model -Thinking $preset.Reviewer.Thinking -ReviewBase (git -C $repo rev-parse HEAD^)
    if (!$review.Success -or !$review.FinalMessage) { throw "Native review failed: $($review.FailureReason)" }
    Assert-FixtureUnchanged
    Write-Output 'Native review returned a result and preserved the fixture.'
    $options.Model = $preset.ReviewClassifier.Model
    $options.Thinking = $preset.ReviewClassifier.Thinking
    $options.SchemaPath = Join-Path $PSScriptRoot '../schemas/review-classification-v1.schema.json'
    $options.Role = 'ReviewClassifier'
    $classifier = Invoke-CodexCliRole @options -Mode Exec -Prompt 'Classify the following synthetic review only. Use schemaVersion 1.0. No commands or file access. Review: No findings.'
    if (!$classifier.Success -or !$classifier.ThreadId -or $classifier.StructuredResult.hasFindings -ne $false) {
        throw "Structured exec failed: $($classifier.FailureReason)"
    }
    Assert-FixtureUnchanged
    $again = Invoke-CodexCliRole @options -Mode Resume -ThreadId $classifier.ThreadId `
        -Prompt 'Classify only this new synthetic review. Use schemaVersion 1.0. No commands or file access. Review: [P1] Correct the broken link to the missing guide in README.md:2.'
    if (!$again.Success -or $again.ThreadId -cne $classifier.ThreadId -or $again.StructuredResult.hasFindings -ne $true) {
        throw "Structured resume failed: $($again.FailureReason)"
    }
    Assert-FixtureUnchanged
    Write-Output 'Structured exec and same-thread resume returned opposite, schema-validated classifications.'
}
finally {
    if ($fixture.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -or
        !$fixture.Name.StartsWith('reviewloop-live-') -or $fixture.LinkType) { throw 'Unexpected test directory.' }
    Remove-Item -LiteralPath $fixture.FullName -Recurse -Force
}
