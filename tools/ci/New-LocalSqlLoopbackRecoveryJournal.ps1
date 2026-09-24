#Requires -Version 7.0

# Immutable, hash-bound recovery journal for the fixed local MSSQLSERVER loopback transition.
# The journal is admitted only into the pre-created private runtime state directory. This file
# never creates directories, overwrites an approval journal, mutates SQL, or invokes a fallback.

Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'Invoke-LocalSqlLoopbackSnapshotRollback.ps1')

$script:LocalSqlLoopbackRecoveryRoot = 'F:\kakou-agent-runtime'
$script:LocalSqlLoopbackRecoveryStateRoot = 'F:\kakou-agent-runtime\state'
$script:LocalSqlLoopbackRecoverySystemSid = 'S-1-5-18'
$script:LocalSqlLoopbackRecoveryAdministratorsSid = 'S-1-5-32-544'
$script:LocalSqlLoopbackRecoveryJournalMaximumBytes = 65536

function Test-LocalSqlLoopbackRecoveryPathEqual {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Left,[Parameter(Mandatory)][string]$Right)
    return [string]::Equals($Left,$Right,[StringComparison]::OrdinalIgnoreCase)
}

function Get-LocalSqlLoopbackRecoveryMemberNames {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Value)
    if($Value -is [Collections.IDictionary]){return @($Value.Keys|ForEach-Object{[string]$_})}
    return @($Value.PSObject.Properties.Name)
}

function Assert-LocalSqlLoopbackRecoveryExactMembers {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Value,
        [Parameter(Mandatory)][string[]]$Expected,
        [Parameter(Mandatory)][string]$Context
    )
    $actual=@(Get-LocalSqlLoopbackRecoveryMemberNames -Value $Value|Sort-Object -CaseSensitive)
    $wanted=@($Expected|Sort-Object -CaseSensitive)
    if($actual.Count-ne$wanted.Count -or ($actual-join"`n")-cne($wanted-join"`n")){
        throw "$Context has an unexpected member set."
    }
}

function ConvertTo-LocalSqlLoopbackRecoveryApprovalId {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$ApprovalId)
    if($ApprovalId-cnotmatch'^[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$'){
        throw 'The recovery journal approval identifier is not an exact GUID.'
    }
    try{$parsed=[guid]::ParseExact($ApprovalId,'D')}catch{throw 'The recovery journal approval identifier is not an exact GUID.'}
    return $parsed.ToString('D').ToLowerInvariant()
}

function Get-LocalSqlLoopbackRecoveryJournalPath {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$ApprovalId)
    $canonical=ConvertTo-LocalSqlLoopbackRecoveryApprovalId -ApprovalId $ApprovalId
    return $script:LocalSqlLoopbackRecoveryStateRoot+'\local-sql-loopback-recovery-'+$canonical+'.json'
}

function Get-LocalSqlLoopbackRecoverySha256 {
    [CmdletBinding()]
    param([Parameter(Mandatory)][byte[]]$Bytes)
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes)).ToLowerInvariant()
}

function Assert-LocalSqlLoopbackRecoverySha256 {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Value,[Parameter(Mandatory)][string]$Context)
    if($Value-cnotmatch'^[0-9a-fA-F]{64}$'){throw "$Context is not an exact SHA-256 digest."}
    return $Value.ToLowerInvariant()
}

function Assert-LocalSqlLoopbackRecoveryDirectoryItem {
    [CmdletBinding()]
    param([AllowNull()][object]$Item,[Parameter(Mandatory)][string]$ExpectedPath)
    try{
        if($null-eq$Item -or -not(Test-LocalSqlLoopbackRecoveryPathEqual -Left ([string]$Item.FullName) -Right $ExpectedPath) -or -not[bool]$Item.PSIsContainer){throw'invalid'}
        $attributes=[IO.FileAttributes]$Item.Attributes
        if(($attributes-band[IO.FileAttributes]::Directory)-eq0 -or ($attributes-band[IO.FileAttributes]::ReparsePoint)-ne0){throw'invalid'}
    }catch{throw "The required private recovery journal directory is missing or invalid: $ExpectedPath"}
}

function Assert-LocalSqlLoopbackRecoveryFileItem {
    [CmdletBinding()]
    param([AllowNull()][object]$Item,[Parameter(Mandatory)][string]$ExpectedPath,[Parameter(Mandatory)][int64]$ExpectedLength)
    try{
        if($null-eq$Item -or -not(Test-LocalSqlLoopbackRecoveryPathEqual -Left ([string]$Item.FullName) -Right $ExpectedPath) -or [bool]$Item.PSIsContainer){throw'invalid'}
        $attributes=[IO.FileAttributes]$Item.Attributes
        if(($attributes-band[IO.FileAttributes]::Directory)-ne0 -or ($attributes-band[IO.FileAttributes]::ReparsePoint)-ne0 -or [int64]$Item.Length-ne$ExpectedLength){throw'invalid'}
    }catch{throw 'The recovery journal read-back file identity or length is invalid.'}
}

function Assert-LocalSqlLoopbackRecoveryCallerSid {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$CallerSid)
    try{
        $sid=[Security.Principal.SecurityIdentifier]::new($CallerSid)
        if([string]$sid.Value-cne$CallerSid -or $CallerSid-ceq$script:LocalSqlLoopbackRecoverySystemSid -or $CallerSid-ceq$script:LocalSqlLoopbackRecoveryAdministratorsSid){throw'invalid'}
    }catch{throw 'The recovery journal caller identity is invalid.'}
    return $CallerSid
}

function Get-LocalSqlLoopbackRecoveryExpectedRuleKeys {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$CallerSid)
    $rights=[int64][Security.AccessControl.FileSystemRights]::FullControl
    $inheritance=[int][Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [int][Security.AccessControl.InheritanceFlags]::ObjectInherit
    return @($CallerSid,$script:LocalSqlLoopbackRecoverySystemSid,$script:LocalSqlLoopbackRecoveryAdministratorsSid)|
        ForEach-Object{'{0}|{1}|Allow|False|{2}|0'-f$_,$rights,$inheritance}|Sort-Object -CaseSensitive
}

function Assert-LocalSqlLoopbackRecoveryPrivateAcl {
    [CmdletBinding()]
    param([AllowNull()][object]$AclFacts,[Parameter(Mandatory)][string]$CallerSid,[Parameter(Mandatory)][string]$Context)
    try{
        if($null-eq$AclFacts -or [string]$AclFacts.OwnerSid-cne$CallerSid -or -not[bool]$AclFacts.DaclProtected){throw'invalid'}
        $actual=@($AclFacts.Rules|ForEach-Object{
            '{0}|{1}|{2}|{3}|{4}|{5}'-f[string]$_.Sid,[int64]$_.Rights,[string]$_.AccessType,[bool]$_.IsInherited,[int]$_.InheritanceFlags,[int]$_.PropagationFlags
        }|Sort-Object -CaseSensitive)
        $expected=@(Get-LocalSqlLoopbackRecoveryExpectedRuleKeys -CallerSid $CallerSid)
        if($actual.Count-ne$expected.Count -or ($actual-join"`n")-cne($expected-join"`n")){throw'invalid'}
    }catch{throw "The private recovery journal ACL contract is invalid for $Context."}
}

function New-LocalSqlLoopbackRecoveryJournalRecord {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ApprovalId,
        [Parameter(Mandatory)][string]$PolicySha256,
        [Parameter(Mandatory)][string]$PlanSha256,
        [Parameter(Mandatory)][string]$SnapshotSha256,
        [Parameter(Mandatory)][object]$PreChangeSnapshot
    )
    return [ordered]@{
        schema='coding-agent-local-sql-loopback-recovery-journal/v1'
        approvalId=$ApprovalId
        policySha256=$PolicySha256
        planSha256=$PlanSha256
        snapshotSha256=$SnapshotSha256
        preChangeSnapshot=$PreChangeSnapshot
    }
}

function ConvertTo-LocalSqlLoopbackRecoveryJournalBytes {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Record)
    $json=$Record|ConvertTo-Json -Depth 40 -Compress
    $bytes=[Text.UTF8Encoding]::new($false,$true).GetBytes($json)
    if($bytes.Length-lt1 -or $bytes.Length-gt$script:LocalSqlLoopbackRecoveryJournalMaximumBytes){
        throw "The recovery journal canonical JSON is outside the allowed byte bound: $($bytes.Length)."
    }
    return ,$bytes
}

function Assert-LocalSqlLoopbackRecoveryJournalReadBack {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][byte[]]$Bytes,
        [Parameter(Mandatory)][string]$ApprovalId,
        [Parameter(Mandatory)][string]$PolicySha256,
        [Parameter(Mandatory)][string]$PlanSha256,
        [Parameter(Mandatory)][string]$SnapshotSha256
    )
    if($Bytes.Length-lt1 -or $Bytes.Length-gt$script:LocalSqlLoopbackRecoveryJournalMaximumBytes){throw 'The recovery journal read-back length is outside the allowed bound.'}
    if($Bytes.Length-ge3 -and $Bytes[0]-eq0xef -and $Bytes[1]-eq0xbb -and $Bytes[2]-eq0xbf){throw 'The recovery journal read-back contains a forbidden UTF-8 BOM.'}
    try{
        $json=[Text.UTF8Encoding]::new($false,$true).GetString($Bytes)
        $record=$json|ConvertFrom-Json -Depth 40 -NoEnumerate
    }catch{throw "The recovery journal read-back is not strict UTF-8 canonical JSON: $($_.Exception.Message)"}
    Assert-LocalSqlLoopbackRecoveryExactMembers -Value $record -Expected @('schema','approvalId','policySha256','planSha256','snapshotSha256','preChangeSnapshot') -Context 'recovery journal read-back'
    if([string]$record.schema-cne'coding-agent-local-sql-loopback-recovery-journal/v1' -or
        [string]$record.approvalId-cne$ApprovalId -or [string]$record.policySha256-cne$PolicySha256 -or
        [string]$record.planSha256-cne$PlanSha256 -or [string]$record.snapshotSha256-cne$SnapshotSha256){
        throw 'The recovery journal read-back hash binding is invalid.'
    }
    $owned=ConvertTo-LocalSqlLoopbackRollbackSnapshot -Snapshot $record.preChangeSnapshot
    $actualSnapshotSha256=Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $owned
    if($actualSnapshotSha256-cne$SnapshotSha256){throw 'The recovery journal read-back snapshot digest is invalid.'}
    $canonicalRecord=New-LocalSqlLoopbackRecoveryJournalRecord -ApprovalId $ApprovalId -PolicySha256 $PolicySha256 -PlanSha256 $PlanSha256 -SnapshotSha256 $SnapshotSha256 -PreChangeSnapshot $owned
    [byte[]]$canonicalBytes=ConvertTo-LocalSqlLoopbackRecoveryJournalBytes -Record $canonicalRecord
    if($canonicalBytes.Length-ne$Bytes.Length){throw 'The recovery journal read-back is not canonical.'}
    for($index=0;$index-lt$Bytes.Length;$index++){if($Bytes[$index]-ne$canonicalBytes[$index]){throw 'The recovery journal read-back is not canonical.'}}
}

function Assert-LocalSqlLoopbackRecoveryJournalReceipt {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Receipt,
        [Parameter(Mandatory)][string]$ApprovalId,
        [Parameter(Mandatory)][string]$PolicySha256,
        [Parameter(Mandatory)][string]$PlanSha256,
        [Parameter(Mandatory)][string]$SnapshotSha256
    )
    try{
        $canonicalApprovalId=ConvertTo-LocalSqlLoopbackRecoveryApprovalId -ApprovalId $ApprovalId
        $policy=Assert-LocalSqlLoopbackRecoverySha256 -Value $PolicySha256 -Context 'Expected policy digest'
        $plan=Assert-LocalSqlLoopbackRecoverySha256 -Value $PlanSha256 -Context 'Expected plan digest'
        $snapshot=Assert-LocalSqlLoopbackRecoverySha256 -Value $SnapshotSha256 -Context 'Expected snapshot digest'
        Assert-LocalSqlLoopbackRecoveryExactMembers -Value $Receipt -Expected @('schema','status','prepared','path','sha256','length','approvalId','policySha256','planSha256','snapshotSha256','liveProductionAcceptance') -Context 'recovery journal receipt'
        $expectedPath=Get-LocalSqlLoopbackRecoveryJournalPath -ApprovalId $canonicalApprovalId
        if([string]$Receipt.schema-cne'coding-agent-local-sql-loopback-recovery-journal-receipt/v1' -or
            [string]$Receipt.status-cne'recovery-journal-prepared' -or -not[bool]$Receipt.prepared -or
            -not(Test-LocalSqlLoopbackRecoveryPathEqual -Left ([string]$Receipt.path) -Right $expectedPath) -or
            [string]$Receipt.approvalId-cne$canonicalApprovalId -or [string]$Receipt.policySha256-cne$policy -or
            [string]$Receipt.planSha256-cne$plan -or [string]$Receipt.snapshotSha256-cne$snapshot -or
            [string]$Receipt.sha256-cnotmatch'^[0-9a-f]{64}$' -or [int64]$Receipt.length-lt1 -or
            [int64]$Receipt.length-gt$script:LocalSqlLoopbackRecoveryJournalMaximumBytes -or
            [string]$Receipt.liveProductionAcceptance-cne'pending'){
            throw'invalid'
        }
    }catch{throw "The recovery journal receipt is invalid: $($_.Exception.Message)"}
}

function Assert-LocalSqlLoopbackRecoveryJournalApi {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$Api)
    foreach($name in @('GetCurrentCallerSid','GetItem','GetAclFacts','WriteNewDurable','ReadAllBytes')){
        if(-not$Api.Contains($name) -or $Api[$name]-isnot[scriptblock]){throw "The recovery journal API is missing the required scriptblock: $name"}
    }
}

function New-LocalSqlLoopbackRecoveryJournalCore {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ApprovalId,
        [Parameter(Mandatory)][string]$PolicySha256,
        [Parameter(Mandatory)][string]$PlanSha256,
        [Parameter(Mandatory)][string]$ExpectedSnapshotSha256,
        [Parameter(Mandatory)][object]$PreChangeSnapshot,
        [Parameter(Mandatory)][Collections.IDictionary]$Api
    )
    Assert-LocalSqlLoopbackRecoveryJournalApi -Api $Api
    $canonicalApprovalId=ConvertTo-LocalSqlLoopbackRecoveryApprovalId -ApprovalId $ApprovalId
    $policy=Assert-LocalSqlLoopbackRecoverySha256 -Value $PolicySha256 -Context 'Policy digest'
    $plan=Assert-LocalSqlLoopbackRecoverySha256 -Value $PlanSha256 -Context 'Plan digest'
    $snapshot=Assert-LocalSqlLoopbackRecoverySha256 -Value $ExpectedSnapshotSha256 -Context 'Snapshot digest'
    $ownedSnapshot=ConvertTo-LocalSqlLoopbackRollbackSnapshot -Snapshot $PreChangeSnapshot
    $actualSnapshotSha256=Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $ownedSnapshot
    if($actualSnapshotSha256-cne$snapshot){throw 'The recovery journal snapshot digest does not match the approved digest.'}

    $callerSid=Assert-LocalSqlLoopbackRecoveryCallerSid -CallerSid ([string](& $Api.GetCurrentCallerSid))
    foreach($directory in @($script:LocalSqlLoopbackRecoveryRoot,$script:LocalSqlLoopbackRecoveryStateRoot)){
        $item=& $Api.GetItem $directory
        Assert-LocalSqlLoopbackRecoveryDirectoryItem -Item $item -ExpectedPath $directory
        $acl=& $Api.GetAclFacts $directory
        Assert-LocalSqlLoopbackRecoveryPrivateAcl -AclFacts $acl -CallerSid $callerSid -Context $directory
    }

    $target=Get-LocalSqlLoopbackRecoveryJournalPath -ApprovalId $canonicalApprovalId
    if($null-ne(& $Api.GetItem $target)){throw "The recovery journal for this approval already exists: $target"}
    $record=New-LocalSqlLoopbackRecoveryJournalRecord -ApprovalId $canonicalApprovalId -PolicySha256 $policy -PlanSha256 $plan -SnapshotSha256 $snapshot -PreChangeSnapshot $ownedSnapshot
    [byte[]]$bytes=ConvertTo-LocalSqlLoopbackRecoveryJournalBytes -Record $record
    & $Api.WriteNewDurable $target $bytes

    try{
        $readResult=& $Api.ReadAllBytes $target
        [byte[]]$readBack=$null
        if($readResult-is[byte[]]){$readBack=$readResult}else{$readBack=[byte[]]@($readResult)}
        Assert-LocalSqlLoopbackRecoveryFileItem -Item (& $Api.GetItem $target) -ExpectedPath $target -ExpectedLength $bytes.Length
        if($readBack.Length-ne$bytes.Length){throw 'The recovery journal read-back length differs from the durable write.'}
        Assert-LocalSqlLoopbackRecoveryJournalReadBack -Bytes $readBack -ApprovalId $canonicalApprovalId -PolicySha256 $policy -PlanSha256 $plan -SnapshotSha256 $snapshot
        $journalSha256=Get-LocalSqlLoopbackRecoverySha256 -Bytes $readBack
        if($journalSha256-cne(Get-LocalSqlLoopbackRecoverySha256 -Bytes $bytes)){throw 'The recovery journal read-back digest differs from the durable write.'}
    }catch{throw "The recovery journal read-back verification failed: $($_.Exception.Message)"}

    $receipt=[pscustomobject][ordered]@{
        schema='coding-agent-local-sql-loopback-recovery-journal-receipt/v1'
        status='recovery-journal-prepared'
        prepared=$true
        path=$target
        sha256=$journalSha256
        length=[int64]$readBack.Length
        approvalId=$canonicalApprovalId
        policySha256=$policy
        planSha256=$plan
        snapshotSha256=$snapshot
        liveProductionAcceptance='pending'
    }
    Assert-LocalSqlLoopbackRecoveryJournalReceipt -Receipt $receipt -ApprovalId $canonicalApprovalId -PolicySha256 $policy -PlanSha256 $plan -SnapshotSha256 $snapshot
    return $receipt
}

function New-LocalSqlLoopbackRecoveryJournalApi {
    [CmdletBinding()]
    param()
    return @{
        GetCurrentCallerSid={
            $identity=[Security.Principal.WindowsIdentity]::GetCurrent()
            if($null-eq$identity.User){throw 'The current Windows identity has no SID.'}
            return [string]$identity.User.Value
        }
        GetItem={
            param([string]$LiteralPath)
            try{return Microsoft.PowerShell.Management\Get-Item -LiteralPath $LiteralPath -Force -ErrorAction Stop}
            catch{if($_.Exception-is[System.Management.Automation.ItemNotFoundException]){return $null};throw}
        }
        GetAclFacts={
            param([string]$LiteralPath)
            $acl=Microsoft.PowerShell.Security\Get-Acl -LiteralPath $LiteralPath -ErrorAction Stop
            $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier])
            $rules=@($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])|ForEach-Object{
                [pscustomobject]@{Sid=[string]$_.IdentityReference.Value;Rights=[int64]$_.FileSystemRights;AccessType=[string]$_.AccessControlType;IsInherited=[bool]$_.IsInherited;InheritanceFlags=[int]$_.InheritanceFlags;PropagationFlags=[int]$_.PropagationFlags}
            })
            return [pscustomobject]@{OwnerSid=[string]$owner.Value;DaclProtected=[bool]$acl.AreAccessRulesProtected;Rules=$rules}
        }
        WriteNewDurable={
            param([string]$LiteralPath,[byte[]]$Bytes)
            $stream=[IO.FileStream]::new($LiteralPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None,4096,[IO.FileOptions]::WriteThrough)
            try{$stream.Write($Bytes,0,$Bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
        }
        ReadAllBytes={param([string]$LiteralPath);return ,([IO.File]::ReadAllBytes($LiteralPath))}
    }
}

function New-LocalSqlLoopbackRecoveryJournal {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$')][string]$ApprovalId,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$PolicySha256,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$PlanSha256,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSnapshotSha256,
        [Parameter(Mandatory)][object]$PreChangeSnapshot
    )
    return New-LocalSqlLoopbackRecoveryJournalCore -ApprovalId $ApprovalId -PolicySha256 $PolicySha256 -PlanSha256 $PlanSha256 `
        -ExpectedSnapshotSha256 $ExpectedSnapshotSha256 -PreChangeSnapshot $PreChangeSnapshot -Api (New-LocalSqlLoopbackRecoveryJournalApi)
}