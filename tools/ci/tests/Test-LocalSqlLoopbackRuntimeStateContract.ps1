#Requires -Version 7.0

$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '..\Test-LocalSqlLoopbackRuntimeState.ps1')
$results=@()
function Assert-Equal($Expected,$Actual,[string]$Message){if($Expected-ne$Actual){throw "$Message expected=[$Expected] actual=[$Actual]"}}
function Assert-Contains($Expected,$Values,[string]$Message){if($Expected-notin@($Values)){throw "$Message missing=[$Expected] values=[$(@($Values)-join ',')]"}}
function Assert-True([bool]$Value,[string]$Message){if(-not$Value){throw $Message}}
function New-Observation{
    return [ordered]@{
        sqlService=[pscustomobject]@{name='MSSQLSERVER';state='Running';startMode='Auto';processId=[uint32]5948}
        protocol=[pscustomobject]@{instanceName='MSSQLSERVER';instanceId='MSSQL16.MSSQLSERVER';protocolName='Tcp';enabled=1;listenOnAllIPs=0;ipAllDynamicPorts='';ipAllTcpPort=''}
        ipEntries=@(
            [pscustomobject]@{name='IP1';address='fe80::1';active=1;enabled=0;tcpDynamicPorts='';tcpPort=''},
            [pscustomobject]@{name='IP2';address='26.26.26.1';active=1;enabled=0;tcpDynamicPorts='';tcpPort=''},
            [pscustomobject]@{name='IP3';address='192.168.0.21';active=1;enabled=0;tcpDynamicPorts='';tcpPort=''},
            [pscustomobject]@{name='IP4';address='::1';active=1;enabled=0;tcpDynamicPorts='';tcpPort=''},
            [pscustomobject]@{name='IP5';address='127.0.0.1';active=1;enabled=1;tcpDynamicPorts='';tcpPort='1433'}
        )
        listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=1433;owningProcess=[uint32]5948})
    }
}
function Invoke-Core($o){Test-LocalSqlLoopbackRuntimeObservation -PolicySha256 $script:LocalSqlLoopbackRuntimePolicySha256 -SqlService $o.sqlService -Protocol $o.protocol -IpEntries @($o.ipEntries) -Listeners @($o.listeners)}

$cases=@(
    @{name='exact';mutate={param($o)};check={param($r)Assert-Equal 'read-only-runtime-verification-passed' $r.status 'exact pass';Assert-Equal 'exact' $r.state 'exact state';Assert-Equal 0 @($r.blockers).Count 'no blockers'}},
    @{name='tcp-disabled';mutate={param($o)$o.protocol.enabled=0};check={param($r)Assert-Contains 'tcp-protocol-not-enabled' $r.blockers 'TCP enabled'}},
    @{name='listen-all';mutate={param($o)$o.protocol.listenOnAllIPs=1};check={param($r)Assert-Contains 'listen-on-all-ips-not-disabled' $r.blockers 'listen all denied'}},
    @{name='ipall-dynamic';mutate={param($o)$o.protocol.ipAllDynamicPorts='0'};check={param($r)Assert-Contains 'ipall-dynamic-port-not-empty' $r.blockers 'IPAll dynamic denied'}},
    @{name='ipall-static';mutate={param($o)$o.protocol.ipAllTcpPort='1433'};check={param($r)Assert-Contains 'ipall-static-port-not-empty' $r.blockers 'IPAll static fail closed'}},
    @{name='loopback-disabled';mutate={param($o)$o.ipEntries[4].enabled=0};check={param($r)Assert-Contains 'loopback-ip-entry-not-enabled' $r.blockers 'loopback enabled'}},
    @{name='loopback-inactive';mutate={param($o)$o.ipEntries[4].active=0};check={param($r)Assert-Contains 'loopback-ip-entry-not-active' $r.blockers 'loopback active'}},
    @{name='loopback-dynamic';mutate={param($o)$o.ipEntries[4].tcpDynamicPorts='0'};check={param($r)Assert-Contains 'loopback-dynamic-port-not-empty' $r.blockers 'loopback dynamic denied'}},
    @{name='loopback-port';mutate={param($o)$o.ipEntries[4].tcpPort='1444'};check={param($r)Assert-Contains 'loopback-static-port-not-1433' $r.blockers 'loopback port'}},
    @{name='loopback-missing';mutate={param($o)$o.ipEntries[4].address='127.0.0.2'};check={param($r)Assert-Contains 'loopback-ip-entry-not-unique' $r.blockers 'loopback required'}},
    @{name='nonloopback-enabled';mutate={param($o)$o.ipEntries[0].enabled=1};check={param($r)Assert-Contains 'non-loopback-ip-entry-enabled:IP1' $r.blockers 'other entry disabled'}},
    @{name='nonloopback-dynamic';mutate={param($o)$o.ipEntries[0].tcpDynamicPorts='0'};check={param($r)Assert-Contains 'non-loopback-dynamic-port-not-empty:IP1' $r.blockers 'other dynamic empty'}},
    @{name='nonloopback-static';mutate={param($o)$o.ipEntries[0].tcpPort='1433'};check={param($r)Assert-Contains 'non-loopback-static-port-not-empty:IP1' $r.blockers 'other static empty'}},
    @{name='listener-missing';mutate={param($o)$o.listeners=[object[]]@()};check={param($r)Assert-Contains 'tcp1433-listener-count-not-one' $r.blockers 'one listener'}},
    @{name='listener-wildcard';mutate={param($o)$o.listeners=@([pscustomobject]@{localAddress='0.0.0.0';localPort=1433;owningProcess=[uint32]5948})};check={param($r)Assert-Contains 'tcp1433-listener-not-loopback-only' $r.blockers 'wildcard denied'}},
    @{name='listener-owner';mutate={param($o)$o.listeners[0].owningProcess=[uint32]999};check={param($r)Assert-Contains 'tcp1433-listener-owner-not-mssqlserver' $r.blockers 'owner exact'}},
    @{name='listener-extra';mutate={param($o)$o.listeners+=([pscustomobject]@{localAddress='127.0.0.1';localPort=1433;owningProcess=[uint32]5948})};check={param($r)Assert-Contains 'tcp1433-listener-count-not-one' $r.blockers 'single listener'}},
    @{name='service-stopped';mutate={param($o)$o.sqlService.state='Stopped'};check={param($r)Assert-Contains 'sql-service-not-running' $r.blockers 'service running'}},
    @{name='service-not-auto';mutate={param($o)$o.sqlService.startMode='Manual'};check={param($r)Assert-Contains 'sql-service-not-automatic' $r.blockers 'service auto'}},
    @{name='protocol-identity';mutate={param($o)$o.protocol.instanceId='MSSQL15.MSSQLSERVER'};check={param($r)Assert-Contains 'sql-protocol-identity-mismatch' $r.blockers 'identity exact'}},
    @{name='duplicate-name';mutate={param($o)$o.ipEntries[4].name='IP4'};check={param($r)Assert-Contains 'observation-or-contract-error' $r.blockers 'unique names'}},
    @{name='duplicate-address';mutate={param($o)$o.ipEntries[3].address='127.0.0.1'};check={param($r)Assert-Contains 'observation-or-contract-error' $r.blockers 'unique addresses'}},
    @{name='wrong-listener-port';mutate={param($o)$o.listeners[0].localPort=1444};check={param($r)Assert-Contains 'observation-or-contract-error' $r.blockers 'prefiltered listeners'}}
)
foreach($case in $cases){
    try{$o=New-Observation;& $case.mutate $o;$r=Invoke-Core $o;& $case.check $r;Assert-Equal 'none' $r.mutation 'read only';Assert-Equal 'none' $r.wmiMutation 'no WMI mutation';Assert-Equal 'none' $r.registryWrite 'no registry write';Assert-Equal 'none' $r.serviceRestart 'no restart';Assert-Equal 'none' $r.sqlQuery 'no SQL query';Assert-Equal $false $r.fallbackAttempted 'no fallback';if($null-ne$r.observedConfigurationSha256){Assert-True($r.observedConfigurationSha256-match'^[0-9a-f]{64}$')'digest format'};$results+=@{name=$case.name;passed=$true}}catch{$results+=@{name=$case.name;passed=$false;error=$_.Exception.Message}}
}
try{$a=New-Observation;$b=New-Observation;[array]::Reverse($b.ipEntries);$ra=Invoke-Core $a;$rb=Invoke-Core $b;Assert-Equal $ra.observedConfigurationSha256 $rb.observedConfigurationSha256 'entry ordering must not change digest';$results+=@{name='stable-digest-order';passed=$true}}catch{$results+=@{name='stable-digest-order';passed=$false;error=$_.Exception.Message}}

$script:wrapperCase='';$script:calls=[ordered]@{policy=0;observation=0}
function New-LocalSqlLoopbackRuntimeObservationApi{
    return @{
        ReadPolicy={param([string]$Path);$script:calls.policy++;[pscustomobject]@{sha256=$(if($script:wrapperCase-eq'hash'){'0'*64}else{$script:LocalSqlLoopbackRuntimePolicySha256})}}
        GetObservation={$script:calls.observation++;$o=New-Observation;[pscustomobject]@{sqlService=$o.sqlService;protocol=$o.protocol;ipEntries=$o.ipEntries;listeners=$o.listeners}}
    }
}
foreach($name in @('wrapper-exact','wrapper-policy-hash')){
    try{$script:wrapperCase=$(if($name-eq'wrapper-policy-hash'){'hash'}else{'exact'});$script:calls.policy=0;$script:calls.observation=0;$r=Invoke-LocalSqlLoopbackRuntimeVerification -PolicyPath 'mock.json';Assert-Equal 1 $script:calls.policy 'one policy read';if($name-eq'wrapper-exact'){Assert-Equal 1 $script:calls.observation 'one observation';Assert-Equal 'read-only-runtime-verification-passed' $r.status 'wrapper exact'}else{Assert-Equal 0 $script:calls.observation 'hash mismatch before observation';Assert-Contains 'observation-or-contract-error' $r.blockers 'hash fail closed'};Assert-Equal 'none' $r.mutation 'wrapper no mutation';$results+=@{name=$name;passed=$true}}catch{$results+=@{name=$name;passed=$false;error=$_.Exception.Message}}
}
$failed=@($results|Where-Object{-not$_.passed})
[pscustomobject]@{mode='offline-independent-loopback-runtime-verifier';tests=$results.Count;failed=$failed.Count;results=$results;liveQueries=0;mutations=0;serviceRestarts=0;outputDirectoriesCreated=0}|ConvertTo-Json -Depth 8 -Compress
if($failed.Count){exit 1}