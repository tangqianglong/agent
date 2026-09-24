#Requires -Version 7.0

# Hash-bound public entrypoint for the fixed local MSSQLSERVER loopback transition.
# The default parameter set is read-only preflight. Execution requires an explicit switch,
# exact plan and snapshot digests, a change-approval identifier, and a fixed acknowledgement.
# Dot-sourcing and constructing every default adapter are inert; no host access occurs until
# this entrypoint is invoked, and service control is not constructed during preflight.

Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'Get-LocalSqlLoopbackConfigurationPlan.ps1')
. (Join-Path $PSScriptRoot 'New-LocalSqlLoopbackRecoveryJournal.ps1')
. (Join-Path $PSScriptRoot 'New-LocalSqlLoopbackTransitionLease.ps1')
. (Join-Path $PSScriptRoot 'New-LocalSqlLoopbackWmiProvider.ps1')
. (Join-Path $PSScriptRoot 'New-LocalSqlLoopbackServiceControlAdapter.ps1')
. (Join-Path $PSScriptRoot 'Invoke-LocalSqlLoopbackControlledTransition.ps1')

$script:LocalSqlLoopbackLivePolicySha256 = '063b474839629b83422b545296212c26a122e5fbafdb3607f2363c8ba3c50727'
$script:LocalSqlLoopbackExecutionAcknowledgement = 'APPROVE-SHARED-MSSQLSERVER-LOOPBACK-TRANSITION'

function Get-LocalSqlLoopbackLivePlanDigest {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Plan)

    $json = $Plan | ConvertTo-Json -Depth 40 -Compress
    return [Convert]::ToHexString(
        [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($json))
    ).ToLowerInvariant()
}

function Assert-LocalSqlLoopbackLiveEntryApi {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][scriptblock]$ReadPolicy,
        [Parameter(Mandatory)][Collections.IDictionary]$ConfigurationApi,
        [Parameter(Mandatory)][scriptblock]$RecoveryJournalWriter,
        [Parameter(Mandatory)][scriptblock]$ControlApiFactory,
        [Parameter(Mandatory)][scriptblock]$TransitionInvoker,
        [Parameter(Mandatory)][Collections.IDictionary]$TransitionLeaseApi
    )

    if (-not $ConfigurationApi.Contains('ReadObservation') -or
        $ConfigurationApi.ReadObservation -isnot [scriptblock]) {
        throw 'The live SQL entry configuration API is missing ReadObservation.'
    }
    if ($RecoveryJournalWriter -isnot [scriptblock]) {
        throw 'The live SQL entry recovery journal writer is invalid.'
    }
    Assert-LocalSqlLoopbackTransitionLeaseApi -Api $TransitionLeaseApi
}

function Get-LocalSqlLoopbackLiveRequiredMember {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Value,[Parameter(Mandatory)][string]$Name,[Parameter(Mandatory)][string]$Context)

    $property = $Value.PSObject.Properties[$Name]
    if ($null -eq $property) { throw "$Context is missing the required member $Name." }
    return $property.Value
}

function Invoke-LocalSqlLoopbackLiveTransitionCore {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('Preflight','Execute')][string]$Mode,
        [Parameter(Mandatory)][string]$PolicyPath,
        [Parameter(Mandatory)][scriptblock]$ReadPolicy,
        [Parameter(Mandatory)][Collections.IDictionary]$ConfigurationApi,
        [Parameter(Mandatory)][scriptblock]$RecoveryJournalWriter,
        [Parameter(Mandatory)][scriptblock]$ControlApiFactory,
        [Parameter(Mandatory)][scriptblock]$TransitionInvoker,
        [Parameter(Mandatory)][Collections.IDictionary]$TransitionLeaseApi,
        [AllowEmptyString()][string]$ExpectedPlanSha256 = '',
        [AllowEmptyString()][string]$ExpectedSnapshotSha256 = '',
        [AllowEmptyString()][string]$ApprovalId = '',
        [AllowEmptyString()][string]$ExecutionAcknowledgement = ''
    )

    $result = [ordered]@{
        schema='coding-agent-local-sql-loopback-live-transition-entry/v2'
        status='entry-failed-stopped-no-fallback'
        state='failed-stopped-no-fallback'
        mode=$Mode.ToLowerInvariant()
        policySha256=$null
        planSha256=$null
        snapshotSha256=$null
        baselineObservationSha256=$null
        approvalId=$(if ($Mode -ceq 'Execute') {$ApprovalId} else {$null})
        plan=$null
        transitionResult=$null
        recoveryJournalPrepared=$false
        recoveryJournalPath=$null
        recoveryJournalSha256=$null
        recoveryJournalLength=$null
        controlApiConstructed=$false
        transitionLeaseIdentity=$script:LocalSqlLoopbackTransitionLeaseIdentity
        transitionLeaseName=$script:LocalSqlLoopbackTransitionLeaseName
        transitionLeaseAcquired=$false
        transitionLeaseReleased=$false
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
        liveProductionAcceptance='pending'
    }

    $leaseReceipt = $null
    try {
        Assert-LocalSqlLoopbackLiveEntryApi -ReadPolicy $ReadPolicy -ConfigurationApi $ConfigurationApi `
            -RecoveryJournalWriter $RecoveryJournalWriter -ControlApiFactory $ControlApiFactory -TransitionInvoker $TransitionInvoker `
            -TransitionLeaseApi $TransitionLeaseApi

        if ($Mode -ceq 'Execute') {
            if ($ExecutionAcknowledgement -cne $script:LocalSqlLoopbackExecutionAcknowledgement) {
                throw 'The shared MSSQLSERVER execution acknowledgement is missing or invalid.'
            }
            if ($ApprovalId -cnotmatch '^[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$') {
                throw 'The shared MSSQLSERVER change approval identifier is not an exact GUID.'
            }
            if ($ExpectedPlanSha256 -cnotmatch '^[0-9a-fA-F]{64}$' -or
                $ExpectedSnapshotSha256 -cnotmatch '^[0-9a-fA-F]{64}$') {
                throw 'Execute requires exact 64-hex plan and snapshot digests.'
            }
            try {
                $leaseReceipt = & $TransitionLeaseApi.Acquire $ApprovalId
                Assert-LocalSqlLoopbackTransitionLeaseReceipt -Receipt $leaseReceipt -ApprovalId $ApprovalId
            }
            catch {
                $result.blockers = @($result.blockers + 'transition-lease-acquisition-or-receipt-failed' | Sort-Object -Unique)
                throw
            }
            if ([string]$leaseReceipt.status -ceq 'transition-lease-unavailable') {
                $result.blockers = @($result.blockers + 'transition-lease-unavailable' | Sort-Object -Unique)
                throw 'Another approved shared MSSQLSERVER transition currently owns the fixed transition lease.'
            }
            if ([string]$leaseReceipt.status -ceq 'transition-lease-abandoned') {
                $result.blockers = @($result.blockers + 'transition-lease-abandoned' | Sort-Object -Unique)
                $result.manualRecoveryRequired = $true
                throw 'The previous shared MSSQLSERVER transition abandoned its lease; manual recovery is required.'
            }
            $result.transitionLeaseAcquired = $true
        }

        $policy = & $ReadPolicy $PolicyPath
        $policyHash = [string](Get-LocalSqlLoopbackLiveRequiredMember -Value $policy -Name 'sha256' -Context 'SQL policy receipt')
        if ($policyHash -cne $script:LocalSqlLoopbackLivePolicySha256) {
            throw 'The local SQL host-relay policy hash does not match the live entry contract.'
        }
        $result.policySha256 = $policyHash

        $observation = & $ConfigurationApi.ReadObservation
        $plan = Resolve-LocalSqlLoopbackConfigurationPlan -PolicySha256 $policyHash `
            -SqlService $observation.sqlService -Protocol $observation.protocol `
            -IpEntries @($observation.ipEntries) -Listeners @($observation.listeners)
        $result.plan = $plan
        $result.planSha256 = Get-LocalSqlLoopbackLivePlanDigest -Plan $plan
        $result.snapshotSha256 = [string]$plan.preChangeSnapshotSha256
        $result.blockers = @($plan.blockers)
        $result.state = [string]$plan.state
        $baseline = $null
        if (@($plan.blockers).Count -eq 0) {
            $baseline = ConvertTo-LocalSqlLoopbackTransitionObservation -Observation $observation
            $result.baselineObservationSha256 = [string]$baseline.digest
        }

        if ($Mode -ceq 'Preflight') {
            $result.status = 'read-only-entry-preflight-complete'
            return [pscustomobject]$result
        }

        if ($ExpectedPlanSha256.ToLowerInvariant() -cne [string]$result.planSha256) {
            throw 'The recomputed live SQL plan digest does not match the approved digest.'
        }
        if ($ExpectedSnapshotSha256.ToLowerInvariant() -cne [string]$result.snapshotSha256) {
            throw 'The recomputed live SQL snapshot digest does not match the approved digest.'
        }
        if ([string]$plan.status -cne 'read-only-plan-complete' -or
            [string]$plan.state -cne 'change-plan-ready' -or
            -not [bool]$plan.readyForSeparatelyApprovedApply -or
            -not [bool]$plan.restartRequired -or
            @($plan.blockers).Count -ne 0) {
            throw 'The recomputed live SQL plan is not an exact admitted change plan.'
        }

        Assert-LocalSqlLoopbackApplyApi -Api $ConfigurationApi
        $journalReceipt = & $RecoveryJournalWriter $ApprovalId $policyHash $result.planSha256 $result.snapshotSha256 `
            $plan.preChangeSnapshot $result.baselineObservationSha256 $baseline.value
        Assert-LocalSqlLoopbackRecoveryJournalReceipt -Receipt $journalReceipt -ApprovalId $ApprovalId `
            -PolicySha256 $policyHash -PlanSha256 $result.planSha256 -SnapshotSha256 $result.snapshotSha256 `
            -BaselineObservationSha256 $result.baselineObservationSha256
        $result.approvalId = [string]$journalReceipt.approvalId
        $result.recoveryJournalPrepared = $true
        $result.recoveryJournalPath = [string]$journalReceipt.path
        $result.recoveryJournalSha256 = [string]$journalReceipt.sha256
        $result.recoveryJournalLength = [int64]$journalReceipt.length
        $result.baselineObservationSha256 = [string]$journalReceipt.baselineObservationSha256

        $controlApi = & $ControlApiFactory
        if ($controlApi -isnot [Collections.IDictionary]) {
            throw 'The SQL service-control factory did not return an API dictionary.'
        }
        Assert-LocalSqlLoopbackTransitionControlApi -ControlApi $controlApi
        $result.controlApiConstructed = $true

        $transition = & $TransitionInvoker $plan $result.snapshotSha256 $policyHash $ConfigurationApi $controlApi
        $transitionSchema = [string](Get-LocalSqlLoopbackLiveRequiredMember -Value $transition -Name 'schema' -Context 'controlled transition result')
        if ($transitionSchema -cne 'coding-agent-local-sql-loopback-controlled-transition/v2' -or
            [string]$transition.liveProductionAcceptance -cne 'pending' -or
            [string]$transition.registryWrite -cne 'none' -or
            [string]$transition.serviceRestart -cnotin @('none','attempted-via-injected-control-api') -or
            [string]$transition.serviceStart -cnotin @('none','attempted-via-injected-control-api') -or
            [string]$transition.sqlQuery -cne 'none' -or
            [string]$transition.certificateOrStoreAccess -cne 'none' -or
            [string]$transition.crmDataAccess -cne 'none' -or
            [bool]$transition.fallbackAttempted) {
            throw 'The controlled transition result violated the live entry boundary.'
        }

        $result.transitionResult = $transition
        $result.status = [string]$transition.status
        $result.state = [string]$transition.state
        $result.blockers = @($transition.blockers)
        $result.manualRecoveryRequired = [bool]$transition.manualRecoveryRequired
        $result.mutation = [string]$transition.mutation
        $result.wmiMutation = [string]$transition.wmiMutation
        $result.serviceRestart = [string]$transition.serviceRestart
        $result.serviceStart = [string]$transition.serviceStart
    }
    catch {
        $result.blockers = @($result.blockers + 'entry-contract-or-execution-error' | Sort-Object -Unique)
        if ($Mode -ceq 'Execute' -and [bool]$result.controlApiConstructed) {
            $result.manualRecoveryRequired = $true
        }
        $result.errorType = $_.Exception.GetType().FullName
        $result.errorId = $_.FullyQualifiedErrorId
        $result.errorMessage = $_.Exception.Message
    }
    finally {
        if ($null -ne $leaseReceipt -and [bool]$result.transitionLeaseAcquired) {
            try {
                $releaseReceipt = & $TransitionLeaseApi.Release $leaseReceipt
                Assert-LocalSqlLoopbackTransitionLeaseReleaseReceipt -Receipt $releaseReceipt -LeaseReceipt $leaseReceipt
                $result.transitionLeaseReleased = $true
            }
            catch {
                $result.status = 'entry-failed-stopped-no-fallback'
                $result.state = 'failed-stopped-no-fallback'
                $result.blockers = @($result.blockers + 'transition-lease-release-failed' | Sort-Object -Unique)
                $result.manualRecoveryRequired = $true
                $result.leaseReleaseErrorType = $_.Exception.GetType().FullName
                $result.leaseReleaseErrorId = $_.FullyQualifiedErrorId
                $result.leaseReleaseErrorMessage = $_.Exception.Message
            }
        }
    }
    return [pscustomobject]$result
}

function Invoke-LocalSqlLoopbackLiveTransition {
    [CmdletBinding(DefaultParameterSetName='Preflight')]
    param(
        [Parameter(ParameterSetName='Preflight')][switch]$Preflight,
        [Parameter(Mandatory,ParameterSetName='Execute')][switch]$Execute,
        [Parameter(Mandatory,ParameterSetName='Execute')][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedPlanSha256,
        [Parameter(Mandatory,ParameterSetName='Execute')][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSnapshotSha256,
        [Parameter(Mandatory,ParameterSetName='Execute')][ValidatePattern('^[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$')][string]$ApprovalId,
        [Parameter(Mandatory,ParameterSetName='Execute')][ValidateSet('APPROVE-SHARED-MSSQLSERVER-LOOPBACK-TRANSITION')][string]$ExecutionAcknowledgement,
        [string]$PolicyPath = (Join-Path $PSScriptRoot '..\..\deploy\local-sql-host-relay-policy.json')
    )

    $mode = $(if ($Execute) {'Execute'} else {'Preflight'})
    $policyApi = New-LocalSqlLoopbackConfigurationObservationApi
    $configurationApi = New-LocalSqlLoopbackWmiProvider
    $recoveryJournalWriter = {
        param($ApprovalId,$PolicySha256,$PlanSha256,$SnapshotSha256,$PreChangeSnapshot,$BaselineObservationSha256,$BaselineObservation)
        return New-LocalSqlLoopbackRecoveryJournal -ApprovalId $ApprovalId -PolicySha256 $PolicySha256 `
            -PlanSha256 $PlanSha256 -ExpectedSnapshotSha256 $SnapshotSha256 -PreChangeSnapshot $PreChangeSnapshot `
            -ExpectedBaselineObservationSha256 $BaselineObservationSha256 -BaselineObservation $BaselineObservation
    }.GetNewClosure()
    $transitionLeaseApi = New-LocalSqlLoopbackTransitionLeaseApi
    $controlApiFactory = { return New-LocalSqlLoopbackServiceControlAdapter }.GetNewClosure()
    $transitionInvoker = {
        param($Plan,$SnapshotSha256,$PolicySha256,$ConfigurationApi,$ControlApi)
        return Invoke-LocalSqlLoopbackControlledTransition -Plan $Plan -ExpectedSnapshotSha256 $SnapshotSha256 `
            -PolicySha256 $PolicySha256 -ConfigurationApi $ConfigurationApi -ControlApi $ControlApi
    }.GetNewClosure()

    return Invoke-LocalSqlLoopbackLiveTransitionCore -Mode $mode -PolicyPath $PolicyPath `
        -ReadPolicy $policyApi.ReadPolicy -ConfigurationApi $configurationApi `
        -RecoveryJournalWriter $recoveryJournalWriter -ControlApiFactory $controlApiFactory -TransitionInvoker $transitionInvoker `
        -TransitionLeaseApi $transitionLeaseApi `
        -ExpectedPlanSha256 $ExpectedPlanSha256 -ExpectedSnapshotSha256 $ExpectedSnapshotSha256 `
        -ApprovalId $ApprovalId -ExecutionAcknowledgement $ExecutionAcknowledgement
}
