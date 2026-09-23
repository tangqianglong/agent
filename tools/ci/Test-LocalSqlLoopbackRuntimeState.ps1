#Requires -Version 7.0

# Independent read-only runtime verifier for the fixed local SQL loopback endpoint.
# This file deliberately does not reuse the change planner's classification logic.

$script:LocalSqlLoopbackRuntimePolicySha256 = '063b474839629b83422b545296212c26a122e5fbafdb3607f2363c8ba3c50727'

function Get-LocalSqlLoopbackRuntimeDigest {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Value)
    $json = $Value | ConvertTo-Json -Depth 20 -Compress
    $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($json))
    return [Convert]::ToHexString($hash).ToLowerInvariant()
}

function Test-LocalSqlLoopbackRuntimeObservation {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$PolicySha256,
        [Parameter(Mandatory)][object]$SqlService,
        [Parameter(Mandatory)][object]$Protocol,
        [Parameter(Mandatory)][object[]]$IpEntries,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Listeners
    )

    $result = [ordered]@{
        schema = 'coding-agent-local-sql-loopback-runtime-verification/v1'
        status = 'read-only-runtime-verification-failed-stopped-no-fallback'
        state = 'failed-stopped-no-fallback'
        policySha256 = $PolicySha256.ToLowerInvariant()
        endpoint = '127.0.0.1:1433'
        serviceProcessId = $null
        loopbackEntryName = $null
        blockers = @()
        observedConfigurationSha256 = $null
        mutation = 'none'
        wmiMutation = 'none'
        registryWrite = 'none'
        serviceRestart = 'none'
        sqlQuery = 'none'
        certificateOrStoreAccess = 'none'
        crmDataAccess = 'none'
        fallbackAttempted = $false
        sqlConnectivity = 'unverified'
        sqlTlsIdentity = 'unverified'
        liveProductionAcceptance = 'pending'
    }

    try {
        if ($PolicySha256 -cne $script:LocalSqlLoopbackRuntimePolicySha256) {
            throw 'The local SQL host-relay policy hash does not match the reviewed source contract.'
        }
        if ([string]$SqlService.name -cne 'MSSQLSERVER') {
            $result.blockers += 'sql-service-name-mismatch'
        }
        if ([string]$SqlService.state -cne 'Running') {
            $result.blockers += 'sql-service-not-running'
        }
        if ([string]$SqlService.startMode -cne 'Auto') {
            $result.blockers += 'sql-service-not-automatic'
        }
        if ([uint32]$SqlService.processId -eq 0) {
            $result.blockers += 'sql-service-process-id-missing'
        }
        else {
            $result.serviceProcessId = [uint32]$SqlService.processId
        }

        if ([string]$Protocol.instanceName -cne 'MSSQLSERVER' -or
            [string]$Protocol.instanceId -cne 'MSSQL16.MSSQLSERVER' -or
            [string]$Protocol.protocolName -cne 'Tcp') {
            $result.blockers += 'sql-protocol-identity-mismatch'
        }
        if ([int]$Protocol.enabled -ne 1) {
            $result.blockers += 'tcp-protocol-not-enabled'
        }
        if ([int]$Protocol.listenOnAllIPs -ne 0) {
            $result.blockers += 'listen-on-all-ips-not-disabled'
        }
        if (-not [string]::IsNullOrEmpty([string]$Protocol.ipAllDynamicPorts)) {
            $result.blockers += 'ipall-dynamic-port-not-empty'
        }
        if (-not [string]::IsNullOrEmpty([string]$Protocol.ipAllTcpPort)) {
            $result.blockers += 'ipall-static-port-not-empty'
        }

        if ($IpEntries.Count -lt 1 -or $IpEntries.Count -gt 32) {
            throw 'The SQL TCP IP-entry inventory must contain between 1 and 32 entries.'
        }
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $addresses = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $normalizedEntries = @()
        foreach ($entry in @($IpEntries | Sort-Object -Property name)) {
            $name = [string]$entry.name
            $address = [string]$entry.address
            if ($name -cnotmatch '^IP(?:[1-9]|[12][0-9]|3[0-2])$') {
                throw "Unexpected SQL TCP IP-entry name: $name"
            }
            if (-not $names.Add($name)) {
                throw "Duplicate SQL TCP IP-entry name: $name"
            }
            if ([string]::IsNullOrWhiteSpace($address) -or -not $addresses.Add($address)) {
                throw "Missing or duplicate SQL TCP IP-entry address: $address"
            }
            if ([int]$entry.active -notin @(0,1) -or [int]$entry.enabled -notin @(0,1)) {
                throw "SQL TCP IP-entry $name has a non-Boolean Active or Enabled value."
            }
            $normalizedEntries += [ordered]@{
                name=$name;address=$address;active=[int]$entry.active;enabled=[int]$entry.enabled
                tcpDynamicPorts=[string]$entry.tcpDynamicPorts;tcpPort=[string]$entry.tcpPort
            }
        }

        $loopback = @($normalizedEntries | Where-Object { [string]$_.address -ceq '127.0.0.1' })
        if ($loopback.Count -ne 1) {
            $result.blockers += 'loopback-ip-entry-not-unique'
        }
        else {
            $target = $loopback[0]
            $result.loopbackEntryName = [string]$target.name
            if ([int]$target.active -ne 1) {
                $result.blockers += 'loopback-ip-entry-not-active'
            }
            if ([int]$target.enabled -ne 1) {
                $result.blockers += 'loopback-ip-entry-not-enabled'
            }
            if (-not [string]::IsNullOrEmpty([string]$target.tcpDynamicPorts)) {
                $result.blockers += 'loopback-dynamic-port-not-empty'
            }
            if ([string]$target.tcpPort -cne '1433') {
                $result.blockers += 'loopback-static-port-not-1433'
            }
        }

        foreach ($entry in @($normalizedEntries | Where-Object { [string]$_.address -cne '127.0.0.1' })) {
            if ([int]$entry.enabled -ne 0) {
                $result.blockers += "non-loopback-ip-entry-enabled:$([string]$entry.name)"
            }
            if (-not [string]::IsNullOrEmpty([string]$entry.tcpDynamicPorts)) {
                $result.blockers += "non-loopback-dynamic-port-not-empty:$([string]$entry.name)"
            }
            if (-not [string]::IsNullOrEmpty([string]$entry.tcpPort)) {
                $result.blockers += "non-loopback-static-port-not-empty:$([string]$entry.name)"
            }
        }

        if ($Listeners.Count -ne 1) {
            $result.blockers += 'tcp1433-listener-count-not-one'
        }
        foreach ($listener in $Listeners) {
            if ([uint16]$listener.localPort -ne 1433) {
                throw 'The listener inventory must be prefiltered to TCP/1433.'
            }
            if ([string]$listener.localAddress -cne '127.0.0.1') {
                $result.blockers += 'tcp1433-listener-not-loopback-only'
            }
            if ([uint32]$listener.owningProcess -ne [uint32]$SqlService.processId) {
                $result.blockers += 'tcp1433-listener-owner-not-mssqlserver'
            }
        }

        $normalized = [ordered]@{
            schema='coding-agent-local-sql-loopback-runtime-observation/v1'
            service=[ordered]@{name=[string]$SqlService.name;state=[string]$SqlService.state;startMode=[string]$SqlService.startMode;processId=[uint32]$SqlService.processId}
            protocol=[ordered]@{instanceName=[string]$Protocol.instanceName;instanceId=[string]$Protocol.instanceId;protocolName=[string]$Protocol.protocolName;enabled=[int]$Protocol.enabled;listenOnAllIPs=[int]$Protocol.listenOnAllIPs;ipAllDynamicPorts=[string]$Protocol.ipAllDynamicPorts;ipAllTcpPort=[string]$Protocol.ipAllTcpPort}
            entries=$normalizedEntries
            listeners=@($Listeners | Sort-Object -Property localAddress,localPort,owningProcess | ForEach-Object {[ordered]@{localAddress=[string]$_.localAddress;localPort=[uint16]$_.localPort;owningProcess=[uint32]$_.owningProcess}})
        }
        $result.observedConfigurationSha256 = Get-LocalSqlLoopbackRuntimeDigest -Value $normalized
        $result.blockers = @($result.blockers | Sort-Object -Unique)
        if ($result.blockers.Count -eq 0) {
            $result.status = 'read-only-runtime-verification-passed'
            $result.state = 'exact'
        }
        return [pscustomobject]$result
    }
    catch {
        $result.blockers = @($result.blockers + 'observation-or-contract-error' | Sort-Object -Unique)
        $result.errorType = $_.Exception.GetType().FullName
        $result.errorId = $_.FullyQualifiedErrorId
        $result.errorMessage = $_.Exception.Message
        return [pscustomobject]$result
    }
}

function New-LocalSqlLoopbackRuntimeObservationApi {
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
            $text = [Text.UTF8Encoding]::new($false,$true).GetString($raw)
            if ($text.Contains("`r") -or $text.Contains([char]0)) {
                throw 'The local SQL host-relay policy must be LF-only UTF-8 text without NUL.'
            }
            $policy = $text | ConvertFrom-Json -Depth 20
            if ([string]$policy.schema -cne 'coding-agent-local-sql-host-relay-policy/v1' -or
                [string]$policy.sqlEndpoint.instanceName -cne 'MSSQLSERVER' -or
                [string]$policy.sqlEndpoint.instanceId -cne 'MSSQL16.MSSQLSERVER' -or
                [string]$policy.sqlEndpoint.address -cne '127.0.0.1' -or
                [int]$policy.sqlEndpoint.port -ne 1433 -or
                [bool]$policy.sqlEndpoint.listenOnAllIPs -ne $false -or
                [bool]$policy.sqlEndpoint.dynamicPortsForbidden -ne $true -or
                [bool]$policy.sqlEndpoint.onlyLoopbackIpEntryEnabled -ne $true) {
                throw 'The local SQL policy endpoint contract is not the exact reviewed loopback target.'
            }
            return [pscustomobject]@{sha256=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($raw)).ToLowerInvariant()}
        }
        GetObservation = {
            $mappingKey='Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL'
            $instanceId=[string](Get-ItemPropertyValue -LiteralPath $mappingKey -Name MSSQLSERVER -ErrorAction Stop)
            if($instanceId -cne 'MSSQL16.MSSQLSERVER'){throw 'The installed SQL instance identity drifted.'}
            $service=@(Get-CimInstance -ClassName Win32_Service -Filter "Name='MSSQLSERVER'" -Property Name,State,StartMode,ProcessId -OperationTimeoutSec 10 -ErrorAction Stop)
            if($service.Count-ne1){throw 'The MSSQLSERVER service identity was not unique.'}
            $tcpKey="Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Microsoft SQL Server\$instanceId\MSSQLServer\SuperSocketNetLib\Tcp"
            $root=Get-ItemProperty -LiteralPath $tcpKey -Name Enabled,ListenOnAllIPs -ErrorAction Stop
            $all=Get-ItemProperty -LiteralPath "$tcpKey\IPAll" -Name TcpDynamicPorts,TcpPort -ErrorAction Stop
            $keys=@(Get-ChildItem -LiteralPath $tcpKey -ErrorAction Stop|Where-Object{$_.PSChildName-match'^IP\d+$'}|Select-Object -First 34)
            if($keys.Count-gt32){throw 'The SQL TCP IP-entry inventory exceeds 32 entries.'}
            $entries=@($keys|ForEach-Object{$v=Get-ItemProperty -LiteralPath $_.PSPath -Name IpAddress,Active,Enabled,TcpDynamicPorts,TcpPort -ErrorAction Stop;[pscustomobject]@{name=[string]$_.PSChildName;address=[string]$v.IpAddress;active=[int]$v.Active;enabled=[int]$v.Enabled;tcpDynamicPorts=[string]$v.TcpDynamicPorts;tcpPort=[string]$v.TcpPort}})
            $listeners=@(Get-NetTCPConnection -State Listen -ErrorAction Stop|Where-Object{$_.LocalPort-eq1433}|Select-Object -First 3|ForEach-Object{[pscustomobject]@{localAddress=[string]$_.LocalAddress;localPort=[uint16]$_.LocalPort;owningProcess=[uint32]$_.OwningProcess}})
            return [pscustomobject]@{
                sqlService=[pscustomobject]@{name='MSSQLSERVER';state=[string]$service[0].State;startMode=[string]$service[0].StartMode;processId=[uint32]$service[0].ProcessId}
                protocol=[pscustomobject]@{instanceName='MSSQLSERVER';instanceId=$instanceId;protocolName='Tcp';enabled=[int]$root.Enabled;listenOnAllIPs=[int]$root.ListenOnAllIPs;ipAllDynamicPorts=[string]$all.TcpDynamicPorts;ipAllTcpPort=[string]$all.TcpPort}
                ipEntries=$entries;listeners=$listeners
            }
        }
    }
}

function Invoke-LocalSqlLoopbackRuntimeVerification {
    [CmdletBinding()]
    param([string]$PolicyPath=(Join-Path $PSScriptRoot '..\..\deploy\local-sql-host-relay-policy.json'))
    $failure=[ordered]@{schema='coding-agent-local-sql-loopback-runtime-verification/v1';status='read-only-runtime-verification-failed-stopped-no-fallback';state='failed-stopped-no-fallback';blockers=@();mutation='none';wmiMutation='none';registryWrite='none';serviceRestart='none';sqlQuery='none';certificateOrStoreAccess='none';crmDataAccess='none';fallbackAttempted=$false;sqlConnectivity='unverified';sqlTlsIdentity='unverified';liveProductionAcceptance='pending'}
    try{
        $api=New-LocalSqlLoopbackRuntimeObservationApi
        $policy=& $api.ReadPolicy $PolicyPath
        if([string]$policy.sha256 -cne $script:LocalSqlLoopbackRuntimePolicySha256){throw 'The local SQL host-relay policy hash does not match the reviewed source contract.'}
        $o=& $api.GetObservation
        return Test-LocalSqlLoopbackRuntimeObservation -PolicySha256 ([string]$policy.sha256) -SqlService $o.sqlService -Protocol $o.protocol -IpEntries @($o.ipEntries) -Listeners @($o.listeners)
    }catch{
        $failure.blockers=@('observation-or-contract-error');$failure.errorType=$_.Exception.GetType().FullName;$failure.errorId=$_.FullyQualifiedErrorId;$failure.errorMessage=$_.Exception.Message
        return [pscustomobject]$failure
    }
}