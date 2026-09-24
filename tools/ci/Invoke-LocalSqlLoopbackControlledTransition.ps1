#Requires -Version 7.0

# Injected-provider transaction coordinator for the fixed local MSSQLSERVER loopback transition.
# This source owns no live WMI or service adapter. A caller must inject both boundaries explicitly.

Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'Invoke-LocalSqlLoopbackConfigurationApply.ps1')
. (Join-Path $PSScriptRoot 'Test-LocalSqlLoopbackRuntimeState.ps1')

function Assert-LocalSqlLoopbackTransitionControlApi {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$ControlApi)

    foreach ($name in @('RestartSqlService','StartSqlService')) {
        if (-not $ControlApi.Contains($name) -or $ControlApi[$name] -isnot [scriptblock]) {
            throw "The injected transition control API is missing $name."
        }
    }
}

function ConvertTo-LocalSqlLoopbackTransitionObservation {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Observation)

    $owned = ConvertTo-LocalSqlLoopbackApplyObservation -Observation $Observation
    $listeners = @($owned.listeners | Sort-Object -Property localAddress,localPort | ForEach-Object {
        [ordered]@{
            localAddress=[string]$_.localAddress
            localPort=[uint16]$_.localPort
            ownedBySqlService=([uint32]$_.owningProcess -eq [uint32]$owned.sqlService.processId)
        }
    })
    $value = [ordered]@{
        configuration=$owned.snapshot
        service=[ordered]@{
            name=[string]$owned.sqlService.name
            state=[string]$owned.sqlService.state
            startMode=[string]$owned.sqlService.startMode
        }
        listeners=$listeners
    }
    $json = $value | ConvertTo-Json -Depth 30 -Compress
    $digest = [Convert]::ToHexString(
        [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($json))
    ).ToLowerInvariant()
    return [pscustomobject]@{
        value=$value
        digest=$digest
        configurationSha256=(Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $owned.snapshot)
        serviceProcessId=[uint32]$owned.sqlService.processId
    }
}

function Assert-LocalSqlLoopbackTransitionRestartReceipt {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Receipt,
        [Parameter(Mandatory)][ValidateRange(1,2)][int]$ExpectedAttempt,
        [Nullable[uint32]]$ExpectedPreviousProcessId
    )

    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Receipt -Expected @(
        'schema','status','serviceName','attempt','previousProcessId','currentProcessId','state','startMode'
    ) -Context 'SQL restart receipt'
    if ([string]$Receipt.schema -cne 'coding-agent-local-sql-service-restart-receipt/v1' -or
        [string]$Receipt.status -cne 'restart-complete' -or
        [string]$Receipt.serviceName -cne 'MSSQLSERVER' -or
        [int]$Receipt.attempt -ne $ExpectedAttempt -or
        [string]$Receipt.state -cne 'Running' -or
        [string]$Receipt.startMode -cne 'Auto') {
        throw 'The SQL restart receipt identity or terminal state is invalid.'
    }
    $previous = [uint32]$Receipt.previousProcessId
    $current = [uint32]$Receipt.currentProcessId
    if ($previous -eq 0 -or $current -eq 0 -or $previous -eq $current) {
        throw 'The SQL restart receipt does not prove a bounded process replacement.'
    }
    if ($null -ne $ExpectedPreviousProcessId -and $previous -ne [uint32]$ExpectedPreviousProcessId) {
        throw 'The SQL recovery restart did not continue from the admitted primary process identity.'
    }
}

function ConvertTo-LocalSqlLoopbackTransitionServiceObservation {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Observation)

    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Observation -Expected @(
        'sqlService','protocol','ipEntries','listeners'
    ) -Context 'transition service observation'
    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Observation.sqlService -Expected @(
        'name','state','startMode','processId'
    ) -Context 'transition service observation.sqlService'

    $name = [string]$Observation.sqlService.name
    $state = [string]$Observation.sqlService.state
    $startMode = [string]$Observation.sqlService.startMode
    $processId = [uint32]$Observation.sqlService.processId
    if ($name -cne 'MSSQLSERVER' -or $startMode -cne 'Auto' -or $state -cnotin @('Running','Stopped') -or
        ($state -ceq 'Running' -and $processId -eq 0) -or
        ($state -ceq 'Stopped' -and $processId -ne 0)) {
        throw 'The transition service observation is outside the exact Running/Stopped MSSQLSERVER contract.'
    }
    $configuration = ConvertTo-LocalSqlLoopbackRollbackObservationSnapshot -Observation ([pscustomobject]@{
        protocol=$Observation.protocol
        ipEntries=@($Observation.ipEntries)
    })
    return [pscustomobject]@{
        state=$state
        processId=$processId
        configurationSha256=(Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $configuration)
    }
}

function Assert-LocalSqlLoopbackTransitionStartReceipt {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Receipt)

    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Receipt -Expected @(
        'schema','status','serviceName','attempt','previousState','previousProcessId','currentProcessId','state','startMode'
    ) -Context 'SQL recovery start receipt'
    if ([string]$Receipt.schema -cne 'coding-agent-local-sql-service-start-receipt/v1' -or
        [string]$Receipt.status -cne 'start-complete' -or
        [string]$Receipt.serviceName -cne 'MSSQLSERVER' -or
        [int]$Receipt.attempt -ne 1 -or
        [string]$Receipt.previousState -cne 'Stopped' -or
        [uint32]$Receipt.previousProcessId -ne 0 -or
        [uint32]$Receipt.currentProcessId -eq 0 -or
        [string]$Receipt.state -cne 'Running' -or
        [string]$Receipt.startMode -cne 'Auto') {
        throw 'The SQL recovery start receipt identity or terminal state is invalid.'
    }
}

function Invoke-LocalSqlLoopbackControlledTransition {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Plan,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSnapshotSha256,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$PolicySha256,
        [Parameter(Mandatory)][Collections.IDictionary]$ConfigurationApi,
        [Parameter(Mandatory)][Collections.IDictionary]$ControlApi
    )

    $expectedDigest = $ExpectedSnapshotSha256.ToLowerInvariant()
    $result = [ordered]@{
        schema='coding-agent-local-sql-loopback-controlled-transition/v2'
        status='transition-failed-stopped-no-fallback'
        state='failed-stopped-no-fallback'
        phase='preflight'
        policySha256=$PolicySha256.ToLowerInvariant()
        preChangeSnapshotSha256=$expectedDigest
        baselineObservationSha256=$null
        applyResult=$null
        primaryRestartReceipt=$null
        runtimeVerification=$null
        rollbackResult=$null
        recoveryRestartReceipt=$null
        recoveryStartReceipt=$null
        recoveryControlObservationState=$null
        recoveryControlObservationProcessId=$null
        recoveryControlConfigurationSha256=$null
        recoveryObservationSha256=$null
        blockers=@()
        restartAttempts=0
        startAttempts=0
        rollbackAttempted=$false
        recoveryRestartAttempted=$false
        recoveryStartAttempted=$false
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
        liveProductionAcceptance='pending'
    }

    $baseline = $null
    try {
        if ($PolicySha256.ToLowerInvariant() -cne $script:LocalSqlLoopbackApplyPolicySha256 -or
            $PolicySha256.ToLowerInvariant() -cne $script:LocalSqlLoopbackRuntimePolicySha256) {
            throw 'The local SQL host-relay policy hash does not match every controlled-transition component.'
        }
        Assert-LocalSqlLoopbackApplyApi -Api $ConfigurationApi
        Assert-LocalSqlLoopbackTransitionControlApi -ControlApi $ControlApi
        $baseline = ConvertTo-LocalSqlLoopbackTransitionObservation -Observation (& $ConfigurationApi.ReadObservation)
        $result.baselineObservationSha256 = [string]$baseline.digest
        if ([string]$baseline.configurationSha256 -cne $expectedDigest) {
            throw 'The controlled-transition baseline drifted from the owned pre-change snapshot.'
        }

        $result.phase = 'apply'
        $apply = Invoke-LocalSqlLoopbackConfigurationApply -Plan $Plan -ExpectedSnapshotSha256 $expectedDigest -PolicySha256 $PolicySha256 -Api $ConfigurationApi
        $result.applyResult = $apply
        $result.mutation = [string]$apply.mutation
        $result.wmiMutation = [string]$apply.wmiMutation
        if ([string]$apply.status -cne 'apply-complete-stopped-before-restart' -or
            [string]$apply.state -cne 'staged-awaiting-separately-approved-restart' -or
            -not [bool]$apply.restartRequired -or
            -not [bool]$apply.readyForSeparatelyApprovedRestart) {
            $result.blockers += 'configuration-apply-not-admitted'
            if ([int]$apply.mutationsAttempted -gt 0 -and [bool]$apply.rollbackSnapshotOwned) {
                $result.phase = 'apply-failure-rollback'
                $result.rollbackAttempted = $true
                $rollback = Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $Plan.preChangeSnapshot -ExpectedSnapshotSha256 $expectedDigest -PolicySha256 $PolicySha256 -Api $ConfigurationApi
                $result.rollbackResult = $rollback
                if ([string]$rollback.status -ceq 'rollback-complete-stopped-before-restart' -and
                    [string]$rollback.readbackObservationSha256 -ceq $expectedDigest) {
                    $recovered = ConvertTo-LocalSqlLoopbackTransitionObservation -Observation (& $ConfigurationApi.ReadObservation)
                    $result.recoveryObservationSha256 = [string]$recovered.digest
                    if ([string]$recovered.digest -ceq [string]$baseline.digest) {
                        $result.status = 'transition-failed-configuration-restored-before-restart'
                        $result.state = 'apply-failed-baseline-restored-no-restart'
                        $result.phase = 'complete'
                        return [pscustomobject]$result
                    }
                    $result.blockers += 'pre-restart-recovery-observation-mismatch'
                }
                else {
                    $result.blockers += 'pre-restart-rollback-failed'
                }
            }
            $result.manualRecoveryRequired = [int]$apply.mutationsAttempted -gt 0
            $result.blockers = @($result.blockers | Sort-Object -Unique)
            return [pscustomobject]$result
        }

        $result.phase = 'primary-restart'
        $result.restartAttempts = 1
        $result.serviceRestart = 'attempted-via-injected-control-api'
        $primaryRestartValid = $false
        try {
            $primary = & $ControlApi.RestartSqlService ([int]1)
            $result.primaryRestartReceipt = $primary
            Assert-LocalSqlLoopbackTransitionRestartReceipt -Receipt $primary -ExpectedAttempt 1 -ExpectedPreviousProcessId ([Nullable[uint32]]([uint32]$baseline.serviceProcessId))
            $primaryRestartValid = $true
        }
        catch {
            $result.blockers += 'primary-restart-or-receipt-failed'
        }

        $result.phase = 'runtime-verification'
        $runtimePassed = $false
        $primaryProcessIdentityBound = $false
        try {
            $runtimeObservation = & $ConfigurationApi.ReadObservation
            $primaryService = ConvertTo-LocalSqlLoopbackTransitionServiceObservation -Observation $runtimeObservation
            if ([string]$primaryService.state -ceq 'Stopped') {
                $result.blockers += 'primary-service-stopped-after-control'
            }
            else {
                $runtime = Test-LocalSqlLoopbackRuntimeObservation -PolicySha256 $PolicySha256 -SqlService $runtimeObservation.sqlService -Protocol $runtimeObservation.protocol -IpEntries @($runtimeObservation.ipEntries) -Listeners @($runtimeObservation.listeners)
                $runtimeCanonical = ConvertTo-LocalSqlLoopbackTransitionObservation -Observation $runtimeObservation
                $result.runtimeVerification = $runtime
                $runtimePassed = [string]$runtime.status -ceq 'read-only-runtime-verification-passed' -and
                    [string]$runtime.state -ceq 'exact'
                if (-not $runtimePassed) { $result.blockers += 'post-restart-runtime-verification-failed' }
                if ($primaryRestartValid) {
                    $primaryProcessIdentityBound = [uint32]$runtimeCanonical.serviceProcessId -eq [uint32]$primary.currentProcessId
                    if (-not $primaryProcessIdentityBound) { $result.blockers += 'primary-restart-observation-identity-mismatch' }
                }
            }
        }
        catch {
            $result.blockers += 'post-restart-runtime-observation-failed'
        }

        if ($primaryRestartValid -and $runtimePassed -and $primaryProcessIdentityBound) {
            $result.status = 'transition-complete-runtime-verified'
            $result.state = 'exact'
            $result.phase = 'complete'
            $result.blockers = @()
            return [pscustomobject]$result
        }

        $result.phase = 'recovery-rollback'
        $result.rollbackAttempted = $true
        $rollback = Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $Plan.preChangeSnapshot -ExpectedSnapshotSha256 $expectedDigest -PolicySha256 $PolicySha256 -Api $ConfigurationApi
        $result.rollbackResult = $rollback
        if ([string]$rollback.status -cne 'rollback-complete-stopped-before-restart' -or
            [string]$rollback.readbackObservationSha256 -cne $expectedDigest) {
            $result.blockers += 'recovery-rollback-failed'
            $result.manualRecoveryRequired = $true
            $result.blockers = @($result.blockers | Sort-Object -Unique)
            return [pscustomobject]$result
        }

        $result.phase = 'recovery-control-observation'
        try {
            $recoveryControlObservation = & $ConfigurationApi.ReadObservation
            $recoveryService = ConvertTo-LocalSqlLoopbackTransitionServiceObservation -Observation $recoveryControlObservation
            $result.recoveryControlObservationState = [string]$recoveryService.state
            $result.recoveryControlObservationProcessId = [uint32]$recoveryService.processId
            $result.recoveryControlConfigurationSha256 = [string]$recoveryService.configurationSha256
            if ([string]$recoveryService.configurationSha256 -cne $expectedDigest) {
                $result.blockers += 'recovery-control-configuration-drift'
                throw 'The rollback configuration drifted before the recovery service-control action.'
            }
        }
        catch {
            $result.blockers += 'recovery-control-observation-failed'
            $result.manualRecoveryRequired = $true
            $result.blockers = @($result.blockers | Sort-Object -Unique)
            return [pscustomobject]$result
        }

        [uint32]$expectedRecoveredProcessId = 0
        [string]$recoveryIdentityBlocker = ''
        try {
            if ([string]$recoveryService.state -ceq 'Stopped') {
                $result.phase = 'recovery-start'
                $result.recoveryStartAttempted = $true
                $result.startAttempts = 1
                $result.serviceStart = 'attempted-via-injected-control-api'
                $recovery = & $ControlApi.StartSqlService ([int]1)
                $result.recoveryStartReceipt = $recovery
                Assert-LocalSqlLoopbackTransitionStartReceipt -Receipt $recovery
                $expectedRecoveredProcessId = [uint32]$recovery.currentProcessId
                $recoveryIdentityBlocker = 'recovery-start-observation-identity-mismatch'
            }
            else {
                $result.phase = 'recovery-restart'
                $result.recoveryRestartAttempted = $true
                $result.restartAttempts = 2
                $recovery = & $ControlApi.RestartSqlService ([int]2)
                $result.recoveryRestartReceipt = $recovery
                Assert-LocalSqlLoopbackTransitionRestartReceipt -Receipt $recovery -ExpectedAttempt 2 `
                    -ExpectedPreviousProcessId ([Nullable[uint32]]([uint32]$recoveryService.processId))
                $expectedRecoveredProcessId = [uint32]$recovery.currentProcessId
                $recoveryIdentityBlocker = 'recovery-restart-observation-identity-mismatch'
            }
        }
        catch {
            $result.blockers += $(if ([string]$recoveryService.state -ceq 'Stopped') {'recovery-start-or-receipt-failed'} else {'recovery-restart-or-receipt-failed'})
            $result.manualRecoveryRequired = $true
            $result.blockers = @($result.blockers | Sort-Object -Unique)
            return [pscustomobject]$result
        }

        $result.phase = 'recovery-verification'
        try {
            $recovered = ConvertTo-LocalSqlLoopbackTransitionObservation -Observation (& $ConfigurationApi.ReadObservation)
            $result.recoveryObservationSha256 = [string]$recovered.digest
            if ([uint32]$recovered.serviceProcessId -ne $expectedRecoveredProcessId) {
                $result.blockers += $recoveryIdentityBlocker
                throw 'The recovered SQL service process identity does not match the recovery control receipt.'
            }
            if ([string]$recovered.digest -cne [string]$baseline.digest -or
                [string]$recovered.configurationSha256 -cne $expectedDigest) {
                throw 'The recovered SQL observation is not baseline-equivalent.'
            }
        }
        catch {
            $result.blockers += 'recovery-verification-failed'
            $result.manualRecoveryRequired = $true
            $result.blockers = @($result.blockers | Sort-Object -Unique)
            return [pscustomobject]$result
        }

        $result.status = 'transition-failed-rolled-back-and-recovered'
        $result.state = 'baseline-restored-after-failed-transition'
        $result.phase = 'complete'
        $result.blockers = @($result.blockers | Sort-Object -Unique)
        return [pscustomobject]$result
    }
    catch {
        $result.blockers = @($result.blockers + 'transition-contract-or-execution-error' | Sort-Object -Unique)
        $result.manualRecoveryRequired = $result.restartAttempts -gt 0 -or $result.startAttempts -gt 0 -or
            ($null -ne $result.applyResult -and [int]$result.applyResult.mutationsAttempted -gt 0)
        $result.errorType = $_.Exception.GetType().FullName
        $result.errorId = $_.FullyQualifiedErrorId
        $result.errorMessage = $_.Exception.Message
        return [pscustomobject]$result
    }
}