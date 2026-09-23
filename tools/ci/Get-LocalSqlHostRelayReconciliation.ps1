# Read-only reconciliation for the fixed Windows loopback SQL host-relay contract.
# Dot-source only defines functions; no SQL, firewall, service, registry or network query runs.
$script:LocalSqlHostRelayPolicySha256 = '063b474839629b83422b545296212c26a122e5fbafdb3607f2363c8ba3c50727'
$script:LocalSqlHostRelayRuleName = 'CodingAgent.LocalSqlRelay.DefaultSwitch.1433'
$script:LocalSqlHostRelayInterfaceAlias = 'vEthernet (Default Switch)'

function ConvertTo-LocalSqlIpv4UInt32 {
    param([Parameter(Mandatory)][string]$Address)
    $parsed = $null
    if (-not [Net.IPAddress]::TryParse($Address, [ref]$parsed) -or
        $parsed.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or
        $parsed.ToString() -cne $Address) {
        throw 'address-not-canonical-ipv4'
    }
    $bytes = $parsed.GetAddressBytes()
    if (-not ($bytes[0] -eq 10 -or
        ($bytes[0] -eq 172 -and $bytes[1] -ge 16 -and $bytes[1] -le 31) -or
        ($bytes[0] -eq 192 -and $bytes[1] -eq 168))) {
        throw 'address-not-rfc1918'
    }
    return [uint32](([uint64]$bytes[0] * 16777216) + ([uint64]$bytes[1] * 65536) +
        ([uint64]$bytes[2] * 256) + [uint64]$bytes[3])
}

function Assert-LocalSqlGuestAddressAdmission {
    param(
        [Parameter(Mandatory)][string]$HostAddress,
        [Parameter(Mandatory)][string]$GuestAddress,
        [Parameter(Mandatory)][int]$PrefixLength
    )
    if ($PrefixLength -lt 8 -or $PrefixLength -gt 30) { throw 'default-switch-prefix-outside-admitted-range' }
    [uint32]$hostValue = ConvertTo-LocalSqlIpv4UInt32 $HostAddress
    [uint32]$guest = ConvertTo-LocalSqlIpv4UInt32 $GuestAddress
    [int]$hostBits = 32 - $PrefixLength
    [uint64]$hostMask = ([uint64]1 -shl $hostBits) - 1
    [uint64]$mask = [uint64][uint32]::MaxValue - $hostMask
    [uint64]$network = ([uint64]$hostValue) -band $mask
    [uint64]$broadcast = $network + $hostMask
    if ((([uint64]$guest) -band $mask) -ne $network) { throw 'guest-address-outside-default-switch-prefix' }
    if ($guest -eq $hostValue) { throw 'guest-address-equals-host-address' }
    if ($guest -eq $network -or $guest -eq $broadcast) { throw 'guest-address-is-network-or-broadcast' }
}

function ConvertFrom-LocalSqlPortProxyShow {
    param([AllowEmptyString()][string]$Stdout)
    if ($null -eq $Stdout -or $Stdout.Length -gt 32768 -or $Stdout -match '[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]') {
        throw 'portproxy-output-invalid'
    }
    $rules = @()
    foreach ($line in ($Stdout -split '\r?\n')) {
        if ($line -match '^\s*(?<listen>\d{1,3}(?:\.\d{1,3}){3})\s+(?<lport>\d{1,5})\s+(?<connect>\d{1,3}(?:\.\d{1,3}){3})\s+(?<cport>\d{1,5})\s*$') {
            $listen = [Net.IPAddress]::Parse($Matches.listen).ToString()
            $connect = [Net.IPAddress]::Parse($Matches.connect).ToString()
            [int]$listenPort = $Matches.lport
            [int]$connectPort = $Matches.cport
            if ($listenPort -lt 1 -or $listenPort -gt 65535 -or $connectPort -lt 1 -or $connectPort -gt 65535) {
                throw 'portproxy-output-invalid'
            }
            $rules += [pscustomobject]@{
                type = 'v4tov4'
                listenAddress = $listen
                listenPort = $listenPort
                connectAddress = $connect
                connectPort = $connectPort
                protocol = 'tcp'
            }
        }
    }
    if ($rules.Count -gt 32) { throw 'portproxy-rule-bound-exceeded' }
    return @($rules)
}

function Test-LocalSqlFirewallRuleExact {
    param($Rule, [string]$HostAddress, [string]$GuestAddress)
    if ($null -eq $Rule) { return $false }
    return [string]$Rule.name -ceq $script:LocalSqlHostRelayRuleName -and
        [string]$Rule.displayName -ceq 'Coding Agent local SQL relay (Default Switch TCP 1433)' -and
        [string]$Rule.group -ceq 'Coding Agent Local Runtime' -and
        [string]$Rule.enabled -ceq 'True' -and
        [string]$Rule.direction -ceq 'Inbound' -and
        [string]$Rule.action -ceq 'Allow' -and
        [string]$Rule.profile -ceq 'Any' -and
        [string]$Rule.interfaceAlias -ceq $script:LocalSqlHostRelayInterfaceAlias -and
        [string]$Rule.protocol -in @('TCP','6') -and
        [string]$Rule.localAddress -ceq $HostAddress -and
        [string]$Rule.remoteAddress -in @($GuestAddress, "$GuestAddress/32") -and
        [string]$Rule.localPort -ceq '1433' -and
        [string]$Rule.remotePort -ceq 'Any' -and
        [string]$Rule.program -ceq 'Any' -and
        [string]$Rule.service -ceq 'Any'
}

function Resolve-LocalSqlHostRelayObservation {
    param(
        [Parameter(Mandatory)][string]$ExpectedHostAddress,
        [Parameter(Mandatory)][string]$ExpectedGuestAddress,
        [Parameter(Mandatory)]$SwitchAddress,
        [Parameter(Mandatory)]$SqlService,
        [Parameter(Mandatory)]$IpHelperService,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Listeners,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$PortProxyRules,
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$FirewallRules
    )
    $result = [ordered]@{
        schema = 'coding-agent-local-sql-host-relay-reconciliation/v1'
        status = 'read-only-reconciliation-complete'
        state = 'unknown'
        expectedHostAddress = $ExpectedHostAddress
        expectedGuestAddress = $ExpectedGuestAddress
        sqlEndpoint = '127.0.0.1:1433'
        relayEndpoint = "$ExpectedHostAddress`:1433"
        blockers = @()
        observed = $null
        applySteps = @()
        rollbackSteps = @(
            'disable-or-remove-exact-firewall-rule-first',
            'delete-exact-v4tov4-portproxy-rule',
            'verify-relay-listener-absent',
            'preserve-unrelated-firewall-and-portproxy-rules',
            'do-not-change-sql-listener-without-separate-approval'
        )
        readyForSeparatelyApprovedApply = $false
        alreadyConverged = $false
        mutation = 'none'
        sqlQuery = 'none'
        certificateOrStoreAccess = 'none'
        crmDataAccess = 'none'
        fallbackAttempted = $false
        liveConnectivity = 'unverified'
        liveProductionAcceptance = 'pending'
    }

    try {
        if ([string]$SwitchAddress.interfaceAlias -cne $script:LocalSqlHostRelayInterfaceAlias -or
            [string]$SwitchAddress.address -cne $ExpectedHostAddress -or
            [string]$SwitchAddress.addressState -cne 'Preferred') {
            throw 'default-switch-address-drift'
        }
        Assert-LocalSqlGuestAddressAdmission -HostAddress $ExpectedHostAddress `
            -GuestAddress $ExpectedGuestAddress -PrefixLength ([int]$SwitchAddress.prefixLength)

        if ([string]$SqlService.name -cne 'MSSQLSERVER' -or [string]$SqlService.state -cne 'Running' -or
            [uint32]$SqlService.processId -eq 0) {
            $result.blockers += 'sql-service-identity-or-state-invalid'
        }
        if ([string]$IpHelperService.name -cne 'iphlpsvc' -or [string]$IpHelperService.state -cne 'Running' -or
            [string]$IpHelperService.startMode -cne 'Auto') {
            $result.blockers += 'ip-helper-service-not-running-auto'
        }

        $portListeners = @($Listeners | Where-Object { [int]$_.localPort -eq 1433 })
        if ($portListeners.Count -gt 8) { throw 'listener-observation-bound-exceeded' }
        $loopback = @($portListeners | Where-Object { [string]$_.localAddress -ceq '127.0.0.1' })
        if ($loopback.Count -ne 1) {
            $result.blockers += 'sql-loopback-listener-missing-or-ambiguous'
        }
        elseif ([uint32]$loopback[0].owningProcess -ne [uint32]$SqlService.processId) {
            $result.blockers += 'sql-loopback-listener-owner-mismatch'
        }
        if (@($portListeners | Where-Object { [string]$_.localAddress -in @('0.0.0.0','::','[::]') }).Count -gt 0) {
            $result.blockers += 'wildcard-sql-port-listener-present'
        }
        if (@($portListeners | Where-Object {
            [string]$_.localAddress -notin @('127.0.0.1',$ExpectedHostAddress,'0.0.0.0','::','[::]')
        }).Count -gt 0) {
            $result.blockers += 'unreviewed-sql-port-listener-present'
        }

        if ($PortProxyRules.Count -gt 32) { throw 'portproxy-rule-bound-exceeded' }
        $ownedProxy = @($PortProxyRules | Where-Object {
            [string]$_.type -ceq 'v4tov4' -and [string]$_.listenAddress -ceq $ExpectedHostAddress -and
            [int]$_.listenPort -eq 1433
        })
        $proxyExact = $ownedProxy.Count -eq 1 -and
            [string]$ownedProxy[0].connectAddress -ceq '127.0.0.1' -and
            [int]$ownedProxy[0].connectPort -eq 1433 -and [string]$ownedProxy[0].protocol -ceq 'tcp'
        $proxyDrift = $ownedProxy.Count -gt 1 -or ($ownedProxy.Count -eq 1 -and -not $proxyExact)

        if ($FirewallRules.Count -gt 2) { throw 'firewall-rule-bound-exceeded' }
        $firewallExact = $FirewallRules.Count -eq 1 -and
            (Test-LocalSqlFirewallRuleExact $FirewallRules[0] $ExpectedHostAddress $ExpectedGuestAddress)
        $firewallDrift = $FirewallRules.Count -gt 1 -or ($FirewallRules.Count -eq 1 -and -not $firewallExact)

        $result.observed = [ordered]@{
            defaultSwitch = [ordered]@{
                interfaceAlias = [string]$SwitchAddress.interfaceAlias
                address = [string]$SwitchAddress.address
                prefixLength = [int]$SwitchAddress.prefixLength
                addressState = [string]$SwitchAddress.addressState
            }
            sqlService = [ordered]@{
                state = [string]$SqlService.state
                startMode = [string]$SqlService.startMode
                processId = [uint32]$SqlService.processId
            }
            ipHelperService = [ordered]@{
                state = [string]$IpHelperService.state
                startMode = [string]$IpHelperService.startMode
                processId = [uint32]$IpHelperService.processId
            }
            tcp1433Listeners = @($portListeners | ForEach-Object {
                [ordered]@{localAddress=[string]$_.localAddress;localPort=[int]$_.localPort;owningProcess=[uint32]$_.owningProcess}
            })
            portProxyRuleCount = $PortProxyRules.Count
            ownedPortProxyRuleCount = $ownedProxy.Count
            firewallRuleCount = $FirewallRules.Count
        }

        $relayListeners = @($portListeners | Where-Object { [string]$_.localAddress -ceq $ExpectedHostAddress })
        if ($relayListeners.Count -gt 1) { $result.blockers += 'relay-listener-ambiguous' }
        if ($relayListeners.Count -eq 1 -and -not $proxyExact) { $result.blockers += 'relay-listener-without-exact-portproxy' }
        if ($proxyExact -and $relayListeners.Count -ne 1) { $result.blockers += 'exact-portproxy-listener-missing' }

        if ($proxyDrift -or $firewallDrift) {
            $result.state = 'drifted'
            if ($proxyDrift) { $result.blockers += 'portproxy-rule-drift' }
            if ($firewallDrift) { $result.blockers += 'firewall-rule-drift' }
        }
        elseif (($ownedProxy.Count -eq 0) -xor ($FirewallRules.Count -eq 0)) {
            $result.state = 'partial'
            $result.blockers += 'partial-host-relay-state'
        }
        elseif ($ownedProxy.Count -eq 0 -and $FirewallRules.Count -eq 0) {
            $result.state = 'absent'
            if ($relayListeners.Count -gt 0) { $result.blockers += 'unexpected-host-relay-listener' }
            $result.applySteps = @(
                'revalidate-read-only-admission',
                'create-exact-firewall-rule',
                'add-exact-v4tov4-portproxy-rule',
                'verify-exact-firewall-and-portproxy-state',
                'verify-loopback-and-host-relay-listeners',
                'verify-guest-source-deny-and-allow-boundary'
            )
        }
        elseif ($proxyExact -and $firewallExact) {
            $result.state = 'exact'
        }
        else {
            $result.state = 'drifted'
            $result.blockers += 'unclassified-host-relay-state'
        }

        $result.blockers = @($result.blockers | Sort-Object -Unique)
        $result.readyForSeparatelyApprovedApply = $result.state -ceq 'absent' -and $result.blockers.Count -eq 0
        $result.alreadyConverged = $result.state -ceq 'exact' -and $result.blockers.Count -eq 0
        return [pscustomobject]$result
    }
    catch {
        $result.status = 'read-only-reconciliation-failed-stopped-no-fallback'
        $result.state = 'unknown'
        $result.error = $_.Exception.Message
        $result.blockers = @()
        $result.applySteps = @()
        return [pscustomobject]$result
    }
}

function Get-LocalSqlHostRelayFirewallFacts {
    $rules = @(Get-NetFirewallRule -Name $script:LocalSqlHostRelayRuleName -PolicyStore ActiveStore `
        -ErrorAction SilentlyContinue | Select-Object -First 3)
    $facts = @()
    foreach ($rule in $rules) {
        $ports = @(Get-NetFirewallPortFilter -AssociatedNetFirewallRule $rule -ErrorAction Stop | Select-Object -First 2)
        $addresses = @(Get-NetFirewallAddressFilter -AssociatedNetFirewallRule $rule -ErrorAction Stop | Select-Object -First 2)
        $interfaces = @(Get-NetFirewallInterfaceFilter -AssociatedNetFirewallRule $rule -ErrorAction Stop | Select-Object -First 2)
        $applications = @(Get-NetFirewallApplicationFilter -AssociatedNetFirewallRule $rule -ErrorAction Stop | Select-Object -First 2)
        $services = @(Get-NetFirewallServiceFilter -AssociatedNetFirewallRule $rule -ErrorAction Stop | Select-Object -First 2)
        if ($ports.Count -ne 1 -or $addresses.Count -ne 1 -or $interfaces.Count -ne 1 -or
            $applications.Count -ne 1 -or $services.Count -ne 1) { throw 'firewall-filter-cardinality-invalid' }
        $facts += [pscustomobject]@{
            name = [string]$rule.Name; displayName = [string]$rule.DisplayName; group = [string]$rule.Group
            enabled = [string]$rule.Enabled; direction = [string]$rule.Direction; action = [string]$rule.Action
            profile = [string]$rule.Profile; interfaceAlias = [string]$interfaces[0].InterfaceAlias
            protocol = [string]$ports[0].Protocol; localPort = [string]$ports[0].LocalPort
            remotePort = [string]$ports[0].RemotePort; localAddress = [string]$addresses[0].LocalAddress
            remoteAddress = [string]$addresses[0].RemoteAddress; program = [string]$applications[0].Program
            service = [string]$services[0].Service
        }
    }
    return @($facts)
}

function New-LocalSqlHostRelayObservationApi {
    return @{
        ReadPolicy = {
            param([string]$Path)
            $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
            if (-not $item.PSIsContainer -and
                ([IO.FileAttributes]$item.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -and
                $item.Length -gt 0 -and $item.Length -le 32768) {
                $hash = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
                return [pscustomobject]@{path=$item.FullName;sha256=$hash}
            }
            throw 'policy-file-invalid'
        }
        GetSwitchAddresses = {
            @(Get-NetIPAddress -InterfaceAlias $script:LocalSqlHostRelayInterfaceAlias -AddressFamily IPv4 `
                -ErrorAction Stop | Select-Object -First 3 | ForEach-Object {
                    [pscustomobject]@{interfaceAlias=[string]$_.InterfaceAlias;address=[string]$_.IPAddress;prefixLength=[int]$_.PrefixLength;addressState=[string]$_.AddressState}
                })
        }
        GetService = {
            param([string]$Name)
            @(Get-CimInstance -ClassName Win32_Service -Filter "Name='$Name'" -Property Name,State,StartMode,ProcessId `
                -OperationTimeoutSec 10 | Select-Object -First 2 | ForEach-Object {
                    [pscustomobject]@{name=[string]$_.Name;state=[string]$_.State;startMode=[string]$_.StartMode;processId=[uint32]$_.ProcessId}
                })
        }
        GetListeners = {
            @(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object { $_.LocalPort -eq 1433 } | Select-Object -First 9 | ForEach-Object {
                [pscustomobject]@{localAddress=[string]$_.LocalAddress;localPort=[int]$_.LocalPort;owningProcess=[uint32]$_.OwningProcess}
            })
        }
        GetPortProxyRules = {
            $output = & netsh interface portproxy show v4tov4 2>&1 | Out-String
            if ($LASTEXITCODE -ne 0) { throw 'portproxy-observation-failed' }
            @(ConvertFrom-LocalSqlPortProxyShow $output)
        }
        GetFirewallRules = { @(Get-LocalSqlHostRelayFirewallFacts) }
    }
}

function Invoke-LocalSqlHostRelayReconciliation {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ExpectedHostAddress,
        [Parameter(Mandatory)][string]$ExpectedGuestAddress,
        [string]$PolicyPath = (Join-Path $PSScriptRoot '..\..\deploy\local-sql-host-relay-policy.json')
    )
    $result = [ordered]@{
        schema='coding-agent-local-sql-host-relay-reconciliation/v1';status='started';state='unknown'
        expectedHostAddress=$ExpectedHostAddress;expectedGuestAddress=$ExpectedGuestAddress
        blockers=@();applySteps=@();rollbackSteps=@();readyForSeparatelyApprovedApply=$false
        alreadyConverged=$false;mutation='none';sqlQuery='none';certificateOrStoreAccess='none'
        crmDataAccess='none';fallbackAttempted=$false;liveConnectivity='unverified';liveProductionAcceptance='pending'
    }
    try {
        [void](ConvertTo-LocalSqlIpv4UInt32 $ExpectedHostAddress)
        [void](ConvertTo-LocalSqlIpv4UInt32 $ExpectedGuestAddress)
        $api = New-LocalSqlHostRelayObservationApi
        $policy = & $api.ReadPolicy $PolicyPath
        if ([string]$policy.sha256 -cne $script:LocalSqlHostRelayPolicySha256) { throw 'policy-hash-mismatch' }
        $switches = @(& $api.GetSwitchAddresses)
        if ($switches.Count -ne 1) { throw 'default-switch-address-not-unique' }
        $sql = @(& $api.GetService 'MSSQLSERVER')
        $iphelper = @(& $api.GetService 'iphlpsvc')
        if ($sql.Count -ne 1 -or $iphelper.Count -ne 1) { throw 'service-identity-not-unique' }
        return Resolve-LocalSqlHostRelayObservation -ExpectedHostAddress $ExpectedHostAddress `
            -ExpectedGuestAddress $ExpectedGuestAddress -SwitchAddress $switches[0] `
            -SqlService $sql[0] -IpHelperService $iphelper[0] -Listeners @(& $api.GetListeners) `
            -PortProxyRules @(& $api.GetPortProxyRules) -FirewallRules @(& $api.GetFirewallRules)
    }
    catch {
        $result.status='read-only-reconciliation-failed-stopped-no-fallback';$result.error=$_.Exception.Message
        return [pscustomobject]$result
    }
}
