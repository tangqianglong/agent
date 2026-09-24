#Requires -Version 7.0

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\Invoke-LocalSqlLoopbackLiveTransition.ps1')

$results=@()
function Assert-Equal($Expected,$Actual,[string]$Message){if($Expected-ne$Actual){throw "$Message expected=[$Expected] actual=[$Actual]"}}
function Assert-True([bool]$Value,[string]$Message){if(-not$Value){throw $Message}}
function Assert-Contains($Expected,$Values,[string]$Message){if($Expected-notin@($Values)){throw "$Message missing=[$Expected] values=[$(@($Values)-join ',')]"}}
function Assert-NotContains($Expected,$Values,[string]$Message){if($Expected-in@($Values)){throw "$Message unexpected=[$Expected]"}}
function Add-Case([string]$Name,[scriptblock]$Action){try{&$Action;$script:results+=@{name=$Name;passed=$true}}catch{$script:results+=@{name=$Name;passed=$false;error=$_.Exception.Message}}}
function Copy-Value($Value){return ($Value|ConvertTo-Json -Depth 40|ConvertFrom-Json -Depth 40)}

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
function Set-ExactObservation($Observation,[bool]$WithListener=$true){
    $Observation.protocol.enabled=1;$Observation.protocol.listenOnAllIPs=0;$Observation.protocol.ipAllDynamicPorts='';$Observation.protocol.ipAllTcpPort=''
    foreach($entry in $Observation.ipEntries){$entry.enabled=$(if($entry.address-ceq'127.0.0.1'){1}else{0});$entry.tcpDynamicPorts='';$entry.tcpPort=$(if($entry.address-ceq'127.0.0.1'){'1433'}else{''})}
    if($WithListener){
        $Observation.listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=[uint16]1433;owningProcess=[uint32]4242})
    }else{
        $Observation.listeners=[object[]]@()
    }
}
function Reset-Fake {
    $script:observation=New-BaseObservation
    $script:policyHash=$script:LocalSqlLoopbackLivePolicySha256
    $script:policyCalls=0;$script:observationCalls=0;$script:journalCalls=0;$script:controlFactoryCalls=0;$script:transitionCalls=0;$script:setterCalls=0
    $script:leaseAcquireCalls=0;$script:leaseReleaseCalls=0;$script:leaseAcquireFailure=$false;$script:leaseReleaseFailure=$false
    $script:leaseAcquireStatus='transition-lease-acquired';$script:leaseReceiptOverride=$null;$script:leaseReleaseReceiptOverride=$null
    $script:journalFailure=$false;$script:journalReceiptOverride=$null;$script:events=@()
    $script:factoryResult=@{RestartSqlService={param([int]$Attempt);throw 'must not be called by entrypoint unit test'};StartSqlService={param([int]$Attempt);throw 'must not be called by entrypoint unit test'}}
    $script:transitionResult=[pscustomobject]@{
        schema='coding-agent-local-sql-loopback-controlled-transition/v2';status='transition-complete-runtime-verified';state='exact';blockers=@();manualRecoveryRequired=$false
        mutation='attempted-via-injected-api';wmiMutation='delegated-to-injected-api';registryWrite='none';serviceRestart='attempted-via-injected-control-api';serviceStart='none'
        sqlQuery='none';certificateOrStoreAccess='none';crmDataAccess='none';fallbackAttempted=$false;liveProductionAcceptance='pending'
    }
}
function New-FakeReadPolicy {return {param([string]$Path)$script:policyCalls++;[pscustomobject]@{sha256=$script:policyHash}}}
function New-FakeConfigurationApi {
    return @{
        ReadObservation={$script:observationCalls++;return Copy-Value $script:observation}
        ReadConfiguration={throw 'not called by entrypoint wiring test'}
        SetProtocolEnabled={param([int]$Enabled)$script:setterCalls++}
        SetIpEntry={param([string]$Name,[string]$Address,[int]$Active,[int]$Enabled,[string]$Dynamic,[string]$Port)$script:setterCalls++}
        SetListenOnAllIPs={param([int]$Enabled)$script:setterCalls++}
        SetIpAll={param([string]$Dynamic,[string]$Port)$script:setterCalls++}
    }
}
function New-FakeJournalReceipt {
    param([string]$ApprovalId,[string]$PolicySha256,[string]$PlanSha256,[string]$SnapshotSha256,[string]$BaselineObservationSha256)
    return [pscustomobject][ordered]@{
        schema='coding-agent-local-sql-loopback-recovery-journal-receipt/v2';status='recovery-journal-prepared';prepared=$true
        path=(Get-LocalSqlLoopbackRecoveryJournalPath -ApprovalId $ApprovalId);sha256=('c'*64);length=[int64]1024
        approvalId=$ApprovalId.ToLowerInvariant();policySha256=$PolicySha256;planSha256=$PlanSha256;snapshotSha256=$SnapshotSha256
        baselineObservationSha256=$BaselineObservationSha256;liveProductionAcceptance='pending'
    }
}
function New-FakeRecoveryJournalWriter {
    return {
        param($ApprovalId,$PolicySha256,$PlanSha256,$SnapshotSha256,$PreChangeSnapshot,$BaselineObservationSha256,$BaselineObservation)
        $script:journalCalls++;$script:events+='journal'
        if($script:journalFailure){throw 'injected recovery journal failure'}
        Assert-Equal $script:LocalSqlLoopbackLivePolicySha256 $PolicySha256 'journal policy'
        Assert-Equal $SnapshotSha256 (Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $PreChangeSnapshot) 'journal snapshot body'
        Assert-Equal $BaselineObservationSha256 (Get-LocalSqlLoopbackRecoveryBaselineObservationDigest -Observation $BaselineObservation) 'journal baseline body'
        Assert-Equal $SnapshotSha256 (Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $BaselineObservation.configuration) 'journal baseline snapshot binding'
        if($null-ne$script:journalReceiptOverride){return $script:journalReceiptOverride}
        return New-FakeJournalReceipt -ApprovalId $ApprovalId -PolicySha256 $PolicySha256 -PlanSha256 $PlanSha256 -SnapshotSha256 $SnapshotSha256 -BaselineObservationSha256 $BaselineObservationSha256
    }
}
function New-FakeControlFactory {return {$script:controlFactoryCalls++;$script:events+='control';return $script:factoryResult}}
function New-FakeTransitionInvoker {
    return {
        param($Plan,$SnapshotSha256,$PolicySha256,$ConfigurationApi,$ControlApi)
        $script:transitionCalls++;$script:events+='transition'
        Assert-Equal 'change-plan-ready' $Plan.state 'transition plan state'
        Assert-Equal $Plan.preChangeSnapshotSha256 $SnapshotSha256 'transition snapshot'
        Assert-Equal $script:LocalSqlLoopbackLivePolicySha256 $PolicySha256 'transition policy'
        Assert-True ([object]::ReferenceEquals($ConfigurationApi,$script:lastConfigurationApi)) 'configuration API identity'
        Assert-True ([object]::ReferenceEquals($ControlApi,$script:factoryResult)) 'control API identity'
        return $script:transitionResult
    }
}
function New-FakeTransitionLeaseApi {
    return @{
        Acquire={
            param([string]$ApprovalId)
            $script:leaseAcquireCalls++;$script:events+='lease-acquire'
            if($script:leaseAcquireFailure){throw 'injected transition lease acquisition failure'}
            if($null-ne$script:leaseReceiptOverride){return $script:leaseReceiptOverride}
            $token=$(if($script:leaseAcquireStatus-ceq'transition-lease-acquired'){'11111111-1111-1111-1111-111111111111'}else{''})
            return New-LocalSqlLoopbackTransitionLeaseReceipt -Status $script:leaseAcquireStatus -ApprovalId $ApprovalId -LeaseToken $token
        }
        Release={
            param($LeaseReceipt)
            $script:leaseReleaseCalls++;$script:events+='lease-release'
            if($script:leaseReleaseFailure){throw 'injected transition lease release failure'}
            if($null-ne$script:leaseReleaseReceiptOverride){return $script:leaseReleaseReceiptOverride}
            return [pscustomobject][ordered]@{schema='coding-agent-local-sql-loopback-transition-lease-release-receipt/v1';status='transition-lease-released';released=$true;identity=$script:LocalSqlLoopbackTransitionLeaseIdentity;name=$script:LocalSqlLoopbackTransitionLeaseName;approvalId=[string]$LeaseReceipt.approvalId;leaseToken=[string]$LeaseReceipt.leaseToken;liveProductionAcceptance='pending'}
        }
    }
}
function Invoke-FakeCore {
    param([string]$Mode='Preflight',[string]$ExpectedPlan='',[string]$ExpectedSnapshot='',[string]$ApprovalId='',[string]$Acknowledgement='',[Collections.IDictionary]$ConfigurationApi,[scriptblock]$RecoveryJournalWriter,[Collections.IDictionary]$TransitionLeaseApi)
    if($null-eq$ConfigurationApi){$ConfigurationApi=New-FakeConfigurationApi}
    if($null-eq$RecoveryJournalWriter){$RecoveryJournalWriter=New-FakeRecoveryJournalWriter}
    if($null-eq$TransitionLeaseApi){$TransitionLeaseApi=New-FakeTransitionLeaseApi}
    $script:lastConfigurationApi=$ConfigurationApi
    return Invoke-LocalSqlLoopbackLiveTransitionCore -Mode $Mode -PolicyPath 'mock-policy.json' -ReadPolicy (New-FakeReadPolicy) `
        -ConfigurationApi $ConfigurationApi -RecoveryJournalWriter $RecoveryJournalWriter -ControlApiFactory (New-FakeControlFactory) -TransitionInvoker (New-FakeTransitionInvoker) `
        -TransitionLeaseApi $TransitionLeaseApi -ExpectedPlanSha256 $ExpectedPlan -ExpectedSnapshotSha256 $ExpectedSnapshot -ApprovalId $ApprovalId -ExecutionAcknowledgement $Acknowledgement
}
function Invoke-FakeExecuteFromPreflight {
    param($Preflight,[string]$ExpectedPlan=$Preflight.planSha256,[string]$ExpectedSnapshot=$Preflight.snapshotSha256,[string]$ApprovalId='12345678-1234-1234-1234-1234567890ab',[string]$Acknowledgement='APPROVE-SHARED-MSSQLSERVER-LOOPBACK-TRANSITION',[Collections.IDictionary]$ConfigurationApi)
    return Invoke-FakeCore -Mode Execute -ExpectedPlan $ExpectedPlan -ExpectedSnapshot $ExpectedSnapshot -ApprovalId $ApprovalId -Acknowledgement $Acknowledgement -ConfigurationApi $ConfigurationApi
}

Add-Case 'preflight-is-default-read-only-core-path' {
    Reset-Fake;$r=Invoke-FakeCore
    Assert-Equal 'read-only-entry-preflight-complete' $r.status 'preflight status';Assert-Equal 'change-plan-ready' $r.state 'preflight state'
    Assert-Equal 1 $script:policyCalls 'policy reads';Assert-Equal 1 $script:observationCalls 'observation reads';Assert-Equal 0 $script:journalCalls 'journal writes';Assert-Equal 0 $script:controlFactoryCalls 'control factory';Assert-Equal 0 $script:transitionCalls 'transition calls';Assert-Equal 0 $script:setterCalls 'setter calls'
    Assert-True ($r.planSha256-match'^[0-9a-f]{64}$') 'plan digest';Assert-Equal $r.plan.preChangeSnapshotSha256 $r.snapshotSha256 'snapshot digest';Assert-True ($r.baselineObservationSha256-match'^[0-9a-f]{64}$') 'baseline digest';Assert-Equal $false $r.recoveryJournalPrepared 'no journal';Assert-Equal $false $r.controlApiConstructed 'no service adapter';Assert-Equal 'pending' $r.liveProductionAcceptance 'acceptance pending'
}
Add-Case 'preflight-plan-digest-is-order-stable' {
    Reset-Fake;$a=Invoke-FakeCore;[array]::Reverse($script:observation.ipEntries);$b=Invoke-FakeCore;Assert-Equal $a.planSha256 $b.planSha256 'stable plan digest';Assert-Equal $a.snapshotSha256 $b.snapshotSha256 'stable snapshot digest'
}
Add-Case 'policy-mismatch-stops-before-observation' {
    Reset-Fake;$script:policyHash='0'*64;$r=Invoke-FakeCore;Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'policy blocker';Assert-Equal 0 $script:observationCalls 'no observation';Assert-Equal 0 $script:controlFactoryCalls 'no control factory'
}
Add-Case 'missing-read-observation-stops-before-policy' {
    Reset-Fake;$r=Invoke-FakeCore -ConfigurationApi @{};Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'API blocker';Assert-Equal 0 $script:policyCalls 'no policy read';Assert-Equal 0 $script:controlFactoryCalls 'no control factory'
}
Add-Case 'blocked-plan-remains-read-only' {
    Reset-Fake;$script:observation.sqlService.state='Stopped';$script:observation.sqlService.processId=0;$r=Invoke-FakeCore;Assert-Contains 'sql-service-not-exact-running-auto-instance' $r.blockers 'service blocker';Assert-Equal 0 $script:controlFactoryCalls 'no control factory';Assert-Equal 'none' $r.mutation 'no mutation'
}
Add-Case 'already-exact-plan-remains-read-only' {
    Reset-Fake;Set-ExactObservation $script:observation $true;$r=Invoke-FakeCore;Assert-Equal 'exact' $r.state 'exact state';Assert-Equal 0 $script:controlFactoryCalls 'no control factory';Assert-Equal 0 $script:transitionCalls 'no transition'
}
Add-Case 'restart-only-plan-remains-read-only' {
    Reset-Fake;Set-ExactObservation $script:observation $false;$r=Invoke-FakeCore;Assert-Equal 'staged-awaiting-separately-approved-restart' $r.state 'restart-only state';Assert-Equal 0 $script:controlFactoryCalls 'no control factory'
}

Add-Case 'execute-requires-acknowledgement-before-control-construction' {
    Reset-Fake;$p=Invoke-FakeCore;$r=Invoke-FakeExecuteFromPreflight $p -Acknowledgement '';Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'ack blocker';Assert-Equal 0 $script:journalCalls 'no journal';Assert-Equal 0 $script:controlFactoryCalls 'no control factory';Assert-Equal 0 $script:transitionCalls 'no transition'
}
Add-Case 'execute-requires-guid-approval-before-control-construction' {
    Reset-Fake;$p=Invoke-FakeCore;$r=Invoke-FakeExecuteFromPreflight $p -ApprovalId 'not-approved';Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'approval blocker';Assert-Equal 0 $script:controlFactoryCalls 'no control factory'
}
Add-Case 'execute-requires-plan-digest-before-control-construction' {
    Reset-Fake;$p=Invoke-FakeCore;$r=Invoke-FakeExecuteFromPreflight $p -ExpectedPlan ('0'*64);Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'plan blocker';Assert-Equal 0 $script:controlFactoryCalls 'no control factory'
}
Add-Case 'execute-requires-snapshot-digest-before-control-construction' {
    Reset-Fake;$p=Invoke-FakeCore;$r=Invoke-FakeExecuteFromPreflight $p -ExpectedSnapshot ('0'*64);Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'snapshot blocker';Assert-Equal 0 $script:controlFactoryCalls 'no control factory'
}
Add-Case 'execute-rejects-blocked-recomputed-plan' {
    Reset-Fake;$p=Invoke-FakeCore;$script:observation.sqlService.state='Stopped';$script:observation.sqlService.processId=0;$r=Invoke-FakeExecuteFromPreflight $p;Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'blocked plan';Assert-Equal 0 $script:controlFactoryCalls 'no control factory'
}
Add-Case 'execute-validates-full-configuration-api-before-control-construction' {
    Reset-Fake;$full=New-FakeConfigurationApi;$p=Invoke-FakeCore -ConfigurationApi $full;$full.Remove('SetIpAll');$r=Invoke-FakeExecuteFromPreflight $p -ConfigurationApi $full;Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'configuration API blocker';Assert-Equal 0 $script:journalCalls 'no journal';Assert-Equal 0 $script:controlFactoryCalls 'no control factory'
}
Add-Case 'recovery-journal-failure-stops-before-control-construction' {
    Reset-Fake;$p=Invoke-FakeCore;$script:journalFailure=$true;$r=Invoke-FakeExecuteFromPreflight $p
    Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'journal failure blocker';Assert-Equal 1 $script:journalCalls 'journal call';Assert-Equal 0 $script:controlFactoryCalls 'no control';Assert-Equal 0 $script:transitionCalls 'no transition';Assert-Equal $false $r.recoveryJournalPrepared 'not prepared';Assert-Equal 'lease-acquire,journal,lease-release' ($script:events-join ',') 'failure ordering';Assert-Equal 1 $script:leaseReleaseCalls 'lease released after journal failure'
}
Add-Case 'mismatched-recovery-journal-receipt-stops-before-control-construction' {
    Reset-Fake;$p=Invoke-FakeCore;$script:journalReceiptOverride=New-FakeJournalReceipt -ApprovalId '12345678-1234-1234-1234-1234567890ab' -PolicySha256 $script:LocalSqlLoopbackLivePolicySha256 -PlanSha256 ('0'*64) -SnapshotSha256 $p.snapshotSha256 -BaselineObservationSha256 $p.baselineObservationSha256;$r=Invoke-FakeExecuteFromPreflight $p
    Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'receipt blocker';Assert-Equal 1 $script:journalCalls 'journal call';Assert-Equal 0 $script:controlFactoryCalls 'no control';Assert-Equal 0 $script:transitionCalls 'no transition';Assert-Equal $false $r.recoveryJournalPrepared 'invalid receipt not prepared'
}
Add-Case 'execute-wires-exact-plan-journal-apis-and-result' {
    Reset-Fake;$p=Invoke-FakeCore;$r=Invoke-FakeExecuteFromPreflight $p
    Assert-Equal 1 $script:journalCalls 'journal calls';Assert-Equal $p.baselineObservationSha256 $r.baselineObservationSha256 'baseline digest preserved';Assert-Equal 'lease-acquire,journal,control,transition,lease-release' ($script:events-join ',') 'admission ordering';Assert-Equal $true $r.transitionLeaseAcquired 'lease acquired';Assert-Equal $true $r.transitionLeaseReleased 'lease released';Assert-Equal $true $r.recoveryJournalPrepared 'journal prepared';Assert-Equal (Get-LocalSqlLoopbackRecoveryJournalPath -ApprovalId '12345678-1234-1234-1234-1234567890ab') $r.recoveryJournalPath 'journal path';Assert-Equal ('c'*64) $r.recoveryJournalSha256 'journal hash';Assert-Equal 1 $script:controlFactoryCalls 'factory calls';Assert-Equal 1 $script:transitionCalls 'transition calls';Assert-Equal $true $r.controlApiConstructed 'control constructed';Assert-Equal 'transition-complete-runtime-verified' $r.status 'transition status';Assert-Equal 'exact' $r.state 'transition state';Assert-Equal 'attempted-via-injected-api' $r.mutation 'mutation projection';Assert-Equal 'attempted-via-injected-control-api' $r.serviceRestart 'restart projection';Assert-Equal 'none' $r.serviceStart 'start projection';Assert-Equal $false $r.manualRecoveryRequired 'manual recovery';Assert-Equal 'pending' $r.liveProductionAcceptance 'acceptance pending'
}
Add-Case 'recovery-start-projection-is-preserved' {
    Reset-Fake;$p=Invoke-FakeCore;$script:transitionResult.serviceRestart='attempted-via-injected-control-api';$script:transitionResult.serviceStart='attempted-via-injected-control-api';$r=Invoke-FakeExecuteFromPreflight $p;Assert-Equal 'attempted-via-injected-control-api' $r.serviceStart 'recovery start projection'
}
Add-Case 'invalid-control-factory-result-stops-before-transition' {
    Reset-Fake;$p=Invoke-FakeCore;$script:factoryResult=@{};$r=Invoke-FakeExecuteFromPreflight $p;Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'control API blocker';Assert-Equal 1 $script:controlFactoryCalls 'factory calls';Assert-Equal 0 $script:transitionCalls 'no transition';Assert-Equal $false $r.controlApiConstructed 'not admitted as constructed'
}
Add-Case 'invalid-transition-boundary-requires-manual-recovery' {
    Reset-Fake;$p=Invoke-FakeCore;$script:transitionResult.registryWrite='attempted';$r=Invoke-FakeExecuteFromPreflight $p;Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'transition boundary blocker';Assert-Equal $true $r.controlApiConstructed 'control constructed';Assert-Equal $true $r.manualRecoveryRequired 'conservative manual recovery'
}
Add-Case 'invalid-service-start-projection-requires-manual-recovery' {
    Reset-Fake;$p=Invoke-FakeCore;$script:transitionResult.serviceStart='unbounded-fallback';$r=Invoke-FakeExecuteFromPreflight $p;Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'invalid start projection blocker';Assert-Equal $true $r.manualRecoveryRequired 'invalid start projection is conservative'
}
Add-Case 'transition-manual-recovery-is-preserved' {
    Reset-Fake;$p=Invoke-FakeCore;$script:transitionResult.status='transition-failed-stopped-no-fallback';$script:transitionResult.state='failed-stopped-no-fallback';$script:transitionResult.blockers=@('recovery-restart-or-receipt-failed');$script:transitionResult.manualRecoveryRequired=$true;$r=Invoke-FakeExecuteFromPreflight $p;Assert-Contains 'recovery-restart-or-receipt-failed' $r.blockers 'transition blocker';Assert-Equal $true $r.manualRecoveryRequired 'manual recovery preserved'
}

Add-Case 'lease-acquisition-failure-stops-before-policy-or-observation' {
    Reset-Fake;$p=Invoke-FakeCore;$script:policyCalls=0;$script:observationCalls=0;$script:events=@();$script:leaseAcquireFailure=$true
    $r=Invoke-FakeExecuteFromPreflight $p
    Assert-Contains 'transition-lease-acquisition-or-receipt-failed' $r.blockers 'lease acquisition blocker';Assert-Equal 0 $script:policyCalls 'no policy';Assert-Equal 0 $script:observationCalls 'no observation';Assert-Equal 0 $script:journalCalls 'no journal';Assert-Equal 0 $script:controlFactoryCalls 'no control';Assert-Equal 0 $script:leaseReleaseCalls 'nothing to release'
}
Add-Case 'malformed-lease-receipt-stops-before-policy-or-observation' {
    Reset-Fake;$p=Invoke-FakeCore;$script:policyCalls=0;$script:observationCalls=0;$script:events=@();$script:leaseReceiptOverride=[pscustomobject]@{status='transition-lease-acquired'}
    $r=Invoke-FakeExecuteFromPreflight $p
    Assert-Contains 'transition-lease-acquisition-or-receipt-failed' $r.blockers 'malformed receipt blocker';Assert-Equal 0 $script:policyCalls 'no policy';Assert-Equal 0 $script:observationCalls 'no observation';Assert-Equal 0 $script:journalCalls 'no journal';Assert-Equal 0 $script:leaseReleaseCalls 'invalid receipt not released by core'
}
Add-Case 'abandoned-lease-requires-manual-recovery-before-policy-or-observation' {
    Reset-Fake;$p=Invoke-FakeCore;$script:policyCalls=0;$script:observationCalls=0;$script:events=@();$script:leaseAcquireStatus='transition-lease-abandoned'
    $r=Invoke-FakeExecuteFromPreflight $p
    Assert-Contains 'transition-lease-abandoned' $r.blockers 'abandoned blocker';Assert-Equal $true $r.manualRecoveryRequired 'manual recovery';Assert-Equal 0 $script:policyCalls 'no policy';Assert-Equal 0 $script:observationCalls 'no observation';Assert-Equal 0 $script:journalCalls 'no journal';Assert-Equal $false $r.transitionLeaseAcquired 'abandoned not admitted'
}
Add-Case 'lease-release-failure-fails-closed-after-transition-without-retry' {
    Reset-Fake;$p=Invoke-FakeCore;$script:leaseReleaseFailure=$true;$r=Invoke-FakeExecuteFromPreflight $p
    Assert-Contains 'transition-lease-release-failed' $r.blockers 'release blocker';Assert-Equal 'entry-failed-stopped-no-fallback' $r.status 'release failure status';Assert-Equal 'failed-stopped-no-fallback' $r.state 'release failure state';Assert-Equal $true $r.manualRecoveryRequired 'release failure manual recovery';Assert-Equal 1 $script:transitionCalls 'transition executed once';Assert-Equal 1 $script:leaseReleaseCalls 'single release attempt';Assert-Equal $false $r.transitionLeaseReleased 'release not admitted'
}
Add-Case 'malformed-lease-release-receipt-fails-closed-without-retry' {
    Reset-Fake;$p=Invoke-FakeCore;$script:leaseReleaseReceiptOverride=[pscustomobject]@{status='transition-lease-released'};$r=Invoke-FakeExecuteFromPreflight $p
    Assert-Contains 'transition-lease-release-failed' $r.blockers 'release receipt blocker';Assert-Equal $true $r.manualRecoveryRequired 'malformed release manual recovery';Assert-Equal 1 $script:leaseReleaseCalls 'single release call';Assert-Equal $false $r.transitionLeaseReleased 'malformed release not admitted'
}
Add-Case 'post-acquisition-plan-rejection-still-releases-the-lease' {
    Reset-Fake;$p=Invoke-FakeCore;$script:observation.sqlService.state='Stopped';$script:observation.sqlService.processId=0;$r=Invoke-FakeExecuteFromPreflight $p
    Assert-Contains 'entry-contract-or-execution-error' $r.blockers 'plan rejection';Assert-Equal 1 $script:leaseAcquireCalls 'lease acquired';Assert-Equal 1 $script:leaseReleaseCalls 'lease released';Assert-Equal $true $r.transitionLeaseReleased 'release admitted';Assert-Equal 0 $script:journalCalls 'no journal';Assert-Equal 0 $script:controlFactoryCalls 'no control'
}
Add-Case 'different-approval-execute-is-rejected-while-shared-transition-lease-is-held' {
    Reset-Fake
    $preflight=Invoke-FakeCore
    $script:leaseHeld=$false;$script:leaseAcquireCalls=0;$script:leaseReleaseCalls=0
    $leaseApi=@{
        Acquire={
            param([string]$ApprovalId)
            $script:leaseAcquireCalls++
            if($script:leaseHeld){
                return [pscustomobject][ordered]@{schema='coding-agent-local-sql-loopback-transition-lease-receipt/v1';status='transition-lease-unavailable';acquired=$false;abandoned=$false;identity=$script:LocalSqlLoopbackTransitionLeaseIdentity;name=$script:LocalSqlLoopbackTransitionLeaseName;approvalId=$ApprovalId.ToLowerInvariant();leaseToken='';liveProductionAcceptance='pending'}
            }
            $script:leaseHeld=$true
            return [pscustomobject][ordered]@{schema='coding-agent-local-sql-loopback-transition-lease-receipt/v1';status='transition-lease-acquired';acquired=$true;abandoned=$false;identity=$script:LocalSqlLoopbackTransitionLeaseIdentity;name=$script:LocalSqlLoopbackTransitionLeaseName;approvalId=$ApprovalId.ToLowerInvariant();leaseToken='11111111-1111-1111-1111-111111111111';liveProductionAcceptance='pending'}
        }
        Release={
            param($LeaseReceipt)
            $script:leaseReleaseCalls++;$script:leaseHeld=$false
            return [pscustomobject][ordered]@{schema='coding-agent-local-sql-loopback-transition-lease-release-receipt/v1';status='transition-lease-released';released=$true;identity=$script:LocalSqlLoopbackTransitionLeaseIdentity;name=$script:LocalSqlLoopbackTransitionLeaseName;approvalId=[string]$LeaseReceipt.approvalId;leaseToken=[string]$LeaseReceipt.leaseToken;liveProductionAcceptance='pending'}
        }
    }
    $firstApproval='aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
    $secondApproval='bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'
    $heldReceipt=& $leaseApi.Acquire $firstApproval
    try{
        $script:policyCalls=0;$script:observationCalls=0;$script:journalCalls=0;$script:controlFactoryCalls=0;$script:transitionCalls=0
        $configurationApi=New-FakeConfigurationApi;$script:lastConfigurationApi=$configurationApi
        $result=Invoke-LocalSqlLoopbackLiveTransitionCore -Mode Execute -PolicyPath 'mock-policy.json' -ReadPolicy (New-FakeReadPolicy) `
            -ConfigurationApi $configurationApi -RecoveryJournalWriter (New-FakeRecoveryJournalWriter) -ControlApiFactory (New-FakeControlFactory) `
            -TransitionInvoker (New-FakeTransitionInvoker) -TransitionLeaseApi $leaseApi -ExpectedPlanSha256 $preflight.planSha256 `
            -ExpectedSnapshotSha256 $preflight.snapshotSha256 -ApprovalId $secondApproval `
            -ExecutionAcknowledgement 'APPROVE-SHARED-MSSQLSERVER-LOOPBACK-TRANSITION'
        Assert-Contains 'transition-lease-unavailable' $result.blockers 'shared lease blocker'
        Assert-Equal 0 $script:policyCalls 'no policy read while another approval holds lease'
        Assert-Equal 0 $script:observationCalls 'no observation while another approval holds lease'
        Assert-Equal 0 $script:journalCalls 'no journal while another approval holds lease'
        Assert-Equal 0 $script:controlFactoryCalls 'no control construction while another approval holds lease'
        Assert-Equal 0 $script:transitionCalls 'no transition while another approval holds lease'
        Assert-Equal $false $result.transitionLeaseAcquired 'second approval did not acquire lease'
    }finally{
        [void](& $leaseApi.Release $heldReceipt)
    }
    Assert-Equal 2 $script:leaseAcquireCalls 'two distinct approval acquisitions'
    Assert-Equal 1 $script:leaseReleaseCalls 'first approval release'
}
Add-Case 'public-entrypoint-exposes-no-injection-parameters' {
    $parameters=(Get-Command Invoke-LocalSqlLoopbackLiveTransition).Parameters.Keys
    foreach($forbidden in @('ReadPolicy','ConfigurationApi','RecoveryJournalWriter','ControlApiFactory','TransitionInvoker','TransitionLeaseApi','LowLevelApi')){Assert-NotContains $forbidden $parameters "public parameter $forbidden"}
    foreach($required in @('Preflight','Execute','ExpectedPlanSha256','ExpectedSnapshotSha256','ApprovalId','ExecutionAcknowledgement','PolicyPath')){Assert-Contains $required $parameters "public parameter $required"}
}
Add-Case 'source-defaults-to-preflight-and-has-no-output-or-fallback' {
    $source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\Invoke-LocalSqlLoopbackLiveTransition.ps1'))
    foreach($required in @("DefaultParameterSetName='Preflight'",'APPROVE-SHARED-MSSQLSERVER-LOOPBACK-TRANSITION','ExpectedPlanSha256','ExpectedSnapshotSha256','baselineObservationSha256','New-LocalSqlLoopbackRecoveryJournal','Assert-LocalSqlLoopbackRecoveryJournalReceipt','New-LocalSqlLoopbackTransitionLeaseApi','Assert-LocalSqlLoopbackTransitionLeaseReceipt','New-LocalSqlLoopbackWmiProvider','New-LocalSqlLoopbackServiceControlAdapter','Invoke-LocalSqlLoopbackControlledTransition')){Assert-True ($source-cmatch[regex]::Escape($required)) "required live-entry contract missing: $required"}
    foreach($forbidden in @('Restart-Service','Stop-Service','Start-Service','Set-ItemProperty','Invoke-Sqlcmd','sqlcmd.exe','Out-File','Set-Content','Add-Content','Export-Clixml','New-CimSession','ComputerName','X509Store','X509Certificate','\.pfx')){Assert-True ($source-cnotmatch[regex]::Escape($forbidden)) "forbidden side path: $forbidden"}
}
Add-Case 'core-result-never-claims-production-acceptance' {
    Reset-Fake;$preflight=Invoke-FakeCore;$execute=Invoke-FakeExecuteFromPreflight $preflight;Assert-Equal 'pending' $preflight.liveProductionAcceptance 'preflight pending';Assert-Equal 'pending' $execute.liveProductionAcceptance 'execute pending';Assert-Equal 'none' $preflight.registryWrite 'preflight registry';Assert-Equal 'none' $execute.registryWrite 'execute registry';Assert-Equal 'none' $execute.sqlQuery 'execute SQL query';Assert-Equal 'none' $execute.certificateOrStoreAccess 'execute certificate';Assert-Equal 'none' $execute.crmDataAccess 'execute CRM'
}

$failed=@($results|Where-Object{-not$_.passed})
[pscustomobject]@{mode='offline-injected-hash-bound-sql-live-transition-entry';tests=$results.Count;failed=$failed.Count;results=$results;livePolicyReads=0;liveServiceQueries=0;realWmiMutations=0;realServiceStops=0;realServiceStarts=0;registryWrites=0;sqlQueries=0;certificateAccesses=0;outputDirectoriesCreated=0}|ConvertTo-Json -Depth 10 -Compress
if($failed.Count){exit 1}
