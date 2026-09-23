#Requires -Version 7.0

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\Get-LocalSqlLoopbackConfigurationPlan.ps1')

$results = @()
function Assert-Equal($Expected,$Actual,[string]$Message){if($Expected -ne $Actual){throw "$Message expected=[$Expected] actual=[$Actual]"}}
function Assert-True([bool]$Value,[string]$Message){if(-not $Value){throw $Message}}
function Assert-Contains($Expected,$Values,[string]$Message){if($Expected -notin @($Values)){throw "$Message missing=[$Expected] values=[$(@($Values)-join ',')]"}}
function Assert-NotContains($Expected,$Values,[string]$Message){if($Expected -in @($Values)){throw "$Message unexpected=[$Expected]"}}

function New-BaseObservation {
    $entries = @(
        [pscustomobject]@{name='IP1';address='fe80::b2eb:c15:cf7d:5f8%24';active=1;enabled=0;tcpDynamicPorts='';tcpPort='1433'},
        [pscustomobject]@{name='IP2';address='26.26.26.1';active=1;enabled=0;tcpDynamicPorts='';tcpPort='1433'},
        [pscustomobject]@{name='IP3';address='192.168.0.21';active=1;enabled=0;tcpDynamicPorts='';tcpPort='1433'},
        [pscustomobject]@{name='IP4';address='::1';active=1;enabled=0;tcpDynamicPorts='';tcpPort='1433'},
        [pscustomobject]@{name='IP5';address='127.0.0.1';active=1;enabled=0;tcpDynamicPorts='';tcpPort='1433'}
    )
    return [ordered]@{
        sqlService=[pscustomobject]@{name='MSSQLSERVER';state='Running';startMode='Auto';processId=[uint32]5948}
        protocol=[pscustomobject]@{instanceName='MSSQLSERVER';instanceId='MSSQL16.MSSQLSERVER';protocolName='Tcp';enabled=0;listenOnAllIPs=1;ipAllDynamicPorts='';ipAllTcpPort='1433'}
        ipEntries=$entries
        listeners=@()
    }
}

function Set-ExactConfiguration($Observation,[bool]$WithListener=$true){
    $Observation.protocol.enabled=1
    $Observation.protocol.listenOnAllIPs=0
    $Observation.protocol.ipAllDynamicPorts=''
    $Observation.protocol.ipAllTcpPort=''
    foreach($entry in $Observation.ipEntries){
        $entry.enabled=$(if($entry.address-ceq'127.0.0.1'){1}else{0})
        $entry.tcpDynamicPorts=''
        $entry.tcpPort=$(if($entry.address-ceq'127.0.0.1'){'1433'}else{''})
    }
    if($WithListener){$Observation.listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=1433;owningProcess=[uint32]5948})}else{$Observation.listeners=[object[]]@()}
}

function Invoke-Core($Observation){
    Resolve-LocalSqlLoopbackConfigurationPlan -PolicySha256 $script:LocalSqlLoopbackPolicySha256 -SqlService $Observation.sqlService -Protocol $Observation.protocol -IpEntries @($Observation.ipEntries) -Listeners @($Observation.listeners)
}

$cases = @(
    @{name='current-plan';mutate={param($o)};check={param($r)
        Assert-Equal 'change-plan-ready' $r.state 'current state'
        Assert-Equal $true $r.readyForSeparatelyApprovedApply 'apply readiness'
        Assert-Contains 'wmi-set-listen-on-all-ips:0' $r.plannedChanges 'listen-all change'
        Assert-Contains 'wmi-clear-ipall-static-port' $r.plannedChanges 'IPAll port cleared fail closed'
        Assert-Contains 'wmi-enable-loopback-ip-entry:IP5' $r.plannedChanges 'loopback enabled'
        Assert-Contains 'wmi-enable-tcp-protocol' $r.plannedChanges 'protocol enabled'
        Assert-Contains 'wmi-clear-non-loopback-static-port:IP1' $r.plannedChanges 'disabled address port cleared'
    }},
    @{name='exact';mutate={param($o) Set-ExactConfiguration $o $true};check={param($r) Assert-Equal 'exact' $r.state 'exact state';Assert-Equal $true $r.alreadyConverged 'converged';Assert-Equal 0 @($r.plannedChanges).Count 'no changes'}},
    @{name='staged-no-listener';mutate={param($o) Set-ExactConfiguration $o $false};check={param($r) Assert-Equal 'staged-awaiting-separately-approved-restart' $r.state 'staged state';Assert-Equal $true $r.readyForSeparatelyApprovedRestart 'restart readiness'}},
    @{name='loopback-missing';mutate={param($o) $o.ipEntries[4].address='127.0.0.2'};check={param($r) Assert-Contains 'loopback-ip-entry-missing' $r.blockers 'loopback required'}},
    @{name='loopback-inactive';mutate={param($o) $o.ipEntries[4].active=0};check={param($r) Assert-Contains 'loopback-ip-entry-not-active' $r.blockers 'active loopback required'}},
    @{name='service-stopped';mutate={param($o) $o.sqlService.state='Stopped'};check={param($r) Assert-Contains 'sql-service-not-exact-running-auto-instance' $r.blockers 'service state'}},
    @{name='service-pid-zero';mutate={param($o) $o.sqlService.processId=[uint32]0};check={param($r) Assert-Contains 'sql-service-not-exact-running-auto-instance' $r.blockers 'service PID'}},
    @{name='protocol-identity';mutate={param($o) $o.protocol.instanceId='MSSQL15.MSSQLSERVER'};check={param($r) Assert-Contains 'sql-protocol-identity-mismatch' $r.blockers 'instance identity'}},
    @{name='wildcard-listener';mutate={param($o) $o.listeners=@([pscustomobject]@{localAddress='0.0.0.0';localPort=1433;owningProcess=[uint32]5948})};check={param($r) Assert-Contains 'wildcard-sql-port-listener-present' $r.blockers 'wildcard denied'}},
    @{name='non-loopback-listener';mutate={param($o) $o.listeners=@([pscustomobject]@{localAddress='192.168.0.21';localPort=1433;owningProcess=[uint32]5948})};check={param($r) Assert-Contains 'non-loopback-sql-port-listener-present' $r.blockers 'non-loopback denied'}},
    @{name='owner-mismatch';mutate={param($o) $o.listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=1433;owningProcess=[uint32]999})};check={param($r) Assert-Contains 'loopback-sql-listener-owner-mismatch' $r.blockers 'owner mismatch'}},
    @{name='ambiguous-listeners';mutate={param($o) $o.listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=1433;owningProcess=[uint32]5948},[pscustomobject]@{localAddress='127.0.0.1';localPort=1433;owningProcess=[uint32]5948})};check={param($r) Assert-Contains 'ambiguous-sql-port-listener-inventory' $r.blockers 'ambiguous listeners'}},
    @{name='wrong-listener-port';mutate={param($o) $o.listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=1444;owningProcess=[uint32]5948})};check={param($r) Assert-Contains 'observation-or-contract-error' $r.blockers 'prefilter invariant'}},
    @{name='invalid-protocol-boolean';mutate={param($o) $o.protocol.enabled=2};check={param($r) Assert-Contains 'observation-or-contract-error' $r.blockers 'boolean invariant'}},
    @{name='duplicate-name';mutate={param($o) $o.ipEntries[4].name='IP4'};check={param($r) Assert-Contains 'observation-or-contract-error' $r.blockers 'unique name'}},
    @{name='duplicate-address';mutate={param($o) $o.ipEntries[3].address='127.0.0.1'};check={param($r) Assert-Contains 'observation-or-contract-error' $r.blockers 'unique address'}},
    @{name='invalid-entry-name';mutate={param($o) $o.ipEntries[4].name='IP99'};check={param($r) Assert-Contains 'observation-or-contract-error' $r.blockers 'entry name bound'}},
    @{name='non-loopback-dynamic';mutate={param($o) $o.ipEntries[0].tcpDynamicPorts='0'};check={param($r) Assert-Contains 'wmi-clear-non-loopback-dynamic-port:IP1' $r.plannedChanges 'all dynamic ports forbidden'}},
    @{name='loopback-dynamic';mutate={param($o) $o.ipEntries[4].tcpDynamicPorts='0';$o.ipEntries[4].tcpPort=''};check={param($r) Assert-Contains 'wmi-clear-loopback-dynamic-port:IP5' $r.plannedChanges 'loopback dynamic cleared';Assert-Contains 'wmi-set-loopback-static-port:IP5:1433' $r.plannedChanges 'loopback static set'}}
)

foreach($case in $cases){
    try{
        $o=New-BaseObservation
        & $case.mutate $o
        $r=Invoke-Core $o
        & $case.check $r
        Assert-Equal 'none' $r.mutation 'must remain read-only'
        Assert-Equal 'none' $r.wmiMutation 'must not mutate WMI'
        Assert-Equal 'none' $r.registryWrite 'must not write registry'
        Assert-Equal 'none' $r.serviceRestart 'must not restart service'
        Assert-Equal 'none' $r.sqlQuery 'must not query SQL'
        Assert-Equal $false $r.fallbackAttempted 'must not fall back'
        if($r.status -eq 'read-only-plan-complete'){Assert-True ($r.preChangeSnapshotSha256 -match '^[0-9a-f]{64}$') 'snapshot digest required for classified observations'}
        $results += @{name=$case.name;passed=$true}
    }catch{$results += @{name=$case.name;passed=$false;error=$_.Exception.Message}}
}

try{
    $a=New-BaseObservation
    $b=New-BaseObservation
    [array]::Reverse($b.ipEntries)
    $ra=Invoke-Core $a
    $rb=Invoke-Core $b
    Assert-Equal $ra.preChangeSnapshotSha256 $rb.preChangeSnapshotSha256 'snapshot hash must ignore observation order'
    Assert-Equal (@($ra.plannedChanges)-join '|') (@($rb.plannedChanges)-join '|') 'plan must ignore observation order'
    $results += @{name='stable-ordering';passed=$true}
}catch{$results += @{name='stable-ordering';passed=$false;error=$_.Exception.Message}}

try{
    $o=New-BaseObservation
    $tooMany=@()
    foreach($i in 1..32){$tooMany += [pscustomobject]@{name="IP$i";address="10.0.0.$i";active=1;enabled=0;tcpDynamicPorts='';tcpPort=''}}
    $tooMany += [pscustomobject]@{name='IP33';address='127.0.0.1';active=1;enabled=0;tcpDynamicPorts='';tcpPort='1433'}
    $o.ipEntries=$tooMany
    $r=Invoke-Core $o
    Assert-Contains 'observation-or-contract-error' $r.blockers 'inventory bound'
    $results += @{name='inventory-bound';passed=$true}
}catch{$results += @{name='inventory-bound';passed=$false;error=$_.Exception.Message}}

$script:wrapperCase='';$script:apiCreated=0;$script:apiCalls=[ordered]@{policy=0;observation=0}
function New-LocalSqlLoopbackConfigurationObservationApi {
    $script:apiCreated++
    return @{
        ReadPolicy={param([string]$Path);$script:apiCalls.policy++;[pscustomobject]@{sha256=$(if($script:wrapperCase-eq'policy-hash'){'0'*64}else{$script:LocalSqlLoopbackPolicySha256})}}
        GetObservation={$script:apiCalls.observation++;$o=New-BaseObservation;[pscustomobject]@{sqlService=$o.sqlService;protocol=$o.protocol;ipEntries=$o.ipEntries;listeners=$o.listeners}}
    }
}
foreach($name in @('wrapper-current','wrapper-policy-hash')){
    try{
        $script:wrapperCase=$(if($name-eq'wrapper-policy-hash'){'policy-hash'}else{'current'})
        $script:apiCreated=0;$script:apiCalls.policy=0;$script:apiCalls.observation=0
        $r=Invoke-LocalSqlLoopbackConfigurationPlan -PolicyPath 'mock-policy.json'
        Assert-Equal 1 $script:apiCreated 'one API object'
        Assert-Equal 1 $script:apiCalls.policy 'one policy read'
        if($name-eq'wrapper-current'){
            Assert-Equal 1 $script:apiCalls.observation 'one observation'
            Assert-Equal 'change-plan-ready' $r.state 'wrapper plan'
        }else{
            Assert-Equal 0 $script:apiCalls.observation 'hash mismatch must stop before observation'
            Assert-Equal 'read-only-plan-failed-stopped-no-fallback' $r.status 'hash mismatch status'
        }
        Assert-Equal 'none' $r.mutation 'wrapper read-only'
        Assert-Equal $false $r.fallbackAttempted 'wrapper no fallback'
        $results += @{name=$name;passed=$true}
    }catch{$results += @{name=$name;passed=$false;error=$_.Exception.Message}}
}

$failed=@($results|Where-Object{-not $_.passed})
[pscustomobject]@{mode='offline-loopback-configuration-plan-only';tests=$results.Count;failed=$failed.Count;results=$results;liveQueries=0;mutations=0;serviceRestarts=0;outputDirectoriesCreated=0}|ConvertTo-Json -Depth 8 -Compress
if($failed.Count -gt 0){exit 1}