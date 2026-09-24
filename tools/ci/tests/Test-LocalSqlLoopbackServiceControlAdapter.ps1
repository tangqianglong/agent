#Requires -Version 7.0

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\New-LocalSqlLoopbackServiceControlAdapter.ps1')
. (Join-Path $PSScriptRoot '..\Invoke-LocalSqlLoopbackControlledTransition.ps1')

$results = @()
function Assert-Equal($Expected,$Actual,[string]$Message){if($Expected-ne$Actual){throw "$Message expected=[$Expected] actual=[$Actual]"}}
function Assert-True([bool]$Value,[string]$Message){if(-not$Value){throw $Message}}
function Assert-Sequence($Expected,$Actual,[string]$Message){$e=@($Expected)-join "`n";$a=@($Actual)-join "`n";if($e-cne$a){throw "$Message expected=[$(@($Expected)-join ',')] actual=[$(@($Actual)-join ',')]"}}
function Assert-Members($Value,[string[]]$Expected,[string]$Message){$a=@($Value.PSObject.Properties.Name|Sort-Object)-join "`n";$e=@($Expected|Sort-Object)-join "`n";if($a-cne$e){throw "$Message expected=[$($Expected-join ',')] actual=[$($Value.PSObject.Properties.Name-join ',')]"}}
function Assert-Throws([scriptblock]$Action,[string]$Pattern,[string]$Message){try{&$Action;throw "$Message did not throw"}catch{if($_.Exception.Message-cnotmatch$Pattern){throw "$Message wrong error: $($_.Exception.Message)"}}}
function Add-Case([string]$Name,[scriptblock]$Action){try{&$Action;$script:results+=@{name=$Name;passed=$true}}catch{$script:results+=@{name=$Name;passed=$false;error=$_.Exception.Message}}}

function New-Service([string]$State='Running',[uint32]$ProcessId=4242,[string]$Name='MSSQLSERVER',[string]$StartMode='Auto'){
    return [pscustomobject]@{Name=$Name;State=$State;StartMode=$StartMode;ProcessId=$ProcessId}
}
function New-Step([object[]]$Rows){return [pscustomobject]@{rows=@($Rows)}}
function New-HappySequence([uint32]$NewProcessId=5001){
    return @(
        (New-Step @((New-Service 'Running' 4242))),
        (New-Step @((New-Service 'Stop Pending' 4242))),
        (New-Step @((New-Service 'Stopped' 0))),
        (New-Step @((New-Service 'Stopped' 0))),
        (New-Step @((New-Service 'Start Pending' 0))),
        (New-Step @((New-Service 'Running' $NewProcessId))),
        (New-Step @((New-Service 'Running' $NewProcessId)))
    )
}
function New-HappyStartSequence([uint32]$NewProcessId=5001){
    return @(
        (New-Step @((New-Service 'Stopped' 0))),
        (New-Step @((New-Service 'Start Pending' 0))),
        (New-Step @((New-Service 'Running' $NewProcessId))),
        (New-Step @((New-Service 'Running' $NewProcessId)))
    )
}
function Reset-Fake {
    $script:sequence=New-HappySequence
    $script:queryIndex=0
    $script:queryCalls=0
    $script:methodCalls=@()
    $script:delays=@()
    $script:stopResults=@([pscustomobject]@{ReturnValue=[uint32]0})
    $script:startResults=@([pscustomobject]@{ReturnValue=[uint32]0})
    $script:throwStop=$false
    $script:throwStart=$false
}
function New-FakeLowLevelApi {
    return @{
        QueryExactService={
            $script:queryCalls++
            if($script:sequence.Count-eq0){return @()}
            $index=[Math]::Min($script:queryIndex,$script:sequence.Count-1)
            $script:queryIndex++
            return @($script:sequence[$index].rows)
        }
        InvokeServiceMethod={
            param([object]$InputObject,[string]$MethodName)
            $script:methodCalls+=@([pscustomobject]@{method=$MethodName;name=[string]$InputObject.Name;state=[string]$InputObject.State;processId=[uint32]$InputObject.ProcessId})
            if($MethodName-ceq'StopService'){
                if($script:throwStop){throw 'injected stop failure'}
                return @($script:stopResults)
            }
            if($MethodName-ceq'StartService'){
                if($script:throwStart){throw 'injected start failure'}
                return @($script:startResults)
            }
            throw "unexpected method $MethodName"
        }
        Delay={param([int]$Milliseconds)$script:delays+=@($Milliseconds)}
    }
}
function New-FakeAdapter {
    param([Collections.IDictionary]$LowLevelApi)
    if($null-eq$LowLevelApi){$LowLevelApi=New-FakeLowLevelApi}
    return New-LocalSqlLoopbackServiceControlAdapter -LowLevelApi $LowLevelApi -MaximumPolls 8 -PollIntervalMilliseconds 1 -RequiredStableReads 2
}

Reset-Fake
Add-Case 'construction-is-side-effect-free' {
    $api=New-FakeAdapter
    Assert-Equal 0 $script:queryCalls 'constructor query count'
    Assert-Equal 0 $script:methodCalls.Count 'constructor method count'
    Assert-Equal 0 $script:delays.Count 'constructor delay count'
    Assert-Equal 2 $api.Count 'adapter member count'
    Assert-True ($api.Contains('RestartSqlService')) 'adapter RestartSqlService member'
    Assert-True ($api.Contains('StartSqlService')) 'adapter StartSqlService member'
}
Add-Case 'happy-restart-emits-exact-transition-receipt' {
    Reset-Fake;$api=New-FakeAdapter;$receipt=&$api.RestartSqlService 1
    Assert-Members $receipt @('schema','status','serviceName','attempt','previousProcessId','currentProcessId','state','startMode') 'receipt members'
    Assert-Equal 'coding-agent-local-sql-service-restart-receipt/v1' $receipt.schema 'receipt schema'
    Assert-Equal 'restart-complete' $receipt.status 'receipt status'
    Assert-Equal 'MSSQLSERVER' $receipt.serviceName 'service name'
    Assert-Equal 1 $receipt.attempt 'attempt'
    Assert-Equal 4242 $receipt.previousProcessId 'previous pid'
    Assert-Equal 5001 $receipt.currentProcessId 'current pid'
    Assert-Equal 'Running' $receipt.state 'state'
    Assert-Equal 'Auto' $receipt.startMode 'start mode'
    Assert-Sequence @('StopService','StartService') @($script:methodCalls.method) 'method order'
    Assert-Equal 2 $script:methodCalls.Count 'exact method count'
    Assert-True ($script:queryCalls-le8) 'bounded query count'
    Assert-True ($script:delays.Count-le6) 'bounded delay count'
    Assert-LocalSqlLoopbackTransitionRestartReceipt -Receipt $receipt -ExpectedAttempt 1 -ExpectedPreviousProcessId ([Nullable[uint32]]([uint32]4242))
}
Add-Case 'happy-start-from-stopped-emits-exact-recovery-receipt' {
    Reset-Fake;$script:sequence=New-HappyStartSequence;$api=New-FakeAdapter;$receipt=&$api.StartSqlService 1
    Assert-Members $receipt @('schema','status','serviceName','attempt','previousState','previousProcessId','currentProcessId','state','startMode') 'start receipt members'
    Assert-Equal 'coding-agent-local-sql-service-start-receipt/v1' $receipt.schema 'start receipt schema';Assert-Equal 'start-complete' $receipt.status 'start receipt status'
    Assert-Equal 'MSSQLSERVER' $receipt.serviceName 'start service name';Assert-Equal 1 $receipt.attempt 'start attempt';Assert-Equal 'Stopped' $receipt.previousState 'previous state'
    Assert-Equal 0 $receipt.previousProcessId 'previous pid';Assert-Equal 5001 $receipt.currentProcessId 'current pid';Assert-Equal 'Running' $receipt.state 'state';Assert-Equal 'Auto' $receipt.startMode 'start mode'
    Assert-Sequence @('StartService') @($script:methodCalls.method) 'single start only';Assert-True ($script:queryCalls-le4) 'bounded start query count';Assert-True ($script:delays.Count-le3) 'bounded start delay count'
}
Add-Case 'start-from-running-or-malformed-stopped-state-fails-before-method' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 4242))));$api=New-FakeAdapter;Assert-Throws {&$api.StartSqlService 1} 'not in the admitted stopped' 'running start';Assert-Equal 0 $script:methodCalls.Count 'running start method count'
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Stopped' 77))));$api=New-FakeAdapter;Assert-Throws {&$api.StartSqlService 1} 'retained a process identity' 'stopped pid';Assert-Equal 0 $script:methodCalls.Count 'stopped pid method count'
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Stopped' 0 -StartMode 'Manual'))));$api=New-FakeAdapter;Assert-Throws {&$api.StartSqlService 1} 'start mode' 'manual start';Assert-Equal 0 $script:methodCalls.Count 'manual start method count'
}
Add-Case 'direct-start-method-failure-and-timeout-never-retry-or-stop' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Stopped' 0))));$script:startResults=@([pscustomobject]@{ReturnValue=[uint32]2});$api=New-FakeAdapter;Assert-Throws {&$api.StartSqlService 1} 'ReturnValue 2' 'direct start return';Assert-Sequence @('StartService') @($script:methodCalls.method) 'direct start one method'
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Stopped' 0))));$api=New-FakeAdapter;Assert-Throws {&$api.StartSqlService 1} 'stable Running.*bounded polls' 'direct start timeout';Assert-Sequence @('StartService') @($script:methodCalls.method) 'direct start timeout one method'
}
Add-Case 'recovery-attempt-two-is-admitted' {
    Reset-Fake;$api=New-FakeAdapter;$receipt=&$api.RestartSqlService 2
    Assert-Equal 2 $receipt.attempt 'attempt two'
    Assert-LocalSqlLoopbackTransitionRestartReceipt -Receipt $receipt -ExpectedAttempt 2 -ExpectedPreviousProcessId ([Nullable[uint32]]([uint32]4242))
}
Add-Case 'invalid-attempt-stops-before-query' {
    Reset-Fake;$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 3} 'attempt one or two' 'invalid attempt';Assert-Equal 0 $script:queryCalls 'invalid attempt query count'
    Reset-Fake;$api=New-FakeAdapter;Assert-Throws {&$api.StartSqlService 2} 'only controlled attempt one' 'invalid start attempt';Assert-Equal 0 $script:queryCalls 'invalid start attempt query count'
}

foreach($missing in @('QueryExactService','InvokeServiceMethod','Delay')){
    Add-Case "missing-$missing-fails-before-query" {
        Reset-Fake;$low=New-FakeLowLevelApi;$low.Remove($missing);Assert-Throws {New-FakeAdapter $low} "missing.*$missing" 'missing API';Assert-Equal 0 $script:queryCalls 'missing API query count'
    }.GetNewClosure()
}

Add-Case 'missing-initial-service-fails-before-method' {
    Reset-Fake;$script:sequence=@((New-Step @()));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'not resolved uniquely' 'missing service';Assert-Equal 0 $script:methodCalls.Count 'missing service method count'
}
Add-Case 'duplicate-initial-service-fails-before-method' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service),(New-Service))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'not resolved uniquely' 'duplicate service';Assert-Equal 0 $script:methodCalls.Count 'duplicate service method count'
}
Add-Case 'wrong-service-name-fails-before-method' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service -Name 'MSSQL$OTHER'))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'identity is not MSSQLSERVER' 'wrong name';Assert-Equal 0 $script:methodCalls.Count 'wrong name method count'
}
Add-Case 'manual-start-mode-fails-before-method' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service -StartMode 'Manual'))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'start mode' 'manual mode';Assert-Equal 0 $script:methodCalls.Count 'manual mode method count'
}
Add-Case 'stopped-baseline-fails-before-method' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Stopped' 0))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'not in the admitted running' 'stopped baseline';Assert-Equal 0 $script:methodCalls.Count 'stopped baseline method count'
}
Add-Case 'running-zero-pid-fails-before-method' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 0))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'no process identity' 'zero pid';Assert-Equal 0 $script:methodCalls.Count 'zero pid method count'
}
Add-Case 'stopped-nonzero-pid-fails-closed' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Stopped' 77))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'retained a process identity' 'stopped pid';Assert-Equal 0 $script:methodCalls.Count 'stopped pid method count'
}
Add-Case 'missing-required-member-fails-before-method' {
    Reset-Fake;$script:sequence=@((New-Step @([pscustomobject]@{Name='MSSQLSERVER';State='Running';StartMode='Auto'})));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'missing.*ProcessId' 'missing member';Assert-Equal 0 $script:methodCalls.Count 'missing member method count'
}
Add-Case 'paused-state-fails-before-method' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Paused' 4242))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'outside the admitted' 'paused state';Assert-Equal 0 $script:methodCalls.Count 'paused method count'
}

Add-Case 'stop-nonzero-return-never-starts' {
    Reset-Fake;$script:stopResults=@([pscustomobject]@{ReturnValue=[uint32]5});$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'ReturnValue 5' 'stop return';Assert-Sequence @('StopService') @($script:methodCalls.method) 'stop only'
}
Add-Case 'stop-missing-return-never-starts' {
    Reset-Fake;$script:stopResults=@([pscustomobject]@{Other=0});$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'did not return a WMI ReturnValue' 'stop missing result';Assert-Sequence @('StopService') @($script:methodCalls.method) 'stop only'
}
Add-Case 'stop-multiple-results-never-starts' {
    Reset-Fake;$script:stopResults=@([pscustomobject]@{ReturnValue=0},[pscustomobject]@{ReturnValue=0});$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'one exact WMI result' 'stop multiple results';Assert-Sequence @('StopService') @($script:methodCalls.method) 'stop only'
}
Add-Case 'stop-throw-never-starts' {
    Reset-Fake;$script:throwStop=$true;$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'injected stop failure' 'stop throw';Assert-Sequence @('StopService') @($script:methodCalls.method) 'stop only'
}
Add-Case 'stop-timeout-never-starts' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 4242))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'stable Stopped.*bounded polls' 'stop timeout';Assert-Sequence @('StopService') @($script:methodCalls.method) 'stop only';Assert-Equal 9 $script:queryCalls 'initial plus eight repeated bounded reads'
}
Add-Case 'stop-process-drift-never-starts' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 4242))),(New-Step @((New-Service 'Stop Pending' 7777))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'changed process identity while stopping' 'stop drift';Assert-Sequence @('StopService') @($script:methodCalls.method) 'stop only'
}
Add-Case 'missing-service-during-stop-never-starts' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 4242))),(New-Step @()));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'not resolved uniquely' 'missing during stop';Assert-Sequence @('StopService') @($script:methodCalls.method) 'stop only'
}
Add-Case 'service-leaving-stopped-stability-never-starts' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 4242))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Stop Pending' 0))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'left the observed Stopped' 'stopped stability';Assert-Sequence @('StopService') @($script:methodCalls.method) 'stop only'
}

Add-Case 'start-nonzero-return-stops-without-fallback' {
    Reset-Fake;$script:startResults=@([pscustomobject]@{ReturnValue=[uint32]2});$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'ReturnValue 2' 'start return';Assert-Sequence @('StopService','StartService') @($script:methodCalls.method) 'single stop and start'
}
Add-Case 'start-throw-stops-without-fallback' {
    Reset-Fake;$script:throwStart=$true;$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'injected start failure' 'start throw';Assert-Sequence @('StopService','StartService') @($script:methodCalls.method) 'single stop and start'
}
Add-Case 'start-timeout-stops-without-fallback' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 4242))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Start Pending' 0))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'stable Running.*bounded polls' 'start timeout';Assert-Sequence @('StopService','StartService') @($script:methodCalls.method) 'single stop and start'
}
Add-Case 'start-pending-pid-churn-fails-closed' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 4242))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Start Pending' 5001))),(New-Step @((New-Service 'Running' 5002))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'changed process identity during terminal' 'start pending pid churn';Assert-Sequence @('StopService','StartService') @($script:methodCalls.method) 'single stop and start'
}
Add-Case 'old-pid-after-start-fails-closed' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 4242))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Running' 4242))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'reused the pre-restart' 'old pid';Assert-Sequence @('StopService','StartService') @($script:methodCalls.method) 'single stop and start'
}
Add-Case 'running-pid-churn-fails-closed' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 4242))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Running' 5001))),(New-Step @((New-Service 'Running' 5002))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'changed process identity during terminal' 'pid churn';Assert-Sequence @('StopService','StartService') @($script:methodCalls.method) 'single stop and start'
}
Add-Case 'running-terminal-state-must-remain-stable' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 4242))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Running' 5001))),(New-Step @((New-Service 'Start Pending' 5001))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'left the observed Running' 'running stability';Assert-Sequence @('StopService','StartService') @($script:methodCalls.method) 'single stop and start'
}
Add-Case 'duplicate-service-during-start-fails-closed' {
    Reset-Fake;$script:sequence=@((New-Step @((New-Service 'Running' 4242))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Stopped' 0))),(New-Step @((New-Service 'Running' 5001),(New-Service 'Running' 5001))));$api=New-FakeAdapter;Assert-Throws {&$api.RestartSqlService 1} 'not resolved uniquely' 'duplicate during start';Assert-Sequence @('StopService','StartService') @($script:methodCalls.method) 'single stop and start'
}

Add-Case 'source-has-bounded-single-service-control-path' {
    $source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\New-LocalSqlLoopbackServiceControlAdapter.ps1'))
    foreach($required in @('Win32_Service','MSSQLSERVER','StopService','StartService','ReturnValue','MaximumPolls','RequiredStableReads','GetNewClosure')){Assert-True ($source-cmatch[regex]::Escape($required)) "required binding missing: $required"}
    foreach($forbidden in @('Restart-Service','Stop-Service','Start-Service','sc.exe','net.exe','Set-ItemProperty','Invoke-Sqlcmd','sqlcmd.exe','New-CimSession','ComputerName','SessionOption','X509Store','X509Certificate','\.pfx','while (','while(')){Assert-True ($source-cnotmatch[regex]::Escape($forbidden)) "forbidden fallback or unbounded path: $forbidden"}
}
Add-Case 'live-low-level-api-is-not-invoked-by-construction' {
    Reset-Fake
    $api=New-LocalSqlLoopbackServiceControlAdapter -LowLevelApi (New-FakeLowLevelApi) -MaximumPolls 2 -PollIntervalMilliseconds 1 -RequiredStableReads 2
    Assert-Equal 2 $api.Count 'constructed API member count';Assert-True ($api.Contains('RestartSqlService')) 'constructed RestartSqlService member';Assert-True ($api.Contains('StartSqlService')) 'constructed StartSqlService member';Assert-Equal 0 $script:queryCalls 'live-style construction query count'
}

$failed=@($results|Where-Object{-not$_.passed})
[pscustomobject]@{mode='offline-injected-exact-mssqlserver-service-control-adapter';tests=$results.Count;failed=$failed.Count;results=$results;liveServiceQueries=0;realServiceStops=0;realServiceStarts=0;registryWrites=0;sqlQueries=0;certificateAccesses=0;outputDirectoriesCreated=0}|ConvertTo-Json -Depth 8 -Compress
if($failed.Count){exit 1}
