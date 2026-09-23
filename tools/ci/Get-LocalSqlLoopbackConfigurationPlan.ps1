#Requires -Version 7.0

# Read-only planning contract for the fixed local MSSQLSERVER loopback endpoint.
# Dot-source this file, then call Invoke-LocalSqlLoopbackConfigurationPlan explicitly.
# No function in this file mutates SQL Server, services, registry, firewall, or certificates.

$script:LocalSqlLoopbackPolicySha256 = '063b474839629b83422b545296212c26a122e5fbafdb3607f2363c8ba3c50727'

function Get-LocalSqlLoopbackSnapshotDigest {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Snapshot)

    $json = $Snapshot | ConvertTo-Json -Depth 20 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $hash = [Security.Cryptography.SHA256]::HashData($bytes)
    return [Convert]::ToHexString($hash).ToLowerInvariant()
}

function New-LocalSqlLoopbackSnapshot {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Protocol,
        [Parameter(Mandatory)][object[]]$IpEntries
    )

    $normalizedEntries = @($IpEntries | Sort-Object -Property name | ForEach-Object {
        [ordered]@{
            name = [string]$_.name
            address = [string]$_.address
            active = [int]$_.active
            enabled = [int]$_.enabled
            tcpDynamicPorts = [string]$_.tcpDynamicPorts
            tcpPort = [string]$_.tcpPort
        }
    })

    return [ordered]@{
        schema = 'coding-agent-local-sql-loopback-snapshot/v1'
        instanceName = [string]$Protocol.instanceName
        instanceId = [string]$Protocol.instanceId
        protocolName = [string]$Protocol.protocolName
        enabled = [int]$Protocol.enabled
        listenOnAllIPs = [int]$Protocol.listenOnAllIPs
        ipAll = [ordered]@{
            tcpDynamicPorts = [string]$Protocol.ipAllDynamicPorts
            tcpPort = [string]$Protocol.ipAllTcpPort
        }
        entries = $normalizedEntries
    }
}

function Resolve-LocalSqlLoopbackConfigurationPlan {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$PolicySha256,
        [Parameter(Mandatory)][object]$SqlService,
        [Parameter(Mandatory)][object]$Protocol,
        [Parameter(Mandatory)][object[]]$IpEntries,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Listeners
    )

    $result = [ordered]@{
        schema = 'coding-agent-local-sql-loopback-configuration-plan/v1'
        status = 'read-only-plan-failed-stopped-no-fallback'
        state = 'unclassified'
        policySha256 = $PolicySha256.ToLowerInvariant()
        provider = 'sql-server-wmi-provider'
        providerNamespace = 'root/Microsoft/SqlServer/ComputerManagement16'
        instanceName = 'MSSQLSERVER'
        instanceId = 'MSSQL16.MSSQLSERVER'
        targetEndpoint = '127.0.0.1:1433'
        targetEntry = $null
        blockers = @()
        plannedChanges = @()
        applySequence = @()
        rollbackSequence = @(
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
        preChangeSnapshot = $null
        preChangeSnapshotSha256 = $null
        readyForSeparatelyApprovedApply = $false
        readyForSeparatelyApprovedRestart = $false
        alreadyConverged = $false
        restartRequired = $false
        restartPerformed = $false
        mutation = 'none'
        wmiMutation = 'none'
        registryWrite = 'none'
        serviceRestart = 'none'
        sqlQuery = 'none'
        certificateOrStoreAccess = 'none'
        crmDataAccess = 'none'
        fallbackAttempted = $false
        liveConnectivity = 'unverified'
        liveProductionAcceptance = 'pending'
    }

    try {
        if ($PolicySha256 -cne $script:LocalSqlLoopbackPolicySha256) {
            throw 'The local SQL host-relay policy hash does not match the reviewed source contract.'
        }
        if ([string]$SqlService.name -cne 'MSSQLSERVER' -or
            [string]$SqlService.state -cne 'Running' -or
            [string]$SqlService.startMode -cne 'Auto' -or
            [uint32]$SqlService.processId -eq 0) {
            $result.blockers += 'sql-service-not-exact-running-auto-instance'
        }
        if ([string]$Protocol.instanceName -cne 'MSSQLSERVER' -or
            [string]$Protocol.instanceId -cne 'MSSQL16.MSSQLSERVER' -or
            [string]$Protocol.protocolName -cne 'Tcp') {
            $result.blockers += 'sql-protocol-identity-mismatch'
        }
        if ([int]$Protocol.enabled -notin @(0, 1) -or [int]$Protocol.listenOnAllIPs -notin @(0, 1)) {
            throw 'SQL protocol Boolean fields must be represented as 0 or 1.'
        }
        if ($IpEntries.Count -lt 1 -or $IpEntries.Count -gt 32) {
            throw 'The SQL TCP IP-entry inventory must contain between 1 and 32 entries.'
        }

        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $addresses = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($entry in $IpEntries) {
            if ([string]$entry.name -cnotmatch '^IP(?:[1-9]|[12][0-9]|3[0-2])$') {
                throw "Unexpected SQL TCP IP-entry name: $([string]$entry.name)"
            }
            if (-not $names.Add([string]$entry.name)) {
                throw "Duplicate SQL TCP IP-entry name: $([string]$entry.name)"
            }
            if ([string]::IsNullOrWhiteSpace([string]$entry.address)) {
                throw "SQL TCP IP-entry $([string]$entry.name) has no address."
            }
            if (-not $addresses.Add([string]$entry.address)) {
                throw "Duplicate SQL TCP IP-entry address: $([string]$entry.address)"
            }
            if ([int]$entry.active -notin @(0, 1) -or [int]$entry.enabled -notin @(0, 1)) {
                throw "SQL TCP IP-entry $([string]$entry.name) has a non-Boolean Active or Enabled value."
            }
        }

        $loopbackEntries = @($IpEntries | Where-Object { [string]$_.address -ceq '127.0.0.1' })
        if ($loopbackEntries.Count -eq 0) {
            $result.blockers += 'loopback-ip-entry-missing'
        }
        elseif ($loopbackEntries.Count -gt 1) {
            $result.blockers += 'loopback-ip-entry-ambiguous'
        }
        else {
            $loopback = $loopbackEntries[0]
            $result.targetEntry = [ordered]@{
                name = [string]$loopback.name
                address = [string]$loopback.address
                active = [int]$loopback.active
            }
            if ([int]$loopback.active -ne 1) {
                $result.blockers += 'loopback-ip-entry-not-active'
            }
        }

        foreach ($listener in $Listeners) {
            if ([uint16]$listener.localPort -ne 1433) {
                throw 'The listener inventory must be prefiltered to TCP/1433.'
            }
            $address = [string]$listener.localAddress
            if ($address -in @('0.0.0.0', '::', '[::]')) {
                $result.blockers += 'wildcard-sql-port-listener-present'
            }
            elseif ($address -cne '127.0.0.1') {
                $result.blockers += 'non-loopback-sql-port-listener-present'
            }
            elseif ([uint32]$listener.owningProcess -ne [uint32]$SqlService.processId) {
                $result.blockers += 'loopback-sql-listener-owner-mismatch'
            }
        }
        if ($Listeners.Count -gt 1) {
            $result.blockers += 'ambiguous-sql-port-listener-inventory'
        }

        $snapshot = New-LocalSqlLoopbackSnapshot -Protocol $Protocol -IpEntries $IpEntries
        $result.preChangeSnapshot = $snapshot
        $result.preChangeSnapshotSha256 = Get-LocalSqlLoopbackSnapshotDigest -Snapshot $snapshot

        if ($loopbackEntries.Count -eq 1) {
            $loopback = $loopbackEntries[0]
            foreach ($entry in @($IpEntries | Sort-Object -Property name)) {
                if ([string]$entry.name -cne [string]$loopback.name) {
                    if ([int]$entry.enabled -ne 0) {
                        $result.plannedChanges += "wmi-disable-non-loopback-ip-entry:$([string]$entry.name)"
                    }
                    if (-not [string]::IsNullOrEmpty([string]$entry.tcpDynamicPorts)) {
                        $result.plannedChanges += "wmi-clear-non-loopback-dynamic-port:$([string]$entry.name)"
                    }
                    if (-not [string]::IsNullOrEmpty([string]$entry.tcpPort)) {
                        $result.plannedChanges += "wmi-clear-non-loopback-static-port:$([string]$entry.name)"
                    }
                }
            }
            if ([int]$Protocol.listenOnAllIPs -ne 0) {
                $result.plannedChanges += 'wmi-set-listen-on-all-ips:0'
            }
            if (-not [string]::IsNullOrEmpty([string]$Protocol.ipAllDynamicPorts)) {
                $result.plannedChanges += 'wmi-clear-ipall-dynamic-port'
            }
            if (-not [string]::IsNullOrEmpty([string]$Protocol.ipAllTcpPort)) {
                $result.plannedChanges += 'wmi-clear-ipall-static-port'
            }
            if (-not [string]::IsNullOrEmpty([string]$loopback.tcpDynamicPorts)) {
                $result.plannedChanges += "wmi-clear-loopback-dynamic-port:$([string]$loopback.name)"
            }
            if ([string]$loopback.tcpPort -cne '1433') {
                $result.plannedChanges += "wmi-set-loopback-static-port:$([string]$loopback.name):1433"
            }
            if ([int]$loopback.enabled -ne 1) {
                $result.plannedChanges += "wmi-enable-loopback-ip-entry:$([string]$loopback.name)"
            }
            if ([int]$Protocol.enabled -ne 1) {
                $result.plannedChanges += 'wmi-enable-tcp-protocol'
            }
        }

        $result.blockers = @($result.blockers | Sort-Object -Unique)
        $result.plannedChanges = @($result.plannedChanges | Sort-Object -Unique)
        $hasExactListener = $Listeners.Count -eq 1 -and
            [string]$Listeners[0].localAddress -ceq '127.0.0.1' -and
            [uint32]$Listeners[0].owningProcess -eq [uint32]$SqlService.processId

        if ($result.blockers.Count -gt 0) {
            $result.state = 'failed-stopped-no-fallback'
            $result.status = 'read-only-plan-complete'
            return [pscustomobject]$result
        }

        if ($result.plannedChanges.Count -eq 0) {
            if ($hasExactListener) {
                $result.state = 'exact'
                $result.alreadyConverged = $true
                $result.status = 'read-only-plan-complete'
                return [pscustomobject]$result
            }
            $result.state = 'staged-awaiting-separately-approved-restart'
            $result.readyForSeparatelyApprovedRestart = $true
            $result.restartRequired = $true
            $result.status = 'read-only-plan-complete'
            return [pscustomobject]$result
        }

        $result.applySequence = @(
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
        $result.state = 'change-plan-ready'
        $result.readyForSeparatelyApprovedApply = $true
        $result.restartRequired = $true
        $result.status = 'read-only-plan-complete'
        return [pscustomobject]$result
    }
    catch {
        $result.status = 'read-only-plan-failed-stopped-no-fallback'
        $result.state = 'failed-stopped-no-fallback'
        $result.blockers = @($result.blockers + 'observation-or-contract-error' | Sort-Object -Unique)
        $result.errorType = $_.Exception.GetType().FullName
        $result.errorId = $_.FullyQualifiedErrorId
        $result.errorMessage = $_.Exception.Message
        return [pscustomobject]$result
    }
}

function New-LocalSqlLoopbackConfigurationObservationApi {
    [CmdletBinding()]
    param()

    return @{
        ReadPolicy = {
            param([string]$Path)
            $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
            if (-not ($item -is [IO.FileInfo]) -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'The local SQL host-relay policy must be a regular non-reparse file.'
            }
            if ($item.Length -lt 1 -or $item.Length -gt 32768) {
                throw 'The local SQL host-relay policy length is outside the admitted bound.'
            }
            $raw = [IO.File]::ReadAllBytes($item.FullName)
            if ($raw.Length -ge 3 -and $raw[0] -eq 0xEF -and $raw[1] -eq 0xBB -and $raw[2] -eq 0xBF) {
                throw 'The local SQL host-relay policy must not contain a UTF-8 BOM.'
            }
            $text = [Text.UTF8Encoding]::new($false, $true).GetString($raw)
            if ($text.Contains("`r") -or $text.Contains([char]0)) {
                throw 'The local SQL host-relay policy must be LF-only UTF-8 text without NUL.'
            }
            $policy = $text | ConvertFrom-Json -Depth 20
            $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($raw)).ToLowerInvariant()
            if ([string]$policy.schema -cne 'coding-agent-local-sql-host-relay-policy/v1' -or
                [string]$policy.sqlEndpoint.instanceName -cne 'MSSQLSERVER' -or
                [string]$policy.sqlEndpoint.instanceId -cne 'MSSQL16.MSSQLSERVER' -or
                [string]$policy.sqlEndpoint.address -cne '127.0.0.1' -or
                [int]$policy.sqlEndpoint.port -ne 1433 -or
                [bool]$policy.sqlEndpoint.listenOnAllIPs -ne $false -or
                [bool]$policy.sqlEndpoint.dynamicPortsForbidden -ne $true -or
                [bool]$policy.sqlEndpoint.onlyLoopbackIpEntryEnabled -ne $true -or
                [bool]$policy.sqlEndpoint.directRegistryWriteForbidden -ne $true -or
                [string]$policy.sqlEndpoint.restartBoundary -cne 'separate-explicit-approval') {
                throw 'The local SQL policy endpoint contract is not the exact reviewed loopback target.'
            }
            return [pscustomobject]@{ sha256 = $hash }
        }
        GetObservation = {
            $mappingKey = 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL'
            $instanceId = [string](Get-ItemPropertyValue -LiteralPath $mappingKey -Name 'MSSQLSERVER' -ErrorAction Stop)
            if ($instanceId -cne 'MSSQL16.MSSQLSERVER') {
                throw 'The installed default SQL instance identity drifted from MSSQL16.MSSQLSERVER.'
            }
            $services = @(Get-CimInstance -ClassName Win32_Service -Filter "Name='MSSQLSERVER'" -Property Name,State,StartMode,ProcessId -OperationTimeoutSec 10 -ErrorAction Stop)
            if ($services.Count -ne 1) {
                throw 'The exact MSSQLSERVER service identity was not resolved uniquely.'
            }
            $tcpKey = "Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Microsoft SQL Server\$instanceId\MSSQLServer\SuperSocketNetLib\Tcp"
            $tcpRoot = Get-ItemProperty -LiteralPath $tcpKey -Name Enabled,ListenOnAllIPs -ErrorAction Stop
            $ipAll = Get-ItemProperty -LiteralPath "$tcpKey\IPAll" -Name TcpDynamicPorts,TcpPort -ErrorAction Stop
            $keys = @(Get-ChildItem -LiteralPath $tcpKey -ErrorAction Stop | Where-Object { $_.PSChildName -match '^IP\d+$' } | Select-Object -First 34)
            if ($keys.Count -gt 32) {
                throw 'The SQL TCP IP-entry inventory exceeds the 32-entry observation bound.'
            }
            $entries = @($keys | ForEach-Object {
                $property = Get-ItemProperty -LiteralPath $_.PSPath -Name IpAddress,Active,Enabled,TcpDynamicPorts,TcpPort -ErrorAction Stop
                [pscustomobject]@{
                    name = [string]$_.PSChildName
                    address = [string]$property.IpAddress
                    active = [int]$property.Active
                    enabled = [int]$property.Enabled
                    tcpDynamicPorts = [string]$property.TcpDynamicPorts
                    tcpPort = [string]$property.TcpPort
                }
            })
            $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object { $_.LocalPort -eq 1433 } | Select-Object -First 3 | ForEach-Object {
                [pscustomobject]@{ localAddress=[string]$_.LocalAddress;localPort=[uint16]$_.LocalPort;owningProcess=[uint32]$_.OwningProcess }
            })
            return [pscustomobject]@{
                sqlService = [pscustomobject]@{ name='MSSQLSERVER';state=[string]$services[0].State;startMode=[string]$services[0].StartMode;processId=[uint32]$services[0].ProcessId }
                protocol = [pscustomobject]@{ instanceName='MSSQLSERVER';instanceId=$instanceId;protocolName='Tcp';enabled=[int]$tcpRoot.Enabled;listenOnAllIPs=[int]$tcpRoot.ListenOnAllIPs;ipAllDynamicPorts=[string]$ipAll.TcpDynamicPorts;ipAllTcpPort=[string]$ipAll.TcpPort }
                ipEntries = $entries
                listeners = $listeners
            }
        }
    }
}

function Invoke-LocalSqlLoopbackConfigurationPlan {
    [CmdletBinding()]
    param(
        [string]$PolicyPath = (Join-Path $PSScriptRoot '..\..\deploy\local-sql-host-relay-policy.json')
    )

    $failure = [ordered]@{
        schema='coding-agent-local-sql-loopback-configuration-plan/v1';status='read-only-plan-failed-stopped-no-fallback'
        state='failed-stopped-no-fallback';blockers=@();mutation='none';wmiMutation='none';registryWrite='none'
        serviceRestart='none';sqlQuery='none';certificateOrStoreAccess='none';crmDataAccess='none'
        fallbackAttempted=$false;liveConnectivity='unverified';liveProductionAcceptance='pending'
    }
    try {
        $api = New-LocalSqlLoopbackConfigurationObservationApi
        $policy = & $api.ReadPolicy $PolicyPath
        if ([string]$policy.sha256 -cne $script:LocalSqlLoopbackPolicySha256) {
            throw 'The local SQL host-relay policy hash does not match the reviewed source contract.'
        }
        $observation = & $api.GetObservation
        return Resolve-LocalSqlLoopbackConfigurationPlan -PolicySha256 ([string]$policy.sha256) -SqlService $observation.sqlService -Protocol $observation.protocol -IpEntries @($observation.ipEntries) -Listeners @($observation.listeners)
    }
    catch {
        $failure.blockers=@('observation-or-contract-error')
        $failure.errorType=$_.Exception.GetType().FullName
        $failure.errorId=$_.FullyQualifiedErrorId
        $failure.errorMessage=$_.Exception.Message
        return [pscustomobject]$failure
    }
}