#Requires -Version 7.0

$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '..\New-LocalSqlLoopbackTransitionLease.ps1')

$results=@()
function Assert-Equal($Expected,$Actual,[string]$Message){if($Expected-ne$Actual){throw "$Message expected=[$Expected] actual=[$Actual]"}}
function Assert-True([bool]$Value,[string]$Message){if(-not$Value){throw $Message}}
function Assert-Contains($Expected,$Values,[string]$Message){if($Expected-notin@($Values)){throw "$Message missing=[$Expected] values=[$(@($Values)-join ',')]"}}
function Assert-ThrowsLike([scriptblock]$Action,[string]$Pattern,[string]$Message){try{&$Action;throw "$Message did not throw"}catch{if($_.Exception.Message-notlike$Pattern){throw "$Message wrong exception: $($_.Exception.Message)"}}}
function Add-Case([string]$Name,[scriptblock]$Action){try{&$Action;$script:results+=@{name=$Name;passed=$true}}catch{$script:results+=@{name=$Name;passed=$false;error=$_.Exception.Message}}}

function New-ValidSecurityFacts {
    $rights=[int64][Security.AccessControl.MutexRights]::FullControl
    return [pscustomobject]@{
        ownerSid=$script:callerSid;daclProtected=$true
        rules=@($script:callerSid,$script:LocalSqlLoopbackTransitionLeaseSystemSid,$script:LocalSqlLoopbackTransitionLeaseAdministratorsSid)|ForEach-Object{
            [pscustomobject]@{sid=$_;rights=$rights;accessType='Allow';isInherited=$false}
        }
    }
}
function Reset-Fake {
    $script:callerSid='S-1-5-21-1111111111-2222222222-3333333333-1001'
    $script:createCalls=0;$script:securityCalls=0;$script:acquireCalls=0;$script:releaseCalls=0;$script:disposeCalls=0
    $script:outcome='acquired';$script:securityFactsOverride=$null;$script:releaseFailure=$false;$script:disposeFailure=$false;$script:events=@()
}
function New-FakePlatformApi {
    return @{
        GetCurrentCallerSid={$script:callerSid}
        CreateOrOpenSecureMutex={
            param([string]$Name,$Security)
            $script:createCalls++;$script:events+='create'
            Assert-Equal $script:LocalSqlLoopbackTransitionLeaseName $Name 'fixed mutex name'
            Assert-True ($Security-is[Security.AccessControl.MutexSecurity]) 'explicit mutex security'
            return [pscustomobject][ordered]@{mutex=[pscustomobject]@{id=$script:createCalls};createdNew=($script:createCalls-eq1)}
        }
        ReadSecurityFacts={
            param([string]$Name)
            $script:securityCalls++;$script:events+='security'
            Assert-Equal $script:LocalSqlLoopbackTransitionLeaseName $Name 'security mutex name'
            if($null-ne$script:securityFactsOverride){return $script:securityFactsOverride}
            return New-ValidSecurityFacts
        }
        TryAcquire={param($Mutex);$script:acquireCalls++;$script:events+='acquire';return $script:outcome}
        Release={param($Mutex);$script:releaseCalls++;$script:events+='release';if($script:releaseFailure){throw'injected release failure'}}
        Dispose={param($Mutex);$script:disposeCalls++;$script:events+='dispose';if($script:disposeFailure){throw'injected dispose failure'}}
    }
}

Add-Case 'fixed-identity-and-platform-construction-are-inert' {
    Reset-Fake
    Assert-Equal 'coding-agent-local-sql-loopback-mssqlserver-transition/v1' $script:LocalSqlLoopbackTransitionLeaseIdentity 'identity'
    Assert-Equal 'Global\CodingAgent.LocalSqlLoopback.MSSQLSERVER.Transition.v1' $script:LocalSqlLoopbackTransitionLeaseName 'name'
    $api=New-LocalSqlLoopbackTransitionLeaseApiCore -PlatformApi (New-FakePlatformApi)
    Assert-Equal 0 $script:createCalls 'no mutex creation while constructing API'
    Assert-True ($api.Acquire-is[scriptblock]) 'acquire boundary';Assert-True ($api.Release-is[scriptblock]) 'release boundary'
}
Add-Case 'acquired-lease-is-approval-bound-and-released-once' {
    Reset-Fake;$api=New-LocalSqlLoopbackTransitionLeaseApiCore -PlatformApi (New-FakePlatformApi)
    $lease=&$api.Acquire 'AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA'
    Assert-Equal 'transition-lease-acquired' $lease.status 'status';Assert-Equal 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa' $lease.approvalId 'canonical approval'
    Assert-True ($lease.leaseToken-match'^[0-9a-f-]{36}$') 'token';Assert-Equal 'create,security,acquire' ($script:events-join',') 'acquisition order'
    $released=&$api.Release $lease
    Assert-Equal 'transition-lease-released' $released.status 'release status';Assert-Equal $lease.leaseToken $released.leaseToken 'token binding'
    Assert-Equal 1 $script:releaseCalls 'one release';Assert-Equal 1 $script:disposeCalls 'one disposal'
}
Add-Case 'different-approval-is-unavailable-while-first-handle-remains-owned' {
    Reset-Fake;$api=New-LocalSqlLoopbackTransitionLeaseApiCore -PlatformApi (New-FakePlatformApi)
    $first=&$api.Acquire 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
    $script:outcome='unavailable';$second=&$api.Acquire 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'
    Assert-Equal 'transition-lease-unavailable' $second.status 'second status';Assert-Equal $false $second.acquired 'second not acquired';Assert-Equal 1 $script:disposeCalls 'contender handle disposed'
    [void](&$api.Release $first)
    Assert-Equal 1 $script:releaseCalls 'only owner released';Assert-Equal 2 $script:disposeCalls 'both handles disposed'
}
Add-Case 'invalid-existing-mutex-acl-stops-before-acquisition' {
    Reset-Fake;$script:securityFactsOverride=New-ValidSecurityFacts;$script:securityFactsOverride.daclProtected=$false
    $api=New-LocalSqlLoopbackTransitionLeaseApiCore -PlatformApi (New-FakePlatformApi)
    Assert-ThrowsLike {&$api.Acquire 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'} '*mutex ACL contract is invalid*' 'ACL failure'
    Assert-Equal 0 $script:acquireCalls 'no wait on invalid ACL';Assert-Equal 1 $script:disposeCalls 'invalid handle disposed';Assert-Equal 0 $script:releaseCalls 'never owned'
}
Add-Case 'abandoned-owner-is-released-but-never-admitted' {
    Reset-Fake;$script:outcome='abandoned';$api=New-LocalSqlLoopbackTransitionLeaseApiCore -PlatformApi (New-FakePlatformApi)
    $receipt=&$api.Acquire 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
    Assert-Equal 'transition-lease-abandoned' $receipt.status 'abandoned status';Assert-Equal $true $receipt.abandoned 'abandoned flag';Assert-Equal $false $receipt.acquired 'not admitted'
    Assert-Equal 1 $script:releaseCalls 'abandoned ownership released';Assert-Equal 1 $script:disposeCalls 'abandoned handle disposed'
    Assert-ThrowsLike {&$api.Release $receipt} '*Only an acquired*' 'abandoned receipt release rejected'
}
Add-Case 'unknown-platform-outcome-fails-closed-and-disposes' {
    Reset-Fake;$script:outcome='retry-later';$api=New-LocalSqlLoopbackTransitionLeaseApiCore -PlatformApi (New-FakePlatformApi)
    Assert-ThrowsLike {&$api.Acquire 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'} '*acquisition outcome is invalid*' 'unknown outcome'
    Assert-Equal 1 $script:disposeCalls 'unknown outcome disposed';Assert-Equal 0 $script:releaseCalls 'unknown outcome not released'
}
Add-Case 'unavailable-dispose-failure-has-no-hidden-retry' {
    Reset-Fake;$script:outcome='unavailable';$script:disposeFailure=$true
    $api=New-LocalSqlLoopbackTransitionLeaseApiCore -PlatformApi (New-FakePlatformApi)
    Assert-ThrowsLike {&$api.Acquire 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'} '*injected dispose failure*' 'unavailable disposal failure'
    Assert-Equal 1 $script:disposeCalls 'single unavailable handle disposal attempt';Assert-Equal 0 $script:releaseCalls 'unavailable handle never owned'
}
Add-Case 'release-failure-has-no-retry-or-fallback' {
    Reset-Fake;$api=New-LocalSqlLoopbackTransitionLeaseApiCore -PlatformApi (New-FakePlatformApi);$lease=&$api.Acquire 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
    $script:releaseFailure=$true
    Assert-ThrowsLike {&$api.Release $lease} '*mutex release failed*' 'release failure'
    Assert-Equal 1 $script:releaseCalls 'single release attempt';Assert-Equal 1 $script:disposeCalls 'failed release handle disposed'
    Assert-ThrowsLike {&$api.Release $lease} '*token is not active*' 'no hidden release retry'
    Assert-Equal 1 $script:releaseCalls 'still one release attempt'
}
Add-Case 'receipt-contract-rejects-forged-identity-and-token' {
    $valid=New-LocalSqlLoopbackTransitionLeaseReceipt -Status transition-lease-acquired -ApprovalId 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa' -LeaseToken '11111111-1111-1111-1111-111111111111'
    $forged=$valid|ConvertTo-Json|ConvertFrom-Json;$forged.name='Local\other'
    Assert-ThrowsLike {Assert-LocalSqlLoopbackTransitionLeaseReceipt -Receipt $forged -ApprovalId $valid.approvalId} '*receipt is invalid*' 'forged name'
    $forged=$valid|ConvertTo-Json|ConvertFrom-Json;$forged.leaseToken='not-a-guid'
    Assert-ThrowsLike {Assert-LocalSqlLoopbackTransitionLeaseReceipt -Receipt $forged -ApprovalId $valid.approvalId} '*receipt is invalid*' 'forged token'
}
Add-Case 'production-source-uses-secured-zero-wait-global-mutex-without-retry' {
    $source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\New-LocalSqlLoopbackTransitionLease.ps1'))
    foreach($required in @('[Threading.MutexAcl]::Create','MutexSecurity','SetAccessRuleProtection($true,$false)','WaitOne(0)','AbandonedMutexException','Global\CodingAgent.LocalSqlLoopback.MSSQLSERVER.Transition.v1')){Assert-True ($source-cmatch[regex]::Escape($required)) "required lease contract missing: $required"}
    foreach($forbidden in @('Start-Sleep','Delete','Remove-Item','FileStream','CreateNew','while(','for(')){Assert-True ($source-cnotmatch[regex]::Escape($forbidden)) "forbidden lease fallback: $forbidden"}
}

$failed=@($results|Where-Object{-not$_.passed})
[pscustomobject]@{mode='offline-injected-shared-mssqlserver-transition-lease';tests=$results.Count;failed=$failed.Count;results=$results;realMutexCreations=0;liveServiceQueries=0;realServiceStops=0;realServiceStarts=0;registryWrites=0;sqlQueries=0;certificateAccesses=0;outputDirectoriesCreated=0}|ConvertTo-Json -Depth 10 -Compress
if($failed.Count){exit 1}