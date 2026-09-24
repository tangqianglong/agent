#Requires -Version 7.0

# Crash-resumable recovery entrypoint for the fixed local MSSQLSERVER loopback transition.
# The default parameter set is read-only. Execute is hash-bound to one immutable v2 recovery
# journal and requires an exact acknowledgement. The journal is retained after recovery.

Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'Get-LocalSqlLoopbackConfigurationPlan.ps1')
. (Join-Path $PSScriptRoot 'New-LocalSqlLoopbackRecoveryJournal.ps1')
. (Join-Path $PSScriptRoot 'New-LocalSqlLoopbackWmiProvider.ps1')
. (Join-Path $PSScriptRoot 'New-LocalSqlLoopbackServiceControlAdapter.ps1')
. (Join-Path $PSScriptRoot 'Invoke-LocalSqlLoopbackControlledTransition.ps1')

$script:LocalSqlLoopbackRecoveryPolicySha256 = '063b474839629b83422b545296212c26a122e5fbafdb3607f2363c8ba3c50727'
$script:LocalSqlLoopbackRecoveryExecutionAcknowledgement = 'APPROVE-SHARED-MSSQLSERVER-LOOPBACK-RECOVERY'

function Assert-LocalSqlLoopbackRecoveryEntryApi {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][scriptblock]$ReadPolicy,
        [Parameter(Mandatory)][Collections.IDictionary]$ConfigurationApi,
        [Parameter(Mandatory)][scriptblock]$JournalReader,
        [Parameter(Mandatory)][scriptblock]$ControlApiFactory,
        [Parameter(Mandatory)][scriptblock]$RollbackInvoker
    )
    if (-not $ConfigurationApi.Contains('ReadObservation') -or $ConfigurationApi.ReadObservation -isnot [scriptblock]) {
        throw 'The recovery entry configuration API is missing ReadObservation.'
    }
    foreach ($value in @($ReadPolicy,$JournalReader,$ControlApiFactory,$RollbackInvoker)) {
        if ($value -isnot [scriptblock]) { throw 'The recovery entry contains an invalid injected boundary.' }
    }
}

function Assert-LocalSqlLoopbackRecoveryJournalReadReceipt {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Receipt,
        [Parameter(Mandatory)][string]$ApprovalId,
        [AllowEmptyString()][string]$ExpectedJournalSha256=''
    )
    try {
        $canonicalApprovalId=ConvertTo-LocalSqlLoopbackRecoveryApprovalId -ApprovalId $ApprovalId
        Assert-LocalSqlLoopbackRecoveryExactMembers -Value $Receipt -Expected @(
            'schema','status','path','sha256','length','approvalId','policySha256','planSha256','snapshotSha256','baselineObservationSha256','record','liveProductionAcceptance'
        ) -Context 'recovery journal read receipt'
        if ([string]$Receipt.schema -cne 'coding-agent-local-sql-loopback-recovery-journal-read/v1' -or
            [string]$Receipt.status -cne 'recovery-journal-verified' -or
            [string]$Receipt.approvalId -cne $canonicalApprovalId -or
            -not (Test-LocalSqlLoopbackRecoveryPathEqual -Left ([string]$Receipt.path) -Right (Get-LocalSqlLoopbackRecoveryJournalPath -ApprovalId $canonicalApprovalId)) -or
            [string]$Receipt.sha256 -cnotmatch '^[0-9a-f]{64}$' -or [int64]$Receipt.length -lt 1 -or
            [int64]$Receipt.length -gt $script:LocalSqlLoopbackRecoveryJournalMaximumBytes -or
            [string]$Receipt.liveProductionAcceptance -cne 'pending') { throw 'identity' }
        if (-not [string]::IsNullOrEmpty($ExpectedJournalSha256) -and
            [string]$Receipt.sha256 -cne (Assert-LocalSqlLoopbackRecoverySha256 -Value $ExpectedJournalSha256 -Context 'Expected recovery journal digest')) { throw 'digest' }
        $recordBytes=ConvertTo-LocalSqlLoopbackRecoveryJournalBytes -Record $Receipt.record
        if ((Get-LocalSqlLoopbackRecoverySha256 -Bytes $recordBytes) -cne [string]$Receipt.sha256) { throw 'record-digest-binding' }
        $record=ConvertFrom-LocalSqlLoopbackRecoveryJournalBytes -Bytes $recordBytes
        if ([string]$record.approvalId -cne $canonicalApprovalId -or
            [string]$Receipt.policySha256 -cne [string]$record.policySha256 -or
            [string]$Receipt.planSha256 -cne [string]$record.planSha256 -or
            [string]$Receipt.snapshotSha256 -cne [string]$record.snapshotSha256 -or
            [string]$Receipt.baselineObservationSha256 -cne [string]$record.baselineObservationSha256) { throw 'binding' }
    }
    catch { throw "The recovery journal read receipt is invalid: $($_.Exception.Message)" }
    return $record
}

function ConvertTo-LocalSqlLoopbackRecoveryServiceObservation {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Observation)

    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Observation -Expected @(
        'sqlService','protocol','ipEntries','listeners'
    ) -Context 'recovery observation'
    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Observation.sqlService -Expected @(
        'name','state','startMode','processId'
    ) -Context 'recovery observation.sqlService'

    $name=[string]$Observation.sqlService.name
    $state=[string]$Observation.sqlService.state
    $startMode=[string]$Observation.sqlService.startMode
    $processId=[uint32]$Observation.sqlService.processId
    if ($name -cne 'MSSQLSERVER' -or $startMode -cne 'Auto') {
        throw 'The recovery observation is not the fixed automatic MSSQLSERVER service.'
    }
    if ($state -ceq 'Running') {
        if ($processId -eq 0) { throw 'The running recovery observation has no MSSQLSERVER process identity.' }
    }
    elseif ($state -ceq 'Stopped') {
        if ($processId -ne 0) { throw 'The stopped recovery observation retained an MSSQLSERVER process identity.' }
        if (@($Observation.listeners).Count -ne 0) { throw 'The stopped recovery observation has a conflicting TCP/1433 listener.' }
    }
    else {
        throw "The recovery observation service state is not admitted: $state"
    }

    return [pscustomobject]@{name=$name;state=$state;startMode=$startMode;processId=$processId}
}

function Assert-LocalSqlLoopbackRecoveryControlApi {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$ControlApi)

    Assert-LocalSqlLoopbackTransitionControlApi -ControlApi $ControlApi
    if (-not $ControlApi.Contains('StartSqlService') -or $ControlApi.StartSqlService -isnot [scriptblock]) {
        throw 'The injected recovery control API is missing StartSqlService.'
    }
}

function Assert-LocalSqlLoopbackRecoveryStartReceipt {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Receipt)

    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Receipt -Expected @(
        'schema','status','serviceName','attempt','previousState','previousProcessId','currentProcessId','state','startMode'
    ) -Context 'SQL recovery start receipt'
    if ([string]$Receipt.schema -cne 'coding-agent-local-sql-service-start-receipt/v1' -or
        [string]$Receipt.status -cne 'start-complete' -or [string]$Receipt.serviceName -cne 'MSSQLSERVER' -or
        [int]$Receipt.attempt -ne 1 -or [string]$Receipt.previousState -cne 'Stopped' -or
        [uint32]$Receipt.previousProcessId -ne 0 -or [uint32]$Receipt.currentProcessId -eq 0 -or
        [string]$Receipt.state -cne 'Running' -or [string]$Receipt.startMode -cne 'Auto') {
        throw 'The SQL recovery start receipt identity or terminal state is invalid.'
    }
}

function Test-LocalSqlLoopbackRecoveryTargetObservation {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Observation,[Parameter(Mandatory)][string]$PolicySha256)
    return Test-LocalSqlLoopbackRuntimeObservation -PolicySha256 $PolicySha256 `
        -SqlService $Observation.sqlService -Protocol $Observation.protocol `
        -IpEntries @($Observation.ipEntries) -Listeners @($Observation.listeners)
}

function Invoke-LocalSqlLoopbackRecoveryCore {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('Preflight','Execute')][string]$Mode,
        [Parameter(Mandatory)][string]$PolicyPath,
        [Parameter(Mandatory)][scriptblock]$ReadPolicy,
        [Parameter(Mandatory)][Collections.IDictionary]$ConfigurationApi,
        [Parameter(Mandatory)][scriptblock]$JournalReader,
        [Parameter(Mandatory)][scriptblock]$ControlApiFactory,
        [Parameter(Mandatory)][scriptblock]$RollbackInvoker,
        [Parameter(Mandatory)][string]$ApprovalId,
        [AllowEmptyString()][string]$ExpectedJournalSha256='',
        [AllowEmptyString()][string]$ExecutionAcknowledgement=''
    )

    $result=[ordered]@{
        schema='coding-agent-local-sql-loopback-recovery-entry/v2'
        status='recovery-entry-failed-stopped-no-fallback'
        state='failed-stopped-no-fallback'
        mode=$Mode.ToLowerInvariant()
        approvalId=$ApprovalId
        policySha256=$null
        journalVerified=$false
        journalPath=$null
        journalSha256=$null
        snapshotSha256=$null
        baselineObservationSha256=$null
        currentObservationSha256=$null
        currentObservationCanonical=$false
        initialServiceState=$null
        initialServiceProcessId=$null
        targetRuntimeExact=$false
        recoveryRequired=$false
        rollbackResult=$null
        restartReceipt=$null
        startReceipt=$null
        controlApiConstructed=$false
        mutationBoundaryCrossed=$false
        blockers=@()
        manualRecoveryRequired=$false
        mutation='none'
        wmiMutation='none'
        registryWrite='none'
        serviceRestart='none'
        serviceStart='none'
        sqlQuery='none'
        certificateOrStoreAccess='none'
        crmDataAccess='none'
        fallbackAttempted=$false
        journalRetained=$true
        liveProductionAcceptance='pending'
    }

    try {
        Assert-LocalSqlLoopbackRecoveryEntryApi -ReadPolicy $ReadPolicy -ConfigurationApi $ConfigurationApi `
            -JournalReader $JournalReader -ControlApiFactory $ControlApiFactory -RollbackInvoker $RollbackInvoker
        $canonicalApprovalId=ConvertTo-LocalSqlLoopbackRecoveryApprovalId -ApprovalId $ApprovalId
        $result.approvalId=$canonicalApprovalId

        $policy=& $ReadPolicy $PolicyPath
        $policyHash=[string]$policy.sha256
        if ($policyHash -cne $script:LocalSqlLoopbackRecoveryPolicySha256) { throw 'The local SQL host-relay policy hash does not match the recovery entry contract.' }
        $result.policySha256=$policyHash

        if ($Mode -ceq 'Execute') {
            if ($ExecutionAcknowledgement -cne $script:LocalSqlLoopbackRecoveryExecutionAcknowledgement) { throw 'The shared MSSQLSERVER recovery acknowledgement is missing or invalid.' }
            if ($ExpectedJournalSha256 -cnotmatch '^[0-9a-fA-F]{64}$') { throw 'Execute requires the exact recovery journal SHA-256 digest.' }
        }

        $journal=& $JournalReader $canonicalApprovalId $ExpectedJournalSha256
        $record=Assert-LocalSqlLoopbackRecoveryJournalReadReceipt -Receipt $journal -ApprovalId $canonicalApprovalId -ExpectedJournalSha256 $ExpectedJournalSha256
        if ([string]$record.policySha256 -cne $policyHash) { throw 'The recovery journal policy digest does not match the current reviewed policy.' }
        $result.journalVerified=$true;$result.journalPath=[string]$journal.path;$result.journalSha256=[string]$journal.sha256
        $result.snapshotSha256=[string]$record.snapshotSha256;$result.baselineObservationSha256=[string]$record.baselineObservationSha256

        $observation=& $ConfigurationApi.ReadObservation
        $initialService=ConvertTo-LocalSqlLoopbackRecoveryServiceObservation -Observation $observation
        $result.initialServiceState=[string]$initialService.state
        $result.initialServiceProcessId=[uint32]$initialService.processId
        try {
            $canonical=ConvertTo-LocalSqlLoopbackTransitionObservation -Observation $observation
            $result.currentObservationCanonical=$true
            $result.currentObservationSha256=[string]$canonical.digest
        }
        catch {
            $result.currentObservationCanonical=$false
        }
        if ([string]$initialService.state -ceq 'Running') {
            $runtime=Test-LocalSqlLoopbackRecoveryTargetObservation -Observation $observation -PolicySha256 $policyHash
            $result.targetRuntimeExact=([string]$runtime.state -ceq 'exact' -and @($runtime.blockers).Count -eq 0)
        }

        if ($result.currentObservationCanonical -and [string]$result.currentObservationSha256 -ceq [string]$result.baselineObservationSha256) {
            $result.status=$(if($Mode-ceq'Execute'){'recovery-not-required-baseline-already-restored'}else{'read-only-recovery-preflight-complete'})
            $result.state='baseline-restored';return [pscustomobject]$result
        }
        if ($result.targetRuntimeExact) {
            $result.status=$(if($Mode-ceq'Execute'){'recovery-not-required-transition-target-exact'}else{'read-only-recovery-preflight-complete'})
            $result.state='transition-target-exact';return [pscustomobject]$result
        }

        $result.recoveryRequired=$true
        $result.state='recovery-required'
        $result.blockers=@('recovery-required')
        if ($Mode -ceq 'Preflight') { $result.status='read-only-recovery-preflight-complete';return [pscustomobject]$result }

        Assert-LocalSqlLoopbackRollbackApi -Api $ConfigurationApi
        $controlApi=& $ControlApiFactory
        if ($controlApi -isnot [Collections.IDictionary]) { throw 'The SQL recovery service-control factory did not return an API dictionary.' }
        Assert-LocalSqlLoopbackRecoveryControlApi -ControlApi $controlApi
        $result.controlApiConstructed=$true

        $result.mutationBoundaryCrossed=$true
        $rollback=& $RollbackInvoker $record.preChangeSnapshot $record.snapshotSha256 $policyHash $ConfigurationApi
        $result.rollbackResult=$rollback
        Assert-LocalSqlLoopbackRollbackExactMembers -Value $rollback -Expected @(
            'schema','status','state','policySha256','expectedSnapshotSha256','actualSnapshotSha256','preflightObservationSha256','readbackObservationSha256',
            'blockers','executedSteps','mutationsAttempted','mutationsCompleted','mutation','wmiMutation','registryWrite','serviceRestart','sqlQuery',
            'certificateOrStoreAccess','crmDataAccess','fallbackAttempted','restartRequired','readyForSeparatelyApprovedRestart','liveProductionAcceptance'
        ) -Context 'recovery rollback result'
        $rollbackState=[string]$rollback.state
        $rollbackCount=[int]$rollback.mutationsCompleted
        if ([string]$rollback.schema -cne 'coding-agent-local-sql-loopback-rollback-result/v1' -or
            [string]$rollback.status -cne 'rollback-complete-stopped-before-restart' -or
            $rollbackState -notin @('already-exact','snapshot-restored-awaiting-separately-approved-restart') -or
            [string]$rollback.policySha256 -cne $policyHash -or [string]$rollback.expectedSnapshotSha256 -cne [string]$record.snapshotSha256 -or
            [string]$rollback.actualSnapshotSha256 -cne [string]$record.snapshotSha256 -or [string]$rollback.readbackObservationSha256 -cne [string]$record.snapshotSha256 -or
            [int]$rollback.mutationsAttempted -lt $rollbackCount -or $rollbackCount -lt 0 -or @($rollback.blockers).Count -ne 0 -or
            [string]$rollback.registryWrite -cne 'none' -or [string]$rollback.serviceRestart -cne 'none' -or
            [string]$rollback.sqlQuery -cne 'none' -or [string]$rollback.certificateOrStoreAccess -cne 'none' -or
            [string]$rollback.crmDataAccess -cne 'none' -or [bool]$rollback.fallbackAttempted -or
            [string]$rollback.liveProductionAcceptance -cne 'pending' -or
            ($rollbackState -ceq 'already-exact' -and ($rollbackCount -ne 0 -or [bool]$rollback.restartRequired -or [bool]$rollback.readyForSeparatelyApprovedRestart)) -or
            ($rollbackState -ceq 'snapshot-restored-awaiting-separately-approved-restart' -and ($rollbackCount -lt 1 -or -not [bool]$rollback.restartRequired -or -not [bool]$rollback.readyForSeparatelyApprovedRestart))) {
            throw 'The snapshot rollback result violated the recovery entry boundary.'
        }
        $result.mutation=[string]$rollback.mutation;$result.wmiMutation=[string]$rollback.wmiMutation

        [uint32]$expectedRecoveredProcessId=0
        if ([string]$initialService.state -ceq 'Stopped') {
            $start=& $controlApi.StartSqlService 1
            Assert-LocalSqlLoopbackRecoveryStartReceipt -Receipt $start
            $expectedRecoveredProcessId=[uint32]$start.currentProcessId
            $result.startReceipt=$start;$result.serviceStart='attempted-via-injected-control-api'
        }
        else {
            $restart=& $controlApi.RestartSqlService 1
            Assert-LocalSqlLoopbackTransitionRestartReceipt -Receipt $restart -ExpectedAttempt 1 `
                -ExpectedPreviousProcessId ([Nullable[uint32]]([uint32]$initialService.processId))
            $expectedRecoveredProcessId=[uint32]$restart.currentProcessId
            $result.restartReceipt=$restart;$result.serviceRestart='attempted-via-injected-control-api'
        }

        $recovered=ConvertTo-LocalSqlLoopbackTransitionObservation -Observation (& $ConfigurationApi.ReadObservation)
        $result.currentObservationCanonical=$true;$result.currentObservationSha256=[string]$recovered.digest
        if ([uint32]$recovered.serviceProcessId -ne $expectedRecoveredProcessId) { throw 'The recovered SQL service process identity does not match the control receipt.' }
        if ([string]$recovered.digest -cne [string]$record.baselineObservationSha256) { throw 'The recovered SQL observation is not baseline-equivalent.' }

        $result.status='recovery-complete-baseline-verified';$result.state='baseline-restored';$result.recoveryRequired=$false;$result.blockers=@();$result.manualRecoveryRequired=$false
        return [pscustomobject]$result
    }
    catch {
        $result.blockers=@($result.blockers+'recovery-entry-contract-or-execution-error'|Sort-Object -Unique)
        if ($Mode -ceq 'Execute' -and $result.mutationBoundaryCrossed) { $result.manualRecoveryRequired=$true }
        $result.errorType=$_.Exception.GetType().FullName;$result.errorId=$_.FullyQualifiedErrorId;$result.errorMessage=$_.Exception.Message
        return [pscustomobject]$result
    }
}

function Invoke-LocalSqlLoopbackRecovery {
    [CmdletBinding(DefaultParameterSetName='Preflight')]
    param(
        [Parameter(ParameterSetName='Preflight')][switch]$Preflight,
        [Parameter(Mandatory,ParameterSetName='Execute')][switch]$Execute,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$')][string]$ApprovalId,
        [Parameter(Mandatory,ParameterSetName='Execute')][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedJournalSha256,
        [Parameter(Mandatory,ParameterSetName='Execute')][ValidateSet('APPROVE-SHARED-MSSQLSERVER-LOOPBACK-RECOVERY')][string]$ExecutionAcknowledgement,
        [string]$PolicyPath=(Join-Path $PSScriptRoot '..\..\deploy\local-sql-host-relay-policy.json')
    )
    $mode=$(if($Execute){'Execute'}else{'Preflight'})
    $policyApi=New-LocalSqlLoopbackConfigurationObservationApi
    $configurationApi=New-LocalSqlLoopbackWmiProvider
    $journalReader={param($ApprovalId,$ExpectedJournalSha256);return Read-LocalSqlLoopbackRecoveryJournal -ApprovalId $ApprovalId -ExpectedJournalSha256 $ExpectedJournalSha256}.GetNewClosure()
    $controlApiFactory={return New-LocalSqlLoopbackServiceControlAdapter}.GetNewClosure()
    $rollbackInvoker={param($Snapshot,$SnapshotSha256,$PolicySha256,$ConfigurationApi);return Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $Snapshot -ExpectedSnapshotSha256 $SnapshotSha256 -PolicySha256 $PolicySha256 -Api $ConfigurationApi}.GetNewClosure()
    return Invoke-LocalSqlLoopbackRecoveryCore -Mode $mode -PolicyPath $PolicyPath -ReadPolicy $policyApi.ReadPolicy `
        -ConfigurationApi $configurationApi -JournalReader $journalReader -ControlApiFactory $controlApiFactory -RollbackInvoker $rollbackInvoker `
        -ApprovalId $ApprovalId -ExpectedJournalSha256 $ExpectedJournalSha256 -ExecutionAcknowledgement $ExecutionAcknowledgement
}
