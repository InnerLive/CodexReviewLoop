#requires -Version 7.4
# Check the actual module against files whose Git names resemble pathspecs.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$module = Import-Module (Join-Path $PSScriptRoot '../CodexReviewLoop.psd1') -Force -PassThru
$folder = [IO.Directory]::CreateTempSubdirectory('reviewloop-git-paths-')
try {
    $repo = $folder.FullName
    git init -q -b project $repo
    git -C $repo config status.showUntrackedFiles no
    foreach ($filename in 'a1.txt','a[1].txt','Übung mit Leerzeichen.txt') {
        Set-Content -LiteralPath (Join-Path $repo $filename) -Value initial
    }
    git -C $repo add -A
    git -C $repo -c user.name=Fixture -c user.email=fixture@example.invalid -c commit.gpgSign=false commit -qm initial
    $head = git -C $repo rev-parse HEAD
    Set-Content -LiteralPath (Join-Path $repo '未追跡.txt') -Value new
    & $module {
        param($repo, $head)
        if (Test-ReviewLoopGitClean $repo) { throw 'Git preferences concealed an untracked file.' }
        $first = Get-ReviewLoopWorktreeFingerprint $repo
        Set-Content -LiteralPath (Join-Path $repo '未追跡.txt') -Value changed
        if ((Get-ReviewLoopWorktreeFingerprint $repo) -eq $first) { throw 'Unicode file missing from fingerprint.' }
        Set-Content -LiteralPath (Join-Path $repo 'a[1].txt') -Value changed
        Set-Content -LiteralPath (Join-Path $repo 'Übung mit Leerzeichen.txt') -Value changed
        $patch = Get-ReviewLoopTrackedPathPatchHash $repo $head 'a[1].txt'
        Set-Content -LiteralPath (Join-Path $repo 'a1.txt') -Value unrelated
        if ((Get-ReviewLoopTrackedPathPatchHash $repo $head 'a[1].txt') -ne $patch) { throw 'Glob selected unrelated file.' }
        $paths = @(Get-ReviewLoopChangedPaths $repo)
        if ($paths.Count -ne 4 -or '未追跡.txt' -cnotin $paths -or 'Übung mit Leerzeichen.txt' -cnotin $paths) {
            throw 'Lost or quoted Git paths.'
        }
        # A legacy Windows console code page can silently replace characters
        # passed to Git on stdin. Compare the bytes with an independent file.
        $text = 'Ä ü 中文 ✓'
        [IO.File]::WriteAllText((Join-Path $repo '未追跡.txt'), $text, [Text.UTF8Encoding]::new($false))
        $expected = git -C $repo hash-object --no-filters '未追跡.txt'
        $actual = Get-ReviewLoopGitValue $repo @('hash-object','--stdin') -InputText $text
        if (!$expected -or $actual -cne $expected) { throw 'Git stdin lost UTF-8 data.' }
        if (@(Get-ReviewLoopDistinctPaths @('Foo','foo','foo')).Count -ne 2) { throw 'Collapsed case-distinct files.' }
        $policy = @{ Mode = 'RestoreMatching'; PathRegex = @('^generated/file$') }
        if (!(Test-ReviewLoopHostGateMutationAllowed $policy 'generated/file')) { throw 'Matching path was rejected.' }
        if (!$IsWindows -and (Test-ReviewLoopHostGateMutationAllowed $policy 'Generated/file')) { throw 'Unsafe case match.' }

        $profile = Join-Path $repo 'probe.psd1'
        $valid = "@{Name='Test'; LogRoot='runs'; ReviewBase='HEAD'; HostGates=@(); AutoCommit=" + '$false' + "; CommitMessagePrefix='Alpha'}"
        Set-Content -LiteralPath $profile -Value $valid
        $config = Import-ReviewLoopConfig $profile
        $config.__ConfigPath = $profile
        Set-Content -LiteralPath $profile -Value $valid.Replace('$false', "'false'")
        $caught = $false
        try { Update-ReviewLoopLiveConfig $config } catch { $caught = $_.Exception.Message -match 'AutoCommit' }
        if (!$caught -or $config.AutoCommit) { throw 'Reload accepted an invalid commit policy.' }
        Set-Content -LiteralPath $profile -Value $valid.Replace('Alpha','alpha')
        Update-ReviewLoopLiveConfig $config
        if ($config.CommitMessagePrefix -cne 'alpha') { throw 'Case-only live change was ignored.' }
    } $repo $head
    Write-Output 'Repository boundaries passed.'
}
finally {
    if ($folder.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -or
        !$folder.Name.StartsWith('reviewloop-git-paths-')) { throw 'Unexpected fixture directory.' }
    Remove-Item -LiteralPath $folder.FullName -Force -Recurse
}
