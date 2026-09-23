# Offline contract: registry, CIM and network commands are mocked before loading.
# No UAC, live SQL query, service mutation, certificate/store access or output write.
$ErrorActionPreference = 'Stop'
$script:case = ''
$script:calls = [ordered]@{ mapping = 0; service = 0; address = 0; tcp = 0; keys = 0; entry = 0; listeners = 0 }

function Get-ItemPropertyValue {
    [CmdletBinding()]param($LiteralPath, $Name)
    $script:calls.mapping++
    if ($LiteralPath -cne 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL' -or $Name -cne 'MSSQLSERVER') { throw 'Expanded mapping query' }
    if ($script:case -eq 'mapping-denied') { throw 'offline simulated mapping denial' }
    if ($script:case -eq 'bad-mapping') { return 'unexpected' }
    if ($script:case -eq 'instance-id-drift') { return 'MSSQL17.MSSQLSERVER' }
    return 'MSSQL16.MSSQLSERVER'
}
function Get-CimInstance {
    [CmdletBinding()]param($ClassName, $Filter, $Property, $OperationTimeoutSec)
    $script:calls.service++
    if ($ClassName -cne 'Win32_Service' -or $Filter -cne "Name='MSSQLSERVER'" -or $OperationTimeoutSec -ne 10) { throw 'Expanded service query' }
    if ($script:case -eq 'service-duplicate') { return @([pscustomobject]@{Name='MSSQLSERVER';State='Running';StartMode='Auto';ProcessId=11},[pscustomobject]@{Name='MSSQLSERVER';State='Running';StartMode='Auto';ProcessId=12}) }
    $state = if ($script:case -eq 'service-stopped') { 'Stopped' } else { 'Running' }
    [pscustomobject]@{Name='MSSQLSERVER';State=$state;StartMode='Auto';ProcessId=11}
}
function Get-NetIPAddress {
    [CmdletBinding()]param($InterfaceAlias, $AddressFamily)
    $script:calls.address++
    if ($InterfaceAlias -cne 'vEthernet (Default Switch)' -or [string]$AddressFamily -cne 'IPv4') { throw 'Expanded address query' }
    if ($script:case -eq 'address-denied') { throw 'offline simulated address denial' }
    if ($script:case -eq 'address-duplicate') { return @([pscustomobject]@{InterfaceAlias=$InterfaceAlias;IPAddress='172.19.208.1';PrefixLength=20;AddressState='Preferred'},[pscustomobject]@{InterfaceAlias=$InterfaceAlias;IPAddress='172.19.208.2';PrefixLength=20;AddressState='Preferred'}) }
    $address = if ($script:case -eq 'address-drift') { '172.19.224.1' } else { '172.19.208.1' }
    $state = if ($script:case -eq 'address-tentative') { 'Tentative' } else { 'Preferred' }
    [pscustomobject]@{InterfaceAlias=$InterfaceAlias;IPAddress=$address;PrefixLength=20;AddressState=$state}
}
function Get-ItemProperty {
    [CmdletBinding()]param($LiteralPath, $Name)
    $script:calls.tcp++
    if ($LiteralPath -like '*\SuperSocketNetLib\Tcp') {
        return [pscustomobject]@{Enabled=0;ListenOnAllIPs=1}
    }
    if ($LiteralPath -like '*\SuperSocketNetLib\Tcp\IPAll') {
        return [pscustomobject]@{TcpDynamicPorts='';TcpPort='1433'}
    }
    $script:calls.entry++
    $leaf = Split-Path -Leaf $LiteralPath
    $address = switch ($leaf) {
        'IP1' { '127.0.0.1' }
        'IP2' { if ($script:case -eq 'target-missing') { '192.168.0.21' } else { '172.19.208.1' } }
        'IP3' { if ($script:case -eq 'target-duplicate') { '172.19.208.1' } else { '192.168.0.21' } }
        default { throw 'Unexpected IP entry' }
    }
    $active = if ($script:case -eq 'target-inactive' -and $leaf -eq 'IP2') { 0 } else { 1 }
    $enabled = if ($script:case -eq 'other-enabled' -and $leaf -eq 'IP3') { 1 } else { 0 }
    $dynamic = if ($script:case -eq 'target-dynamic' -and $leaf -eq 'IP2') { '0' } else { '' }
    $port = if ($script:case -eq 'target-port-change' -and $leaf -eq 'IP2') { '1444' } else { '1433' }
    [pscustomobject]@{IpAddress=$address;Active=$active;Enabled=$enabled;TcpDynamicPorts=$dynamic;TcpPort=$port}
}
function Get-ChildItem {
    [CmdletBinding()]param($LiteralPath)
    $script:calls.keys++
    if ($LiteralPath -notlike '*\SuperSocketNetLib\Tcp') { throw 'Expanded registry inventory' }
    $count = if ($script:case -eq 'entry-limit') { 33 } else { 3 }
    for ($i=1; $i -le $count; $i++) { [pscustomobject]@{PSChildName="IP$i";PSPath="$LiteralPath\IP$i"} }
}
function Get-NetTCPConnection {
    [CmdletBinding()]param($State)
    $script:calls.listeners++
    if ([string]$State -cne 'Listen') { throw 'Expanded listener query' }
    if ($script:case -eq 'port-occupied') { [pscustomobject]@{LocalAddress='0.0.0.0';LocalPort=1433;OwningProcess=99} }
    else { [pscustomobject]@{LocalAddress='127.0.0.1';LocalPort=9999;OwningProcess=98} }
}

$sourcePath = Join-Path (Split-Path -Path $PSScriptRoot -Parent) 'Get-LocalSqlTcpChangePreflight.ps1'
$sourceText = [IO.File]::ReadAllText($sourcePath)
foreach ($forbidden in @('Set-ItemProperty','New-ItemProperty','Remove-ItemProperty','Restart-Service','Start-Service','Stop-Service','SetServiceAccount','Invoke-Sqlcmd','sqlcmd','X509Store')) {
    if ($sourceText.Contains($forbidden, [StringComparison]::OrdinalIgnoreCase)) { throw "Forbidden mutating or protected operation in source: $forbidden" }
}
. $sourcePath
if (($script:calls.Values | Measure-Object -Sum).Sum -ne 0) { throw 'Loading the preflight queried a live dependency' }

function Assert-Equal($Expected, $Actual, [string]$Reason) {
    if ($Expected -cne $Actual) { throw "$Reason expected=[$Expected] actual=[$Actual]" }
}
function Assert-Contains([string]$Expected, $Actual, [string]$Reason) {
    if ($Expected -cnotin @($Actual)) { throw "$Reason missing=[$Expected] actual=[$(@($Actual) -join ',')]" }
}

$cases = @(
    'ready-plan','target-missing','target-duplicate','target-inactive','other-enabled','target-dynamic','target-port-change',
    'service-stopped','address-drift','address-tentative','address-duplicate','port-occupied','entry-limit','mapping-denied',
    'bad-mapping','instance-id-drift','service-duplicate','address-denied','invalid-public-input','alternate-port'
)
$results = @()
foreach ($name in $cases) {
    $script:case = $name
    $script:calls = [ordered]@{ mapping = 0; service = 0; address = 0; tcp = 0; keys = 0; entry = 0; listeners = 0 }
    try {
        $address = if ($name -eq 'invalid-public-input') { '203.0.113.10' } else { '172.19.208.1' }
        $port = if ($name -eq 'alternate-port') { 14330 } else { 1433 }
        $r = Invoke-LocalSqlTcpChangePreflight -ExpectedHostAddress $address -ExpectedPort $port
        Assert-Equal 'none' $r.mutation 'preflight must remain read-only'
        Assert-Equal 'none' $r.sqlQuery 'preflight must not query SQL'
        Assert-Equal 'none' $r.certificateOrStoreAccess 'preflight must not inspect certificate material'
        Assert-Equal 'none' $r.crmDataAccess 'preflight must not access CRM data'
        Assert-Equal $false $r.fallbackAttempted 'preflight must not fall back'

        if ($name -in @('mapping-denied','bad-mapping','instance-id-drift','service-duplicate','address-denied','address-duplicate','entry-limit','invalid-public-input','alternate-port')) {
            Assert-Equal 'read-only-preflight-failed-stopped-no-fallback' $r.status 'invalid/denied observation must fail closed'
            if ($name -in @('invalid-public-input','alternate-port')) { Assert-Equal 0 (($script:calls.Values | Measure-Object -Sum).Sum) 'invalid input rejected before dependency query' }
            if ($name -in @('mapping-denied','bad-mapping','instance-id-drift')) { Assert-Equal 0 $script:calls.service 'mapping failure stops before service query' }
        }
        else {
            Assert-Equal 'read-only-preflight-complete' $r.status 'bounded observation completes'
            if ($name -eq 'ready-plan') {
                Assert-Equal $true $r.sqlConfigurationChangeReady 'exact target produces a reviewable SQL configuration plan'
                Assert-Contains 'enable-tcp-protocol' $r.plannedChanges 'protocol change recorded'
                Assert-Contains 'set-listen-on-all-ips:0' $r.plannedChanges 'interface restriction recorded'
                Assert-Contains 'enable-target-ip-entry:IP2' $r.plannedChanges 'target enable recorded'
            }
            elseif ($name -eq 'target-missing') { Assert-Contains 'target-ip-entry-missing' $r.blockers 'missing target blocks mutation' }
            elseif ($name -eq 'target-duplicate') { Assert-Contains 'target-ip-entry-ambiguous' $r.blockers 'duplicate target blocks mutation' }
            elseif ($name -eq 'target-inactive') { Assert-Contains 'target-ip-entry-not-active' $r.blockers 'inactive target blocks mutation' }
            elseif ($name -eq 'other-enabled') { Assert-Contains 'disable-non-target-ip-entry:IP3' $r.plannedChanges 'non-target exposure is removed from plan' }
            elseif ($name -eq 'target-dynamic') { Assert-Contains 'clear-target-dynamic-port:IP2' $r.plannedChanges 'dynamic target port is removed from plan' }
            elseif ($name -eq 'target-port-change') { Assert-Contains 'set-target-static-port:IP2:1433' $r.plannedChanges 'static target port is exact' }
            elseif ($name -eq 'service-stopped') { Assert-Contains 'sql-service-not-running' $r.blockers 'stopped service blocks mutation' }
            elseif ($name -eq 'address-drift') { Assert-Contains 'expected-host-address-drift' $r.blockers 'address drift blocks mutation' }
            elseif ($name -eq 'address-tentative') { Assert-Contains 'default-switch-address-not-preferred' $r.blockers 'tentative address blocks mutation' }
            elseif ($name -eq 'port-occupied') { Assert-Contains 'target-port-already-listening' $r.blockers 'occupied port blocks mutation' }
        }
        $results += @{name=$name;passed=$true}
    }
    catch {
        $results += @{name=$name;passed=$false;error=$_.Exception.Message}
    }
}
$failed = @($results | Where-Object { -not $_.passed }).Count
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::WriteLine(([ordered]@{mode='offline-mocked-only';tests=$results.Count;failed=$failed;results=$results;liveDependencyQueries=0;mutations=0;outputDirectoriesCreated=0} | ConvertTo-Json -Depth 6 -Compress))
if ($failed -ne 0) { exit 1 }
exit 0
