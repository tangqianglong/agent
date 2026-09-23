#Requires -Version 7.0

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\Invoke-LocalSqlLoopbackSnapshotRollback.ps1')
. (Join-Path $PSScriptRoot '..\Get-LocalSqlLoopbackConfigurationPlan.ps1')

$results = @()
function Assert-Equal($Expected,$Actual,[string]$Message){if($Expected-ne$Actual){throw "$Message expected=[$Expected] actual=[$Actual]"}}
function Assert-True([bool]$Value,[string]$Message){if(-not$Value){throw $Message}}
function Assert-Contains($Expected,$Values,[string]$Message){if($Expected-notin@($Values)){throw "$Message missing=[$Expected] values=[$(@($Values)-join ',')]"}}

function New-Snapshot([int]$Enabled=0){
    return [ordered]@{
        schema='coding-agent-local-sql-loopback-snapshot/v1'
        instanceName='MSSQLSERVER'
        instanceId='MSSQL16.MSSQLSERVER'
        protocolName='Tcp'
        enabled=$Enabled
        listenOnAllIPs=1
        ipAll=[ordered]@{tcpDynamicPorts='';tcpPort='1433'}
        entries=@(
            [ordered]@{name='IP1';address='fe80::1';active=1;enabled=0;tcpDynamicPorts='';tcpPort='1433'},
            [ordered]@{name='IP2';address='26.26.26.1';active=1;enabled=0;tcpDynamicPorts='';tcpPort='1433'},
            [ordered]@{name='IP3';address='192.168.0.21';active=1;enabled=0;tcpDynamicPorts='';tcpPort='1433'},
            [ordered]@{name='IP4';address='::1';active=1;enabled=0;tcpDynamicPorts='';tcpPort='1433'},
            [ordered]@{name='IP5';address='127.0.0.1';active=1;enabled=0;tcpDynamicPorts='';tcpPort='1433'}
        )
    }
}

function Copy-Value($Value){return ($Value|ConvertTo-Json -Depth 20|ConvertFrom-Json -Depth 20)}

function Convert-SnapshotToObservation($Snapshot){
    return [pscustomobject]@{
        protocol=[pscustomobject]@{
            instanceName=[string]$Snapshot.instanceName;instanceId=[string]$Snapshot.instanceId;protocolName=[string]$Snapshot.protocolName
            enabled=[int]$Snapshot.enabled;listenOnAllIPs=[int]$Snapshot.listenOnAllIPs
            ipAllDynamicPorts=[string]$Snapshot.ipAll.tcpDynamicPorts;ipAllTcpPort=[string]$Snapshot.ipAll.tcpPort
        }
        ipEntries=@($Snapshot.entries|ForEach-Object{[pscustomobject]@{name=[string]$_.name;address=[string]$_.address;active=[int]$_.active;enabled=[int]$_.enabled;tcpDynamicPorts=[string]$_.tcpDynamicPorts;tcpPort=[string]$_.tcpPort}})
    }
}

$script:mockState=$null
$script:mockCalls=@()
$script:readCount=0
$script:failStep=$null
$script:readbackDrift=$null
function New-MockApi($InitialState){
    $script:mockState=Copy-Value $InitialState
    $script:mockCalls=@()
    $script:readCount=0
    $script:failStep=$null
    $script:readbackDrift=$null
    return @{
        ReadConfiguration={
            $script:readCount++
            $value=Convert-SnapshotToObservation (Copy-Value $script:mockState)
            if($script:readCount-ge2 -and $null-ne$script:readbackDrift){& $script:readbackDrift $value}
            return $value
        }
        SetProtocolEnabled={param([int]$Enabled)
            $step="protocol:$Enabled";$script:mockCalls+=$step;if($script:failStep-ceq$step){throw 'injected mutation failure'};$script:mockState.enabled=$Enabled
        }
        SetIpEntry={param([string]$Name,[string]$Address,[int]$Active,[int]$Enabled,[string]$Dynamic,[string]$Port)
            $step="entry:$Name";$script:mockCalls+=$step;if($script:failStep-ceq$step){throw 'injected mutation failure'}
            $entry=@($script:mockState.entries|Where-Object{$_.name-ceq$Name});if($entry.Count-ne1){throw 'mock inventory mismatch'}
            if([string]$entry[0].address-cne$Address -or [int]$entry[0].active-ne$Active){throw 'mock identity mutation refused'}
            $entry[0].enabled=$Enabled;$entry[0].tcpDynamicPorts=$Dynamic;$entry[0].tcpPort=$Port
        }
        SetListenOnAllIPs={param([int]$Value)
            $step="listen:$Value";$script:mockCalls+=$step;if($script:failStep-ceq$step){throw 'injected mutation failure'};$script:mockState.listenOnAllIPs=$Value
        }
        SetIpAll={param([string]$Dynamic,[string]$Port)
            $step="ipall:$Dynamic`:$Port";$script:mockCalls+=$step;if($script:failStep-ceq$step){throw 'injected mutation failure'};$script:mockState.ipAll.tcpDynamicPorts=$Dynamic;$script:mockState.ipAll.tcpPort=$Port
        }
    }
}

function New-StagedState([int]$Enabled=1){
    $state=New-Snapshot -Enabled $Enabled
    $state.listenOnAllIPs=0;$state.ipAll.tcpPort=''
    foreach($entry in $state.entries){$entry.tcpPort=$(if($entry.address-ceq'127.0.0.1'){'1433'}else{''});$entry.enabled=$(if($entry.address-ceq'127.0.0.1'){1}else{0})}
    return $state
}

function Invoke-Case($Snapshot,$InitialState,$Api=$null){
    if($null-eq$Api){$Api=New-MockApi $InitialState}
    $digest=Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $Snapshot
    return Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $Snapshot -ExpectedSnapshotSha256 $digest -PolicySha256 $script:LocalSqlLoopbackRollbackPolicySha256 -Api $Api
}

try{
    $snapshot=New-Snapshot;$r=Invoke-Case $snapshot $snapshot
    Assert-Equal 'already-exact' $r.state 'exact state';Assert-Equal 0 $r.mutationsAttempted 'exact no mutations';Assert-Equal 2 $script:readCount 'exact preflight and readback';Assert-Equal 'none' $r.serviceRestart 'no restart'
    $results+=@{name='already-exact';passed=$true}
}catch{$results+=@{name='already-exact';passed=$false;error=$_.Exception.Message}}

try{
    $snapshot=New-Snapshot;$r=Invoke-Case $snapshot (New-StagedState)
    Assert-Equal 'snapshot-restored-awaiting-separately-approved-restart' $r.state 'disabled snapshot restored';Assert-Equal 'protocol:0' $script:mockCalls[0] 'disabled first'
    Assert-Equal 'protocol:0|entry:IP1|entry:IP2|entry:IP3|entry:IP4|entry:IP5|listen:1|ipall::1433' ($script:mockCalls-join '|') 'disabled rollback order'
    Assert-Equal 'ipall::1433' $script:mockCalls[-1] 'IPAll after entries and listen';Assert-Equal $true $r.restartRequired 'restart separated';Assert-Equal $true $r.readyForSeparatelyApprovedRestart 'restart ready'
    Assert-Equal $r.actualSnapshotSha256 $r.readbackObservationSha256 'readback equivalent';Assert-Equal 'none' $r.serviceRestart 'restart not performed'
    $results+=@{name='disabled-first-full-restore';passed=$true}
}catch{$results+=@{name='disabled-first-full-restore';passed=$false;error=$_.Exception.Message}}

try{
    $snapshot=New-Snapshot -Enabled 1;$current=Copy-Value $snapshot;$current.enabled=0;$current.listenOnAllIPs=0;$current.ipAll.tcpPort='';$current.entries[4].enabled=1
    $r=Invoke-Case $snapshot $current
    Assert-Equal 'entry:IP5|listen:1|ipall::1433|protocol:1' ($script:mockCalls-join '|') 'enabled rollback order';Assert-Equal 'protocol:1' $script:mockCalls[-1] 'enabled restored last';Assert-True ($script:mockCalls[0]-cne'protocol:1') 'enable must not be first';Assert-Equal 'rollback-complete-stopped-before-restart' $r.status 'enabled snapshot restored'
    $results+=@{name='enabled-last';passed=$true}
}catch{$results+=@{name='enabled-last';passed=$false;error=$_.Exception.Message}}

try{
    $snapshot=New-Snapshot;$api=New-MockApi $snapshot
    $r=Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $snapshot -ExpectedSnapshotSha256 ('0'*64) -PolicySha256 $script:LocalSqlLoopbackRollbackPolicySha256 -Api $api
    Assert-Contains 'rollback-contract-or-execution-error' $r.blockers 'digest fail closed';Assert-Equal 0 $script:readCount 'digest before observation';Assert-Equal 0 $r.mutationsAttempted 'digest before mutation'
    $results+=@{name='snapshot-digest-mismatch';passed=$true}
}catch{$results+=@{name='snapshot-digest-mismatch';passed=$false;error=$_.Exception.Message}}

try{
    $snapshot=New-Snapshot;$api=New-MockApi $snapshot;$digest=Get-LocalSqlLoopbackRollbackSnapshotDigest $snapshot
    $r=Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $snapshot -ExpectedSnapshotSha256 $digest -PolicySha256 ('0'*64) -Api $api
    Assert-Equal 0 $script:readCount 'policy before observation';Assert-Equal 0 $r.mutationsAttempted 'policy before mutation';Assert-Contains 'rollback-contract-or-execution-error' $r.blockers 'policy fail closed'
    $results+=@{name='policy-digest-mismatch';passed=$true}
}catch{$results+=@{name='policy-digest-mismatch';passed=$false;error=$_.Exception.Message}}

foreach($case in @(
    @{name='inventory-extra';mutate={param($s)$s.entries+=([ordered]@{name='IP6';address='10.0.0.6';active=1;enabled=0;tcpDynamicPorts='';tcpPort=''})}},
    @{name='inventory-missing';mutate={param($s)$s.entries=@($s.entries|Where-Object{$_.name-cne'IP4'})}},
    @{name='inventory-address-drift';mutate={param($s)$s.entries[0].address='fe80::2'}},
    @{name='inventory-active-drift';mutate={param($s)$s.entries[0].active=0}}
)){
    try{$snapshot=New-Snapshot;$current=Copy-Value $snapshot;& $case.mutate $current;$r=Invoke-Case $snapshot $current;Assert-Equal 0 $r.mutationsAttempted 'inventory drift before mutation';Assert-Contains 'rollback-contract-or-execution-error' $r.blockers 'inventory ownership';$results+=@{name=$case.name;passed=$true}}catch{$results+=@{name=$case.name;passed=$false;error=$_.Exception.Message}}
}

foreach($case in @(
    @{name='snapshot-unknown-member';mutate={param($s)$s|Add-Member -NotePropertyName surprise -NotePropertyValue 1}},
    @{name='snapshot-duplicate-name';mutate={param($s)$s.entries[4].name='IP4'}},
    @{name='snapshot-duplicate-address';mutate={param($s)$s.entries[4].address='::1'}},
    @{name='snapshot-invalid-boolean';mutate={param($s)$s.entries[0].enabled=2}}
)){
    try{$snapshot=Copy-Value (New-Snapshot);& $case.mutate $snapshot;$api=New-MockApi (New-Snapshot);$r=Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $snapshot -ExpectedSnapshotSha256 ('0'*64) -PolicySha256 $script:LocalSqlLoopbackRollbackPolicySha256 -Api $api;Assert-Equal 0 $script:readCount 'invalid snapshot before observation';Assert-Equal 0 $r.mutationsAttempted 'invalid snapshot before mutation';Assert-Contains 'rollback-contract-or-execution-error' $r.blockers 'invalid snapshot fail closed';$results+=@{name=$case.name;passed=$true}}catch{$results+=@{name=$case.name;passed=$false;error=$_.Exception.Message}}
}

try{
    $snapshot=New-Snapshot;$current=New-StagedState;$api=New-MockApi $current;$script:failStep='entry:IP2';$digest=Get-LocalSqlLoopbackRollbackSnapshotDigest $snapshot
    $r=Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $snapshot -ExpectedSnapshotSha256 $digest -PolicySha256 $script:LocalSqlLoopbackRollbackPolicySha256 -Api $api
    Assert-Equal 'rollback-failed-stopped-no-fallback' $r.status 'mutation failure';Assert-Equal $false $r.fallbackAttempted 'no fallback';Assert-Equal 3 $r.mutationsAttempted 'stop on failed mutation';Assert-Equal 2 $r.mutationsCompleted 'only completed recorded';Assert-Equal $true $r.restartRequired 'attempted mutation is conservatively restart-relevant';Assert-Equal $false $r.readyForSeparatelyApprovedRestart 'failed mutation never grants restart readiness';Assert-Equal 1 $script:readCount 'no readback after failure'
    $results+=@{name='mutation-failure-stops';passed=$true}
}catch{$results+=@{name='mutation-failure-stops';passed=$false;error=$_.Exception.Message}}

try{
    $snapshot=New-Snapshot;$api=New-MockApi (New-StagedState);$script:readbackDrift={param($o)$o.protocol.ipAllTcpPort='9999'};$digest=Get-LocalSqlLoopbackRollbackSnapshotDigest $snapshot
    $r=Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $snapshot -ExpectedSnapshotSha256 $digest -PolicySha256 $script:LocalSqlLoopbackRollbackPolicySha256 -Api $api
    Assert-Equal 'rollback-failed-stopped-no-fallback' $r.status 'readback mismatch fails';Assert-Equal $false $r.readyForSeparatelyApprovedRestart 'failed readback blocks restart readiness';Assert-Equal $false $r.fallbackAttempted 'no readback fallback'
    $results+=@{name='readback-mismatch';passed=$true}
}catch{$results+=@{name='readback-mismatch';passed=$false;error=$_.Exception.Message}}
try{
    $snapshot=New-Snapshot;$api=New-MockApi (New-StagedState);$script:readbackDrift={param($o)$o.ipEntries+=([pscustomobject]@{name='IP6';address='10.0.0.6';active=1;enabled=0;tcpDynamicPorts='';tcpPort=''})};$digest=Get-LocalSqlLoopbackRollbackSnapshotDigest $snapshot
    $r=Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $snapshot -ExpectedSnapshotSha256 $digest -PolicySha256 $script:LocalSqlLoopbackRollbackPolicySha256 -Api $api
    Assert-Equal 'rollback-failed-stopped-no-fallback' $r.status 'readback inventory drift fails';Assert-Equal $false $r.readyForSeparatelyApprovedRestart 'readback inventory drift blocks restart readiness';Assert-Contains 'rollback-contract-or-execution-error' $r.blockers 'readback inventory fail closed'
    $results+=@{name='readback-inventory-extra';passed=$true}
}catch{$results+=@{name='readback-inventory-extra';passed=$false;error=$_.Exception.Message}}

try{
    $snapshot=New-Snapshot;$api=New-MockApi $snapshot;$api.Remove('SetIpAll');$digest=Get-LocalSqlLoopbackRollbackSnapshotDigest $snapshot
    $r=Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $snapshot -ExpectedSnapshotSha256 $digest -PolicySha256 $script:LocalSqlLoopbackRollbackPolicySha256 -Api $api
    Assert-Equal 0 $script:readCount 'API validation before observation';Assert-Equal 0 $r.mutationsAttempted 'API validation before mutation'
    $results+=@{name='missing-api-method';passed=$true}
}catch{$results+=@{name='missing-api-method';passed=$false;error=$_.Exception.Message}}

try{
    $a=New-Snapshot;$b=Copy-Value $a;[array]::Reverse($b.entries);Assert-Equal (Get-LocalSqlLoopbackRollbackSnapshotDigest $a) (Get-LocalSqlLoopbackRollbackSnapshotDigest $b) 'snapshot digest stable by entry order'
    $results+=@{name='stable-snapshot-digest';passed=$true}
}catch{$results+=@{name='stable-snapshot-digest';passed=$false;error=$_.Exception.Message}}

try{
    $protocol=[pscustomobject]@{instanceName='MSSQLSERVER';instanceId='MSSQL16.MSSQLSERVER';protocolName='Tcp';enabled=0;listenOnAllIPs=1;ipAllDynamicPorts='';ipAllTcpPort='1433'}
    $entries=@((New-Snapshot).entries|ForEach-Object{[pscustomobject]@{name=$_.name;address=$_.address;active=$_.active;enabled=$_.enabled;tcpDynamicPorts=$_.tcpDynamicPorts;tcpPort=$_.tcpPort}})
    $plannerSnapshot=New-LocalSqlLoopbackSnapshot -Protocol $protocol -IpEntries $entries
    Assert-Equal (Get-LocalSqlLoopbackSnapshotDigest $plannerSnapshot) (Get-LocalSqlLoopbackRollbackSnapshotDigest $plannerSnapshot) 'planner and rollback digest contract'
    $results+=@{name='planner-digest-compatibility';passed=$true}
}catch{$results+=@{name='planner-digest-compatibility';passed=$false;error=$_.Exception.Message}}

try{
    $source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\Invoke-LocalSqlLoopbackSnapshotRollback.ps1'))
    foreach($forbidden in @('Get-CimInstance','Set-ItemProperty','Restart-Service','Invoke-Sqlcmd','sqlcmd.exe','New-CimSession')){Assert-True ($source-cnotmatch [regex]::Escape($forbidden)) "live adapter command forbidden in injected-only contract: $forbidden"}
    $results+=@{name='no-live-adapter-commands';passed=$true}
}catch{$results+=@{name='no-live-adapter-commands';passed=$false;error=$_.Exception.Message}}

$failed=@($results|Where-Object{-not$_.passed})
[pscustomobject]@{mode='offline-injected-api-snapshot-rollback-only';tests=$results.Count;failed=$failed.Count;results=$results;liveQueries=0;realWmiMutations=0;serviceRestarts=0;registryWrites=0;certificateAccesses=0;outputDirectoriesCreated=0}|ConvertTo-Json -Depth 8 -Compress
if($failed.Count){exit 1}