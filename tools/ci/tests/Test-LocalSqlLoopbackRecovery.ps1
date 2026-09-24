#Requires -Version 7.0

$ErrorActionPreference='Stop'
$script:ProductionScript=Join-Path (Split-Path -Path $PSScriptRoot -Parent) 'Invoke-LocalSqlLoopbackRecovery.ps1'
. $script:ProductionScript

$results=@()
function Assert-Equal($Expected,$Actual,[string]$Message){if($Expected-ne$Actual){throw "$Message expected=[$Expected] actual=[$Actual]"}}
function Assert-True([bool]$Value,[string]$Message){if(-not$Value){throw $Message}}
function Assert-Contains($Expected,$Values,[string]$Message){if($Expected-notin@($Values)){throw "$Message missing=[$Expected] values=[$(@($Values)-join ',')]"}}
function Assert-NotContains($Expected,$Values,[string]$Message){if($Expected-in@($Values)){throw "$Message unexpected=[$Expected]"}}
function Add-Case([string]$Name,[scriptblock]$Action){try{&$Action;$script:results+=@{name=$Name;passed=$true}}catch{$script:results+=@{name=$Name;passed=$false;error=$_.Exception.Message}}}
function Copy-Value($Value){return ($Value|ConvertTo-Json -Depth 40|ConvertFrom-Json -Depth 40)}

$script:ApprovalId='12345678-1234-1234-1234-1234567890ab'
$script:JournalSha256=$null
$script:PolicySha256=$script:LocalSqlLoopbackRecoveryPolicySha256
$script:PlanSha256='b'*64

function New-BaselineRawObservation([uint32]$ProcessId=4242){
    return [pscustomobject]@{
        sqlService=[pscustomobject]@{name='MSSQLSERVER';state='Running';startMode='Auto';processId=$ProcessId}
        protocol=[pscustomobject]@{instanceName='MSSQLSERVER';instanceId='MSSQL16.MSSQLSERVER';protocolName='Tcp';enabled=0;listenOnAllIPs=1;ipAllDynamicPorts='';ipAllTcpPort='1433'}
        ipEntries=@(
            [pscustomobject]@{name='IP1';address='fe80::1';active=1;enabled=1;tcpDynamicPorts='';tcpPort='1433'},
            [pscustomobject]@{name='IP5';address='127.0.0.1';active=1;enabled=0;tcpDynamicPorts='0';tcpPort=''}
        )
        listeners=[object[]]@()
    }
}
function New-TargetRawObservation([uint32]$ProcessId=5252){
    $value=Copy-Value (New-BaselineRawObservation -ProcessId $ProcessId)
    $value.protocol.enabled=1;$value.protocol.listenOnAllIPs=0;$value.protocol.ipAllDynamicPorts='';$value.protocol.ipAllTcpPort=''
    foreach($entry in $value.ipEntries){$loopback=[string]$entry.address-ceq'127.0.0.1';$entry.enabled=$(if($loopback){1}else{0});$entry.tcpDynamicPorts='';$entry.tcpPort=$(if($loopback){'1433'}else{''})}
    $value.listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=[uint16]1433;owningProcess=$ProcessId})
    return $value
}
function New-DriftRawObservation {
    $value=Copy-Value (New-BaselineRawObservation)
    $value.protocol.enabled=1
    return $value
}
function New-StoppedRawObservation {
    $value=Copy-Value (New-BaselineRawObservation)
    $value.sqlService.state='Stopped';$value.sqlService.processId=[uint32]0;$value.listeners=@()
    return $value
}
function New-ValidRollbackResult([string]$State='snapshot-restored-awaiting-separately-approved-restart'){
    $mutated=$State-ceq'snapshot-restored-awaiting-separately-approved-restart'
    return [pscustomobject][ordered]@{
        schema='coding-agent-local-sql-loopback-rollback-result/v1';status='rollback-complete-stopped-before-restart';state=$State
        policySha256=$script:PolicySha256;expectedSnapshotSha256=$script:snapshotSha256;actualSnapshotSha256=$script:snapshotSha256
        preflightObservationSha256=('e'*64);readbackObservationSha256=$script:snapshotSha256;blockers=@();executedSteps=$(if($mutated){@('restore-protocol-disabled-first')}else{@()})
        mutationsAttempted=$(if($mutated){1}else{0});mutationsCompleted=$(if($mutated){1}else{0});mutation=$(if($mutated){'attempted-via-injected-api'}else{'none'})
        wmiMutation=$(if($mutated){'delegated-to-injected-api'}else{'none'});registryWrite='none';serviceRestart='none';sqlQuery='none';certificateOrStoreAccess='none';crmDataAccess='none'
        fallbackAttempted=$false;restartRequired=$mutated;readyForSeparatelyApprovedRestart=$mutated;liveProductionAcceptance='pending'
    }
}
function New-RestartReceipt([uint32]$PreviousProcessId=4242,[uint32]$CurrentProcessId=6262){
    return [pscustomobject][ordered]@{schema='coding-agent-local-sql-service-restart-receipt/v1';status='restart-complete';serviceName='MSSQLSERVER';attempt=1;previousProcessId=$PreviousProcessId;currentProcessId=$CurrentProcessId;state='Running';startMode='Auto'}
}
function New-StartReceipt([uint32]$CurrentProcessId=6262){
    return [pscustomobject][ordered]@{schema='coding-agent-local-sql-service-start-receipt/v1';status='start-complete';serviceName='MSSQLSERVER';attempt=1;previousState='Stopped';previousProcessId=[uint32]0;currentProcessId=$CurrentProcessId;state='Running';startMode='Auto'}
}

function Reset-Fake {
    $script:baselineRaw=New-BaselineRawObservation
    $canonical=ConvertTo-LocalSqlLoopbackTransitionObservation -Observation $script:baselineRaw
    $script:baseline=$canonical.value;$script:baselineSha256=$canonical.digest;$script:snapshot=$canonical.value.configuration
    $script:snapshotSha256=Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $script:snapshot
    $script:record=New-LocalSqlLoopbackRecoveryJournalRecord -ApprovalId $script:ApprovalId -PolicySha256 $script:PolicySha256 -PlanSha256 $script:PlanSha256 `
        -SnapshotSha256 $script:snapshotSha256 -BaselineObservationSha256 $script:baselineSha256 -PreChangeSnapshot $script:snapshot -BaselineObservation $script:baseline
    $recordBytes=ConvertTo-LocalSqlLoopbackRecoveryJournalBytes -Record $script:record
    $script:JournalSha256=Get-LocalSqlLoopbackRecoverySha256 -Bytes $recordBytes
    $script:journal=[pscustomobject][ordered]@{
        schema='coding-agent-local-sql-loopback-recovery-journal-read/v1';status='recovery-journal-verified';path=(Get-LocalSqlLoopbackRecoveryJournalPath -ApprovalId $script:ApprovalId)
        sha256=$script:JournalSha256;length=[int64]$recordBytes.Length;approvalId=$script:ApprovalId;policySha256=$script:PolicySha256;planSha256=$script:PlanSha256
        snapshotSha256=$script:snapshotSha256;baselineObservationSha256=$script:baselineSha256;record=$script:record;liveProductionAcceptance='pending'
    }
    $script:policyHash=$script:PolicySha256;$script:observations=@($script:baselineRaw);$script:observationCalls=0;$script:policyCalls=0;$script:journalCalls=0
    $script:controlFactoryCalls=0;$script:rollbackCalls=0;$script:restartCalls=0;$script:startCalls=0;$script:setterCalls=0;$script:events=@()
    $script:journalFailure=$false;$script:rollbackResult=New-ValidRollbackResult;$script:restartReceipt=New-RestartReceipt;$script:startReceipt=New-StartReceipt
    $script:configurationApi=@{
        ReadObservation={
            $index=[Math]::Min($script:observationCalls,$script:observations.Count-1);$script:observationCalls++;return Copy-Value $script:observations[$index]
        }
        ReadConfiguration={throw 'not called by injected recovery test'}
        SetProtocolEnabled={param([int]$Enabled)$script:setterCalls++}
        SetIpEntry={param([string]$Name,[string]$Address,[int]$Active,[int]$Enabled,[string]$Dynamic,[string]$Port)$script:setterCalls++}
        SetListenOnAllIPs={param([int]$Enabled)$script:setterCalls++}
        SetIpAll={param([string]$Dynamic,[string]$Port)$script:setterCalls++}
    }
}
function New-FakeReadPolicy {return {param([string]$Path)$script:policyCalls++;return [pscustomobject]@{sha256=$script:policyHash}}}
function New-FakeJournalReader {return {
    param($ApprovalId,$ExpectedJournalSha256)$script:journalCalls++;$script:events+='journal'
    if($script:journalFailure){throw 'injected journal read failure'}
    Assert-Equal $script:ApprovalId $ApprovalId 'reader approval'
    if(-not[string]::IsNullOrEmpty($ExpectedJournalSha256)){Assert-Equal $script:JournalSha256 $ExpectedJournalSha256 'reader approved hash'}
    return $script:journal
}}
function New-FakeControlFactory {return {
    $script:controlFactoryCalls++;$script:events+='control'
    return @{
        RestartSqlService={param([int]$Attempt)$script:restartCalls++;$script:events+='restart';Assert-Equal 1 $Attempt 'restart attempt';return $script:restartReceipt}
        StartSqlService={param([int]$Attempt)$script:startCalls++;$script:events+='start';Assert-Equal 1 $Attempt 'start attempt';return $script:startReceipt}
    }
}}
function New-FakeRollbackInvoker {return {
    param($Snapshot,$SnapshotSha256,$PolicySha256,$ConfigurationApi)
    $script:rollbackCalls++;$script:events+='rollback'
    Assert-Equal $script:snapshotSha256 $SnapshotSha256 'rollback snapshot hash';Assert-Equal $script:snapshotSha256 (Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $Snapshot) 'rollback snapshot body'
    Assert-Equal $script:PolicySha256 $PolicySha256 'rollback policy';Assert-True ([object]::ReferenceEquals($ConfigurationApi,$script:configurationApi)) 'configuration API identity'
    return $script:rollbackResult
}}
function Invoke-FakeCore {
    param([string]$Mode='Preflight',[string]$ExpectedJournalSha256='',[string]$Acknowledgement='',[string]$ApprovalId=$script:ApprovalId)
    return Invoke-LocalSqlLoopbackRecoveryCore -Mode $Mode -PolicyPath 'mock-policy.json' -ReadPolicy (New-FakeReadPolicy) `
        -ConfigurationApi $script:configurationApi -JournalReader (New-FakeJournalReader) -ControlApiFactory (New-FakeControlFactory) `
        -RollbackInvoker (New-FakeRollbackInvoker) -ApprovalId $ApprovalId -ExpectedJournalSha256 $ExpectedJournalSha256 -ExecutionAcknowledgement $Acknowledgement
}
function Invoke-FakeExecute {return Invoke-FakeCore -Mode Execute -ExpectedJournalSha256 $script:JournalSha256 -Acknowledgement 'APPROVE-SHARED-MSSQLSERVER-LOOPBACK-RECOVERY'}

Add-Case 'preflight-recognizes-baseline-restored-and-is-read-only' {
    Reset-Fake;$r=Invoke-FakeCore
    Assert-Equal 'read-only-recovery-preflight-complete' $r.status 'status';Assert-Equal 'baseline-restored' $r.state 'state';Assert-Equal $false $r.recoveryRequired 'not required'
    Assert-Equal $true $r.journalVerified 'journal';Assert-Equal $script:baselineSha256 $r.currentObservationSha256 'current digest';Assert-Equal 1 $script:observationCalls 'one observation'
    Assert-Equal 0 $script:controlFactoryCalls 'no control';Assert-Equal 0 $script:rollbackCalls 'no rollback';Assert-Equal 0 $script:restartCalls 'no restart';Assert-Equal 'pending' $r.liveProductionAcceptance 'pending'
}
Add-Case 'preflight-recognizes-transition-target-and-does-not-rollback-success' {
    Reset-Fake;$script:observations=@(New-TargetRawObservation);$r=Invoke-FakeCore
    Assert-Equal 'transition-target-exact' $r.state 'target state';Assert-Equal $true $r.targetRuntimeExact 'target exact';Assert-Equal $false $r.recoveryRequired 'no recovery'
    Assert-Equal 0 $script:controlFactoryCalls 'no control';Assert-Equal 0 $script:rollbackCalls 'no rollback';Assert-Equal 0 $script:restartCalls 'no restart'
}
Add-Case 'preflight-identifies-recovery-required-without-mutation' {
    Reset-Fake;$script:observations=@(New-DriftRawObservation);$r=Invoke-FakeCore
    Assert-Equal 'recovery-required' $r.state 'state';Assert-Equal $true $r.recoveryRequired 'required';Assert-Contains 'recovery-required' $r.blockers 'blocker'
    Assert-Equal 0 $script:controlFactoryCalls 'no control';Assert-Equal 0 $script:rollbackCalls 'no rollback';Assert-Equal 0 $script:restartCalls 'no restart';Assert-Equal $false $r.manualRecoveryRequired 'preflight is actionable'
}
Add-Case 'preflight-classifies-an-exact-stopped-service-as-recoverable-without-mutation' {
    Reset-Fake;$script:observations=@(New-StoppedRawObservation);$r=Invoke-FakeCore
    Assert-Equal 'coding-agent-local-sql-loopback-recovery-entry/v2' $r.schema 'schema';Assert-Equal 'recovery-required' $r.state 'state';Assert-Equal 'Stopped' $r.initialServiceState 'service state'
    Assert-Equal 0 $r.initialServiceProcessId 'service pid';Assert-Equal $false $r.currentObservationCanonical 'stopped observation is not running canonical';Assert-Equal $false $r.targetRuntimeExact 'not transition target'
    Assert-Equal 0 $script:controlFactoryCalls 'no control';Assert-Equal 0 $script:rollbackCalls 'no rollback';Assert-Equal 0 $script:startCalls 'no start';Assert-Equal 0 $script:restartCalls 'no restart'
}
Add-Case 'policy-and-journal-validation-fail-before-observation-or-mutation' {
    Reset-Fake;$script:policyHash='0'*64;$r=Invoke-FakeCore;Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'policy blocker';Assert-Equal 0 $script:journalCalls 'no journal';Assert-Equal 0 $script:observationCalls 'no observation'
    Reset-Fake;$script:journal.policySha256='0'*64;$r=Invoke-FakeCore;Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'journal blocker';Assert-Equal 0 $script:observationCalls 'no observation';Assert-Equal 0 $script:controlFactoryCalls 'no control'
}
Add-Case 'journal-record-and-receipt-digest-substitution-fails-before-observation-or-mutation' {
    Reset-Fake;$script:journal.sha256='0'*64;$r=Invoke-FakeCore;Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'receipt digest substitution blocker';Assert-Equal 0 $script:observationCalls 'receipt digest no observation';Assert-Equal 0 $script:controlFactoryCalls 'receipt digest no control'
    Reset-Fake;$script:journal.record.planSha256='c'*64;$script:journal.planSha256='c'*64;$r=Invoke-FakeCore;Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'record substitution blocker';Assert-Equal 0 $script:observationCalls 'record substitution no observation';Assert-Equal 0 $script:controlFactoryCalls 'record substitution no control'
}
Add-Case 'execute-requires-acknowledgement-and-exact-journal-hash-before-journal-read' {
    Reset-Fake;$r=Invoke-FakeCore -Mode Execute -ExpectedJournalSha256 $script:JournalSha256;Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'ack blocker';Assert-Equal 0 $script:journalCalls 'no journal'
    Reset-Fake;$r=Invoke-FakeCore -Mode Execute -Acknowledgement 'APPROVE-SHARED-MSSQLSERVER-LOOPBACK-RECOVERY';Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'hash blocker';Assert-Equal 0 $script:journalCalls 'no journal'
}
Add-Case 'execute-is-idempotent-when-baseline-is-already-restored' {
    Reset-Fake;$r=Invoke-FakeExecute;Assert-Equal 'recovery-not-required-baseline-already-restored' $r.status 'status';Assert-Equal 'baseline-restored' $r.state 'state'
    Assert-Equal 0 $script:controlFactoryCalls 'no control';Assert-Equal 0 $script:rollbackCalls 'no rollback';Assert-Equal 0 $script:restartCalls 'no restart';Assert-Equal $true $r.journalRetained 'journal retained'
}
Add-Case 'execute-preserves-an-already-successful-transition-target' {
    Reset-Fake;$script:observations=@(New-TargetRawObservation);$r=Invoke-FakeExecute;Assert-Equal 'recovery-not-required-transition-target-exact' $r.status 'status';Assert-Equal 'transition-target-exact' $r.state 'state'
    Assert-Equal 0 $script:controlFactoryCalls 'no control';Assert-Equal 0 $script:rollbackCalls 'no rollback';Assert-Equal 0 $script:restartCalls 'no restart'
}
Add-Case 'execute-restores-snapshot-restarts-once-and-verifies-full-baseline' {
    Reset-Fake;$script:observations=@((New-DriftRawObservation),(New-BaselineRawObservation -ProcessId 6262));$r=Invoke-FakeExecute
    Assert-Equal 'recovery-complete-baseline-verified' $r.status 'status';Assert-Equal 'baseline-restored' $r.state 'state';Assert-Equal $false $r.recoveryRequired 'complete'
    Assert-Equal 'journal,control,rollback,restart' ($script:events-join ',') 'ordering';Assert-Equal 1 $script:controlFactoryCalls 'control';Assert-Equal 1 $script:rollbackCalls 'rollback';Assert-Equal 1 $script:restartCalls 'restart'
    Assert-Equal $script:baselineSha256 $r.currentObservationSha256 'final baseline';Assert-Equal 'attempted-via-injected-api' $r.mutation 'mutation';Assert-Equal 'attempted-via-injected-control-api' $r.serviceRestart 'restart projection'
    Assert-Equal $false $r.manualRecoveryRequired 'no manual recovery';Assert-Equal $true $r.journalRetained 'journal retained';Assert-Equal 'pending' $r.liveProductionAcceptance 'pending'
}
Add-Case 'execute-recovers-an-exact-stopped-baseline-with-one-start-and-no-restart' {
    Reset-Fake;$script:observations=@((New-StoppedRawObservation),(New-BaselineRawObservation -ProcessId 6262));$script:rollbackResult=New-ValidRollbackResult -State 'already-exact';$r=Invoke-FakeExecute
    Assert-Equal 'recovery-complete-baseline-verified' $r.status 'status';Assert-Equal 'baseline-restored' $r.state 'state';Assert-Equal $false $r.recoveryRequired 'complete'
    Assert-Equal 'journal,control,rollback,start' ($script:events-join ',') 'ordering';Assert-Equal 1 $script:startCalls 'one start';Assert-Equal 0 $script:restartCalls 'no restart'
    Assert-Equal 'coding-agent-local-sql-service-start-receipt/v1' $r.startReceipt.schema 'start receipt';Assert-Equal $null $r.restartReceipt 'no restart receipt'
    Assert-Equal 'attempted-via-injected-control-api' $r.serviceStart 'start projection';Assert-Equal 'none' $r.serviceRestart 'restart projection';Assert-Equal $false $r.manualRecoveryRequired 'no manual recovery'
}
Add-Case 'control-receipt-process-identity-must-match-final-observation' {
    Reset-Fake;$script:observations=@((New-DriftRawObservation),(New-BaselineRawObservation -ProcessId 6262));$script:restartReceipt.currentProcessId=[uint32]7007;$r=Invoke-FakeExecute
    Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'restart identity blocker';Assert-True ($r.errorMessage-cmatch 'process identity') 'restart identity error';Assert-Equal 1 $script:restartCalls 'one restart';Assert-Equal $true $r.manualRecoveryRequired 'restart mismatch manual recovery'

    Reset-Fake;$script:observations=@((New-StoppedRawObservation),(New-BaselineRawObservation -ProcessId 6262));$script:rollbackResult=New-ValidRollbackResult -State 'already-exact';$script:startReceipt.currentProcessId=[uint32]7007;$r=Invoke-FakeExecute
    Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'start identity blocker';Assert-True ($r.errorMessage-cmatch 'process identity') 'start identity error';Assert-Equal 1 $script:startCalls 'one start';Assert-Equal $true $r.manualRecoveryRequired 'start mismatch manual recovery'
}
Add-Case 'invalid-control-api-stops-before-rollback' {
    Reset-Fake;$script:observations=@(New-DriftRawObservation)
    $badFactory={$script:controlFactoryCalls++;return @{}}
    $r=Invoke-LocalSqlLoopbackRecoveryCore -Mode Execute -PolicyPath 'mock' -ReadPolicy (New-FakeReadPolicy) -ConfigurationApi $script:configurationApi -JournalReader (New-FakeJournalReader) -ControlApiFactory $badFactory -RollbackInvoker (New-FakeRollbackInvoker) -ApprovalId $script:ApprovalId -ExpectedJournalSha256 $script:JournalSha256 -ExecutionAcknowledgement 'APPROVE-SHARED-MSSQLSERVER-LOOPBACK-RECOVERY'
    Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'control blocker';Assert-Equal 0 $script:rollbackCalls 'no rollback';Assert-Equal $false $r.mutationBoundaryCrossed 'no mutation boundary';Assert-Equal $false $r.manualRecoveryRequired 'no manual recovery'

    Reset-Fake;$script:observations=@(New-StoppedRawObservation)
    $restartOnlyFactory={$script:controlFactoryCalls++;return @{RestartSqlService={param([int]$Attempt);throw 'must not run'}}}
    $r=Invoke-LocalSqlLoopbackRecoveryCore -Mode Execute -PolicyPath 'mock' -ReadPolicy (New-FakeReadPolicy) -ConfigurationApi $script:configurationApi -JournalReader (New-FakeJournalReader) -ControlApiFactory $restartOnlyFactory -RollbackInvoker (New-FakeRollbackInvoker) -ApprovalId $script:ApprovalId -ExpectedJournalSha256 $script:JournalSha256 -ExecutionAcknowledgement 'APPROVE-SHARED-MSSQLSERVER-LOOPBACK-RECOVERY'
    Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'missing start blocker';Assert-Equal 0 $script:rollbackCalls 'missing start no rollback';Assert-Equal $false $r.mutationBoundaryCrossed 'missing start no mutation boundary';Assert-Equal $false $r.manualRecoveryRequired 'missing start no manual recovery'
}
Add-Case 'invalid-start-receipt-or-stopped-observation-fails-closed' {
    Reset-Fake;$script:observations=@(New-StoppedRawObservation);$script:rollbackResult=New-ValidRollbackResult -State 'already-exact';$script:startReceipt.currentProcessId=[uint32]0;$r=Invoke-FakeExecute
    Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'start receipt blocker';Assert-Equal 1 $script:startCalls 'one start';Assert-Equal 0 $script:restartCalls 'no restart';Assert-Equal $true $r.manualRecoveryRequired 'start failure manual recovery'

    Reset-Fake;$stopped=New-StoppedRawObservation;$stopped.listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=[uint16]1433;owningProcess=[uint32]9999});$script:observations=@($stopped);$r=Invoke-FakeExecute
    Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'conflicting listener blocker';Assert-Equal 0 $script:controlFactoryCalls 'listener conflict no control';Assert-Equal 0 $script:rollbackCalls 'listener conflict no rollback';Assert-Equal $false $r.mutationBoundaryCrossed 'listener conflict no mutation';Assert-Equal $false $r.manualRecoveryRequired 'listener conflict no manual recovery'

    Reset-Fake;$pending=New-StoppedRawObservation;$pending.sqlService.state='Stop Pending';$script:observations=@($pending);$r=Invoke-FakeExecute
    Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'pending state blocker';Assert-Equal 0 $script:controlFactoryCalls 'pending no control';Assert-Equal 0 $script:rollbackCalls 'pending no rollback';Assert-Equal $false $r.manualRecoveryRequired 'pending no manual recovery'
}
Add-Case 'invalid-rollback-receipt-stops-before-restart-and-is-conservative' {
    Reset-Fake;$script:observations=@(New-DriftRawObservation);$script:rollbackResult=New-ValidRollbackResult;$script:rollbackResult.actualSnapshotSha256='0'*64;$r=Invoke-FakeExecute
    Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'rollback blocker';Assert-Equal 1 $script:rollbackCalls 'rollback called';Assert-Equal 0 $script:restartCalls 'no restart';Assert-Equal $true $r.manualRecoveryRequired 'manual recovery'
}
Add-Case 'restart-or-final-baseline-failure-stops-with-manual-recovery' {
    Reset-Fake;$script:observations=@(New-DriftRawObservation);$script:restartReceipt.currentProcessId=4242;$r=Invoke-FakeExecute;Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'restart blocker';Assert-Equal $true $r.manualRecoveryRequired 'restart manual recovery'
    Reset-Fake;$script:observations=@((New-DriftRawObservation),(New-DriftRawObservation));$r=Invoke-FakeExecute;Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'baseline blocker';Assert-Equal 1 $script:restartCalls 'one restart only';Assert-Equal $true $r.manualRecoveryRequired 'baseline manual recovery'
}
Add-Case 'journal-reader-failure-never-constructs-control-or-mutates' {
    Reset-Fake;$script:journalFailure=$true;$r=Invoke-FakeExecute;Assert-Contains 'recovery-entry-contract-or-execution-error' $r.blockers 'reader blocker';Assert-Equal 0 $script:observationCalls 'no observation';Assert-Equal 0 $script:controlFactoryCalls 'no control';Assert-Equal 0 $script:rollbackCalls 'no rollback'
}
Add-Case 'public-entrypoint-exposes-no-injection-boundaries' {
    $parameters=(Get-Command Invoke-LocalSqlLoopbackRecovery).Parameters.Keys
    foreach($forbidden in @('ReadPolicy','ConfigurationApi','JournalReader','ControlApiFactory','RollbackInvoker','LowLevelApi')){Assert-NotContains $forbidden $parameters "public parameter $forbidden"}
    foreach($required in @('Preflight','Execute','ApprovalId','ExpectedJournalSha256','ExecutionAcknowledgement','PolicyPath')){Assert-Contains $required $parameters "public parameter $required"}
}
Add-Case 'production-source-defaults-read-only-retains-journal-and-has-no-side-channel' {
    $source=[IO.File]::ReadAllText($script:ProductionScript)
    foreach($required in @("DefaultParameterSetName='Preflight'",'coding-agent-local-sql-loopback-recovery-entry/v2','APPROVE-SHARED-MSSQLSERVER-LOOPBACK-RECOVERY','Read-LocalSqlLoopbackRecoveryJournal','Invoke-LocalSqlLoopbackSnapshotRollback','RestartSqlService 1','StartSqlService 1',"serviceStart='none'",'journalRetained=$true','baselineObservationSha256')){Assert-True ($source-cmatch[regex]::Escape($required)) "required recovery contract missing: $required"}
    foreach($forbidden in @('Restart-Service','Stop-Service','Start-Service','Set-ItemProperty','Invoke-Sqlcmd','sqlcmd.exe','Remove-Item','Move-Item','Copy-Item','Out-File','Set-Content','Add-Content','Export-Clixml','ComputerName','X509Store','X509Certificate','\.pfx')){Assert-True ($source-cnotmatch[regex]::Escape($forbidden)) "forbidden recovery side path: $forbidden"}
}
Add-Case 'all-core-terminal-results-keep-production-acceptance-pending' {
    Reset-Fake;$baseline=Invoke-FakeCore;Reset-Fake;$script:observations=@(New-TargetRawObservation);$target=Invoke-FakeCore;Reset-Fake;$script:observations=@((New-DriftRawObservation),(New-BaselineRawObservation -ProcessId 6262));$recovered=Invoke-FakeExecute
    Assert-Equal 'pending' $baseline.liveProductionAcceptance 'baseline pending';Assert-Equal 'pending' $target.liveProductionAcceptance 'target pending';Assert-Equal 'pending' $recovered.liveProductionAcceptance 'recovered pending'
    Assert-Equal 'none' $recovered.registryWrite 'registry';Assert-Equal 'none' $recovered.serviceStart 'running recovery start';Assert-Equal 'none' $recovered.sqlQuery 'SQL';Assert-Equal 'none' $recovered.certificateOrStoreAccess 'certificate';Assert-Equal 'none' $recovered.crmDataAccess 'CRM';Assert-Equal $false $recovered.fallbackAttempted 'fallback'
}

$failed=@($results|Where-Object{-not$_.passed})
[pscustomobject]@{mode='offline-injected-hash-bound-sql-recovery-entry';tests=$results.Count;failed=$failed.Count;results=$results;livePolicyReads=0;liveServiceQueries=0;realWmiMutations=0;realServiceStops=0;realServiceStarts=0;registryWrites=0;sqlQueries=0;certificateAccesses=0;outputDirectoriesCreated=0}|ConvertTo-Json -Depth 10 -Compress
if($failed.Count){exit 1}
