# Read-only, bounded preflight for the fixed first local SQL TCP endpoint.
# Dot-source this file, then call Invoke-LocalSqlTcpChangePreflight explicitly.
# Loading the file performs no registry, service, network, SQL or certificate query.
function Test-LocalSqlRfc1918Ipv4 {
    param([Parameter(Mandatory)][string]$Address)

    $parsed = $null
    if (-not [Net.IPAddress]::TryParse($Address, [ref]$parsed) -or
        $parsed.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork) {
        return $false
    }

    $bytes = $parsed.GetAddressBytes()
    return $bytes[0] -eq 10 -or
        ($bytes[0] -eq 172 -and $bytes[1] -ge 16 -and $bytes[1] -le 31) -or
        ($bytes[0] -eq 192 -and $bytes[1] -eq 168)
}

function Invoke-LocalSqlTcpChangePreflight {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$ExpectedHostAddress,

        [ValidatePattern('^MSSQL\d+\.[A-Za-z0-9_.-]+$')]
        [string]$ExpectedInstanceId = 'MSSQL16.MSSQLSERVER',

        [ValidateRange(1, 65535)]
        [int]$ExpectedPort = 1433
    )

    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'

    $result = [ordered]@{
        schema = 'coding-agent-local-sql-tcp-change-preflight/v1'
        startedAt = [DateTimeOffset]::UtcNow.ToString('O')
        status = 'started'
        stage = 'input-admission'
        instanceName = 'MSSQLSERVER'
        instanceId = $null
        expectedHostAddress = $ExpectedHostAddress
        expectedInstanceId = $ExpectedInstanceId
        expectedPort = $ExpectedPort
        service = $null
        defaultSwitch = $null
        tcp = $null
        portListeners = @()
        targetEntry = $null
        plannedChanges = @()
        blockers = @()
        sqlConfigurationChangeReady = $false
        restartRequired = $false
        mutation = 'none'
        sqlQuery = 'none'
        certificateOrStoreAccess = 'none'
        firewallMutation = 'none'
        firewallReadiness = 'unverified'
        crmDataAccess = 'none'
        liveConnectivity = 'unverified'
        liveProductionAcceptance = 'pending'
        fallbackAttempted = $false
    }

    try {
        if ($ExpectedPort -ne 1433) {
            throw 'The first local deployment is fixed to TCP/1433; no alternate-port fallback is allowed.'
        }
        if (-not (Test-LocalSqlRfc1918Ipv4 -Address $ExpectedHostAddress)) {
            throw 'ExpectedHostAddress must be a literal RFC1918 IPv4 address.'
        }

        $result.stage = 'instance-mapping'
        $mappingKey = 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL'
        $instanceId = [string](Get-ItemPropertyValue -LiteralPath $mappingKey -Name 'MSSQLSERVER')
        if ($instanceId -notmatch '^MSSQL\d+\.[A-Za-z0-9_.-]+$') {
            throw 'The default SQL instance mapping is absent or outside the admitted identity pattern.'
        }
        if ($instanceId -cne $ExpectedInstanceId) {
            throw 'The default SQL instance mapping drifted from the admitted instance identity.'
        }
        $result.instanceId = $instanceId

        $result.stage = 'service-state'
        $services = @(Get-CimInstance -ClassName 'Win32_Service' -Filter "Name='MSSQLSERVER'" -Property Name,State,StartMode,ProcessId -OperationTimeoutSec 10)
        if ($services.Count -ne 1 -or [string]$services[0].Name -cne 'MSSQLSERVER') {
            throw 'The exact MSSQLSERVER service identity was not resolved uniquely.'
        }
        $service = $services[0]
        $result.service = [ordered]@{
            state = [string]$service.State
            startMode = [string]$service.StartMode
            processId = [uint32]$service.ProcessId
        }
        if ([string]$service.State -cne 'Running') {
            $result.blockers += 'sql-service-not-running'
        }

        $result.stage = 'default-switch-address'
        $switchAddresses = @(Get-NetIPAddress -InterfaceAlias 'vEthernet (Default Switch)' -AddressFamily IPv4 -ErrorAction Stop | Select-Object -First 3)
        if ($switchAddresses.Count -ne 1) {
            throw 'The Default Switch must have exactly one bounded IPv4 management address.'
        }
        $switchAddress = $switchAddresses[0]
        if ([string]$switchAddress.InterfaceAlias -cne 'vEthernet (Default Switch)') {
            throw 'The Default Switch address identity changed during observation.'
        }
        $result.defaultSwitch = [ordered]@{
            interfaceAlias = [string]$switchAddress.InterfaceAlias
            address = [string]$switchAddress.IPAddress
            prefixLength = [byte]$switchAddress.PrefixLength
            addressState = [string]$switchAddress.AddressState
        }
        if ([string]$switchAddress.IPAddress -cne $ExpectedHostAddress) {
            $result.blockers += 'expected-host-address-drift'
        }
        if ([string]$switchAddress.AddressState -cne 'Preferred') {
            $result.blockers += 'default-switch-address-not-preferred'
        }

        $result.stage = 'tcp-registry'
        $tcpKey = "Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Microsoft SQL Server\$instanceId\MSSQLServer\SuperSocketNetLib\Tcp"
        $tcpRoot = Get-ItemProperty -LiteralPath $tcpKey -Name Enabled,ListenOnAllIPs
        $ipAll = Get-ItemProperty -LiteralPath "$tcpKey\IPAll" -Name TcpDynamicPorts,TcpPort
        $ipKeys = @(Get-ChildItem -LiteralPath $tcpKey | Where-Object { $_.PSChildName -match '^IP\d+$' } | Select-Object -First 34)
        if ($ipKeys.Count -gt 32) {
            throw 'The SQL TCP IP-entry inventory exceeds the 32-entry observation bound.'
        }

        $entries = @()
        foreach ($key in $ipKeys) {
            $property = Get-ItemProperty -LiteralPath $key.PSPath -Name IpAddress,Active,Enabled,TcpDynamicPorts,TcpPort
            $entries += [ordered]@{
                name = [string]$key.PSChildName
                address = [string]$property.IpAddress
                active = [int]$property.Active
                enabled = [int]$property.Enabled
                tcpDynamicPorts = [string]$property.TcpDynamicPorts
                tcpPort = [string]$property.TcpPort
            }
        }
        $result.tcp = [ordered]@{
            enabled = [int]$tcpRoot.Enabled
            listenOnAllIPs = [int]$tcpRoot.ListenOnAllIPs
            ipAll = [ordered]@{
                tcpDynamicPorts = [string]$ipAll.TcpDynamicPorts
                tcpPort = [string]$ipAll.TcpPort
            }
            entries = $entries
        }

        $targetEntries = @($entries | Where-Object { [string]$_.address -ceq $ExpectedHostAddress })
        if ($targetEntries.Count -eq 0) {
            $result.blockers += 'target-ip-entry-missing'
        }
        elseif ($targetEntries.Count -gt 1) {
            $result.blockers += 'target-ip-entry-ambiguous'
        }
        else {
            $target = $targetEntries[0]
            $result.targetEntry = $target
            if ($target.active -ne 1) {
                $result.blockers += 'target-ip-entry-not-active'
            }
            if ($target.enabled -ne 1) {
                $result.plannedChanges += "enable-target-ip-entry:$($target.name)"
            }
            if (-not [string]::IsNullOrEmpty([string]$target.tcpDynamicPorts)) {
                $result.plannedChanges += "clear-target-dynamic-port:$($target.name)"
            }
            if ([string]$target.tcpPort -cne [string]$ExpectedPort) {
                $result.plannedChanges += "set-target-static-port:$($target.name):$ExpectedPort"
            }

            foreach ($entry in @($entries | Where-Object { $_.name -cne $target.name -and $_.enabled -eq 1 })) {
                $result.plannedChanges += "disable-non-target-ip-entry:$($entry.name)"
            }
        }

        if ([int]$tcpRoot.ListenOnAllIPs -ne 0) {
            $result.plannedChanges += 'set-listen-on-all-ips:0'
        }
        if ([int]$tcpRoot.Enabled -ne 1) {
            $result.plannedChanges += 'enable-tcp-protocol'
        }
        if (-not [string]::IsNullOrEmpty([string]$ipAll.TcpDynamicPorts)) {
            $result.plannedChanges += 'clear-ipall-dynamic-port'
        }
        if ([string]$ipAll.TcpPort -cne [string]$ExpectedPort) {
            $result.plannedChanges += "set-ipall-static-port:$ExpectedPort"
        }

        $result.stage = 'port-availability'
        $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object { $_.LocalPort -eq $ExpectedPort } | Select-Object -First 3)
        $result.portListeners = @($listeners | ForEach-Object {
            [ordered]@{
                localAddress = [string]$_.LocalAddress
                localPort = [uint16]$_.LocalPort
                owningProcess = [uint32]$_.OwningProcess
            }
        })
        if ($listeners.Count -gt 0) {
            $result.blockers += 'target-port-already-listening'
        }

        $result.plannedChanges = @($result.plannedChanges | Sort-Object -Unique)
        $result.blockers = @($result.blockers | Sort-Object -Unique)
        $result.sqlConfigurationChangeReady = $result.blockers.Count -eq 0
        $result.restartRequired = $result.plannedChanges.Count -gt 0
        $result.status = 'read-only-preflight-complete'
        $result.stage = 'complete'
    }
    catch {
        $result.status = 'read-only-preflight-failed-stopped-no-fallback'
        $result.errorType = $_.Exception.GetType().FullName
        $result.errorId = $_.FullyQualifiedErrorId
        $result.errorMessage = $_.Exception.Message
        $result.errorCategory = [string]$_.CategoryInfo.Category
    }

    $result.finishedAt = [DateTimeOffset]::UtcNow.ToString('O')
    return [pscustomobject]$result
}
