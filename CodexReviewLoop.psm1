$script:ModuleRoot = $PSScriptRoot
if (-not ('ReviewLoop.ReviewCycle' -as [type])) {
    Add-Type -Path (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' -File).FullName
}

$sourceFiles = @(
    "src\Common.ps1",
    "src\Console.ps1",
    "src\Cli.ps1",
    "src\State.ps1",
    "src\Operator.ps1",
    "src\OperatorStatus.ps1",
    "src\Roles.ps1",
    "src\Loop.ps1"
)

foreach ($sourceFile in $sourceFiles) {
    . (Join-Path $PSScriptRoot $sourceFile)
}

Export-ModuleMember -Function @(
    "Invoke-CodexReviewLoop",
    "Send-ReviewLoopOperatorMessage",
    "Get-ReviewLoopOperatorStatus",
    "Invoke-CodexCliRole",
    "New-ReviewLoopLedger",
    "Read-ReviewLoopLedger",
    "Write-ReviewLoopLedger",
    "Merge-ReviewLoopFindings",
    "Get-ReviewLoopFindingId",
    "New-ReviewLoopState",
    "Read-ReviewLoopState",
    "Write-ReviewLoopState",
    "Get-CodexRoleArguments"
)
