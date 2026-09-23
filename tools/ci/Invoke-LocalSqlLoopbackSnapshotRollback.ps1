#Requires -Version 7.0

# Snapshot-owned rollback executor contract for the fixed local MSSQLSERVER TCP configuration.
# This file intentionally has no default live WMI adapter. Callers must inject an explicit API.
# No service restart, SQL query, direct registry write, certificate access, or fallback is provided.

Set-StrictMode -Version Latest

$script:LocalSqlLoopbackRollbackPolicySha256 = '063b474839629b83422b545296212c26a122e5fbafdb3607f2363c8ba3c50727'

function Get-LocalSqlLoopbackRollbackMemberNames {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Value)

    if ($Value -is [Collections.IDictionary]) {
        return @($Value.Keys | ForEach-Object { [string]$_ })
    }
    return @($Value.PSObject.Properties.Name)
}

function Assert-LocalSqlLoopbackRollbackExactMembers {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Value,
        [Parameter(Mandatory)][string[]]$Expected,
        [Parameter(Mandatory)][string]$Context
    )

    $actual = @(Get-LocalSqlLoopbackRollbackMemberNames -Value $Value | Sort-Object)
    $wanted = @($Expected | Sort-Object)
    if (($actual -join "`n") -cne ($wanted -join "`n")) {
        throw "$Context has an unexpected member set. expected=[$($wanted -join ',')] actual=[$($actual -join ',')]"
    }
}

function ConvertTo-LocalSqlLoopbackRollbackSnapshot {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Snapshot)

    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Snapshot -Expected @(
        'schema','instanceName','instanceId','protocolName','enabled','listenOnAllIPs','ipAll','entries'
    ) -Context 'snapshot'
    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Snapshot.ipAll -Expected @(
        'tcpDynamicPorts','tcpPort'
    ) -Context 'snapshot.ipAll'

    if ([string]$Snapshot.schema -cne 'coding-agent-local-sql-loopback-snapshot/v1' -or
        [string]$Snapshot.instanceName -cne 'MSSQLSERVER' -or
        [string]$Snapshot.instanceId -cne 'MSSQL16.MSSQLSERVER' -or
        [string]$Snapshot.protocolName -cne 'Tcp') {
        throw 'The snapshot identity is not the exact reviewed MSSQLSERVER TCP contract.'
    }
    if ([int]$Snapshot.enabled -notin @(0,1) -or [int]$Snapshot.listenOnAllIPs -notin @(0,1)) {
        throw 'The snapshot protocol Boolean fields must be represented as 0 or 1.'
    }

    $rawEntries = @($Snapshot.entries)
    if ($rawEntries.Count -lt 1 -or $rawEntries.Count -gt 32) {
        throw 'The snapshot IP-entry inventory must contain between 1 and 32 entries.'
    }
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $addresses = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $entries = @($rawEntries | Sort-Object -Property name | ForEach-Object {
        Assert-LocalSqlLoopbackRollbackExactMembers -Value $_ -Expected @(
            'name','address','active','enabled','tcpDynamicPorts','tcpPort'
        ) -Context 'snapshot.entries[]'
        $name = [string]$_.name
        $address = [string]$_.address
        if ($name -cnotmatch '^IP(?:[1-9]|[12][0-9]|3[0-2])$') {
            throw "Unexpected snapshot IP-entry name: $name"
        }
        if (-not $names.Add($name)) {
            throw "Duplicate snapshot IP-entry name: $name"
        }
        if ([string]::IsNullOrWhiteSpace($address) -or -not $addresses.Add($address)) {
            throw "Missing or duplicate snapshot IP-entry address: $address"
        }
        if ([int]$_.active -notin @(0,1) -or [int]$_.enabled -notin @(0,1)) {
            throw "Snapshot IP-entry $name has a non-Boolean Active or Enabled value."
        }
        [ordered]@{
            name=$name
            address=$address
            active=[int]$_.active
            enabled=[int]$_.enabled
            tcpDynamicPorts=[string]$_.tcpDynamicPorts
            tcpPort=[string]$_.tcpPort
        }
    })

    return [ordered]@{
        schema='coding-agent-local-sql-loopback-snapshot/v1'
        instanceName='MSSQLSERVER'
        instanceId='MSSQL16.MSSQLSERVER'
        protocolName='Tcp'
        enabled=[int]$Snapshot.enabled
        listenOnAllIPs=[int]$Snapshot.listenOnAllIPs
        ipAll=[ordered]@{
            tcpDynamicPorts=[string]$Snapshot.ipAll.tcpDynamicPorts
            tcpPort=[string]$Snapshot.ipAll.tcpPort
        }
        entries=$entries
    }
}

function Get-LocalSqlLoopbackRollbackSnapshotDigest {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Snapshot)

    $normalized = ConvertTo-LocalSqlLoopbackRollbackSnapshot -Snapshot $Snapshot
    $json = $normalized | ConvertTo-Json -Depth 20 -Compress
    $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($json))
    return [Convert]::ToHexString($hash).ToLowerInvariant()
}

function ConvertTo-LocalSqlLoopbackRollbackObservationSnapshot {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Observation)

    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Observation -Expected @('protocol','ipEntries') -Context 'observation'
    Assert-LocalSqlLoopbackRollbackExactMembers -Value $Observation.protocol -Expected @(
        'instanceName','instanceId','protocolName','enabled','listenOnAllIPs','ipAllDynamicPorts','ipAllTcpPort'
    ) -Context 'observation.protocol'

    $candidate = [ordered]@{
        schema='coding-agent-local-sql-loopback-snapshot/v1'
        instanceName=[string]$Observation.protocol.instanceName
        instanceId=[string]$Observation.protocol.instanceId
        protocolName=[string]$Observation.protocol.protocolName
        enabled=[int]$Observation.protocol.enabled
        listenOnAllIPs=[int]$Observation.protocol.listenOnAllIPs
        ipAll=[ordered]@{
            tcpDynamicPorts=[string]$Observation.protocol.ipAllDynamicPorts
            tcpPort=[string]$Observation.protocol.ipAllTcpPort
        }
        entries=@($Observation.ipEntries | ForEach-Object {
            [ordered]@{
                name=[string]$_.name
                address=[string]$_.address
                active=[int]$_.active
                enabled=[int]$_.enabled
                tcpDynamicPorts=[string]$_.tcpDynamicPorts
                tcpPort=[string]$_.tcpPort
            }
        })
    }
    return ConvertTo-LocalSqlLoopbackRollbackSnapshot -Snapshot $candidate
}

function Assert-LocalSqlLoopbackRollbackInventoryOwnership {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Snapshot,
        [Parameter(Mandatory)][object]$Observed
    )

    $expectedEntries = @($Snapshot.entries | Sort-Object -Property name)
    $actualEntries = @($Observed.entries | Sort-Object -Property name)
    if ($expectedEntries.Count -ne $actualEntries.Count) {
        throw "The current IP-entry inventory count is not snapshot-owned. expected=$($expectedEntries.Count) actual=$($actualEntries.Count)"
    }
    for ($index = 0; $index -lt $expectedEntries.Count; $index++) {
        $expected = $expectedEntries[$index]
        $actual = $actualEntries[$index]
        if ([string]$expected.name -cne [string]$actual.name -or
            [string]$expected.address -cne [string]$actual.address -or
            [int]$expected.active -ne [int]$actual.active) {
            throw "The current IP-entry inventory is not snapshot-owned at index $index."
        }
    }
}

function Assert-LocalSqlLoopbackRollbackApi {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$Api)

    foreach ($name in @('ReadConfiguration','SetProtocolEnabled','SetIpEntry','SetListenOnAllIPs','SetIpAll')) {
        if (-not $Api.Contains($name) -or $Api[$name] -isnot [scriptblock]) {
            throw "The injected rollback API is missing the required scriptblock: $name"
        }
    }
}

function Invoke-LocalSqlLoopbackSnapshotRollback {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Snapshot,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSnapshotSha256,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$PolicySha256,
        [Parameter(Mandatory)][Collections.IDictionary]$Api
    )

    $result = [ordered]@{
        schema='coding-agent-local-sql-loopback-rollback-result/v1'
        status='rollback-failed-stopped-no-fallback'
        state='failed-stopped-no-fallback'
        policySha256=$PolicySha256.ToLowerInvariant()
        expectedSnapshotSha256=$ExpectedSnapshotSha256.ToLowerInvariant()
        actualSnapshotSha256=$null
        preflightObservationSha256=$null
        readbackObservationSha256=$null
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
        liveProductionAcceptance='pending'
    }

    try {
        if ($PolicySha256.ToLowerInvariant() -cne $script:LocalSqlLoopbackRollbackPolicySha256) {
            throw 'The local SQL host-relay policy hash does not match the reviewed source contract.'
        }
        Assert-LocalSqlLoopbackRollbackApi -Api $Api
        $ownedSnapshot = ConvertTo-LocalSqlLoopbackRollbackSnapshot -Snapshot $Snapshot
        $actualSnapshotSha256 = Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $ownedSnapshot
        $result.actualSnapshotSha256 = $actualSnapshotSha256
        if ($actualSnapshotSha256 -cne $ExpectedSnapshotSha256.ToLowerInvariant()) {
            throw 'The supplied rollback snapshot digest does not match the expected owned digest.'
        }

        $preflight = ConvertTo-LocalSqlLoopbackRollbackObservationSnapshot -Observation (& $Api.ReadConfiguration)
        Assert-LocalSqlLoopbackRollbackInventoryOwnership -Snapshot $ownedSnapshot -Observed $preflight
        $result.preflightObservationSha256 = Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $preflight

        $invokeMutation = {
            param([string]$Step,[scriptblock]$Action,[object[]]$Arguments)
            $result.mutationsAttempted++
            $result.mutation='attempted-via-injected-api'
            $result.wmiMutation='delegated-to-injected-api'
            & $Action @Arguments
            $result.mutationsCompleted++
            $result.executedSteps += $Step
        }

        if ([int]$ownedSnapshot.enabled -eq 0 -and [int]$preflight.enabled -ne 0) {
            & $invokeMutation 'restore-protocol-disabled-first' $Api.SetProtocolEnabled @([int]0)
        }

        $preflightByName = @{}
        foreach ($entry in $preflight.entries) { $preflightByName[[string]$entry.name] = $entry }
        foreach ($entry in @($ownedSnapshot.entries | Sort-Object -Property name)) {
            $current = $preflightByName[[string]$entry.name]
            if ([int]$current.enabled -ne [int]$entry.enabled -or
                [string]$current.tcpDynamicPorts -cne [string]$entry.tcpDynamicPorts -or
                [string]$current.tcpPort -cne [string]$entry.tcpPort) {
                & $invokeMutation "restore-ip-entry:$([string]$entry.name)" $Api.SetIpEntry @(
                    [string]$entry.name,
                    [string]$entry.address,
                    [int]$entry.active,
                    [int]$entry.enabled,
                    [string]$entry.tcpDynamicPorts,
                    [string]$entry.tcpPort
                )
            }
        }

        if ([int]$preflight.listenOnAllIPs -ne [int]$ownedSnapshot.listenOnAllIPs) {
            & $invokeMutation 'restore-listen-on-all-ips' $Api.SetListenOnAllIPs @([int]$ownedSnapshot.listenOnAllIPs)
        }
        if ([string]$preflight.ipAll.tcpDynamicPorts -cne [string]$ownedSnapshot.ipAll.tcpDynamicPorts -or
            [string]$preflight.ipAll.tcpPort -cne [string]$ownedSnapshot.ipAll.tcpPort) {
            & $invokeMutation 'restore-ipall-ports' $Api.SetIpAll @(
                [string]$ownedSnapshot.ipAll.tcpDynamicPorts,
                [string]$ownedSnapshot.ipAll.tcpPort
            )
        }
        if ([int]$ownedSnapshot.enabled -eq 1 -and [int]$preflight.enabled -ne 1) {
            & $invokeMutation 'restore-protocol-enabled-last' $Api.SetProtocolEnabled @([int]1)
        }

        $readback = ConvertTo-LocalSqlLoopbackRollbackObservationSnapshot -Observation (& $Api.ReadConfiguration)
        Assert-LocalSqlLoopbackRollbackInventoryOwnership -Snapshot $ownedSnapshot -Observed $readback
        $readbackSha256 = Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $readback
        $result.readbackObservationSha256 = $readbackSha256
        if ($readbackSha256 -cne $actualSnapshotSha256) {
            throw 'The rollback read-back is not snapshot-equivalent.'
        }

        $result.restartRequired = $result.mutationsCompleted -gt 0
        $result.readyForSeparatelyApprovedRestart = $result.restartRequired
        $result.status = 'rollback-complete-stopped-before-restart'
        $result.state = $(if ($result.mutationsCompleted -eq 0) {'already-exact'} else {'snapshot-restored-awaiting-separately-approved-restart'})
        return [pscustomobject]$result
    }
    catch {
        $result.blockers = @($result.blockers + 'rollback-contract-or-execution-error' | Sort-Object -Unique)
        # An injected mutation may have changed provider state before throwing. Treat any
        # attempted mutation as restart-relevant until a separately controlled inspection proves otherwise.
        $result.restartRequired = $result.mutationsAttempted -gt 0
        $result.readyForSeparatelyApprovedRestart = $false
        $result.errorType = $_.Exception.GetType().FullName
        $result.errorId = $_.FullyQualifiedErrorId
        $result.errorMessage = $_.Exception.Message
        return [pscustomobject]$result
    }
}