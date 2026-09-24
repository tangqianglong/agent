#Requires -Version 7.0

# Injected-provider transaction coordinator for the fixed local MSSQLSERVER loopback transition.
# This source owns no live WMI or service adapter. A caller must inject both boundaries explicitly.

Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'Invoke-LocalSqlLoopbackConfigurationApply.ps1')
. (Join-Path $PSScriptRoot 'Test-LocalSqlLoopbackRuntimeState.ps1')

function Assert-LocalSqlLoopbackTransitionControlApi {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$ControlApi)

    if (-not $ControlApi.Contains('RestartSqlService') -or
        $ControlApi.RestartSqlService -isnot [scriptblock]) {
        throw 'The injected transition control API is missing RestartSqlService.'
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
        schema='coding-agent-local-sql-loopback-controlled-transition/v1'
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
        recoveryObservationSha256=$null
        blockers=@()
        restartAttempts=0
        rollbackAttempted=$false
        recoveryRestartAttempted=$false
        manualRecoveryRequired=$false
        mutation='none'
        wmiMutation='none'
        registryWrite='none'
        serviceRestart='none'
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
        [Nullable[uint32]]$primaryObservedProcessId = $null
        try {
            $runtimeObservation = & $ConfigurationApi.ReadObservation
            $runtime = Test-LocalSqlLoopbackRuntimeObservation -PolicySha256 $PolicySha256 -SqlService $runtimeObservation.sqlService -Protocol $runtimeObservation.protocol -IpEntries @($runtimeObservation.ipEntries) -Listeners @($runtimeObservation.listeners)
            $runtimeCanonical = ConvertTo-LocalSqlLoopbackTransitionObservation -Observation $runtimeObservation
            $primaryObservedProcessId = [Nullable[uint32]]([uint32]$runtimeCanonical.serviceProcessId)
            $result.runtimeVerification = $runtime
            $runtimePassed = [string]$runtime.status -ceq 'read-only-runtime-verification-passed' -and
                [string]$runtime.state -ceq 'exact'
            if (-not $runtimePassed) { $result.blockers += 'post-restart-runtime-verification-failed' }
            if ($primaryRestartValid) {
                $primaryProcessIdentityBound = [uint32]$runtimeCanonical.serviceProcessId -eq [uint32]$primary.currentProcessId
                if (-not $primaryProcessIdentityBound) { $result.blockers += 'primary-restart-observation-identity-mismatch' }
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

        $result.phase = 'recovery-restart'
        $result.recoveryRestartAttempted = $true
        $result.restartAttempts = 2
        try {
            $recovery = & $ControlApi.RestartSqlService ([int]2)
            $result.recoveryRestartReceipt = $recovery
            $expectedPrevious = if ($null -ne $primaryObservedProcessId) {
                [Nullable[uint32]]([uint32]$primaryObservedProcessId)
            }
            elseif ($primaryRestartValid) {
                [Nullable[uint32]]([uint32]$result.primaryRestartReceipt.currentProcessId)
            }
            else { $null }
            Assert-LocalSqlLoopbackTransitionRestartReceipt -Receipt $recovery -ExpectedAttempt 2 -ExpectedPreviousProcessId $expectedPrevious
        }
        catch {
            $result.blockers += 'recovery-restart-or-receipt-failed'
            $result.manualRecoveryRequired = $true
            $result.blockers = @($result.blockers | Sort-Object -Unique)
            return [pscustomobject]$result
        }

        $result.phase = 'recovery-verification'
        try {
            $recovered = ConvertTo-LocalSqlLoopbackTransitionObservation -Observation (& $ConfigurationApi.ReadObservation)
            $result.recoveryObservationSha256 = [string]$recovered.digest
            if ([uint32]$recovered.serviceProcessId -ne [uint32]$recovery.currentProcessId) {
                $result.blockers += 'recovery-restart-observation-identity-mismatch'
                throw 'The recovered SQL service process identity does not match the recovery restart receipt.'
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
        $result.manualRecoveryRequired = $result.restartAttempts -gt 0 -or
            ($null -ne $result.applyResult -and [int]$result.applyResult.mutationsAttempted -gt 0)
        $result.errorType = $_.Exception.GetType().FullName
        $result.errorId = $_.FullyQualifiedErrorId
        $result.errorMessage = $_.Exception.Message
        return [pscustomobject]$result
    }
}