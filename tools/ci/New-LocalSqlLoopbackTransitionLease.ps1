#Requires -Version 7.0

# Cross-process, fail-closed serialization for the one shared local MSSQLSERVER transition.
# The fixed Global mutex has a protected ACL for the invoking user, SYSTEM and Administrators.
# No stale-lock deletion or retry path exists; an abandoned owner requires manual recovery.

Set-StrictMode -Version Latest

$script:LocalSqlLoopbackTransitionLeaseIdentity = 'coding-agent-local-sql-loopback-mssqlserver-transition/v1'
$script:LocalSqlLoopbackTransitionLeaseName = 'Global\CodingAgent.LocalSqlLoopback.MSSQLSERVER.Transition.v1'
$script:LocalSqlLoopbackTransitionLeaseSystemSid = 'S-1-5-18'
$script:LocalSqlLoopbackTransitionLeaseAdministratorsSid = 'S-1-5-32-544'

function Get-LocalSqlLoopbackTransitionLeaseMemberNames {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Value)
    if($Value -is [Collections.IDictionary]){return @($Value.Keys|ForEach-Object{[string]$_})}
    return @($Value.PSObject.Properties.Name)
}

function Assert-LocalSqlLoopbackTransitionLeaseExactMembers {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Value,[Parameter(Mandatory)][string[]]$Expected,[Parameter(Mandatory)][string]$Context)
    $actual=@(Get-LocalSqlLoopbackTransitionLeaseMemberNames -Value $Value|Sort-Object -CaseSensitive)
    $wanted=@($Expected|Sort-Object -CaseSensitive)
    if($actual.Count-ne$wanted.Count -or ($actual-join"`n")-cne($wanted-join"`n")){throw "$Context has an unexpected member set."}
}

function Get-LocalSqlLoopbackTransitionLeaseExpectedRuleKeys {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$CallerSid)
    $rights=[int64][Security.AccessControl.MutexRights]::FullControl
    return @($CallerSid,$script:LocalSqlLoopbackTransitionLeaseSystemSid,$script:LocalSqlLoopbackTransitionLeaseAdministratorsSid)|
        ForEach-Object{'{0}|{1}|Allow|False'-f$_,$rights}|Sort-Object -CaseSensitive
}

function New-LocalSqlLoopbackTransitionLeaseSecurity {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$CallerSid)
    try{
        $caller=[Security.Principal.SecurityIdentifier]::new($CallerSid)
        if([string]$caller.Value-cne$CallerSid -or $CallerSid-ceq$script:LocalSqlLoopbackTransitionLeaseSystemSid -or
            $CallerSid-ceq$script:LocalSqlLoopbackTransitionLeaseAdministratorsSid){throw 'invalid'}
        $security=[Security.AccessControl.MutexSecurity]::new()
        $security.SetAccessRuleProtection($true,$false)
        $security.SetOwner($caller)
        foreach($sidValue in @($CallerSid,$script:LocalSqlLoopbackTransitionLeaseSystemSid,$script:LocalSqlLoopbackTransitionLeaseAdministratorsSid)){
            $sid=[Security.Principal.SecurityIdentifier]::new($sidValue)
            $rule=[Security.AccessControl.MutexAccessRule]::new($sid,[Security.AccessControl.MutexRights]::FullControl,[Security.AccessControl.AccessControlType]::Allow)
            [void]$security.AddAccessRule($rule)
        }
        return $security
    }catch{throw 'The SQL transition lease caller identity or mutex security contract is invalid.'}
}

function Assert-LocalSqlLoopbackTransitionLeaseSecurityFacts {
    [CmdletBinding()]
    param([AllowNull()][object]$Facts,[Parameter(Mandatory)][string]$CallerSid)
    try{
        if($null-eq$Facts -or [string]$Facts.ownerSid-cne$CallerSid -or -not[bool]$Facts.daclProtected){throw 'invalid'}
        $actual=@($Facts.rules|ForEach-Object{
            '{0}|{1}|{2}|{3}'-f[string]$_.sid,[int64]$_.rights,[string]$_.accessType,[bool]$_.isInherited
        }|Sort-Object -CaseSensitive)
        $expected=@(Get-LocalSqlLoopbackTransitionLeaseExpectedRuleKeys -CallerSid $CallerSid)
        if($actual.Count-ne$expected.Count -or ($actual-join"`n")-cne($expected-join"`n")){throw 'invalid'}
    }catch{throw 'The shared MSSQLSERVER transition mutex ACL contract is invalid.'}
}

function Assert-LocalSqlLoopbackTransitionLeasePlatformApi {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$Api)
    foreach($name in @('GetCurrentCallerSid','CreateOrOpenSecureMutex','ReadSecurityFacts','TryAcquire','Release','Dispose')){
        if(-not$Api.Contains($name) -or $Api[$name]-isnot[scriptblock]){throw "The SQL transition lease platform API is missing the required scriptblock: $name"}
    }
}

function Assert-LocalSqlLoopbackTransitionLeaseApi {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$Api)
    foreach($name in @('Acquire','Release')){
        if(-not$Api.Contains($name) -or $Api[$name]-isnot[scriptblock]){throw "The SQL transition lease API is missing the required scriptblock: $name"}
    }
}

function ConvertTo-LocalSqlLoopbackTransitionLeaseApprovalId {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$ApprovalId)
    if($ApprovalId-cnotmatch'^[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$'){
        throw 'The SQL transition lease approval identifier is not an exact GUID.'
    }
    try{$parsed=[guid]::ParseExact($ApprovalId,'D')}catch{throw 'The SQL transition lease approval identifier is not an exact GUID.'}
    return $parsed.ToString('D').ToLowerInvariant()
}

function New-LocalSqlLoopbackTransitionLeaseReceipt {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('transition-lease-acquired','transition-lease-unavailable','transition-lease-abandoned')][string]$Status,
        [Parameter(Mandatory)][string]$ApprovalId,
        [AllowEmptyString()][string]$LeaseToken=''
    )
    $canonical=(ConvertTo-LocalSqlLoopbackTransitionLeaseApprovalId -ApprovalId $ApprovalId)
    return [pscustomobject][ordered]@{
        schema='coding-agent-local-sql-loopback-transition-lease-receipt/v1'
        status=$Status
        acquired=($Status-ceq'transition-lease-acquired')
        abandoned=($Status-ceq'transition-lease-abandoned')
        identity=$script:LocalSqlLoopbackTransitionLeaseIdentity
        name=$script:LocalSqlLoopbackTransitionLeaseName
        approvalId=$canonical
        leaseToken=$LeaseToken
        liveProductionAcceptance='pending'
    }
}

function Assert-LocalSqlLoopbackTransitionLeaseReceipt {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Receipt,[Parameter(Mandatory)][string]$ApprovalId)
    try{
        $canonical=ConvertTo-LocalSqlLoopbackTransitionLeaseApprovalId -ApprovalId $ApprovalId
        Assert-LocalSqlLoopbackTransitionLeaseExactMembers -Value $Receipt -Expected @(
            'schema','status','acquired','abandoned','identity','name','approvalId','leaseToken','liveProductionAcceptance'
        ) -Context 'SQL transition lease receipt'
        if([string]$Receipt.schema-cne'coding-agent-local-sql-loopback-transition-lease-receipt/v1' -or
            [string]$Receipt.identity-cne$script:LocalSqlLoopbackTransitionLeaseIdentity -or
            [string]$Receipt.name-cne$script:LocalSqlLoopbackTransitionLeaseName -or
            [string]$Receipt.approvalId-cne$canonical -or [string]$Receipt.liveProductionAcceptance-cne'pending'){throw 'invalid'}
        switch([string]$Receipt.status){
            'transition-lease-acquired'{if(-not[bool]$Receipt.acquired -or [bool]$Receipt.abandoned -or [string]$Receipt.leaseToken-cnotmatch'^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$'){throw 'invalid'}}
            'transition-lease-unavailable'{if([bool]$Receipt.acquired -or [bool]$Receipt.abandoned -or [string]$Receipt.leaseToken-cne''){throw 'invalid'}}
            'transition-lease-abandoned'{if([bool]$Receipt.acquired -or -not[bool]$Receipt.abandoned -or [string]$Receipt.leaseToken-cne''){throw 'invalid'}}
            default{throw 'invalid'}
        }
    }catch{throw "The SQL transition lease receipt is invalid: $($_.Exception.Message)"}
}

function Assert-LocalSqlLoopbackTransitionLeaseReleaseReceipt {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Receipt,[Parameter(Mandatory)][object]$LeaseReceipt)
    try{
        Assert-LocalSqlLoopbackTransitionLeaseReceipt -Receipt $LeaseReceipt -ApprovalId ([string]$LeaseReceipt.approvalId)
        if(-not[bool]$LeaseReceipt.acquired){throw 'invalid acquisition receipt'}
        Assert-LocalSqlLoopbackTransitionLeaseExactMembers -Value $Receipt -Expected @(
            'schema','status','released','identity','name','approvalId','leaseToken','liveProductionAcceptance'
        ) -Context 'SQL transition lease release receipt'
        if([string]$Receipt.schema-cne'coding-agent-local-sql-loopback-transition-lease-release-receipt/v1' -or
            [string]$Receipt.status-cne'transition-lease-released' -or -not[bool]$Receipt.released -or
            [string]$Receipt.identity-cne[string]$LeaseReceipt.identity -or [string]$Receipt.name-cne[string]$LeaseReceipt.name -or
            [string]$Receipt.approvalId-cne[string]$LeaseReceipt.approvalId -or [string]$Receipt.leaseToken-cne[string]$LeaseReceipt.leaseToken -or
            [string]$Receipt.liveProductionAcceptance-cne'pending'){throw 'invalid'}
    }catch{throw "The SQL transition lease release receipt is invalid: $($_.Exception.Message)"}
}

function New-LocalSqlLoopbackTransitionLeaseApiCore {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$PlatformApi)
    Assert-LocalSqlLoopbackTransitionLeasePlatformApi -Api $PlatformApi
    $handles=[Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $leaseName=$script:LocalSqlLoopbackTransitionLeaseName
    $canonicalizeApprovalId=${function:ConvertTo-LocalSqlLoopbackTransitionLeaseApprovalId}
    $newSecurity=${function:New-LocalSqlLoopbackTransitionLeaseSecurity}
    $assertExactMembers=${function:Assert-LocalSqlLoopbackTransitionLeaseExactMembers}
    $assertSecurityFacts=${function:Assert-LocalSqlLoopbackTransitionLeaseSecurityFacts}
    $newReceipt=${function:New-LocalSqlLoopbackTransitionLeaseReceipt}
    $assertReceipt=${function:Assert-LocalSqlLoopbackTransitionLeaseReceipt}

    $acquire={
        param([string]$ApprovalId)
        $canonical=& $canonicalizeApprovalId -ApprovalId $ApprovalId
        $callerSid=[string](& $PlatformApi.GetCurrentCallerSid)
        $security=& $newSecurity -CallerSid $callerSid
        $opened=$null;$mustDispose=$false
        try{
            $opened=& $PlatformApi.CreateOrOpenSecureMutex $leaseName $security
            & $assertExactMembers -Value $opened -Expected @('mutex','createdNew') -Context 'SQL transition mutex open result'
            if($null-eq$opened.mutex){throw 'The SQL transition mutex open result has no handle.'}
            $mustDispose=$true
            & $assertSecurityFacts -Facts (& $PlatformApi.ReadSecurityFacts $leaseName) -CallerSid $callerSid
            $outcome=[string](& $PlatformApi.TryAcquire $opened.mutex)
            if($outcome-ceq'unavailable'){
                $mustDispose=$false
                & $PlatformApi.Dispose $opened.mutex
                return & $newReceipt -Status transition-lease-unavailable -ApprovalId $canonical
            }
            if($outcome-ceq'abandoned'){
                & $PlatformApi.Release $opened.mutex
                $mustDispose=$false
                & $PlatformApi.Dispose $opened.mutex
                return & $newReceipt -Status transition-lease-abandoned -ApprovalId $canonical
            }
            if($outcome-cne'acquired'){throw 'The SQL transition mutex acquisition outcome is invalid.'}
            $token=[guid]::NewGuid().ToString('D').ToLowerInvariant()
            $handles.Add($token,$opened.mutex);$mustDispose=$false
            return & $newReceipt -Status transition-lease-acquired -ApprovalId $canonical -LeaseToken $token
        }catch{
            if($mustDispose -and $null-ne$opened -and $null-ne$opened.mutex){try{& $PlatformApi.Dispose $opened.mutex}catch{}}
            throw
        }
    }.GetNewClosure()

    $release={
        param($LeaseReceipt)
        & $assertReceipt -Receipt $LeaseReceipt -ApprovalId ([string]$LeaseReceipt.approvalId)
        if(-not[bool]$LeaseReceipt.acquired){throw 'Only an acquired SQL transition lease can be released.'}
        $token=[string]$LeaseReceipt.leaseToken
        if(-not$handles.ContainsKey($token)){throw 'The SQL transition lease token is not active in this API instance.'}
        $mutex=$handles[$token];[void]$handles.Remove($token)
        $releaseError=$null;$disposeError=$null
        try{& $PlatformApi.Release $mutex}catch{$releaseError=$_}
        try{& $PlatformApi.Dispose $mutex}catch{$disposeError=$_}
        if($null-ne$releaseError){throw "The SQL transition mutex release failed: $($releaseError.Exception.Message)"}
        if($null-ne$disposeError){throw "The SQL transition mutex disposal failed: $($disposeError.Exception.Message)"}
        return [pscustomobject][ordered]@{
            schema='coding-agent-local-sql-loopback-transition-lease-release-receipt/v1'
            status='transition-lease-released'
            released=$true
            identity=[string]$LeaseReceipt.identity
            name=[string]$LeaseReceipt.name
            approvalId=[string]$LeaseReceipt.approvalId
            leaseToken=$token
            liveProductionAcceptance='pending'
        }
    }.GetNewClosure()

    return @{Acquire=$acquire;Release=$release}
}

function New-LocalSqlLoopbackTransitionLeasePlatformApi {
    [CmdletBinding()]
    param()
    return @{
        GetCurrentCallerSid={
            $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
            if($null-eq$identity.User){throw 'The current Windows identity has no SID.'}
            return [string]$identity.User.Value
        }
        CreateOrOpenSecureMutex={
            param([string]$Name,[Security.AccessControl.MutexSecurity]$Security)
            $createdNew=$false
            $mutex=[Threading.MutexAcl]::Create($false,$Name,[ref]$createdNew,$Security)
            return [pscustomobject][ordered]@{mutex=$mutex;createdNew=[bool]$createdNew}
        }
        ReadSecurityFacts={
            param([string]$Name)
            $sections=[Security.AccessControl.AccessControlSections]::Owner-bor[Security.AccessControl.AccessControlSections]::Access
            $security=[Security.AccessControl.MutexSecurity]::new($Name,$sections)
            $owner=$security.GetOwner([Security.Principal.SecurityIdentifier])
            $rules=@($security.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])|ForEach-Object{
                [pscustomobject]@{sid=[string]$_.IdentityReference.Value;rights=[int64]$_.MutexRights;accessType=[string]$_.AccessControlType;isInherited=[bool]$_.IsInherited}
            })
            return [pscustomobject]@{ownerSid=[string]$owner.Value;daclProtected=[bool]$security.AreAccessRulesProtected;rules=$rules}
        }
        TryAcquire={
            param([Threading.Mutex]$Mutex)
            try {
                if($Mutex.WaitOne(0)){return 'acquired'}
                return 'unavailable'
            }
            catch [Threading.AbandonedMutexException] {return 'abandoned'}
        }
        Release={param([Threading.Mutex]$Mutex);$Mutex.ReleaseMutex()}
        Dispose={param([Threading.Mutex]$Mutex);$Mutex.Dispose()}
    }
}

function New-LocalSqlLoopbackTransitionLeaseApi {
    [CmdletBinding()]
    param()
    return New-LocalSqlLoopbackTransitionLeaseApiCore -PlatformApi (New-LocalSqlLoopbackTransitionLeasePlatformApi)
}