#Requires -Version 7.0

# Injected-provider apply executor for the fixed local MSSQLSERVER loopback configuration.
# The executor owns no live WMI adapter and always stops before the shared-service restart boundary.

Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'Invoke-LocalSqlLoopbackSnapshotRollback.ps1')

$script:LocalSqlLoopbackApplyPolicySha256 = '063b474839629b83422b545296212c26a122e5fbafdb3607f2363c8ba3c50727'

function Get-LocalSqlLoopbackApplyExpectedChanges {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Snapshot)

    $owned = ConvertTo-LocalSqlLoopbackRollbackSnapshot -Snapshot $Snapshot
    $loopback = @($owned.entries | Where-Object { [string]$_.address -ceq '127.0.0.1' })
    if ($loopback.Count -ne 1 -or [int]$loopback[0].active -ne 1) {
        throw 'The apply snapshot must contain one active 127.0.0.1 IP entry.'
    }
    $changes = @()
    foreach ($entry in @($owned.entries | Sort-Object -Property name)) {
        if ([string]$entry.address -cne '127.0.0.1') {
            if ([int]$entry.enabled -ne 0) { $changes += "wmi-disable-non-loopback-ip-entry:$([string]$entry.name)" }
            if (-not [string]::IsNullOrEmpty([string]$entry.tcpDynamicPorts)) { $changes += "wmi-clear-non-loopback-dynamic-port:$([string]$entry.name)" }
            if (-not [string]::IsNullOrEmpty([string]$entry.tcpPort)) { $changes += "wmi-clear-non-loopback-static-port:$([string]$entry.name)" }
        }
    }
    if ([int]$owned.listenOnAllIPs -ne 0) { $changes += 'wmi-set-listen-on-all-ips:0' }
    if (-not [string]::IsNullOrEmpty([string]$owned.ipAll.tcpDynamicPorts)) { $changes += 'wmi-clear-ipall-dynamic-port' }
    if (-not [string]::IsNullOrEmpty([string]$owned.ipAll.tcpPort)) { $changes += 'wmi-clear-ipall-static-port' }
    if (-not [string]::IsNullOrEmpty([string]$loopback[0].tcpDynamicPorts)) { $changes += "wmi-clear-loopback-dynamic-port:$([string]$loopback[0].name)" }
    if ([string]$loopback[0].tcpPort -cne '1433') { $changes += "wmi-set-loopback-static-port:$([string]$loopback[0].name):1433" }
    if ([int]$loopback[0].enabled -ne 1) { $changes += "wmi-enable-loopback-ip-entry:$([string]$loopback[0].name)" }
    if ([int]$owned.enabled -ne 1) { $changes += 'wmi-enable-tcp-protocol' }
    return @($changes | Sort-Object -Unique)
}

function New-LocalSqlLoopbackApplyTargetSnapshot {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Snapshot)

    $owned = ConvertTo-LocalSqlLoopbackRollbackSnapshot -Snapshot $Snapshot
    $loopback = @($owned.entries | Where-Object { [string]$_.address -ceq '127.0.0.1' })
    if ($loopback.Count -ne 1 -or [int]$loopback[0].active -ne 1) {
        throw 'The apply snapshot must contain one active 127.0.0.1 IP entry.'
    }
    $entries = @($owned.entries | Sort-Object -Property name | ForEach-Object {
        $isLoopback = [string]$_.address -ceq '127.0.0.1'
        [ordered]@{
            name=[string]$_.name
            address=[string]$_.address
            active=[int]$_.active
            enabled=$(if ($isLoopback) { 1 } else { 0 })
            tcpDynamicPorts=''
            tcpPort=$(if ($isLoopback) { '1433' } else { '' })
        }
    })
    return [ordered]@{
        schema='coding-agent-local-sql-loopback-snapshot/v1'
        instanceName='MSSQLSERVER'
        instanceId='MSSQL16.MSSQLSERVER'
        protocolName='Tcp'
        enabled=1
        listenOnAllIPs=0
        ipAll=[ordered]@{tcpDynamicPorts='';tcpPort=''}
        entries=$entries
    }
}

function Assert-LocalSqlLoopbackApplyPlan {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Plan,
        [Parameter(Mandatory)][object]$OwnedSnapshot,
        [Parameter(Mandatory)][string]$ExpectedSnapshotSha256
    )

    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Plan -Expected @(
        'schema','status','state','policySha256','provider','providerNamespace','instanceName','instanceId',
        'targetEndpoint','targetEntry','blockers','plannedChanges','applySequence','rollbackSequence',
        'preChangeSnapshot','preChangeSnapshotSha256','readyForSeparatelyApprovedApply',
        'readyForSeparatelyApprovedRestart','alreadyConverged','restartRequired','restartPerformed',
        'mutation','wmiMutation','registryWrite','serviceRestart','sqlQuery','certificateOrStoreAccess',
        'crmDataAccess','fallbackAttempted','liveConnectivity','liveProductionAcceptance'
    ) -Context 'configuration plan'
    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Plan.targetEntry -Expected @(
        'name','address','active'
    ) -Context 'configuration plan.targetEntry'

    if ([string]$Plan.schema -cne 'coding-agent-local-sql-loopback-configuration-plan/v1' -or
        [string]$Plan.status -cne 'read-only-plan-complete' -or
        [string]$Plan.state -cne 'change-plan-ready' -or
        [string]$Plan.policySha256 -cne $script:LocalSqlLoopbackApplyPolicySha256 -or
        [string]$Plan.provider -cne 'sql-server-wmi-provider' -or
        [string]$Plan.providerNamespace -cne 'root/Microsoft/SqlServer/ComputerManagement16' -or
        [string]$Plan.instanceName -cne 'MSSQLSERVER' -or
        [string]$Plan.instanceId -cne 'MSSQL16.MSSQLSERVER' -or
        [string]$Plan.targetEndpoint -cne '127.0.0.1:1433') {
        throw 'The configuration plan is not the exact reviewed change-plan-ready contract.'
    }
    if ([bool]$Plan.readyForSeparatelyApprovedApply -ne $true -or
        [bool]$Plan.readyForSeparatelyApprovedRestart -ne $false -or
        [bool]$Plan.alreadyConverged -ne $false -or
        [bool]$Plan.restartRequired -ne $true -or
        [bool]$Plan.restartPerformed -ne $false -or
        [string]$Plan.mutation -cne 'none' -or
        [string]$Plan.wmiMutation -cne 'none' -or
        [string]$Plan.registryWrite -cne 'none' -or
        [string]$Plan.serviceRestart -cne 'none' -or
        [string]$Plan.sqlQuery -cne 'none' -or
        [string]$Plan.certificateOrStoreAccess -cne 'none' -or
        [string]$Plan.crmDataAccess -cne 'none' -or
        [bool]$Plan.fallbackAttempted -ne $false -or
        [string]$Plan.liveConnectivity -cne 'unverified' -or
        [string]$Plan.liveProductionAcceptance -cne 'pending' -or
        @($Plan.blockers).Count -ne 0) {
        throw 'The configuration plan readiness or no-side-effect boundary drifted.'
    }
    $loopback = @($OwnedSnapshot.entries | Where-Object { [string]$_.address -ceq '127.0.0.1' })
    if ($loopback.Count -ne 1 -or
        [string]$Plan.targetEntry.name -cne [string]$loopback[0].name -or
        [string]$Plan.targetEntry.address -cne '127.0.0.1' -or
        [int]$Plan.targetEntry.active -ne 1) {
        throw 'The configuration plan target entry drifted from the owned snapshot.'
    }
    if ([string]$Plan.preChangeSnapshotSha256 -cne $ExpectedSnapshotSha256 -or
        (Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $Plan.preChangeSnapshot) -cne $ExpectedSnapshotSha256 -or
        (Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $OwnedSnapshot) -cne $ExpectedSnapshotSha256) {
        throw 'The configuration plan does not own the expected pre-change snapshot digest.'
    }
    $expectedChanges = @(Get-LocalSqlLoopbackApplyExpectedChanges -Snapshot $OwnedSnapshot)
    $plannedChanges = @($Plan.plannedChanges)
    if (($plannedChanges -join "`n") -cne ($expectedChanges -join "`n")) {
        throw "The configuration plan change set drifted. expected=[$($expectedChanges -join ',')] actual=[$($plannedChanges -join ',')]"
    }
    $expectedSequence = @(
        'revalidate-policy-service-protocol-and-listeners',
        'capture-pre-change-snapshot-and-sha256',
        'disable-non-loopback-ip-entries-via-wmi',
        'clear-non-loopback-dynamic-and-static-ports-via-wmi',
        'set-listen-on-all-ips-false-via-wmi',
        'clear-ipall-dynamic-and-static-ports-via-wmi',
        'set-loopback-dynamic-port-empty-and-static-port-1433-via-wmi',
        'enable-only-loopback-ip-entry-via-wmi',
        'enable-tcp-protocol-via-wmi',
        're-read-and-verify-staged-configuration-exact',
        'stop-before-shared-service-restart-boundary',
        'after-separate-restart-verify-only-loopback-listener-owned-by-mssqlserver'
    )
    if ((@($Plan.applySequence) -join "`n") -cne ($expectedSequence -join "`n")) {
        throw 'The configuration plan apply sequence drifted.'
    }
    $expectedRollbackSequence = @(
        'revalidate-owned-snapshot-digest',
        'refuse-if-ip-entry-inventory-changed',
        'restore-protocol-disabled-first-if-originally-disabled',
        'restore-exact-ip-entry-properties-from-snapshot-via-wmi',
        'restore-listen-on-all-ips-from-snapshot-via-wmi',
        'restore-ipall-properties-from-snapshot-via-wmi',
        'restore-protocol-enabled-state-from-snapshot-via-wmi-last',
        're-read-and-verify-snapshot-equivalent',
        'restart-only-under-separate-approval-if-effective-state-changed'
    )
    if ((@($Plan.rollbackSequence) -join "`n") -cne ($expectedRollbackSequence -join "`n")) {
        throw 'The configuration plan rollback sequence drifted.'
    }
}

function ConvertTo-LocalSqlLoopbackApplyObservation {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Observation)

    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Observation -Expected @('sqlService','protocol','ipEntries','listeners') -Context 'apply observation'
    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Observation.sqlService -Expected @('name','state','startMode','processId') -Context 'apply observation.sqlService'
    if ([string]$Observation.sqlService.name -cne 'MSSQLSERVER' -or
        [string]$Observation.sqlService.state -cne 'Running' -or
        [string]$Observation.sqlService.startMode -cne 'Auto' -or
        [uint32]$Observation.sqlService.processId -eq 0) {
        throw 'The MSSQLSERVER service is not the exact running automatic instance.'
    }
    $listeners = @($Observation.listeners)
    if ($listeners.Count -gt 1) { throw 'The TCP/1433 listener inventory is ambiguous.' }
    foreach ($listener in $listeners) {
        Assert-LocalSqlLoopbackRollbackExactMembers -Value $listener -Expected @('localAddress','localPort','owningProcess') -Context 'apply observation.listeners[]'
        if ([uint16]$listener.localPort -ne 1433 -or
            [string]$listener.localAddress -cne '127.0.0.1' -or
            [uint32]$listener.owningProcess -ne [uint32]$Observation.sqlService.processId) {
            throw 'The pre-restart TCP/1433 listener inventory is not empty or exact loopback-owned state.'
        }
    }
    $snapshot = ConvertTo-LocalSqlLoopbackRollbackObservationSnapshot -Observation ([pscustomobject]@{
        protocol=$Observation.protocol
        ipEntries=@($Observation.ipEntries)
    })
    return [pscustomobject]@{snapshot=$snapshot;sqlService=$Observation.sqlService;listeners=$listeners}
}

function Assert-LocalSqlLoopbackApplyApi {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$Api)

    foreach ($name in @('ReadObservation','SetProtocolEnabled','SetIpEntry','SetListenOnAllIPs','SetIpAll')) {
        if (-not $Api.Contains($name) -or $Api[$name] -isnot [scriptblock]) {
            throw "The injected apply API is missing the required scriptblock: $name"
        }
    }
}

function Invoke-LocalSqlLoopbackConfigurationApply {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Plan,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSnapshotSha256,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$PolicySha256,
        [Parameter(Mandatory)][Collections.IDictionary]$Api
    )

    $expectedDigest = $ExpectedSnapshotSha256.ToLowerInvariant()
    $result = [ordered]@{
        schema='coding-agent-local-sql-loopback-apply-result/v1'
        status='apply-failed-stopped-no-fallback'
        state='failed-stopped-no-fallback'
        policySha256=$PolicySha256.ToLowerInvariant()
        preChangeSnapshotSha256=$expectedDigest
        preflightObservationSha256=$null
        stagedConfigurationSha256=$null
        blockers=@()
        executedSteps=@()
        mutationsAttempted=0
        mutationsCompleted=0
        mutation='none'
        wmiMutation='none'
        registryWrite='none'
        serviceRestart='none'
        sqlQuery='none'
        certificateOrStoreAccess='none'
        crmDataAccess='none'
        fallbackAttempted=$false
        restartRequired=$false
        readyForSeparatelyApprovedRestart=$false
        rollbackSnapshotOwned=$false
        liveProductionAcceptance='pending'
    }

    try {
        if ($PolicySha256.ToLowerInvariant() -cne $script:LocalSqlLoopbackApplyPolicySha256) {
            throw 'The local SQL host-relay policy hash does not match the reviewed source contract.'
        }
        Assert-LocalSqlLoopbackApplyApi -Api $Api
        $ownedSnapshot = ConvertTo-LocalSqlLoopbackRollbackSnapshot -Snapshot $Plan.preChangeSnapshot
        Assert-LocalSqlLoopbackApplyPlan -Plan $Plan -OwnedSnapshot $ownedSnapshot -ExpectedSnapshotSha256 $expectedDigest
        $targetSnapshot = New-LocalSqlLoopbackApplyTargetSnapshot -Snapshot $ownedSnapshot
        $targetDigest = Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $targetSnapshot

        $preflight = ConvertTo-LocalSqlLoopbackApplyObservation -Observation (& $Api.ReadObservation)
        Assert-LocalSqlLoopbackRollbackInventoryOwnership -Snapshot $ownedSnapshot -Observed $preflight.snapshot
        $preflightDigest = Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $preflight.snapshot
        $result.preflightObservationSha256 = $preflightDigest
        if ($preflightDigest -cne $expectedDigest) {
            throw 'The live preflight configuration drifted from the owned pre-change snapshot.'
        }
        $result.rollbackSnapshotOwned = $true

        $invokeMutation = {
            param([string]$Step,[scriptblock]$Action,[object[]]$Arguments)
            $result.mutationsAttempted++
            $result.mutation='attempted-via-injected-api'
            $result.wmiMutation='delegated-to-injected-api'
            & $Action @Arguments
            $result.mutationsCompleted++
            $result.executedSteps += $Step
        }

        $currentByName=@{}
        foreach($entry in $preflight.snapshot.entries){$currentByName[[string]$entry.name]=$entry}
        foreach($entry in @($targetSnapshot.entries|Where-Object{[string]$_.address-cne'127.0.0.1'}|Sort-Object -Property name)){
            $current=$currentByName[[string]$entry.name]
            if([int]$current.enabled-ne[int]$entry.enabled -or [string]$current.tcpDynamicPorts-cne[string]$entry.tcpDynamicPorts -or [string]$current.tcpPort-cne[string]$entry.tcpPort){
                & $invokeMutation "configure-non-loopback-entry:$([string]$entry.name)" $Api.SetIpEntry @([string]$entry.name,[string]$entry.address,[int]$entry.active,[int]$entry.enabled,[string]$entry.tcpDynamicPorts,[string]$entry.tcpPort)
            }
        }
        if([int]$preflight.snapshot.listenOnAllIPs-ne0){& $invokeMutation 'set-listen-on-all-ips:0' $Api.SetListenOnAllIPs @([int]0)}
        if(-not[string]::IsNullOrEmpty([string]$preflight.snapshot.ipAll.tcpDynamicPorts) -or -not[string]::IsNullOrEmpty([string]$preflight.snapshot.ipAll.tcpPort)){
            & $invokeMutation 'clear-ipall-ports' $Api.SetIpAll @('','')
        }
        $loopback=@($targetSnapshot.entries|Where-Object{[string]$_.address-ceq'127.0.0.1'})[0]
        $currentLoopback=$currentByName[[string]$loopback.name]
        if([int]$currentLoopback.enabled-ne1 -or -not[string]::IsNullOrEmpty([string]$currentLoopback.tcpDynamicPorts) -or [string]$currentLoopback.tcpPort-cne'1433'){
            & $invokeMutation "configure-loopback-entry:$([string]$loopback.name)" $Api.SetIpEntry @([string]$loopback.name,[string]$loopback.address,[int]$loopback.active,[int]1,'','1433')
        }
        if([int]$preflight.snapshot.enabled-ne1){& $invokeMutation 'enable-tcp-protocol-last' $Api.SetProtocolEnabled @([int]1)}

        $readback = ConvertTo-LocalSqlLoopbackApplyObservation -Observation (& $Api.ReadObservation)
        Assert-LocalSqlLoopbackRollbackInventoryOwnership -Snapshot $targetSnapshot -Observed $readback.snapshot
        $readbackDigest = Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $readback.snapshot
        $result.stagedConfigurationSha256 = $readbackDigest
        if($readbackDigest-cne$targetDigest){throw 'The apply read-back is not the exact staged loopback configuration.'}

        $result.restartRequired=$result.mutationsCompleted-gt0
        $result.readyForSeparatelyApprovedRestart=$result.restartRequired
        $result.status='apply-complete-stopped-before-restart'
        $result.state='staged-awaiting-separately-approved-restart'
        return [pscustomobject]$result
    }
    catch {
        $result.blockers=@($result.blockers+'apply-contract-or-execution-error'|Sort-Object -Unique)
        $result.restartRequired=$result.mutationsAttempted-gt0
        $result.readyForSeparatelyApprovedRestart=$false
        $result.errorType=$_.Exception.GetType().FullName
        $result.errorId=$_.FullyQualifiedErrorId
        $result.errorMessage=$_.Exception.Message
        return [pscustomobject]$result
    }
}
