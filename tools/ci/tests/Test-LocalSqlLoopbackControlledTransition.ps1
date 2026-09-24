#Requires -Version 7.0

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\Invoke-LocalSqlLoopbackControlledTransition.ps1')
. (Join-Path $PSScriptRoot '..\Get-LocalSqlLoopbackConfigurationPlan.ps1')

$results = @()
function Assert-Equal($Expected,$Actual,[string]$Message){if($Expected-ne$Actual){throw "$Message expected=[$Expected] actual=[$Actual]"}}
function Assert-True([bool]$Value,[string]$Message){if(-not$Value){throw $Message}}
function Assert-Contains($Expected,$Values,[string]$Message){if($Expected-notin@($Values)){throw "$Message missing=[$Expected] values=[$(@($Values)-join ',')]"}}
function Copy-Value($Value){return ($Value|ConvertTo-Json -Depth 30 -Compress|ConvertFrom-Json -Depth 30)}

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
    if([string]$plan.state-cne'change-plan-ready'){throw 'The transition fixture did not produce a ready plan.'}
    return $plan
}

$script:state=$null
$script:service=$null
$script:listeners=@()
$script:configurationCalls=@()
$script:restartCalls=@()
$script:readCount=0
$script:primaryMode='success'
$script:recoveryMode='success'
$script:applyFailureStep=$null
$script:rollbackFailure=$false
$script:applyPreflightDrift=$false
$script:recoveryObservationDrift=$false

function Reset-MockState {
    $base=New-BaseObservation
    $script:state=ConvertTo-LocalSqlLoopbackRollbackObservationSnapshot -Observation ([pscustomobject]@{protocol=$base.protocol;ipEntries=$base.ipEntries})
    $script:service=Copy-Value $base.sqlService
    $script:listeners=@()
    $script:configurationCalls=@()
    $script:restartCalls=@()
    $script:readCount=0
    $script:primaryMode='success'
    $script:recoveryMode='success'
    $script:applyFailureStep=$null
    $script:rollbackFailure=$false
    $script:applyPreflightDrift=$false
    $script:recoveryObservationDrift=$false
}

function Get-MockObservation {
    $script:readCount++
    $snapshot=Copy-Value $script:state
    if($script:applyPreflightDrift -and $script:readCount-eq2){$snapshot.listenOnAllIPs=0}
    $listeners=@($script:listeners|ForEach-Object{Copy-Value $_})
    if($script:recoveryObservationDrift -and $script:restartCalls.Count-ge2){
        $listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=[uint16]1433;owningProcess=[uint32]$script:service.processId})
    }
    return [pscustomobject]@{
        sqlService=Copy-Value $script:service
        protocol=[pscustomobject]@{
            instanceName=[string]$snapshot.instanceName;instanceId=[string]$snapshot.instanceId;protocolName=[string]$snapshot.protocolName
            enabled=[int]$snapshot.enabled;listenOnAllIPs=[int]$snapshot.listenOnAllIPs
            ipAllDynamicPorts=[string]$snapshot.ipAll.tcpDynamicPorts;ipAllTcpPort=[string]$snapshot.ipAll.tcpPort
        }
        ipEntries=@($snapshot.entries|ForEach-Object{[pscustomobject]@{name=[string]$_.name;address=[string]$_.address;active=[int]$_.active;enabled=[int]$_.enabled;tcpDynamicPorts=[string]$_.tcpDynamicPorts;tcpPort=[string]$_.tcpPort}})
        listeners=$listeners
    }
}

function New-MockConfigurationApi {
    return @{
        ReadObservation={$script:configurationCalls+='read';Get-MockObservation}
        ReadConfiguration={$script:configurationCalls+='read-config';$o=Get-MockObservation;[pscustomobject]@{protocol=$o.protocol;ipEntries=$o.ipEntries}}
        SetProtocolEnabled={param([int]$Enabled)
            $step="protocol:$Enabled";$script:configurationCalls+=$step
            if($script:rollbackFailure -and $Enabled-eq0){throw 'injected rollback failure'}
            if($script:applyFailureStep-ceq$step){throw 'injected apply failure'}
            $script:state.enabled=$Enabled
        }
        SetIpEntry={param([string]$Name,[string]$Address,[int]$Active,[int]$Enabled,[string]$Dynamic,[string]$Port)
            $step="entry:$Name";$script:configurationCalls+=$step
            if($script:applyFailureStep-ceq$step){$script:applyFailureStep=$null;throw 'injected apply failure'}
            $entry=@($script:state.entries|Where-Object{[string]$_.name-ceq$Name})
            if($entry.Count-ne1 -or [string]$entry[0].address-cne$Address -or [int]$entry[0].active-ne$Active){throw 'mock entry identity drift'}
            $entry[0].enabled=$Enabled;$entry[0].tcpDynamicPorts=$Dynamic;$entry[0].tcpPort=$Port
        }
        SetListenOnAllIPs={param([int]$Enabled)
            $step="listen:$Enabled";$script:configurationCalls+=$step
            if($script:applyFailureStep-ceq$step){throw 'injected apply failure'}
            $script:state.listenOnAllIPs=$Enabled
        }
        SetIpAll={param([string]$Dynamic,[string]$Port)
            $step='ipall';$script:configurationCalls+=$step
            if($script:applyFailureStep-ceq$step){throw 'injected apply failure'}
            $script:state.ipAll.tcpDynamicPorts=$Dynamic;$script:state.ipAll.tcpPort=$Port
        }
    }
}

function Set-RuntimeListenersFromConfiguration([string]$Mode){
    $loopback=@($script:state.entries|Where-Object{[string]$_.address-ceq'127.0.0.1'})[0]
    if($Mode-ceq'runtime-missing'){$script:listeners=@();return}
    if($Mode-ceq'runtime-wildcard'){$script:listeners=@([pscustomobject]@{localAddress='0.0.0.0';localPort=[uint16]1433;owningProcess=[uint32]$script:service.processId});return}
    if([int]$script:state.enabled-eq1 -and [int]$script:state.listenOnAllIPs-eq0 -and [int]$loopback.enabled-eq1 -and [string]$loopback.tcpPort-ceq'1433'){
        $script:listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=[uint16]1433;owningProcess=[uint32]$script:service.processId})
    }else{$script:listeners=@()}
}

function New-MockControlApi {
    return @{
        RestartSqlService={param([int]$Attempt)
            $mode=$(if($Attempt-eq1){$script:primaryMode}else{$script:recoveryMode})
            $previous=[uint32]$script:service.processId
            $current=[uint32](5000+$Attempt)
            $script:restartCalls+="restart:${Attempt}:$mode"
            if($mode-ceq'throw-before'){throw 'injected restart failure before result'}
            $script:service.processId=$current
            Set-RuntimeListenersFromConfiguration -Mode $mode
            if($mode-ceq'throw-after'){throw 'injected restart failure after possible mutation'}
            $receipt=[ordered]@{schema='coding-agent-local-sql-service-restart-receipt/v1';status='restart-complete';serviceName='MSSQLSERVER';attempt=$Attempt;previousProcessId=$previous;currentProcessId=$current;state='Running';startMode='Auto'}
            if($mode-ceq'bad-schema'){$receipt.schema='wrong/v1'}
            if($mode-ceq'same-pid'){$receipt.currentProcessId=$previous}
            if($mode-ceq'wrong-lineage'){$receipt.previousProcessId=[uint32]9999}
            if($mode-ceq'forged-current'){$receipt.currentProcessId=[uint32](9000+$Attempt)}
            return [pscustomobject]$receipt
        }
    }
}

function Invoke-MockTransition([string]$ExpectedDigest=$null,[hashtable]$ConfigurationApi=$null,[hashtable]$ControlApi=$null){
    $plan=New-ReadyPlan
    if([string]::IsNullOrEmpty($ExpectedDigest)){$ExpectedDigest=[string]$plan.preChangeSnapshotSha256}
    if($null-eq$ConfigurationApi){$ConfigurationApi=New-MockConfigurationApi}
    if($null-eq$ControlApi){$ControlApi=New-MockControlApi}
    return Invoke-LocalSqlLoopbackControlledTransition -Plan $plan -ExpectedSnapshotSha256 $ExpectedDigest -PolicySha256 $script:LocalSqlLoopbackPolicySha256 -ConfigurationApi $ConfigurationApi -ControlApi $ControlApi
}

function Add-Test([string]$Name,[scriptblock]$Body){try{Reset-MockState;&$Body;$script:results+=@{name=$Name;passed=$true}}catch{$script:results+=@{name=$Name;passed=$false;error=$_.Exception.Message}}}

Add-Test 'success-one-restart-runtime-exact' {
    $r=Invoke-MockTransition
    Assert-Equal 'transition-complete-runtime-verified' $r.status 'success status'
    Assert-Equal 'exact' $r.state 'success state'
    Assert-Equal 1 $r.restartAttempts 'one restart'
    Assert-Equal $false $r.rollbackAttempted 'no rollback'
    Assert-Equal 'read-only-runtime-verification-passed' $r.runtimeVerification.status 'runtime passed'
    Assert-Equal 0 @($r.blockers).Count 'no blockers'
}
Add-Test 'primary-throw-after-recovers-baseline' {
    $script:primaryMode='throw-after'
    $r=Invoke-MockTransition
    Assert-Equal 'transition-failed-rolled-back-and-recovered' $r.status 'recovered status'
    Assert-Equal 'baseline-restored-after-failed-transition' $r.state 'recovered state'
    Assert-Equal 2 $r.restartAttempts 'two bounded restarts'
    Assert-Equal $true $r.rollbackAttempted 'rollback attempted'
    Assert-Equal $false $r.manualRecoveryRequired 'automatic recovery proved'
    Assert-Contains 'primary-restart-or-receipt-failed' $r.blockers 'primary fault retained'
}
Add-Test 'runtime-missing-listener-recovers-baseline' {
    $script:primaryMode='runtime-missing'
    $r=Invoke-MockTransition
    Assert-Equal 'transition-failed-rolled-back-and-recovered' $r.status 'runtime recovered status'
    Assert-Contains 'post-restart-runtime-verification-failed' $r.blockers 'runtime blocker retained'
    Assert-Equal 2 $r.restartAttempts 'runtime failure gets one recovery restart'
}
Add-Test 'runtime-wildcard-recovers-baseline' {
    $script:primaryMode='runtime-wildcard'
    $r=Invoke-MockTransition
    Assert-Equal 'transition-failed-rolled-back-and-recovered' $r.status 'wildcard recovered status'
    Assert-Equal $false $r.manualRecoveryRequired 'wildcard automatic recovery proved'
}
Add-Test 'recovery-rollback-failure-requires-manual-action' {
    $script:primaryMode='runtime-missing';$script:rollbackFailure=$true
    $r=Invoke-MockTransition
    Assert-Equal 'transition-failed-stopped-no-fallback' $r.status 'rollback failure status'
    Assert-Contains 'recovery-rollback-failed' $r.blockers 'rollback blocker'
    Assert-Equal $true $r.manualRecoveryRequired 'manual recovery required'
    Assert-Equal 1 $r.restartAttempts 'no unsafe recovery restart'
}
Add-Test 'recovery-restart-failure-requires-manual-action' {
    $script:primaryMode='runtime-missing';$script:recoveryMode='throw-after'
    $r=Invoke-MockTransition
    Assert-Contains 'recovery-restart-or-receipt-failed' $r.blockers 'recovery restart blocker'
    Assert-Equal $true $r.manualRecoveryRequired 'manual after recovery restart failure'
    Assert-Equal 2 $r.restartAttempts 'restart attempts bounded at two'
}
Add-Test 'recovery-observation-drift-requires-manual-action' {
    $script:primaryMode='runtime-missing';$script:recoveryObservationDrift=$true
    $r=Invoke-MockTransition
    Assert-Contains 'recovery-verification-failed' $r.blockers 'recovery verification blocker'
    Assert-Equal $true $r.manualRecoveryRequired 'manual after recovery drift'
}
Add-Test 'baseline-digest-drift-stops-before-mutation' {
    $r=Invoke-MockTransition -ExpectedDigest ('0'*64)
    Assert-Contains 'transition-contract-or-execution-error' $r.blockers 'baseline digest blocker'
    Assert-Equal 0 $r.restartAttempts 'no restart on baseline drift'
    Assert-Equal 0 @($script:configurationCalls|Where-Object{$_-notin@('read')}).Count 'no mutation on baseline drift'
}
Add-Test 'missing-configuration-method-stops-before-read' {
    $api=New-MockConfigurationApi;$api.Remove('SetIpAll')
    $r=Invoke-MockTransition -ConfigurationApi $api
    Assert-Contains 'transition-contract-or-execution-error' $r.blockers 'configuration api blocker'
    Assert-Equal 0 $script:readCount 'no host read before api validation'
}
Add-Test 'missing-control-method-stops-before-read' {
    $r=Invoke-MockTransition -ControlApi @{}
    Assert-Contains 'transition-contract-or-execution-error' $r.blockers 'control api blocker'
    Assert-Equal 0 $script:readCount 'no host read before control validation'
}
Add-Test 'partial-apply-failure-rolls-back-before-any-restart' {
    $script:applyFailureStep='entry:IP2'
    $r=Invoke-MockTransition
    Assert-Equal 'transition-failed-configuration-restored-before-restart' $r.status 'partial apply recovered status'
    Assert-Equal 'apply-failed-baseline-restored-no-restart' $r.state 'partial apply recovered state'
    Assert-Equal 0 $r.restartAttempts 'no restart after apply failure'
    Assert-Equal $true $r.rollbackAttempted 'partial apply rollback'
    Assert-Equal $false $r.manualRecoveryRequired 'baseline proved without restart'
}
Add-Test 'apply-preflight-drift-never-owns-or-rolls-back' {
    $script:applyPreflightDrift=$true
    $r=Invoke-MockTransition
    Assert-Equal 'transition-failed-stopped-no-fallback' $r.status 'preflight drift status'
    Assert-Equal $false $r.rollbackAttempted 'unowned state not rolled back'
    Assert-Equal 0 $r.restartAttempts 'no restart'
    Assert-Equal $false $r.manualRecoveryRequired 'no mutation occurred'
}
Add-Test 'invalid-primary-receipt-recovers' {
    $script:primaryMode='bad-schema'
    $r=Invoke-MockTransition
    Assert-Equal 'transition-failed-rolled-back-and-recovered' $r.status 'bad receipt recovered'
    Assert-Contains 'primary-restart-or-receipt-failed' $r.blockers 'receipt failure retained'
}
Add-Test 'same-pid-primary-receipt-recovers' {
    $script:primaryMode='same-pid'
    $r=Invoke-MockTransition
    Assert-Equal 'transition-failed-rolled-back-and-recovered' $r.status 'same pid recovered'
}
Add-Test 'primary-lineage-mismatch-recovers' {
    $script:primaryMode='wrong-lineage'
    $r=Invoke-MockTransition
    Assert-Equal 'transition-failed-rolled-back-and-recovered' $r.status 'wrong primary lineage recovered'
    Assert-Contains 'primary-restart-or-receipt-failed' $r.blockers 'primary lineage blocker'
}
Add-Test 'primary-receipt-current-pid-must-match-runtime-observation' {
    $script:primaryMode='forged-current'
    $r=Invoke-MockTransition
    Assert-Equal 'transition-failed-rolled-back-and-recovered' $r.status 'forged primary recovered'
    Assert-Contains 'primary-restart-observation-identity-mismatch' $r.blockers 'primary observation identity blocker'
    Assert-Equal 2 $r.restartAttempts 'forged primary triggers bounded recovery'
}
Add-Test 'recovery-receipt-current-pid-must-match-recovered-observation' {
    $script:primaryMode='runtime-missing';$script:recoveryMode='forged-current'
    $r=Invoke-MockTransition
    Assert-Contains 'recovery-restart-observation-identity-mismatch' $r.blockers 'recovery observation identity blocker'
    Assert-Contains 'recovery-verification-failed' $r.blockers 'recovery verification blocker'
    Assert-Equal $true $r.manualRecoveryRequired 'forged recovery receipt requires manual action'
}
Add-Test 'recovery-lineage-mismatch-requires-manual-action' {
    $script:primaryMode='runtime-missing';$script:recoveryMode='wrong-lineage'
    $r=Invoke-MockTransition
    Assert-Contains 'recovery-restart-or-receipt-failed' $r.blockers 'lineage mismatch blocker'
    Assert-Equal $true $r.manualRecoveryRequired 'manual after lineage mismatch'
}
Add-Test 'result-never-claims-production-acceptance' {
    $r=Invoke-MockTransition
    Assert-Equal 'pending' $r.liveProductionAcceptance 'production acceptance remains pending'
    Assert-Equal 'none' $r.registryWrite 'no registry write ownership'
    Assert-Equal 'none' $r.sqlQuery 'no SQL query ownership'
    Assert-Equal 'none' $r.certificateOrStoreAccess 'no certificate access'
    Assert-Equal 'none' $r.crmDataAccess 'no CRM access'
    Assert-Equal $false $r.fallbackAttempted 'no fallback'
}
Add-Test 'source-contains-no-live-adapter-or-retry-loop' {
    $source=Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..\Invoke-LocalSqlLoopbackControlledTransition.ps1')
    foreach($forbidden in @('Restart-Service','Start-Service','Stop-Service','Invoke-CimMethod','Set-CimInstance','Set-ItemProperty','Invoke-Sqlcmd','sqlcmd.exe','while (','while(')){
        Assert-True ($source-cnotmatch [regex]::Escape($forbidden)) "forbidden live adapter or retry loop: $forbidden"
    }
}
Add-Test 'restart-count-never-exceeds-two' {
    $script:primaryMode='runtime-missing';$script:recoveryMode='throw-after'
    $r=Invoke-MockTransition
    Assert-True ($r.restartAttempts-le2) 'bounded restart count'
    Assert-True ($script:restartCalls.Count-le2) 'control API called at most twice'
}

$failed=@($results|Where-Object{-not$_.passed})
[pscustomobject]@{mode='offline-controlled-sql-loopback-transition';tests=$results.Count;failed=$failed.Count;results=$results;liveQueries=0;realWmiMutations=0;realServiceRestarts=0;registryWrites=0;certificateAccesses=0;outputDirectoriesCreated=0}|ConvertTo-Json -Depth 10 -Compress
if($failed.Count){exit 1}