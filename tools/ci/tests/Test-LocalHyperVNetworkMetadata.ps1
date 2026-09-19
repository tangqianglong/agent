# Offline contracts: all Hyper-V/CIM/network commands are replaced before loading.
# No UAC, live service access, fixture/output directory or filesystem writes.
param([switch]$DiagnosticsOnly,[switch]$ProviderRepairOnly)
$ErrorActionPreference='Stop'
if($DiagnosticsOnly -and $ProviderRepairOnly){throw 'Choose one frozen selection'}
$script:calls=[ordered]@{switch=0;adapter=0;cim=0;net=0;ip=0}
$script:case=''
$script:fixtureSwitchName='offline-switch-0'
function Get-Command {
    [CmdletBinding()]param($Name,$CommandType)
    if($Name -ne 'Get-VMSwitch' -or $CommandType -ne 'Cmdlet'){throw 'Unexpected metadata lookup'}
    [pscustomobject]@{ModuleName='Hyper-V';Module=[pscustomobject]@{Version=[version]'2.0.0.0';Path='offline-mocked-module'}}
}
function Get-VMSwitch {
    [CmdletBinding()]param()
    $script:calls.switch++
    if($script:case -eq 'denied'){throw 'offline simulated access denial'}
    $n=1;if($script:case -eq 'switch-limit'){$n=9};if($script:case -eq 'empty-switches'){$n=0}
    for($i=0;$i -lt $n;$i++){[pscustomobject]@{Name=$script:fixtureSwitchName;SwitchType='Internal';Id='offline-id'}}
}
function Get-VMNetworkAdapter {
    [CmdletBinding()]param([switch]$ManagementOS,[string]$SwitchName)
    $script:calls.adapter++
    if(-not $ManagementOS -or $SwitchName -cne $script:fixtureSwitchName){throw 'Unexpected adapter scope'}
    $n=1;if($script:case -eq 'adapter-limit'){$n=3};if($script:case -eq 'missing-management-adapter'){$n=0}
    for($i=0;$i -lt $n;$i++){
        $mac='00155D102030';if($script:case -eq 'bad-mac'){$mac="bad' identity"}
        [pscustomobject]@{MacAddress=$mac}
    }
}
function Get-CimInstance {
    [CmdletBinding()]param($ClassName,$Filter,$Property,$OperationTimeoutSec)
    $script:calls.cim++
    if($ClassName -ne 'Win32_NetworkAdapter' -or $Filter -ne "MACAddress='00:15:5D:10:20:30'" -or $OperationTimeoutSec -ne 10){throw 'Unexpected legacy CIM scope'}
    # Frozen reproduction: this deprecated provider does not see an adapter
    # that the current NetAdapter provider does expose with identical MAC.
    if($script:case -eq 'modern-provider-only'){return}
    if($script:case -eq 'cim-failure'){throw 'offline simulated CIM failure'}
    $n=1;if($script:case -eq 'diag-zero'){$n=0};if($script:case -eq 'diag-two'){$n=2};if($script:case -eq 'three-matches'){$n=3}
    for($i=0;$i -lt $n;$i++){[pscustomobject]@{InterfaceIndex=41;NetConnectionID='offline-only';MACAddress='00:15:5D:10:20:30'}}
}
function Get-NetAdapter {
    [CmdletBinding()]param([string]$Name,[switch]$IncludeHidden)
    $script:calls.net++
    $expectedQuery='vEthernet (offline-switch-0)'
    if($script:case -eq 'wildcard-alias'){$expectedQuery='vEthernet (offline`[a`]`*`?)'}
    if($Name -cne $expectedQuery -or -not $IncludeHidden){throw 'Expanded or unescaped NetAdapter query'}
    if($script:case -eq 'cim-failure'){throw 'offline simulated CIM failure'}
    if($script:case -eq 'netadapter-denied'){throw 'offline simulated NetAdapter access denial'}
    $n=1;if($script:case -eq 'diag-zero'){$n=0};if($script:case -eq 'diag-two'){$n=2};if($script:case -eq 'three-matches'){$n=3}
    for($i=0;$i -lt $n;$i++){
        $alias='vEthernet ('+$script:fixtureSwitchName+')';if($script:case -eq 'alias-mismatch'){$alias='another-interface'}
        $mac='00-15-5D-10-20-30';if($script:case -eq 'mac-mismatch'){$mac='00-15-5D-10-20-31'};if($script:case -eq 'bad-host-mac'){$mac='unverified'}
        $index=41;if($script:case -eq 'zero-index'){$index=0};if($script:case -eq 'negative-index'){$index=-1}
        $guid='{11111111-2222-3333-4444-555555555555}';if($script:case -eq 'invalid-guid'){$guid='invalid'};if($script:case -eq 'empty-guid'){$guid=[guid]::Empty.ToString()}
        $virtual=$true;if($script:case -eq 'non-virtual'){$virtual=$false}
        [pscustomobject]@{Name=$alias;InterfaceIndex=$index;MacAddress=$mac;InterfaceGuid=$guid;Virtual=$virtual}
    }
}
function Get-NetIPAddress {
    [CmdletBinding()]param($InterfaceIndex)
    $script:calls.ip++
    if($script:case -in @('diag-zero','diag-two','three-matches') -or $InterfaceIndex -ne 41){throw 'Forbidden IP query on unresolved identity'}
    $n=1;if($script:case -eq 'ip-limit'){$n=9}
    $alias='vEthernet ('+$script:fixtureSwitchName+')';if($script:case -eq 'address-alias-mismatch'){$alias='another-interface'}
    $index=41;if($script:case -eq 'address-index-mismatch'){$index=42}
    for($i=0;$i -lt $n;$i++){[pscustomobject]@{InterfaceIndex=$index;InterfaceAlias=$alias;IPAddress='192.0.2.1';PrefixLength=24;AddressFamily='IPv4'}}
}
. (Join-Path (Split-Path -Path $PSScriptRoot -Parent) 'Get-LocalHyperVNetworkMetadata.ps1')
if(($script:calls.Values | Measure-Object -Sum).Sum -ne 0){throw 'Loading the probe queried a service'}
function Assert-Equal($Expected,$Actual,[string]$Reason){if($Expected -cne $Actual){throw "$Reason expected=[$Expected] actual=[$Actual]"}}
$cases=@('diag-zero','diag-two')
if($ProviderRepairOnly){$cases=@('modern-provider-only','missing-management-adapter')}
elseif(-not $DiagnosticsOnly){$cases+=@('unique-match','three-matches','switch-limit','adapter-limit','bad-mac','cim-failure','ip-limit','denied','empty-switches','modern-provider-only','alias-mismatch','mac-mismatch','bad-host-mac','non-virtual','zero-index','negative-index','invalid-guid','empty-guid','address-alias-mismatch','address-index-mismatch','wildcard-alias','missing-management-adapter','bad-switch-name','netadapter-denied')}
$results=@()
foreach($name in $cases){
    $script:case=$name
    $script:fixtureSwitchName='offline-switch-0'
    if($name -eq 'wildcard-alias'){$script:fixtureSwitchName='offline[a]*?'}
    if($name -eq 'bad-switch-name'){$script:fixtureSwitchName="offline`nbad"}
    foreach($key in @($script:calls.Keys)){$script:calls[$key]=0}
    try{
        $r=Invoke-LocalHyperVNetworkMetadata
        Assert-Equal 1 $script:calls.switch 'exactly one switch query'
        if($name -in @('diag-zero','diag-two','three-matches')){
            Assert-Equal 'read-only-observation-failed-stopped-no-fallback' $r.status 'unresolved identity must fail closed'
            Assert-Equal 0 $script:calls.ip 'no IP query/fallback after unresolved identity'
            if($name -eq 'diag-zero'){
                Assert-Equal 0 $r.managementAdapterMatches[0].matchesObserved 'zero-match diagnostic'
                Assert-Equal 'not-found' $r.managementAdapterMatches[0].outcome 'zero distinct from ambiguity'
            }else{
                Assert-Equal 2 $r.managementAdapterMatches[0].matchesObserved 'ambiguity count capped at sentinel'
                Assert-Equal 'at-least' $r.managementAdapterMatches[0].countKind 'bounded lower bound, not exact count'
                Assert-Equal 'ambiguous' $r.managementAdapterMatches[0].outcome 'ambiguity diagnostic'
            }
        }elseif($name -in @('unique-match','modern-provider-only','wildcard-alias')){
            Assert-Equal 'read-only-observation-complete' $r.status 'unique matching modern interface succeeds'
            Assert-Equal 1 $script:calls.ip 'only exact matching interface queried'
            Assert-Equal '192.0.2.1' $r.internalManagementAddresses[0].addresses[0].address 'exact mocked address'
            Assert-Equal $true $r.managementAdapterMatches[0].identityValidated 'alias AND observed MAC checked'
        }elseif($name -eq 'empty-switches'){
            Assert-Equal 'read-only-observation-complete' $r.status 'empty observation is not runtime readiness'
            Assert-Equal 0 $script:calls.adapter 'no expanded inventory'
        }else{
            Assert-Equal 'read-only-observation-failed-stopped-no-fallback' $r.status 'error/bound must stop'
            if($name -in @('switch-limit','denied')){Assert-Equal 0 $script:calls.adapter 'no adapter query after switch failure'}
            if($name -in @('adapter-limit','missing-management-adapter','bad-mac','bad-switch-name')){Assert-Equal 0 $script:calls.net 'no host query after invalid management identity'}
            if($name -notin @('ip-limit','address-alias-mismatch','address-index-mismatch')){Assert-Equal 0 $script:calls.ip 'no fallback IP query'}
        }
        Assert-Equal 0 $script:calls.cim 'no deprecated provider query or automatic fallback'
        Assert-Equal $false $r.networkMutation 'no mutation'
        Assert-Equal $false $r.fallbackAttempted 'no fallback'
        $results+=@{name=$name;passed=$true}
    }catch{$results+=@{name=$name;passed=$false;error=$_.Exception.Message}}
}
$failed=@($results | Where-Object {-not $_.passed}).Count
[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false)
[Console]::WriteLine(([ordered]@{mode='offline-mocked-only';tests=$results.Count;failed=$failed;results=$results;uacInvoked=$false;liveServiceQueries=0;outputDirectoriesCreated=0} | ConvertTo-Json -Depth 6 -Compress))
if($failed -ne 0){exit 1}
exit 0
