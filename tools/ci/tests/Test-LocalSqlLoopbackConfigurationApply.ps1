#Requires -Version 7.0

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\Invoke-LocalSqlLoopbackConfigurationApply.ps1')
. (Join-Path $PSScriptRoot '..\Get-LocalSqlLoopbackConfigurationPlan.ps1')

$results = @()
function Assert-Equal($Expected,$Actual,[string]$Message){if($Expected-ne$Actual){throw "$Message expected=[$Expected] actual=[$Actual]"}}
function Assert-True([bool]$Value,[string]$Message){if(-not$Value){throw $Message}}
function Assert-Contains($Expected,$Values,[string]$Message){if($Expected-notin@($Values)){throw "$Message missing=[$Expected] values=[$(@($Values)-join ',')]"}}
function Assert-Sequence($Expected,$Actual,[string]$Message){$e=@($Expected)-join "`n";$a=@($Actual)-join "`n";if($e-cne$a){throw "$Message expected=[$(@($Expected)-join ',')] actual=[$(@($Actual)-join ',')]"}}
function Copy-Value($Value){return ($Value|ConvertTo-Json -Depth 30|ConvertFrom-Json -Depth 30)}

function New-BaseObservation {
    return [pscustomobject]@{
        sqlService=[pscustomobject]@{name='MSSQLSERVER';state='Running';startMode='Auto';processId=[uint32]4242}
        protocol=[pscustomobject]@{instanceName='MSSQLSERVER';instanceId='MSSQL16.MSSQLSERVER';protocolName='Tcp';enabled=0;listenOnAllIPs=1;ipAllDynamicPorts='';ipAllTcpPort='1433'}
        ipEntries=@(
            [pscustomobject]@{name='IP1';address='fe80::1';active=1;enabled=1;tcpDynamicPorts='';tcpPort='1433'},
            [pscustomobject]@{name='IP2';address='26.26.26.1';active=1;enabled=1;tcpDynamicPorts='';tcpPort='1433'},
            [pscustomobject]@{name='IP3';address='192.168.0.21';active=1;enabled=1;tcpDynamicPorts='';tcpPort='1433'},
            [pscustomobject]@{name='IP4';address='::1';active=1;enabled=1;tcpDynamicPorts='';tcpPort='1433'},
            [pscustomobject]@{name='IP5';address='127.0.0.1';active=1;enabled=0;tcpDynamicPorts='0';tcpPort=''}
        )
        listeners=@()
    }
}

function New-ReadyPlan {
    $o=New-BaseObservation
    $plan=Resolve-LocalSqlLoopbackConfigurationPlan -PolicySha256 $script:LocalSqlLoopbackPolicySha256 -SqlService $o.sqlService -Protocol $o.protocol -IpEntries $o.ipEntries -Listeners $o.listeners
    if([string]$plan.state-cne'change-plan-ready'){throw "test fixture failed to produce a ready plan: $($plan|ConvertTo-Json -Depth 8 -Compress)"}
    return $plan
}

function Convert-SnapshotToApplyObservation($Snapshot,[object]$Service,[object[]]$Listeners){
    return [pscustomobject]@{
        sqlService=Copy-Value $Service
        protocol=[pscustomobject]@{
            instanceName=[string]$Snapshot.instanceName;instanceId=[string]$Snapshot.instanceId;protocolName=[string]$Snapshot.protocolName
            enabled=[int]$Snapshot.enabled;listenOnAllIPs=[int]$Snapshot.listenOnAllIPs
            ipAllDynamicPorts=[string]$Snapshot.ipAll.tcpDynamicPorts;ipAllTcpPort=[string]$Snapshot.ipAll.tcpPort
        }
        ipEntries=@($Snapshot.entries|ForEach-Object{[pscustomobject]@{name=[string]$_.name;address=[string]$_.address;active=[int]$_.active;enabled=[int]$_.enabled;tcpDynamicPorts=[string]$_.tcpDynamicPorts;tcpPort=[string]$_.tcpPort}})
        listeners=@($Listeners|ForEach-Object{Copy-Value $_})
    }
}

$script:mockState=$null
$script:mockService=$null
$script:mockListeners=@()
$script:mockCalls=@()
$script:readCount=0
$script:failStep=$null
$script:readbackDrift=$null
function New-MockApplyApi($InitialSnapshot,[object]$Service=$null,[object[]]$Listeners=@()){
    $script:mockState=Copy-Value $InitialSnapshot
    $script:mockService=if($null-eq$Service){[pscustomobject]@{name='MSSQLSERVER';state='Running';startMode='Auto';processId=[uint32]4242}}else{Copy-Value $Service}
    $script:mockListeners=@($Listeners|ForEach-Object{Copy-Value $_})
    $script:mockCalls=@();$script:readCount=0;$script:failStep=$null;$script:readbackDrift=$null
    return @{
        ReadObservation={
            $script:readCount++
            $value=Convert-SnapshotToApplyObservation (Copy-Value $script:mockState) $script:mockService $script:mockListeners
            if($script:readCount-ge2 -and $null-ne$script:readbackDrift){& $script:readbackDrift $value}
            return $value
        }
        SetProtocolEnabled={param([int]$Enabled)
            $step="protocol:$Enabled";$script:mockCalls+=$step;if($script:failStep-ceq$step){throw 'injected apply mutation failure'};$script:mockState.enabled=$Enabled
        }
        SetIpEntry={param([string]$Name,[string]$Address,[int]$Active,[int]$Enabled,[string]$Dynamic,[string]$Port)
            $step="entry:$Name";$script:mockCalls+=$step;if($script:failStep-ceq$step){throw 'injected apply mutation failure'}
            $entry=@($script:mockState.entries|Where-Object{[string]$_.name-ceq$Name});if($entry.Count-ne1){throw 'mock apply inventory mismatch'}
            if([string]$entry[0].address-cne$Address -or [int]$entry[0].active-ne$Active){throw 'mock apply identity mutation refused'}
            $entry[0].enabled=$Enabled;$entry[0].tcpDynamicPorts=$Dynamic;$entry[0].tcpPort=$Port
        }
        SetListenOnAllIPs={param([int]$Value)
            $step="listen:$Value";$script:mockCalls+=$step;if($script:failStep-ceq$step){throw 'injected apply mutation failure'};$script:mockState.listenOnAllIPs=$Value
        }
        SetIpAll={param([string]$Dynamic,[string]$Port)
            $step="ipall:$Dynamic`:$Port";$script:mockCalls+=$step;if($script:failStep-ceq$step){throw 'injected apply mutation failure'};$script:mockState.ipAll.tcpDynamicPorts=$Dynamic;$script:mockState.ipAll.tcpPort=$Port
        }
    }
}

function Invoke-ApplyCase($Plan,[Collections.IDictionary]$Api=$null,[string]$ExpectedDigest=$null,[string]$PolicyDigest=$null){
    if([string]::IsNullOrEmpty($ExpectedDigest)){$ExpectedDigest=[string]$Plan.preChangeSnapshotSha256}
    if([string]::IsNullOrEmpty($PolicyDigest)){$PolicyDigest=$script:LocalSqlLoopbackApplyPolicySha256}
    if($null-eq$Api){$Api=New-MockApplyApi $Plan.preChangeSnapshot}
    return Invoke-LocalSqlLoopbackConfigurationApply -Plan $Plan -ExpectedSnapshotSha256 $ExpectedDigest -PolicySha256 $PolicyDigest -Api $Api
}

try{
    $plan=New-ReadyPlan;$api=New-MockApplyApi $plan.preChangeSnapshot;$r=Invoke-ApplyCase $plan $api
    Assert-Equal 'apply-complete-stopped-before-restart' $r.status 'successful injected apply status'
    Assert-Equal 'staged-awaiting-separately-approved-restart' $r.state 'successful injected apply state'
    Assert-Sequence @('entry:IP1','entry:IP2','entry:IP3','entry:IP4','listen:0','ipall::','entry:IP5','protocol:1') $script:mockCalls 'apply mutation order'
    Assert-Sequence @('configure-non-loopback-entry:IP1','configure-non-loopback-entry:IP2','configure-non-loopback-entry:IP3','configure-non-loopback-entry:IP4','set-listen-on-all-ips:0','clear-ipall-ports','configure-loopback-entry:IP5','enable-tcp-protocol-last') $r.executedSteps 'reported apply order'
    Assert-Equal 8 $r.mutationsAttempted 'all mutations attempted';Assert-Equal 8 $r.mutationsCompleted 'all mutations completed';Assert-Equal 2 $script:readCount 'preflight and readback only'
    Assert-Equal $true $r.restartRequired 'staged changes require restart';Assert-Equal $true $r.readyForSeparatelyApprovedRestart 'successful staging may request separate restart approval'
    Assert-Equal 'none' $r.serviceRestart 'must stop before restart';Assert-Equal 'none' $r.sqlQuery 'must not query SQL';Assert-Equal 'none' $r.registryWrite 'must not write registry directly';Assert-Equal $false $r.fallbackAttempted 'must not fall back'
    Assert-Equal (Get-LocalSqlLoopbackRollbackSnapshotDigest (New-LocalSqlLoopbackApplyTargetSnapshot $plan.preChangeSnapshot)) $r.stagedConfigurationSha256 'staged digest exact'
    $results+=@{name='planner-generated-plan-stages-exact-target';passed=$true}
}catch{$results+=@{name='planner-generated-plan-stages-exact-target';passed=$false;error=$_.Exception.Message}}

foreach($case in @(
    @{name='policy-digest-mismatch';prepare={param($p,$a) @{expected=$p.preChangeSnapshotSha256;policy=('0'*64)}};message='policy hash'},
    @{name='snapshot-digest-mismatch';prepare={param($p,$a) @{expected=('0'*64);policy=$script:LocalSqlLoopbackApplyPolicySha256}};message='snapshot digest'}
)){
    try{$plan=New-ReadyPlan;$api=New-MockApplyApi $plan.preChangeSnapshot;$args=& $case.prepare $plan $api;$r=Invoke-ApplyCase $plan $api $args.expected $args.policy;Assert-Equal 'apply-failed-stopped-no-fallback' $r.status $case.message;Assert-Equal 0 $script:readCount "$($case.name) before observation";Assert-Equal 0 $r.mutationsAttempted "$($case.name) before mutation";$results+=@{name=$case.name;passed=$true}}catch{$results+=@{name=$case.name;passed=$false;error=$_.Exception.Message}}
}

$planDrifts=@(
    @{name='plan-provider-drift';mutate={param($p)$p.provider='other'}},
    @{name='plan-namespace-drift';mutate={param($p)$p.providerNamespace='root/other'}},
    @{name='plan-state-drift';mutate={param($p)$p.state='already-converged-no-change'}},
    @{name='plan-readiness-drift';mutate={param($p)$p.readyForSeparatelyApprovedApply=$false}},
    @{name='plan-mutation-marker-drift';mutate={param($p)$p.wmiMutation='performed'}},
    @{name='plan-sql-query-marker-drift';mutate={param($p)$p.sqlQuery='performed'}},
    @{name='plan-certificate-marker-drift';mutate={param($p)$p.certificateOrStoreAccess='performed'}},
    @{name='plan-crm-marker-drift';mutate={param($p)$p.crmDataAccess='performed'}},
    @{name='plan-restart-readiness-drift';mutate={param($p)$p.readyForSeparatelyApprovedRestart=$true}},
    @{name='plan-convergence-marker-drift';mutate={param($p)$p.alreadyConverged=$true}},
    @{name='plan-live-acceptance-drift';mutate={param($p)$p.liveProductionAcceptance='accepted'}},
    @{name='plan-target-entry-drift';mutate={param($p)$p.targetEntry.name='IP4'}},
    @{name='plan-extra-member';mutate={param($p)$p|Add-Member -NotePropertyName unexpected -NotePropertyValue 'drift'}},
    @{name='planned-changes-missing';mutate={param($p)$p.plannedChanges=@($p.plannedChanges|Select-Object -Skip 1)}},
    @{name='planned-changes-extra';mutate={param($p)$p.plannedChanges=@($p.plannedChanges)+@('extra-change')}},
    @{name='planned-changes-reordered';mutate={param($p)$a=@($p.plannedChanges);$first=$a[0];$a[0]=$a[1];$a[1]=$first;$p.plannedChanges=$a}},
    @{name='apply-sequence-missing';mutate={param($p)$p.applySequence=@($p.applySequence|Select-Object -Skip 1)}},
    @{name='apply-sequence-extra';mutate={param($p)$p.applySequence=@($p.applySequence)+@('extra-step')}},
    @{name='apply-sequence-reordered';mutate={param($p)$a=@($p.applySequence);$first=$a[0];$a[0]=$a[1];$a[1]=$first;$p.applySequence=$a}},
    @{name='rollback-sequence-reordered';mutate={param($p)$a=@($p.rollbackSequence);$first=$a[0];$a[0]=$a[1];$a[1]=$first;$p.rollbackSequence=$a}}
)
foreach($case in $planDrifts){
    try{$plan=Copy-Value (New-ReadyPlan);& $case.mutate $plan;$api=New-MockApplyApi $plan.preChangeSnapshot;$r=Invoke-ApplyCase $plan $api;Assert-Equal 'apply-failed-stopped-no-fallback' $r.status $case.name;Assert-Equal 0 $script:readCount "$($case.name) before observation";Assert-Equal 0 $r.mutationsAttempted "$($case.name) before mutation";$results+=@{name=$case.name;passed=$true}}catch{$results+=@{name=$case.name;passed=$false;error=$_.Exception.Message}}
}

$preflightDrifts=@(
    @{name='preflight-configuration-drift';mutate={param($s)$s.listenOnAllIPs=0}},
    @{name='preflight-inventory-missing';mutate={param($s)$s.entries=@($s.entries|Where-Object{$_.name-cne'IP2'})}},
    @{name='preflight-inventory-new';mutate={param($s)$s.entries+=([pscustomobject]@{name='IP6';address='10.0.0.6';active=1;enabled=0;tcpDynamicPorts='';tcpPort=''})}},
    @{name='preflight-address-drift';mutate={param($s)@($s.entries|Where-Object{$_.name-ceq'IP2'})[0].address='10.10.10.10'}},
    @{name='preflight-active-drift';mutate={param($s)@($s.entries|Where-Object{$_.name-ceq'IP2'})[0].active=0}},
    @{name='preflight-duplicate-name';mutate={param($s)@($s.entries|Where-Object{$_.name-ceq'IP2'})[0].name='IP1'}},
    @{name='preflight-duplicate-address';mutate={param($s)@($s.entries|Where-Object{$_.name-ceq'IP2'})[0].address='fe80::1'}}
)
foreach($case in $preflightDrifts){
    try{$plan=New-ReadyPlan;$state=Copy-Value $plan.preChangeSnapshot;& $case.mutate $state;$api=New-MockApplyApi $state;$r=Invoke-ApplyCase $plan $api;Assert-Equal 'apply-failed-stopped-no-fallback' $r.status $case.name;Assert-Equal 1 $script:readCount "$($case.name) one preflight read";Assert-Equal 0 $r.mutationsAttempted "$($case.name) before mutation";Assert-Equal $false $r.readyForSeparatelyApprovedRestart "$($case.name) no restart readiness";$results+=@{name=$case.name;passed=$true}}catch{$results+=@{name=$case.name;passed=$false;error=$_.Exception.Message}}
}

$environmentDrifts=@(
    @{name='service-stopped';service=[pscustomobject]@{name='MSSQLSERVER';state='Stopped';startMode='Auto';processId=[uint32]0};listeners=@()},
    @{name='wildcard-listener';service=[pscustomobject]@{name='MSSQLSERVER';state='Running';startMode='Auto';processId=[uint32]4242};listeners=@([pscustomobject]@{localAddress='0.0.0.0';localPort=[uint16]1433;owningProcess=[uint32]4242})},
    @{name='non-loopback-listener';service=[pscustomobject]@{name='MSSQLSERVER';state='Running';startMode='Auto';processId=[uint32]4242};listeners=@([pscustomobject]@{localAddress='192.168.0.21';localPort=[uint16]1433;owningProcess=[uint32]4242})},
    @{name='wrong-owner-listener';service=[pscustomobject]@{name='MSSQLSERVER';state='Running';startMode='Auto';processId=[uint32]4242};listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=[uint16]1433;owningProcess=[uint32]9999})}
)
foreach($case in $environmentDrifts){
    try{$plan=New-ReadyPlan;$api=New-MockApplyApi $plan.preChangeSnapshot $case.service $case.listeners;$r=Invoke-ApplyCase $plan $api;Assert-Equal 'apply-failed-stopped-no-fallback' $r.status $case.name;Assert-Equal 1 $script:readCount "$($case.name) one preflight read";Assert-Equal 0 $r.mutationsAttempted "$($case.name) before mutation";$results+=@{name=$case.name;passed=$true}}catch{$results+=@{name=$case.name;passed=$false;error=$_.Exception.Message}}
}

try{$plan=New-ReadyPlan;$api=New-MockApplyApi $plan.preChangeSnapshot;$script:failStep='entry:IP2';$r=Invoke-ApplyCase $plan $api;Assert-Equal 'apply-failed-stopped-no-fallback' $r.status 'mutation failure status';Assert-Equal 2 $r.mutationsAttempted 'attempt includes failed mutation';Assert-Equal 1 $r.mutationsCompleted 'only prior mutation completed';Assert-Equal $true $r.restartRequired 'partial mutation conservatively restart relevant';Assert-Equal $false $r.readyForSeparatelyApprovedRestart 'failed mutation never grants restart readiness';Assert-Equal 1 $script:readCount 'no readback after mutation failure';Assert-Equal $false $r.fallbackAttempted 'no mutation fallback';$results+=@{name='mutation-failure-stops';passed=$true}}catch{$results+=@{name='mutation-failure-stops';passed=$false;error=$_.Exception.Message}}

try{$plan=New-ReadyPlan;$api=New-MockApplyApi $plan.preChangeSnapshot;$script:readbackDrift={param($o)$o.protocol.ipAllTcpPort='9999'};$r=Invoke-ApplyCase $plan $api;Assert-Equal 'apply-failed-stopped-no-fallback' $r.status 'readback configuration drift';Assert-Equal 8 $r.mutationsCompleted 'all mutations precede readback drift';Assert-Equal $true $r.restartRequired 'staged mutation remains restart relevant';Assert-Equal $false $r.readyForSeparatelyApprovedRestart 'failed readback blocks restart readiness';$results+=@{name='readback-configuration-drift';passed=$true}}catch{$results+=@{name='readback-configuration-drift';passed=$false;error=$_.Exception.Message}}
try{$plan=New-ReadyPlan;$api=New-MockApplyApi $plan.preChangeSnapshot;$script:readbackDrift={param($o)$o.ipEntries+=([pscustomobject]@{name='IP6';address='10.0.0.6';active=1;enabled=0;tcpDynamicPorts='';tcpPort=''})};$r=Invoke-ApplyCase $plan $api;Assert-Equal 'apply-failed-stopped-no-fallback' $r.status 'readback inventory drift';Assert-Equal $false $r.readyForSeparatelyApprovedRestart 'readback inventory drift blocks restart readiness';Assert-Contains 'apply-contract-or-execution-error' $r.blockers 'readback inventory fail closed';$results+=@{name='readback-inventory-drift';passed=$true}}catch{$results+=@{name='readback-inventory-drift';passed=$false;error=$_.Exception.Message}}

try{$plan=New-ReadyPlan;$api=New-MockApplyApi $plan.preChangeSnapshot;$api.Remove('SetIpAll');$r=Invoke-ApplyCase $plan $api;Assert-Equal 0 $script:readCount 'API validation before observation';Assert-Equal 0 $r.mutationsAttempted 'API validation before mutation';Assert-Equal 'apply-failed-stopped-no-fallback' $r.status 'missing API method';$results+=@{name='missing-api-method';passed=$true}}catch{$results+=@{name='missing-api-method';passed=$false;error=$_.Exception.Message}}

try{$plan=New-ReadyPlan;$plannerDigest=Get-LocalSqlLoopbackSnapshotDigest $plan.preChangeSnapshot;$rollbackDigest=Get-LocalSqlLoopbackRollbackSnapshotDigest $plan.preChangeSnapshot;Assert-Equal $plannerDigest $rollbackDigest 'planner and rollback pre-change digest';$target=New-LocalSqlLoopbackApplyTargetSnapshot $plan.preChangeSnapshot;Assert-Equal (Get-LocalSqlLoopbackRollbackSnapshotDigest $target) (Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot (New-LocalSqlLoopbackApplyTargetSnapshot $plan.preChangeSnapshot)) 'apply target digest stable';$results+=@{name='planner-rollback-apply-digest-compatibility';passed=$true}}catch{$results+=@{name='planner-rollback-apply-digest-compatibility';passed=$false;error=$_.Exception.Message}}

try{
    $source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\Invoke-LocalSqlLoopbackConfigurationApply.ps1'))
    foreach($forbidden in @('Get-CimInstance','Set-CimInstance','Invoke-CimMethod','New-CimSession','Get-ItemProperty','Set-ItemProperty','Restart-Service','Start-Service','Stop-Service','Invoke-Sqlcmd','sqlcmd.exe','sc.exe','net.exe')){Assert-True ($source-cnotmatch [regex]::Escape($forbidden)) "live adapter or side-effect command forbidden in injected-only apply contract: $forbidden"}
    Assert-True ($source-cnotmatch 'function\s+New-LocalSqlLoopbackConfigurationApplyApi') 'apply contract must not own a default live adapter'
    $results+=@{name='no-live-adapter-or-side-effect-commands';passed=$true}
}catch{$results+=@{name='no-live-adapter-or-side-effect-commands';passed=$false;error=$_.Exception.Message}}

$failed=@($results|Where-Object{-not$_.passed})
[pscustomobject]@{mode='offline-injected-api-loopback-configuration-apply-only';tests=$results.Count;failed=$failed.Count;results=$results;liveQueries=0;realWmiMutations=0;serviceRestarts=0;registryWrites=0;certificateAccesses=0;outputDirectoriesCreated=0}|ConvertTo-Json -Depth 8 -Compress
if($failed.Count){exit 1}
