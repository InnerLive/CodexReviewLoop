function Get-ReviewLoopResourcePath {
    param(
        [Parameter(Mandatory = $true)][ValidateSet("prompts", "schemas")][string]$Kind,
        [Parameter(Mandatory = $true)][string]$Name
    )

    return Join-Path (Join-Path $script:ModuleRoot $Kind) $Name
}

function Get-ReviewLoopSharedContextInstructions {
    param([Parameter(Mandatory = $true)][object]$State, [Parameter(Mandatory = $true)][string]$RepoPath,
        [string]$Role = 'Architect')
    if ($Role -notin @('Reviewer', 'Architect', 'Fixer', 'Critic', 'LessonsLearned')) { return '' }
    $orders = @(Get-ReviewLoopOpenWork -State $State)
    if ($Role -eq 'Fixer') { $orders = @($orders | Where-Object id -In $State.ActiveWorkIds) }
    $work = @($orders | ForEach-Object {
        [pscustomobject]@{id=$_.id; objective=$_.objective; doneWhen=$_.doneWhen}
    })
    return Get-ReviewLoopPrompt -Name "architecture-context.md" -Values @{
        WORK = ConvertTo-ReviewLoopJsonCompact ([pscustomobject]@{
            taskContext = [string]$State.TaskContext
            goal = if ($null -ne $State.ArchitectWork.Goal) {
                [pscustomobject]@{
                    statement = [string]$State.ArchitectWork.Goal.statement
                    sources = @($State.ArchitectWork.Goal.sources)
                    uncertainties = @($State.ArchitectWork.Goal.uncertainties)
                }
            } else { $null }
            openWork = $work
        })
    }
}

function Get-ReviewLoopOperationalInstructions {
    param(
        [Parameter(Mandatory = $true)][string]$Role,
        [Parameter(Mandatory = $true)][hashtable]$Config
    )

    $hostGateCommands = @($Config.HostGates | ForEach-Object {
        $arguments = @($_.Arguments | ForEach-Object { [string]$_ }) -join " "
        "- $($_.Name): $($_.FilePath) $arguments".TrimEnd()
    })
    $hostGateText = if ($hostGateCommands.Count -eq 0) {
        "- None configured."
    }
    else {
        $hostGateCommands -join [Environment]::NewLine
    }
    $rolePromptName = switch ($Role) {
        "Architect" { "developer-architect.md" }
        "Fixer" { "developer-fixer.md" }
        "ReviewClassifier" { "developer-review-classifier.md" }
        "LessonsLearned" { "developer-lessons-learned.md" }
        "Critic" { "developer-critic.md" }
        default { "developer-analysis.md" }
    }
    $sections = @(
        Get-ReviewLoopPrompt -Name "developer-common.md" -Values @{
            SHELL_COMMAND_HINT = (Get-ReviewLoopPrompt -Name "shell-command-hint.md" -Values @{}).Trim()
        }
    )
    if ($Role -notin @("ReviewClassifier", "Critic")) {
        $sections += Get-ReviewLoopPrompt `
            -Name "developer-host-gates.md" -Values @{ HOST_GATES = $hostGateText }
    }
    $sections += Get-ReviewLoopPrompt -Name $rolePromptName -Values @{}
    return (@($sections | ForEach-Object { $_.Trim() }) -join (
        [Environment]::NewLine + [Environment]::NewLine))
}

function Get-ReviewLoopRoleInstructions {
    param(
        [Parameter(Mandatory = $true)][string]$Role,
        [Parameter(Mandatory = $true)][hashtable]$Config,
        [Parameter(Mandatory = $true)][string]$RepoPath,
        [object]$State = $null,
        [object]$Critic = $null,
        [object[]]$OperatorMessages = @()
    )

    $sections = @(if ($Role -eq 'Reviewer') {
        (@([string]$Config.ReviewerInstructions,
            (Get-ReviewLoopPrompt -Name 'shell-command-hint.md' -Values @{}).Trim()) |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) -join "`n"
    } else {
        Get-ReviewLoopOperationalInstructions -Role $Role -Config $Config
    })
    if ($null -ne $State -and $State.SchemaVersion -eq '2.0') {
        $sections += Get-ReviewLoopSharedContextInstructions -State $State -RepoPath $RepoPath -Role $Role
    }
    if ($Role -in @('Reviewer', 'Architect', 'Fixer') -and $null -ne $Critic) {
        $feedback = [string](Get-ReviewLoopObjectProperty -Object $Critic.StructuredResult `
            -Name ($Role.ToLowerInvariant() + 'Feedback') -Default '')
        if (-not [string]::IsNullOrWhiteSpace($feedback)) {
            $sections += Get-ReviewLoopPrompt -Name 'critic-feedback.md' -Values @{
                CRITIC_ID = [string]$Critic.CallId
                COVERED_REVIEWS = [string]$Critic.CoveredReviewCount
                FEEDBACK = $feedback
            }
        }
    }
    if ($OperatorMessages.Count -gt 0) {
        $sections += Get-ReviewLoopPrompt -Name 'operator-message.md' -Values @{
            MESSAGES = (@($OperatorMessages | ForEach-Object {
                $label = if ((Get-ReviewLoopObjectProperty $_ -Name Kind -Default '') -eq 'architect_reassessment') { ' (Architect reassessment)' } else { '' }
                "$($_.Id)${label}: $($_.Message)"
            }) -join "`n")
        }
    }
    return (@($sections | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) -join "`n`n")
}

function Get-ReviewLoopPrompt {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][hashtable]$Values
    )

    $path = Get-ReviewLoopResourcePath -Kind prompts -Name $Name
    $template = Get-Content -Raw -LiteralPath $path
    $placeholderPattern = "\{\{([A-Z0-9_]+)\}\}"
    $placeholders = @(
        [regex]::Matches($template, $placeholderPattern) |
            ForEach-Object { $_.Groups[1].Value } |
            Select-Object -Unique
    )
    $missing = @($placeholders | Where-Object { -not $Values.ContainsKey($_) })
    if ($missing.Count -gt 0) {
        throw "Prompt '$Name' is missing values for placeholder(s): $($missing -join ', ')."
    }

    $evaluator = [System.Text.RegularExpressions.MatchEvaluator]{
        param([System.Text.RegularExpressions.Match]$match)
        return [string]$Values[$match.Groups[1].Value]
    }
    return [regex]::Replace($template, $placeholderPattern, $evaluator)
}

function Assert-ReviewLoopExecutionUnchanged {
    param([Parameter(Mandatory = $true)][hashtable]$Config)

    if ($Config.ContainsKey("__ExecutionFingerprint") -and
        $Config.ContainsKey("__ConfigPath")) {
        $fingerprintArguments = @{ ConfigPath = [string]$Config.__ConfigPath }
        if ($Config.ContainsKey("__ReviewBaseSetting")) {
            $fingerprintArguments.ReviewBase = [string]$Config.__ReviewBaseSetting
        }
        if ($Config.ContainsKey("__ReviewerInstructionsOverrideBound") -and
            [bool]$Config.__ReviewerInstructionsOverrideBound) {
            $fingerprintArguments.ReviewerInstructions = [string]$Config.ReviewerInstructions
        }
        if ($Config.ContainsKey("__TaskContext")) {
            $fingerprintArguments.TaskContext = [string]$Config.__TaskContext
        }
        if ((Get-ReviewLoopExecutionFingerprint @fingerprintArguments) -ne
            [string]$Config.__ExecutionFingerprint) {
            throw (New-ReviewLoopFailureException `
                -Message "The review-loop code, prompts, schemas, or active profile changed while this run was executing." `
                -NextSteps @(
                    "Finish the intended tool or profile edits and do not change them again while the loop is running."
                    "Run the same command again; completed model work will be requalified before any commit."
                ))
        }
    }
}

function ConvertFrom-ReviewLoopRoleCallRecord {
    param([Parameter(Mandatory = $true)][object]$Record)

    return [pscustomobject]@{
        Success = [bool]$Record.Success
        CallId = [string]$Record.CallId
        OperatorRevision = [int](Get-ReviewLoopObjectProperty $Record -Name OperatorRevision -Default 0)
        OperatorMessageIds = @((Get-ReviewLoopObjectProperty $Record -Name OperatorMessageIds -Default @()))
        Role = [string]$Record.Role
        Model = [string]$Record.Model
        Thinking = [string]$Record.Thinking
        Speed = [string]$Record.Speed
        ExitCode = [int]$Record.ExitCode
        FailureKind = [string]$Record.FailureKind
        FailureReason = [string]$Record.FailureReason
        ThreadId = [string]$Record.ThreadId
        Usage = $Record.Usage
        FinalMessage = [string]$Record.FinalMessage
        StructuredResult = $Record.StructuredResult
        Arguments = @()
        JsonlPath = [string]$Record.JsonlPath
        ResultPath = [string]$Record.ResultPath
        Attempts = @($Record.Attempts)
        StartedAt = [string]$Record.StartedAt
        FinishedAt = [string]$Record.FinishedAt
    }
}

function Invoke-ReviewLoopRoleCall {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][hashtable]$Config,
        [Parameter(Mandatory = $true)][string]$Role,
        [Parameter(Mandatory = $true)][string]$RepoPath,
        [Parameter(Mandatory = $true)][string]$Speed,
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$Prompt,
        [Parameter(Mandatory = $true)][string]$LogRoot,
        [string]$SchemaName = "",
        [ValidateSet("Exec", "Resume", "Review")][string]$Mode = "Exec",
        [string]$ThreadId = "",
        [string]$ReviewBase = "",
        [string]$CodexPath = "",
        [string]$CallId = "",
        [object]$State = $null,
        [string]$StatePath = "",
        [object[]]$CriticRequests = @(),
        [switch]$RequireWorkSelection,
        [switch]$RequireGoalDecision
    )

    $override = Get-Variable -Name ReviewLoopRoleCallOverride `
        -Scope Script -ValueOnly -ErrorAction SilentlyContinue
    if ($null -ne $override) {
        return & $override @PSBoundParameters
    }
    return Invoke-ConfiguredCodexRole @PSBoundParameters
}

function Assert-ReviewLoopFixerRepositoryIdentity {
    param(
        [Parameter(Mandatory = $true)][object]$Before,
        [Parameter(Mandatory = $true)][object]$After,
        [Parameter(Mandatory = $true)][string]$LogRoot,
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$CallId,
        [object]$State = $null,
        [string]$StatePath = ""
    )

    $active = Get-ReviewLoopObjectProperty -Object $State -Name "ActiveRoleCall"
    $existing = Get-ReviewLoopObjectProperty -Object $active -Name "RepositoryIdentityFailure"
    if ($null -ne $existing) {
        throw "Unresolved Fixer repository identity violation; candidate preserved. Evidence: $($existing.Path)"
    }
    $changed = @("Head", "HeadRef", "RefsFingerprint" | Where-Object {
        [string](Get-ReviewLoopObjectProperty -Object $Before -Name $_ -Default "") -cne
            [string](Get-ReviewLoopObjectProperty -Object $After -Name $_ -Default "")
    })
    $beforeRefs = $null; $afterRefs = $null
    if ($null -ne $Before.PSObject.Properties["Refs"]) { $beforeRefs = $Before.Refs }
    if ($null -ne $After.PSObject.Properties["Refs"]) { $afterRefs = $After.Refs }
    if ($null -ne $beforeRefs -and $null -ne $afterRefs -and
        (@($beforeRefs) -join "`n") -cne (@($afterRefs) -join "`n")) {
        $changed += 'Refs'
    }
    if ($changed.Count -eq 0) { return }
    $delta = if ($null -ne $beforeRefs -and $null -ne $afterRefs) {
        @(Get-ReviewLoopRefDelta -Before @($beforeRefs) -After @($afterRefs))
    } else { $null }
    $stem = if ([string]::IsNullOrWhiteSpace($CallId)) { "fixer" } else { $CallId }
    $path = Join-Path $LogRoot "$stem-repository-identity-failure.json"
    Write-ReviewLoopAtomicJson -Path $path -Value ([pscustomobject]@{
        CallId = $CallId
        ObservedAt = [DateTimeOffset]::UtcNow.ToString("O")
        ChangedFields = $changed
        Before = $Before | Select-Object Head, HeadRef, RefsFingerprint, Refs
        After = $After | Select-Object Head, HeadRef, RefsFingerprint, Refs
        BeforeInventoryAvailable = $null -ne $beforeRefs
        AfterInventoryAvailable = $null -ne $afterRefs
        RefDelta = $delta
    })
    if ($null -ne $active) {
        $active | Add-Member -Force -NotePropertyName RepositoryIdentityFailure -NotePropertyValue (
            [pscustomobject]@{ Path = $path; Sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash })
        Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
    }
    throw "Fixer changed HEAD or Git refs despite its role contract. Changed fields: $($changed -join ', '). Candidate preserved. Evidence: $path"
}

function Invoke-ConfiguredCodexRole {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Config,
        [Parameter(Mandatory = $true)][string]$Role,
        [Parameter(Mandatory = $true)][string]$RepoPath,
        [Parameter(Mandatory = $true)][string]$Speed,
        [Parameter(Mandatory = $true)][AllowEmptyString()][string]$Prompt,
        [Parameter(Mandatory = $true)][string]$LogRoot,
        [string]$SchemaName = "",
        [ValidateSet("Exec", "Resume", "Review")][string]$Mode = "Exec",
        [string]$ThreadId = "",
        [string]$ReviewBase = "",
        [string]$CodexPath = "",
        [string]$CallId = "",
        [object]$State = $null,
        [string]$StatePath = "",
        [object[]]$CriticRequests = @(),
        [switch]$RequireWorkSelection,
        [switch]$RequireGoalDecision
    )

    if ($Role -eq "Reviewer" -and
        ($Mode -ne "Review" -or -not [string]::IsNullOrWhiteSpace($Prompt) -or
         -not [string]::IsNullOrWhiteSpace($SchemaName))) {
        throw "Reviewer must use native Codex review without a prompt or output schema."
    }

    Update-ReviewLoopLiveConfig -Config $Config
    Assert-ReviewLoopExecutionUnchanged -Config $Config
    if ($null -ne $State) { Invoke-ReviewLoopPauseBoundary $State $StatePath Step }
    $roleConfig = Get-ReviewLoopRoleConfig -Config $Config -Role $Role
    $schemaPath = if ([string]::IsNullOrWhiteSpace($SchemaName)) {
        ""
    }
    else {
        Get-ReviewLoopResourcePath -Kind schemas -Name $SchemaName
    }
    if ($null -ne $State -and [string]::IsNullOrWhiteSpace($CallId)) {
        throw "State-backed role calls require a stable CallId."
    }

    $executionFingerprint = if ($Config.ContainsKey("__ExecutionFingerprint")) {
        [string]$Config["__ExecutionFingerprint"]
    }
    else {
        ""
    }
    $critic = if ($Role -in @("Reviewer", "Architect", "Fixer")) {
        Get-ReviewLoopLatestCritique -State $State
    } else { $null }
    $feedbackField = switch ($Role) {
        "Reviewer" { "reviewerFeedback" }
        "Architect" { "architectFeedback" }
        "Fixer" { "fixerFeedback" }
        default { "" }
    }
    if ($null -ne $critic -and [string]::IsNullOrWhiteSpace([string](
        Get-ReviewLoopObjectProperty -Object $critic.StructuredResult -Name $feedbackField -Default ""))) {
        $critic = $null
    }
    $criticId = if ($null -ne $critic) { [string]$critic.CallId } else { "" }
    $workRevision = if ($null -ne $State -and $State.SchemaVersion -eq "2.0") {
        [int]$State.ArchitectWork.Revision
    } else { -1 }
    $activeCallProperty = if ($Role -eq "Critic") { "ActiveCriticCall" } else { "ActiveRoleCall" }
    if ($Role -eq 'Critic' -and $null -ne (Get-ReviewLoopObjectProperty $State -Name ActiveCriticCall)) {
        # A resumed critique keeps exactly the request set selected before its first start.
        $CriticRequests = @((Get-ReviewLoopObjectProperty $State.ActiveCriticCall -Name CriticRequests -Default @()))
    }
    $operatorRevision = 0
    $operatorMessages = @()
    if ($null -ne $State -and $Role -in @('Reviewer','Architect','Fixer')) {
        Sync-ReviewLoopOperatorMessages -State $State -StatePath $StatePath
        $operatorRevision = [int]$State.Operator.Revisions.$Role
        $operatorMessages = @(Get-ReviewLoopPendingOperatorMessages $State -Role $Role)
        if ($SchemaName -eq 'architecture-orientation-v1.schema.json') {
            $operatorMessages = @($operatorMessages | Where-Object {
                (Get-ReviewLoopObjectProperty $_ -Name Kind -Default '') -ne 'architect_reassessment'
            })
        }
    }
    $validateStructuredResult = $null
    if ($null -ne $State -and $SchemaName -in @(
        "architecture-orientation-v1.schema.json", "architecture-advice-v3.schema.json",
        "architecture-assessment-v2.schema.json")) {
        $validateStructuredResult = {
            param($Result)
            $preview = [pscustomobject]@{
                ArchitectWork = $State.ArchitectWork
                ActiveWorkIds = @($State.ActiveWorkIds)
            }
            switch ($SchemaName) {
                "architecture-orientation-v1.schema.json" {
                    Register-ReviewLoopOrientation -State $preview -Result $Result
                }
                "architecture-advice-v3.schema.json" {
                    Register-ReviewLoopWorkPlan -State $preview -Result $Result `
                        -RequireSelection:$RequireWorkSelection
                }
                "architecture-assessment-v2.schema.json" {
                    Register-ReviewLoopWorkAssessment -State $preview -Result $Result.PSObject.Copy() `
                        -RequireGoalDecision:$RequireGoalDecision
                }
            }
        }
    }
    $invalidCompleted = $null
    if ($null -ne $State) {
        if ($State.PSObject.Properties.Name -notcontains $activeCallProperty) {
            $State | Add-Member -NotePropertyName $activeCallProperty -NotePropertyValue $null
        }
        $completed = @($State.RoleCalls | Where-Object {
            [bool](Get-ReviewLoopObjectProperty -Object $_ -Name "Success" -Default $false) -and
            [string](Get-ReviewLoopObjectProperty -Object $_ -Name "CallId" -Default "") -eq $CallId -and
            [string](Get-ReviewLoopObjectProperty -Object $_ -Name "Role" -Default "") -eq $Role -and
            [string](Get-ReviewLoopObjectProperty `
                -Object $_ -Name "ExecutionFingerprint" -Default "") -eq $executionFingerprint -and
            [string](Get-ReviewLoopObjectProperty -Object $_ -Name "CriticId" -Default "") -eq $criticId -and
            [int](Get-ReviewLoopObjectProperty -Object $_ -Name 'OperatorRevision' -Default 0) -eq $operatorRevision -and
            [int](Get-ReviewLoopObjectProperty -Object $_ -Name "WorkRevision" -Default -1) -eq $workRevision
        } | Select-Object -Last 1)
        if ($completed.Count -gt 0) {
            $record = $completed[0]
            $current = Get-ReviewLoopRepositorySnapshot -RepoPath $RepoPath
            $recorded = Get-ReviewLoopObjectProperty -Object $record -Name RepositorySnapshot
            if ($null -eq $recorded -or
                (ConvertTo-ReviewLoopJsonCompact $recorded) -cne (ConvertTo-ReviewLoopJsonCompact $current)) {
                if (Test-ReviewLoopGitClean -RepoPath $RepoPath) {
                    Write-ReviewLoopStatus `
                        -Message "$Role checkpoint '$CallId' is stale; starting the role again." `
                        -Kind Info
                }
                else {
                    Stop-ReviewLoopBlocked -Message "Completed role call '$CallId' no longer matches the repository checkpoint."
                }
            }
            else {
                try {
                    if ($null -ne $validateStructuredResult) {
                        & $validateStructuredResult $record.StructuredResult | Out-Null
                    }
                }
                catch {
                    $invalidCompleted = [pscustomobject]@{
                        ThreadId = [string]$record.ThreadId
                        Reason = $_.Exception.Message
                    }
                }
                if ($null -eq $invalidCompleted) {
                    Write-ReviewLoopStatus -Message "$Role reused completed checkpoint '$CallId'." -Kind Info
                    return ConvertFrom-ReviewLoopRoleCallRecord -Record $record
                }
            }
        }
    }

    $mayEditRepository = $Role -eq "Fixer"
    $pending = if ($null -ne $State) {
        Get-ReviewLoopObjectProperty -Object $State -Name $activeCallProperty
    }
    else {
        $null
    }
    if ($null -ne $pending) {
        if ($Mode -eq "Review" -and $Role -eq "Reviewer") {
            Complete-ReviewLoopInterruptedReviewerRecovery `
                -State $State -StatePath $StatePath -RepoPath $RepoPath | Out-Null
            $pending = $null
        }
    }
    if ($null -ne $pending) {
        if ($Role -eq "Critic") {
            Invoke-ReviewLoopCriticRepositoryRecovery -RepoPath $RepoPath -Recovery $pending
            $pending | Add-Member -Force -NotePropertyName SchemaName -NotePropertyValue $SchemaName
        }
        $pendingSnapshot = [pscustomobject]@{
            Head = [string](Get-ReviewLoopObjectProperty `
                -Object $pending -Name "RepositoryHead" -Default "")
            Fingerprint = [string](Get-ReviewLoopObjectProperty `
                -Object $pending -Name "WorktreeFingerprint" -Default "")
        }
        $currentSnapshot = Get-ReviewLoopRepositorySnapshot -RepoPath $RepoPath
        if ($Role -eq "Fixer" -and [string]$pending.Role -eq "Fixer") {
            $pendingIdentity = [pscustomobject]@{
                Head = Get-ReviewLoopObjectProperty -Object $pending -Name "RepositoryHead" -Default ""
                HeadRef = Get-ReviewLoopObjectProperty -Object $pending -Name "RepositoryHeadRef" -Default ""
                RefsFingerprint = Get-ReviewLoopObjectProperty -Object $pending -Name "RefsFingerprint" -Default ""
                Refs = Get-ReviewLoopObjectProperty -Object $pending -Name "RepositoryRefs"
            }
            Assert-ReviewLoopFixerRepositoryIdentity -Before $pendingIdentity -After $currentSnapshot `
                -LogRoot $LogRoot -CallId $CallId -State $State -StatePath $StatePath
        }
        $pendingExecution = [string](Get-ReviewLoopObjectProperty `
            -Object $pending -Name "ExecutionFingerprint" -Default "")
        $legacyVerifierTransition = (
            [string](Get-ReviewLoopObjectProperty -Object $pending -Name "Role" -Default "") -eq
                "Verifier" -and
            [string](Get-ReviewLoopObjectProperty -Object $pending -Name "CallId" -Default "") -match
                "-verify-" -and
            $Role -eq "Architect" -and
            $CallId -match "-architect-assess-"
        )
        if ($legacyVerifierTransition) {
            if ([string]$pendingSnapshot.Head -ne [string]$currentSnapshot.Head -or
                [string]$pendingSnapshot.Fingerprint -ne [string]$currentSnapshot.Fingerprint) {
                Stop-ReviewLoopBlocked -Message "Interrupted legacy Verifier checkpoint no longer matches the saved repository state."
            }
            $State.$activeCallProperty = $null
            Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
            $pending = $null
        }
        elseif ($pendingExecution -ne $executionFingerprint) {
            if ($Role -eq "Critic" -and [string]$pending.Role -eq "Critic" -and
                [string]$pending.CallId -eq $CallId) {
                $pending.ExecutionFingerprint = $executionFingerprint
                Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
            }
            elseif ($Role -eq "Fixer" -and [string]$pending.Role -eq "Fixer" -and
                [string]$pending.CallId -eq $CallId -and
                [string]$pendingSnapshot.Head -eq [string]$currentSnapshot.Head -and
                -not [string]::IsNullOrWhiteSpace([string]$pending.ThreadId)) {
                Write-ReviewLoopStatus -Message "Resuming interrupted Fixer work under the current execution configuration; the result requires current assessment and gates." -Kind Info
            }
            elseif (Test-ReviewLoopGitClean -RepoPath $RepoPath) {
                $State.$activeCallProperty = $null
                Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
                $pending = $null
            }
            else {
                Stop-ReviewLoopBlocked -Message "Interrupted role call cannot be resumed after the execution fingerprint changed."
            }
        }
        elseif ([string]$pending.CallId -ne $CallId -or [string]$pending.Role -ne $Role) {
            Stop-ReviewLoopBlocked -Message "Expected role call '$CallId' but checkpoint contains interrupted call '$($pending.CallId)'."
        }
        elseif ([string]$pendingSnapshot.Head -ne [string]$currentSnapshot.Head) {
            Stop-ReviewLoopBlocked -Message "Repository HEAD changed during interrupted role call '$CallId'."
        }
        elseif (-not $mayEditRepository -and
            [string]$pendingSnapshot.Fingerprint -ne [string]$currentSnapshot.Fingerprint) {
            Stop-ReviewLoopBlocked -Message "Read-only role '$Role' changed the repository before interruption."
        }
    }

    $effectiveMode = $Mode
    $effectiveThreadId = $ThreadId
    if ($null -ne $State -and $Mode -eq "Exec" -and
        [string]::IsNullOrWhiteSpace($effectiveThreadId)) {
        $effectiveThreadId = Get-ReviewLoopRoleSessionThreadId -State $State -Role $Role
        if (-not [string]::IsNullOrWhiteSpace($effectiveThreadId)) {
            $effectiveMode = "Resume"
        }
    }
    $effectivePrompt = $Prompt
    if ($null -ne $invalidCompleted) {
        if ([string]::IsNullOrWhiteSpace($invalidCompleted.ThreadId)) {
            Stop-ReviewLoopBlocked -Message "Invalid completed role '$CallId' has no resumable thread: $($invalidCompleted.Reason)"
        }
        $effectiveMode = "Resume"
        $effectiveThreadId = $invalidCompleted.ThreadId
        $effectivePrompt = Get-ReviewLoopPrompt -Name "technical-retry-resume.md" -Values @{
            ROLE = $Role
            FAILURE_REASON = $invalidCompleted.Reason
        }
    }
    if ($null -ne $pending) {
        $savedModel = Get-ReviewLoopObjectProperty $pending -Name Model
        $savedThinking = Get-ReviewLoopObjectProperty $pending -Name Thinking
        if ($pending.Role -eq $Role -and $pending.CallId -eq $CallId -and $savedModel -and $savedThinking) {
            $roleConfig = @{ Model = $savedModel; Thinking = $savedThinking }
            Assert-ReviewLoopRoleModel -Role $Role -Value $roleConfig
        }
        $effectiveThreadId = [string](Get-ReviewLoopObjectProperty `
            -Object $pending -Name "ThreadId" -Default "")
        if ([string]::IsNullOrWhiteSpace($effectiveThreadId)) {
            $pendingHead = [string](Get-ReviewLoopObjectProperty `
                -Object $pending -Name "RepositoryHead" -Default "")
            $pendingFingerprint = [string](Get-ReviewLoopObjectProperty `
                -Object $pending -Name "WorktreeFingerprint" -Default "")
            $currentSnapshot = Get-ReviewLoopRepositorySnapshot -RepoPath $RepoPath
            if ($pendingHead -ne [string]$currentSnapshot.Head) {
                Stop-ReviewLoopBlocked -Message "Interrupted mutating role '$Role' changed HEAD without a resumable thread."
            }
            if ($pendingFingerprint -ne [string]$currentSnapshot.Fingerprint -and
                -not ($Role -eq "Fixer" -and
                    $null -ne (Get-ReviewLoopObjectProperty `
                        -Object $State -Name "PartialFixRecovery"))) {
                Stop-ReviewLoopBlocked -Message "Interrupted mutating role '$Role' has no resumable thread."
            }
            $State.$activeCallProperty = $null
            Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
            $pending = $null
        }
        else {
            $effectiveMode = "Resume"
            $effectivePrompt = Get-ReviewLoopPrompt `
                -Name "resume-interrupted-role.md" -Values @{ ROLE = $Role }
            if ($Role -eq 'Fixer') { $effectivePrompt += "`n`n$Prompt" }
        }
    }

    $roleStartSnapshot = Get-ReviewLoopRepositorySnapshot -RepoPath $RepoPath
    $criticRecovery = $null
    if ($Role -eq "Critic" -or ($Role -eq "Reviewer" -and
        -not (Test-ReviewLoopGitClean -RepoPath $RepoPath))) {
        $criticRecovery = if ($null -ne $pending) { $pending } else {
            [pscustomobject]@{
                RepositoryHead = $roleStartSnapshot.Head
                WorktreeFingerprint = $roleStartSnapshot.Fingerprint
                RepositoryBranch = $roleStartSnapshot.Branch
                RepositoryHeadRef = $roleStartSnapshot.HeadRef
                RefsFingerprint = $roleStartSnapshot.RefsFingerprint
                IndexFingerprint = $roleStartSnapshot.IndexFingerprint
            }
        }
        if ($null -eq (Get-ReviewLoopObjectProperty -Object $criticRecovery -Name "RepositoryBackup")) {
            $criticRecovery | Add-Member -NotePropertyName RepositoryBackup -NotePropertyValue (
                New-ReviewLoopRepositoryBackup -RepoPath $RepoPath -LogRoot $LogRoot -Snapshot $roleStartSnapshot)
        }
    }
    if ($null -ne $pending -and $Role -in @("Reviewer", "Architect", "Fixer")) {
        $pending | Add-Member -Force -NotePropertyName CriticId -NotePropertyValue $criticId
        Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
    }
    if ($null -ne $State -and $null -eq $pending) {
        $nextCall = [pscustomobject][ordered]@{
            CallId = $CallId
            Role = $Role
            Model = [string]$roleConfig.Model
            Thinking = [string]$roleConfig.Thinking
            Speed = $Speed
            SchemaName = $SchemaName
            Mode = $effectiveMode
            ThreadId = $effectiveThreadId
            ExecutionFingerprint = $executionFingerprint
            CriticId = $criticId
            WorkRevision = $workRevision
            CoveredReviewCount = if ($Role -eq "Critic") {
                Get-ReviewLoopCompletedReviewCount -State $State
            } else { 0 }
            CheckpointStage = [string]$State.Stage
            RepositoryHead = [string]$roleStartSnapshot.Head
            WorktreeFingerprint = [string]$roleStartSnapshot.Fingerprint
            RepositoryBranch = [string]$roleStartSnapshot.Branch
            RepositoryHeadRef = [string]$roleStartSnapshot.HeadRef
            RefsFingerprint = [string]$roleStartSnapshot.RefsFingerprint
            RepositoryRefs = $roleStartSnapshot.Refs
            IndexFingerprint = [string]$roleStartSnapshot.IndexFingerprint
            StartedAt = [DateTimeOffset]::UtcNow.ToString("O")
            ThreadStartedAt = ""
        }
        if ($null -ne $criticRecovery) {
            $nextCall | Add-Member -NotePropertyName RepositoryBackup `
                -NotePropertyValue $criticRecovery.RepositoryBackup
        }
        if ($Role -eq 'Critic') {
            $nextCall | Add-Member -NotePropertyName CriticRequests -NotePropertyValue @($CriticRequests | Select-Object Id, Message)
        }
        Invoke-ReviewLoopOperatorLock $State {
            param($mailbox)
            Import-ReviewLoopOperatorMessages $State $mailbox -PausesOnly
            Invoke-ReviewLoopPauseBoundary $State $StatePath Step -Locked
            if ($Role -eq 'Fixer' -and @(Get-ReviewLoopPendingOperatorMessages $State -Reassessment).Count -gt 0) {
                Write-ReviewLoopState $StatePath $State | Out-Null
                $exception = [InvalidOperationException]::new('Architect reassessment is due before fixing.')
                $exception.Data['ReviewLoopReassessBeforeFix'] = $true
                throw $exception
            }
            $State.$activeCallProperty = $nextCall
            Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
        }
        if ($Role -in @("Reviewer", "Critic")) {
            Set-ReviewLoopReviewerRecoveryLocator `
                -RepoPath $RepoPath -StatePath $StatePath
        }
    }
    elseif ($Role -eq "Critic" -and $null -ne $State) {
        Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
        Set-ReviewLoopReviewerRecoveryLocator -RepoPath $RepoPath -StatePath $StatePath
    }

    if ($null -ne $State -and $Role -in @('Reviewer','Architect','Fixer')) {
        if ($Role -eq 'Fixer' -and $null -ne $pending) {
            Invoke-ReviewLoopOperatorLock $State {
                param($mailbox)
                Import-ReviewLoopOperatorMessages $State $mailbox -PausesOnly
                Write-ReviewLoopState $StatePath $State | Out-Null
                if (@(Get-ReviewLoopPendingOperatorMessages $State -Reassessment).Count -gt 0) {
                    $exception = [InvalidOperationException]::new('Architect reassessment is due before resuming fixing.')
                    $exception.Data['ReviewLoopReassessBeforeFix'] = $true
                    throw $exception
                }
            }
        }
        $State.$activeCallProperty | Add-Member -Force -NotePropertyName OperatorRevision -NotePropertyValue $operatorRevision
        $State.$activeCallProperty | Add-Member -Force -NotePropertyName OperatorMessageIds -NotePropertyValue @($operatorMessages | ForEach-Object Id)
        foreach ($message in $operatorMessages) {
            foreach ($delivery in @($message.Deliveries | Where-Object { $_.Role -eq $Role -and $_.Status -eq 'pending' })) {
                $delivery.CallId = $CallId
            }
        }
        Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
    }

    $arguments = @{
        Role = $Role
        RepoPath = $RepoPath
        Model = [string]$roleConfig.Model
        Thinking = [string]$roleConfig.Thinking
        Speed = $Speed
        Prompt = $effectivePrompt
        LogRoot = $LogRoot
        SchemaPath = $schemaPath
        Mode = $effectiveMode
        ThreadId = $effectiveThreadId
        ReviewBase = $ReviewBase
        CallId = $CallId
        InactivityTimeoutSeconds = Get-ReviewLoopInactivityTimeoutSeconds -Config $Config
    }
    if (-not [string]::IsNullOrWhiteSpace($CodexPath)) {
        $arguments.CodexPath = $CodexPath
    }
    $developerInstructions = Get-ReviewLoopRoleInstructions -Role $Role -Config $Config `
        -RepoPath $RepoPath -State $State -Critic $critic -OperatorMessages $operatorMessages
    if ($null -ne $script:ReviewLoopHost) {
        $stem = Get-ReviewLoopRoleArtifactStem -CallId $CallId -Role $Role
        $inputText = ConvertTo-ReviewLoopRedactedText ($developerInstructions + "`n`n" + $effectivePrompt)
        Write-ReviewLoopUtf8File -Path (Join-Path $LogRoot "$stem.instructions.txt") -Content $inputText
    }
    if ($Mode -eq 'Review') {
        $arguments.DeveloperInstructions = $developerInstructions
    }
    else {
        # A role receives its relevant task once on stdin, never as a large OS argument.
        $arguments.Prompt = (@($developerInstructions, $effectivePrompt) |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) -join "`n`n"
        $arguments.DeveloperInstructions = ''
    }
    $worktreeBefore = if ($mayEditRepository) {
        ""
    }
    else {
        Get-ReviewLoopWorktreeFingerprint -RepoPath $RepoPath
    }
    if ($null -ne $State) {
        $onThreadStarted = {
            param([string]$ObservedThreadId)

            $active = $State.$activeCallProperty
            if ($null -eq $active -or [string]$active.CallId -ne $CallId) {
                throw "Role thread '$ObservedThreadId' does not match the active role checkpoint."
            }
            $active | Add-Member -Force -NotePropertyName ThreadId `
                -NotePropertyValue $ObservedThreadId
            $active | Add-Member -Force -NotePropertyName ThreadStartedAt `
                -NotePropertyValue ([DateTimeOffset]::UtcNow.ToString("O"))
            Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
        }
        $arguments.OnThreadStarted = $onThreadStarted
    }
    if ($null -ne $validateStructuredResult) {
        $arguments.ValidateStructuredResult = $validateStructuredResult
    }
    $call = $null
    $callError = $null
    try {
        $call = Invoke-CodexCliRole @arguments
        Assert-ReviewLoopExecutionUnchanged -Config $Config
    }
    catch {
        $callError = $_
    }

    if ($Role -eq "Reviewer") {
        $reviewerRecovery = if ($null -ne $State) {
            $State.ActiveRoleCall
        }
        else {
            [pscustomobject]@{
                RepositoryHead = [string]$roleStartSnapshot.Head
                WorktreeFingerprint = [string]$roleStartSnapshot.Fingerprint
                RepositoryBranch = [string]$roleStartSnapshot.Branch
                RepositoryHeadRef = [string]$roleStartSnapshot.HeadRef
            }
        }
        Invoke-ReviewLoopReviewerRepositoryRecovery `
            -RepoPath $RepoPath -Recovery $reviewerRecovery -State $State
    }
    elseif ($Role -eq "Critic") {
        Invoke-ReviewLoopCriticRepositoryRecovery -RepoPath $RepoPath -Recovery $criticRecovery
    }
    if ($null -ne $callError) {
        throw $callError
    }

    if ($mayEditRepository) {
        $current = Get-ReviewLoopRepositorySnapshot -RepoPath $RepoPath
        Assert-ReviewLoopFixerRepositoryIdentity -Before $roleStartSnapshot -After $current `
            -LogRoot $LogRoot -CallId $CallId -State $State -StatePath $StatePath
    }
    if (-not $mayEditRepository -and $Role -notin @("Reviewer", "Critic")) {
        Assert-ReviewLoopRepositoryUnchanged -RepoPath $RepoPath -Snapshot $roleStartSnapshot -Operation "Read-only role '$Role'"
    }
    if ($null -ne $State) {
        $roleEndSnapshot = Get-ReviewLoopRepositorySnapshot -RepoPath $RepoPath
        $call | Add-Member -Force -NotePropertyName RepositorySnapshot -NotePropertyValue $roleEndSnapshot
        $call | Add-Member -Force -NotePropertyName ExecutionFingerprint `
            -NotePropertyValue $executionFingerprint
        $call | Add-Member -Force -NotePropertyName CriticId -NotePropertyValue $criticId
        $call | Add-Member -Force -NotePropertyName WorkRevision -NotePropertyValue $workRevision
        $call | Add-Member -Force -NotePropertyName OperatorRevision -NotePropertyValue $operatorRevision
        $call | Add-Member -Force -NotePropertyName OperatorMessageIds -NotePropertyValue @($operatorMessages | ForEach-Object Id)
        if ($Role -eq 'Critic') {
            $call.OperatorMessageIds = @($CriticRequests | ForEach-Object Id)
        }
        $call | Add-Member -Force -NotePropertyName CoveredReviewCount -NotePropertyValue (
            [int](Get-ReviewLoopObjectProperty -Object $State.$activeCallProperty -Name "CoveredReviewCount" -Default 0))
        $call | Add-Member -Force -NotePropertyName RepositoryHead `
            -NotePropertyValue ([string]$roleEndSnapshot.Head)
        $call | Add-Member -Force -NotePropertyName WorktreeFingerprint `
            -NotePropertyValue ([string]$roleEndSnapshot.Fingerprint)
        if ([bool]$call.Success) {
            if ($Role -eq 'Critic') {
                foreach ($request in @(Get-ReviewLoopPendingCriticRequests $State)) {
                    if ($request.Id -cin $call.OperatorMessageIds) {
                        $request.Status = 'handled'; $request.CallId = $CallId
                    }
                }
            }
            if ($Role -eq 'Architect' -and $SchemaName -eq 'architecture-assessment-v2.schema.json') {
                $call.StructuredResult | Add-Member -Force -NotePropertyName OperatorRevision -NotePropertyValue $operatorRevision
            }
            foreach ($message in $operatorMessages) {
                if ((Get-ReviewLoopObjectProperty $message -Name Kind -Default '') -eq 'architect_reassessment') { continue }
                foreach ($delivery in @($message.Deliveries | Where-Object { $_.Role -eq $Role -and $_.Status -eq 'pending' })) {
                    $delivery.Status = 'delivered'
                }
            }
            Set-ReviewLoopRoleSessionThreadId `
                -State $State -Role $Role -ThreadId ([string]$call.ThreadId)
        }
        Add-ReviewLoopRoleCall -State $State -Call $call | Out-Null
        if ($Role -ne "Critic" -or [bool]$call.Success) {
            $State.$activeCallProperty = $null
        }
        Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
        if ([bool]$call.Success) {
            if ($Role -eq 'Critic') {
                foreach ($request in $CriticRequests) {
                    Write-ReviewLoopStatus -Message "$($request.Id) handled by Critic" -Kind Info
                }
            }
            foreach ($message in $operatorMessages) {
                if ((Get-ReviewLoopObjectProperty $message -Name Kind -Default '') -eq 'architect_reassessment') { continue }
                Write-ReviewLoopStatus -Message "$($message.Id) delivered to $Role" -Kind Info
            }
        }
        if ($Role -eq "Reviewer" -or ($Role -eq "Critic" -and [bool]$call.Success)) {
            Clear-ReviewLoopReviewerRecoveryLocator -RepoPath $RepoPath
        }
    }
    return $call
}

function Assert-ReviewLoopRoleSuccess {
    param([Parameter(Mandatory = $true)][object]$Call)

    if (-not $Call.Success -and [string]$Call.FailureKind -eq 'cyber_safeguard') {
        throw (New-ReviewLoopFailureException `
            -Message "Codex role '$($Call.Role)' stopped on a service cybersecurity safeguard: $($Call.FailureReason)" `
            -NextSteps @(
                'Keep the failed run and its checkpoint; inspect the captured service notice.'
                'If the notice appears mistaken, clarify the authorized task before an explicit retry, as the service suggests; do not obscure its purpose or bypass the safeguard.'
                'Use Codex feedback or provider support if the classification remains unclear.'
            ))
    }
    if (-not $Call.Success) {
        $exception = New-ReviewLoopFailureException `
            -Message "Codex role '$($Call.Role)' failed after its automatic recovery attempts ($($Call.FailureKind)): $($Call.FailureReason)" `
            -NextSteps @(
                "Check the role logs in the run directory and correct the reported Codex, environment, or repository problem."
                "Run the same command again to resume from the saved checkpoint."
                "If the failure repeats, verify that the local Codex CLI is signed in and can complete a simple command."
            )
        if ([string]$Call.FailureKind -eq "timeout") {
            $exception.Data["ReviewLoopRestartReview"] = $true
        }
        throw $exception
    }
}

function Get-ReviewLoopRecentHistory {
    param(
        [Parameter(Mandatory = $true)][object]$Ledger,
        [ValidateRange(0, 50)][int]$Limit = 50
    )

    if ($Limit -eq 0) {
        return @()
    }
    return @($Ledger.Findings |
        Sort-Object UpdatedAt -Descending |
        Select-Object -First $Limit |
        ForEach-Object {
            [pscustomobject][ordered]@{
                id = [string]$_.Id
                status = [string]$_.Status
                title = [string]$_.Title
                description = [string](Get-ReviewLoopObjectProperty `
                    -Object $_ -Name "Description" -Default (
                        Get-ReviewLoopObjectProperty -Object $_ -Name "Evidence" -Default ""))
                locations = @((Get-ReviewLoopObjectProperty `
                    -Object $_ -Name "Locations" -Default @([pscustomobject]@{
                        path = [string]$_.Path
                        line = [int]$_.Line
                    })))
                resolutionCommit = [string]$_.ResolutionCommit
                updatedAt = [string]$_.UpdatedAt
            }
        })
}

function Get-ReviewLoopRepositoryContext {
    param(
        [Parameter(Mandatory = $true)][object]$State,
        [switch]$IncludeCommitMessages,
        [Parameter(Mandatory = $true)][string]$RepoPath
    )

    $head = Get-ReviewLoopGitValue -RepoPath $RepoPath -Arguments @("rev-parse", "HEAD")
    $changed = Get-ReviewLoopGitValue -RepoPath $RepoPath -Arguments @(
        "diff", "--name-only", "$($State.ReviewBaseCommit)...$head", "--"
    )
    return [pscustomobject][ordered]@{
        repositoryRoot = $RepoPath
        branch = [string]$State.Branch
        reviewBase = [string]$State.ReviewBase
        reviewBaseCommit = [string]$State.ReviewBaseCommit
        head = $head
        changedPaths = @(@($changed -split "\r?\n" | Where-Object {
            -not [string]::IsNullOrWhiteSpace($_)
        }) + @(Get-ReviewLoopChangedPaths -RepoPath $RepoPath) | Sort-Object -Unique)
        commitMessages = if ($IncludeCommitMessages) { Get-ReviewLoopGitValue -RepoPath $RepoPath -Arguments @(
            "log", "--format=%H %B", "$($State.ReviewBaseCommit)..$head", "--") } else { "" }
        runStatePath = Join-Path $State.RunRoot "run-v1.json"
    }
}

function Get-ReviewLoopLocalReviewClassification {
    param([AllowEmptyString()][string]$ReviewText)

    if ([string]::IsNullOrWhiteSpace($ReviewText)) {
        return [pscustomobject]@{
            Classification = "invalid"
            Reason = "The native Reviewer returned an empty result."
        }
    }

    $trimmed = $ReviewText.Trim()
    if ($trimmed -in @(
        "Reviewer failed to output a response.",
        "Review interrupted.",
        "Review cancelled.",
        "Review canceled."
    )) {
        return [pscustomobject]@{
            Classification = "invalid"
            Reason = "The native Reviewer returned a technical failure result."
        }
    }

    $findingPatterns = @(
        "(?ims)^\s*(?:full review comments?|review comments?|review comment)\s*:\s*$.*?^\s*-\s*\[[A-Z]+\d+\]\s+",
        "(?im)^\s*findings?\s*:\s*$",
        "(?im)^\s*-\s*\[[A-Z]+\d+\]\s+",
        "(?im)\bshould be fixed\b"
    )
    foreach ($pattern in $findingPatterns) {
        if ($ReviewText -match $pattern) {
            return [pscustomobject]@{
                Classification = "finding"
                Reason = "The native review contains a deterministic finding signal."
            }
        }
    }

    $cleanPatterns = @(
        "(?im)^\s*(no findings|no issues|no problems|nothing to report)\b",
        "(?im)^\s*keine\s+(funde|probleme|beanstandungen|regressionen)\b",
        "(?im)\bno\s+(discrete,?\s+)?((newly\s+)?introduced\s+)?(actionable\s+)?((correctness|runtime|test-breaking)\s+)?(issues?|regressions?|defects?|bugs?|problems?)(\s+or\s+(blocking\s+)?(issues?|regressions?|defects?|bugs?|problems?))?\s+(were\s+)?(found|identified)\b",
        "(?im)\bno actionable ((correctness|runtime|test-breaking)\s+)?(regressions|findings|issues)\b",
        "(?im)\bi did not (identify|find)\s+(any|a)\s+(clear,?\s+)?(discrete,?\s+)?((newly\s+)?introduced\s+)?(actionable\s+)?((correctness|runtime|test-breaking)\s+or\s+)+((correctness|runtime|test-breaking)\s+)?(issues?|issue|regressions?|regression|defects?|defect|bugs?|bug|problems?|problem)\b",
        "(?im)\bi did not (identify|find)\s+(any|a)\s+(clear,?\s+)?(discrete,?\s+)?((newly\s+)?introduced\s+)?(actionable\s+)?((correctness|runtime|test-breaking)\s+)?(issues?|issue|regressions?|regression|defects?|defect|bugs?|bug|problems?|problem)\b",
        "(?im)\bi found no\b",
        "(?im)\bno discrete,\s*actionable\b",
        "(?im)\bwithout introducing a clear\s+(functional\s+)?(correctness\s+)?regression\b",
        "(?im)\bdo(es)? not introduce a clear,?\s+actionable correctness issue\b",
        "(?im)\bkeine diskreten,\s*umsetzbaren\b",
        "(?im)\bkeine umsetzbaren (regressionen|funde|probleme)\b"
    )
    foreach ($pattern in $cleanPatterns) {
        if ($ReviewText -match $pattern) {
            return [pscustomobject]@{
                Classification = "clean"
                Reason = "The native review contains a deterministic clean signal."
            }
        }
    }

    return [pscustomobject]@{
        Classification = "ambiguous"
        Reason = "The native review contains no deterministic finding or clean signal."
    }
}

function Invoke-ReviewLoopReview {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Config,
        [Parameter(Mandatory = $true)][object]$State,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [Parameter(Mandatory = $true)][object]$Ledger,
        [Parameter(Mandatory = $true)][string]$RepoPath,
        [Parameter(Mandatory = $true)][string]$Speed,
        [Parameter(Mandatory = $true)][string]$RunRoot,
        [string]$CodexPath = ""
    )

    $cycle = [int]$State.ReviewCycle
    $context = Get-ReviewLoopRepositoryContext -State $State -RepoPath $RepoPath
    $head = [string]$context.head
    Assert-ReviewLoopRetainedCandidate -State $State
    $reviewSnapshot = Get-ReviewLoopRepositorySnapshot -RepoPath $RepoPath
    if (-not (Test-ReviewLoopGitClean -RepoPath $RepoPath) -and $null -eq $State.RetainedCandidate) {
        throw "The worktree changed before the reviewer started."
    }
    $call = Invoke-ReviewLoopRoleCall `
        -Config $Config -Role "Reviewer" -RepoPath $RepoPath -Speed $Speed `
        -Prompt "" -LogRoot $RunRoot `
        -Mode Review -ReviewBase ([string]$State.ReviewBase) `
        -CodexPath $CodexPath -CallId ("review-{0:d2}" -f $cycle) `
        -State $State -StatePath $StatePath
    Assert-ReviewLoopRoleSuccess $call

    $headAfter = Get-ReviewLoopGitValue -RepoPath $RepoPath -Arguments @("rev-parse", "HEAD")
    if ($headAfter -ne $head -or
        (Get-ReviewLoopWorktreeFingerprint -RepoPath $RepoPath) -ne $reviewSnapshot.Fingerprint) {
        Stop-ReviewLoopBlocked -Message "Repository HEAD or worktree changed during the reviewer role."
    }

    $reviewText = [string]$call.FinalMessage
    $State | Add-Member -Force -NotePropertyName ActiveReviewText -NotePropertyValue $reviewText
    Write-ReviewLoopState -Path $StatePath -State $State | Out-Null

    $classification = Get-ReviewLoopLocalReviewClassification -ReviewText $reviewText
    if ([string]$classification.Classification -eq "invalid") {
        $reviewRecord = @($State.RoleCalls | Where-Object {
            [string](Get-ReviewLoopObjectProperty -Object $_ -Name "CallId" -Default "") -eq
                ("review-{0:d2}" -f $cycle) -and
            [string](Get-ReviewLoopObjectProperty -Object $_ -Name "Role" -Default "") -eq
                "Reviewer"
        } | Select-Object -Last 1)
        if ($reviewRecord.Count -gt 0) {
            $reviewRecord[0].Success = $false
            $reviewRecord[0].FailureKind = "invalid_output"
            $reviewRecord[0].FailureReason = [string]$classification.Reason
            Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
        }
        throw (New-ReviewLoopFailureException `
            -Message ([string]$classification.Reason) `
            -NextSteps @(
                "Check the native Reviewer stdout and stderr logs in the run directory."
                "Run the same command again to retry the native review from the saved checkpoint."
                "If the failure repeats, verify that the local Codex CLI can complete a native review."
            ))
    }

    Invoke-ReviewLoopPauseBoundary $State $StatePath AfterRole
    $classificationSource = "deterministic"
    if ([string]$classification.Classification -eq "ambiguous") {
        $classifierPrompt = Get-ReviewLoopPrompt -Name "review-classifier.md" -Values @{
            REVIEW_OUTPUT = $reviewText
        }
        $classifierCall = Invoke-ReviewLoopRoleCall `
            -Config $Config -Role "ReviewClassifier" -RepoPath $RepoPath -Speed $Speed `
            -Prompt $classifierPrompt -LogRoot $RunRoot `
            -SchemaName "review-classification-v1.schema.json" `
            -CodexPath $CodexPath `
            -CallId ("review-{0:d2}-classify" -f $cycle) `
            -State $State -StatePath $StatePath
        Assert-ReviewLoopRoleSuccess $classifierCall
        Invoke-ReviewLoopPauseBoundary $State $StatePath AfterRole
        $classification = [pscustomobject]@{
            Classification = if ([bool]$classifierCall.StructuredResult.hasFindings) {
                "finding"
            }
            else {
                "clean"
            }
            Reason = "The mechanical ReviewClassifier evaluated ambiguous native review text."
        }
        $classificationSource = "ReviewClassifier"
    }

    $headAfterClassification = Get-ReviewLoopGitValue `
        -RepoPath $RepoPath -Arguments @("rev-parse", "HEAD")
    if ($headAfterClassification -ne $head -or
        (Get-ReviewLoopWorktreeFingerprint -RepoPath $RepoPath) -ne $reviewSnapshot.Fingerprint) {
        Stop-ReviewLoopBlocked -Message "Repository HEAD or worktree changed while the review result was classified."
    }

    $isClean = [string]$classification.Classification -eq "clean"
    $State.LastReview = [pscustomobject]@{ Clean = $isClean; Snapshot = $reviewSnapshot; Cycle = $cycle }
    Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
    $summary = @($reviewText -split "\r?\n" | Where-Object {
        -not [string]::IsNullOrWhiteSpace($_)
    } | Select-Object -First 1) -join ""
    $findings = if ($isClean) {
        @()
    }
    else {
        @([pscustomobject]@{
            title = "Codex review cycle $cycle"
            description = $reviewText
            locations = @()
        })
    }
    if ($isClean) {
        Write-ReviewLoopStatus `
            -Message "Review is clean ($classificationSource): $summary" `
            -Kind Success
    }
    else {
        Write-ReviewLoopStatus `
            -Message "Reviewer returned findings ($classificationSource): $summary" `
            -Kind Review
    }
    $result = [pscustomobject]@{
        summary = $summary
        findings = $findings
        text = $reviewText
        clean = $isClean
        classificationSource = $classificationSource
    }

    return [pscustomobject]@{
        ReviewId = "review-{0:d2}" -f $cycle
        Head = $head
        Snapshot = $reviewSnapshot
        Call = $call
        Result = $result
    }
}

function Invoke-ReviewLoopOrientation {
    param(
        [hashtable]$Config, [object]$State, [string]$StatePath,
        [string]$RepoPath, [string]$Speed, [string]$RunRoot, [string]$CodexPath = ""
    )
    if (-not $State.ArchitectWork.OrientationRequired) { return }
    if ($null -ne $State.ActiveRoleCall -and
        [string](Get-ReviewLoopObjectProperty -Object $State.ActiveRoleCall -Name SchemaName -Default "") -ne "architecture-orientation-v1.schema.json") { return }
    $prompt = Get-ReviewLoopPrompt -Name "architect-orientation.md" -Values @{
        CONTEXT = ConvertTo-ReviewLoopJsonCompact (
            Get-ReviewLoopRepositoryContext -State $State -RepoPath $RepoPath -IncludeCommitMessages)
    }
    $call = Invoke-ReviewLoopRoleCall -Config $Config -Role Architect -RepoPath $RepoPath `
        -Speed $Speed -Prompt $prompt -LogRoot $RunRoot `
        -SchemaName "architecture-orientation-v1.schema.json" -CodexPath $CodexPath `
        -CallId "orientation-w$($State.ArchitectWork.Revision)" -State $State -StatePath $StatePath
    Assert-ReviewLoopRoleSuccess $call
    Register-ReviewLoopOrientation -State $State -Result $call.StructuredResult
    Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
    Write-ReviewLoopStatus -Message "Architect task: $($State.ArchitectWork.Goal.statement)" -Kind Architecture
    Invoke-ReviewLoopPauseBoundary $State $StatePath AfterRole
}

function Invoke-ReviewLoopGoalAssessment {
    param(
        [hashtable]$Config, [object]$State, [string]$StatePath,
        [string]$RepoPath, [string]$Speed, [string]$RunRoot, [string]$CodexPath = ""
    )
    :goalAssessment while ($true) {
        Sync-ReviewLoopOperatorMessages -State $State -StatePath $StatePath
        if (@(Get-ReviewLoopOpenWork -State $State).Count -gt 0) { return $false }
        $pendingRoles = @(Close-ReviewLoopOperatorBoundary -State $State -StatePath $StatePath -Kind completion -AllowRoles Architect)
        if ($pendingRoles.Count -gt 0) {
            $State.CompletionRequalificationRequired = $true
            Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
            return $false
        }
        if (Test-ReviewLoopGoalAccepted -State $State) { return $true }
        Invoke-ReviewLoopOrientation @PSBoundParameters
        $snapshot = Get-ReviewLoopRepositorySnapshot -RepoPath $RepoPath
        $prompt = Get-ReviewLoopPrompt -Name "architect-completion.md" -Values @{
            CONTEXT = ConvertTo-ReviewLoopJsonCompact ([pscustomobject]@{
                statePath = $StatePath
                cleanPasses = [int]$State.CleanPasses
                lessonsLearned = $State.LessonsLearned
            })
        }
        $goalIdentity = {
            ConvertTo-ReviewLoopJsonCompact ([ordered]@{
                Kind = 'goal'; Snapshot = $snapshot; Execution = [string]$State.ExecutionFingerprint
                Revision = [int]$State.ArchitectWork.Revision; Architect = [int]$State.Operator.Revisions.Architect
            })
        }
        $saved = $State.Operator.Assessment
        $record = if ($null -ne $saved -and $saved.Identity -ceq (& $goalIdentity)) {
            $State.RoleCalls | Where-Object { $_.Role -eq 'Architect' -and $_.CallId -ceq $saved.CallId -and $_.Success } | Select-Object -Last 1
        } else { $null }
        if ($null -ne $record) { $call = ConvertFrom-ReviewLoopRoleCallRecord $record }
        else {
            $call = Invoke-ReviewLoopRoleCall -Config $Config -Role Architect -RepoPath $RepoPath `
                -Speed $Speed -Prompt $prompt -LogRoot $RunRoot `
                -SchemaName "architecture-assessment-v2.schema.json" -CodexPath $CodexPath `
                -CallId "goal-c$($State.ReviewCycle)-w$($State.ArchitectWork.Revision)" -State $State -StatePath $StatePath `
                -RequireGoalDecision
            Assert-ReviewLoopRoleSuccess $call
            Register-ReviewLoopWorkAssessment -State $State -Result $call.StructuredResult -RequireGoalDecision
            Complete-ReviewLoopOperatorReassessment $State $call
            $State.Operator.Assessment = [pscustomobject]@{ Identity = & $goalIdentity; CallId = [string]$call.CallId }
        }
        Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
        Invoke-ReviewLoopPauseBoundary $State $StatePath AfterRole
        if (-not $call.StructuredResult.accept -or -not $call.StructuredResult.goalComplete) {
            Open-ReviewLoopOperatorBoundary $State
            Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
            Write-ReviewLoopStatus -Message "Architect: $($call.StructuredResult.summary)" -Kind Architecture
            return $false
        }
        $gates = Invoke-ReviewLoopHostGates -State $State -StatePath $StatePath -RepoPath $RepoPath `
            -HostGates @($Config.HostGates) -RunRoot $RunRoot -ClusterId "goal-w$($State.ArchitectWork.Revision)" `
            -InactivityTimeoutSeconds (Get-ReviewLoopInactivityTimeoutSeconds -Config $Config) -Config $Config
        Assert-ReviewLoopRepositoryUnchanged -RepoPath $RepoPath -Snapshot $snapshot -Operation "Overall completion gates"
        if (-not $gates.Success) { throw "Overall completion failed host gate '$($gates.Failure.Name)'." }
        Sync-ReviewLoopOperatorMessages $State $StatePath
        if (@(Get-ReviewLoopPendingOperatorMessages $State -Reassessment).Count -gt 0) { continue goalAssessment }
        Complete-ReviewLoopArchitectureWork -State $State -Result $call.StructuredResult -RepoPath $RepoPath
        Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
        return Test-ReviewLoopGoalAccepted -State $State
    }
}

function Invoke-ReviewLoopArchitect {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Config,
        [Parameter(Mandatory = $true)][object]$State,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [object]$Ledger,
        [Parameter(Mandatory = $true)][string]$RepoPath,
        [Parameter(Mandatory = $true)][string]$Speed,
        [Parameter(Mandatory = $true)][string]$RunRoot,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][object[]]$Findings,
        [string]$CodexPath = "",
        [switch]$Reassessment
    )

    $architectThreadId = Get-ReviewLoopRoleSessionThreadId `
        -State $State -Role "Architect"
    $prompt = Get-ReviewLoopPrompt -Name "architect.md" -Values @{
        FINDINGS = [string]$State.ActiveReviewText
        REPOSITORY_CONTEXT = ConvertTo-ReviewLoopJsonCompact (
            Get-ReviewLoopRepositoryContext -State $State -RepoPath $RepoPath)
    }
    $call = Invoke-ReviewLoopRoleCall `
        -Config $Config -Role "Architect" -RepoPath $RepoPath -Speed $Speed `
        -Prompt $prompt -LogRoot $RunRoot -SchemaName "architecture-advice-v3.schema.json" `
        -CodexPath $CodexPath `
        -CallId "$($State.ActiveClusterId)-c$($State.ReviewCycle)-architect$(if ($Reassessment) { '-reassess' })" `
        -State $State -StatePath $StatePath -RequireWorkSelection:($Findings.Count -eq 0 -and -not $Reassessment)
    Assert-ReviewLoopRoleSuccess $call
    Register-ReviewLoopWorkPlan -State $State -Result $call.StructuredResult `
        -RequireSelection:($Findings.Count -eq 0 -and -not $Reassessment)
    Complete-ReviewLoopOperatorReassessment $State $call
    if ($Reassessment) {
        $State.ActiveStrategy = $call.StructuredResult
        $State.ActiveRoleCall = $State.Operator.InterruptedFixerCall
        $State.Operator.InterruptedFixerCall = $null
    }
    Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
    Write-ReviewLoopStatus `
        -Message "Architect: $($call.StructuredResult.summary)" `
        -Kind Architecture
    return $call
}

function Invoke-ReviewLoopFixer {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Config,
        [Parameter(Mandatory = $true)][object]$State,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [Parameter(Mandatory = $true)][string]$RepoPath,
        [Parameter(Mandatory = $true)][string]$Speed,
        [Parameter(Mandatory = $true)][string]$RunRoot,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][object[]]$Findings,
        [Parameter(Mandatory = $true)][AllowNull()][object]$Strategy,
        [Parameter(Mandatory = $true)][int]$Attempt,
        [int]$Correction = 0,
        [string]$CallId = "",
        [string]$ThreadId = "",
        [string]$CodexPath = "",
        [string]$Feedback = "None."
    )

    :fixerDispatch while ($true) {
        Sync-ReviewLoopOperatorMessages $State $StatePath
        while (@(Get-ReviewLoopPendingOperatorMessages $State -Reassessment).Count -gt 0 -or
            $null -ne $State.Operator.InterruptedFixerCall) {
            if ($null -ne $State.Operator.InterruptedFixerCall) {
                Assert-ReviewLoopRepositoryUnchanged -RepoPath $RepoPath `
                    -Snapshot $State.Operator.InterruptedFixerCall.ReassessmentSnapshot -Operation 'Suspended Fixer reassessment'
            }
            if ($null -ne $State.ActiveRoleCall -and $State.ActiveRoleCall.Role -eq 'Fixer') {
                $interrupted = $State.ActiveRoleCall
                $snapshot = Get-ReviewLoopRepositorySnapshot $RepoPath
                Assert-ReviewLoopFixerRepositoryIdentity -Before ([pscustomobject]@{
                    Head = $interrupted.RepositoryHead; HeadRef = $interrupted.RepositoryHeadRef
                    RefsFingerprint = $interrupted.RefsFingerprint; Refs = $interrupted.RepositoryRefs
                }) -After $snapshot -LogRoot $RunRoot -CallId $interrupted.CallId -State $State -StatePath $StatePath
                $interrupted | Add-Member -Force -NotePropertyName ReassessmentSnapshot -NotePropertyValue $snapshot
                $State.Operator.InterruptedFixerCall = $interrupted
                $State.ActiveRoleCall = $null
                Write-ReviewLoopState $StatePath $State | Out-Null
            }
            Invoke-ReviewLoopArchitect -Config $Config -State $State -StatePath $StatePath `
                -RepoPath $RepoPath -Speed $Speed -RunRoot $RunRoot -Findings $Findings `
                -CodexPath $CodexPath -Reassessment | Out-Null
            $Strategy = $State.ActiveStrategy
            Invoke-ReviewLoopPauseBoundary $State $StatePath AfterRole
            Sync-ReviewLoopOperatorMessages $State $StatePath
        }
        $fixerThreadId = Get-ReviewLoopRoleSessionThreadId -State $State -Role "Fixer"
        $hasNewFeedback = -not [string]::Equals(
            $Feedback, "None.", [System.StringComparison]::Ordinal)
        $useDeltaContext = $hasNewFeedback -and [int]$State.Operator.Revisions.Architect -eq 0 -and
            -not [string]::IsNullOrWhiteSpace($fixerThreadId)
        $context = if ($useDeltaContext) {
            [pscustomobject]@{}
        }
        else {
            [pscustomobject][ordered]@{
                findings = [string]$State.ActiveReviewText
                architectAdvice = if ($null -ne $Strategy) { [pscustomobject]@{summary=$Strategy.summary; approach=$Strategy.approach; steps=$Strategy.steps; considerations=$Strategy.considerations} } else { $null }
            }
        }
        $prompt = Get-ReviewLoopPrompt -Name "fixer.md" -Values @{
            CONTEXT = ConvertTo-ReviewLoopJsonCompact $context
            FEEDBACK = $Feedback
        }
        $mode = if ([string]::IsNullOrWhiteSpace($ThreadId)) { "Exec" } else { "Resume" }
        $stableCallId = if (-not [string]::IsNullOrWhiteSpace($CallId)) {
            $CallId
        }
        else {
            "$($State.ActiveClusterId)-c$($State.ReviewCycle)-fix-a$Attempt-c$Correction"
        }
        try { return Invoke-ReviewLoopRoleCall `
            -Config $Config -Role "Fixer" -RepoPath $RepoPath -Speed $Speed `
            -Prompt $prompt -LogRoot $RunRoot -SchemaName "fixer-result-v3.schema.json" `
            -Mode $mode -ThreadId $ThreadId -CodexPath $CodexPath `
            -CallId $stableCallId -State $State -StatePath $StatePath
        }
        catch {
            if ($_.Exception.Data.Contains('ReviewLoopReassessBeforeFix')) { continue fixerDispatch }
            throw
        }
    }
}

function Invoke-ReviewLoopArchitectAssessment {
    param(
        [Parameter(Mandatory = $true)][hashtable]$Config,
        [Parameter(Mandatory = $true)][object]$State,
        [Parameter(Mandatory = $true)][string]$StatePath,
        [Parameter(Mandatory = $true)][string]$RepoPath,
        [Parameter(Mandatory = $true)][string]$Speed,
        [Parameter(Mandatory = $true)][string]$RunRoot,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()][object[]]$Findings,
        [Parameter(Mandatory = $true)][object]$FixerCall,
        [Parameter(Mandatory = $true)][int]$Attempt,
        [string]$CodexPath = ""
    )

    $architectThreadId = Get-ReviewLoopRoleSessionThreadId `
        -State $State -Role "Architect"
    $context = if ([string]::IsNullOrWhiteSpace($architectThreadId)) {
        [pscustomobject][ordered]@{
            findings = [string]$State.ActiveReviewText
            architectAdvice = if ($null -ne $State.ActiveStrategy) { [pscustomobject]@{summary=$State.ActiveStrategy.summary; approach=$State.ActiveStrategy.approach; steps=$State.ActiveStrategy.steps; considerations=$State.ActiveStrategy.considerations} } else { $null }
            repositoryContext = Get-ReviewLoopRepositoryContext `
                -State $State -RepoPath $RepoPath
        }
    }
    else {
        [pscustomobject]@{}
    }
    $prompt = Get-ReviewLoopPrompt -Name "architect-assessment.md" -Values @{
        CONTEXT = ConvertTo-ReviewLoopJsonCompact $context
        FIXER_RESULT = ConvertTo-ReviewLoopJsonCompact $FixerCall.StructuredResult
    }
    $fixerCallId = [string](Get-ReviewLoopObjectProperty `
        -Object $FixerCall -Name "CallId" -Default "")
    if ([string]::IsNullOrWhiteSpace($fixerCallId)) {
        $fixerCallId = "a$Attempt-c$([int](Get-ReviewLoopObjectProperty `
            -Object $State.LastFixerResult -Name "Correction" -Default 0))"
    }
    $fixerOperatorRevision = [int](Get-ReviewLoopObjectProperty $FixerCall -Name OperatorRevision -Default 0)
    $verificationIdentity = if ($fixerOperatorRevision -gt 0) {
        ConvertTo-ReviewLoopJsonCompact ([ordered]@{ CallId = $fixerCallId; OperatorRevision = $fixerOperatorRevision })
    } else { $fixerCallId }
    $verificationKey = (Get-ReviewLoopSha256 $verificationIdentity).Substring(0, 12)
    $call = Invoke-ReviewLoopRoleCall `
        -Config $Config -Role "Architect" -RepoPath $RepoPath -Speed $Speed `
        -Prompt $prompt -LogRoot $RunRoot -SchemaName "architecture-assessment-v2.schema.json" `
        -CodexPath $CodexPath `
        -CallId "$($State.ActiveClusterId)-c$($State.ReviewCycle)-architect-assess-$verificationKey" `
        -State $State -StatePath $StatePath
    Assert-ReviewLoopRoleSuccess $call
    Register-ReviewLoopWorkAssessment -State $State -Result $call.StructuredResult
    Complete-ReviewLoopOperatorReassessment $State $call
    Write-ReviewLoopState -Path $StatePath -State $State | Out-Null
    return [pscustomobject]@{
        Accepted = [bool]$call.StructuredResult.accept
        Result = $call.StructuredResult
        Calls = @($call)
        Basis = "Architect assessment"
    }
}
