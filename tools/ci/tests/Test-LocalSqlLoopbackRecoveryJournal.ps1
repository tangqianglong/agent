#Requires -Version 7.0

$ErrorActionPreference = 'Stop'
$script:ProductionScript = Join-Path (Split-Path -Path $PSScriptRoot -Parent) 'New-LocalSqlLoopbackRecoveryJournal.ps1'
. $script:ProductionScript

$results = @()
function Assert-Equal($Expected,$Actual,[string]$Message){if($Expected-ne$Actual){throw "$Message expected=[$Expected] actual=[$Actual]"}}
function Assert-True([bool]$Value,[string]$Message){if(-not $Value){throw $Message}}
function Add-Case([string]$Name,[scriptblock]$Action){try{&$Action;$script:results+=@{name=$Name;passed=$true}}catch{$script:results+=@{name=$Name;passed=$false;error=$_.Exception.Message}}}
function Assert-ThrowsLike([scriptblock]$Action,[string]$Pattern,[string]$Message){
    try { & $Action; throw "$Message did not throw" }
    catch { if($_.Exception.Message -notlike $Pattern){throw "$Message wrong error=[$($_.Exception.Message)] pattern=[$Pattern]"} }
}

$script:Root = 'F:\kakou-agent-runtime'
$script:State = 'F:\kakou-agent-runtime\state'
$script:CallerSid = 'S-1-5-21-1000-1000-1000-1001'
$script:ApprovalId = '12345678-1234-1234-1234-1234567890ab'
$script:PolicySha256 = 'a' * 64
$script:PlanSha256 = 'b' * 64

function New-Snapshot {
    return [ordered]@{
        schema='coding-agent-local-sql-loopback-snapshot/v1'
        instanceName='MSSQLSERVER'
        instanceId='MSSQL16.MSSQLSERVER'
        protocolName='Tcp'
        enabled=0
        listenOnAllIPs=1
        ipAll=[ordered]@{tcpDynamicPorts='';tcpPort='1433'}
        entries=@(
            [ordered]@{name='IP1';address='fe80::1';active=1;enabled=1;tcpDynamicPorts='';tcpPort='1433'},
            [ordered]@{name='IP5';address='127.0.0.1';active=1;enabled=0;tcpDynamicPorts='0';tcpPort=''}
        )
    }
}

function New-PrivateAclFacts {
    param([string]$OwnerSid=$script:CallerSid,[bool]$Protected=$true)
    $rights=[int64][Security.AccessControl.FileSystemRights]::FullControl
    $inheritance=[int][Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [int][Security.AccessControl.InheritanceFlags]::ObjectInherit
    return [pscustomobject]@{
        OwnerSid=$OwnerSid
        DaclProtected=$Protected
        Rules=@($script:CallerSid,'S-1-5-18','S-1-5-32-544' | ForEach-Object {
            [pscustomobject]@{Sid=$_;Rights=$rights;AccessType='Allow';IsInherited=$false;InheritanceFlags=$inheritance;PropagationFlags=0}
        })
    }
}

function New-DirectoryItem([string]$Path){
    return [pscustomobject]@{FullName=$Path;PSIsContainer=$true;Attributes=[IO.FileAttributes]::Directory;Length=0}
}
function New-FileItem([string]$Path,[int64]$Length){
    return [pscustomobject]@{FullName=$Path;PSIsContainer=$false;Attributes=[IO.FileAttributes]::Normal;Length=$Length}
}

function Reset-Fake {
    $script:snapshot=New-Snapshot
    $script:snapshotSha256=Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $script:snapshot
    $script:target=Get-LocalSqlLoopbackRecoveryJournalPath -ApprovalId $script:ApprovalId
    $script:items=@{
        $script:Root=(New-DirectoryItem $script:Root)
        $script:State=(New-DirectoryItem $script:State)
    }
    $script:acls=@{
        $script:Root=(New-PrivateAclFacts)
        $script:State=(New-PrivateAclFacts)
    }
    $script:files=@{}
    $script:writeCalls=0
    $script:readCalls=0
    $script:writeFailure=$false
    $script:corruptRead=$false
    $script:api=@{
        GetCurrentCallerSid={return $script:CallerSid}
        GetItem={
            param([string]$LiteralPath)
            if($script:items.ContainsKey($LiteralPath)){return $script:items[$LiteralPath]}
            if($script:files.ContainsKey($LiteralPath)){return New-FileItem $LiteralPath ([byte[]]$script:files[$LiteralPath]).Length}
            return $null
        }
        GetAclFacts={param([string]$LiteralPath);if(-not $script:acls.ContainsKey($LiteralPath)){throw 'ACL unavailable'};return $script:acls[$LiteralPath]}
        WriteNewDurable={
            param([string]$LiteralPath,[byte[]]$Bytes)
            $script:writeCalls++
            if($script:writeFailure){throw 'injected durable write failure'}
            if($script:files.ContainsKey($LiteralPath)){throw 'target exists'}
            $copy=[byte[]]::new($Bytes.Length);[Array]::Copy($Bytes,$copy,$Bytes.Length);$script:files[$LiteralPath]=$copy
        }
        ReadAllBytes={
            param([string]$LiteralPath)
            $script:readCalls++
            if(-not $script:files.ContainsKey($LiteralPath)){throw 'target missing'}
            $copy=[byte[]]::new(([byte[]]$script:files[$LiteralPath]).Length);[Array]::Copy([byte[]]$script:files[$LiteralPath],$copy,$copy.Length)
            if($script:corruptRead -and $copy.Length -gt 0){$copy[0]=$copy[0]-bxor 1}
            return ,$copy
        }
    }
}

function Invoke-FakeJournal {
    param([string]$ApprovalId=$script:ApprovalId,[string]$PolicySha256=$script:PolicySha256,[string]$PlanSha256=$script:PlanSha256,[string]$SnapshotSha256=$script:snapshotSha256,[object]$Snapshot=$script:snapshot)
    return New-LocalSqlLoopbackRecoveryJournalCore -ApprovalId $ApprovalId -PolicySha256 $PolicySha256 `
        -PlanSha256 $PlanSha256 -ExpectedSnapshotSha256 $SnapshotSha256 -PreChangeSnapshot $Snapshot -Api $script:api
}

Add-Case 'writes-one-bounded-canonical-immutable-journal' {
    Reset-Fake
    $receipt=Invoke-FakeJournal
    Assert-Equal 1 $script:writeCalls 'write calls'
    Assert-Equal 1 $script:readCalls 'read calls'
    Assert-Equal $true $receipt.prepared 'prepared'
    Assert-Equal 'recovery-journal-prepared' $receipt.status 'status'
    Assert-Equal $script:target $receipt.path 'target path'
    Assert-Equal $script:snapshotSha256 $receipt.snapshotSha256 'snapshot digest'
    Assert-True ($receipt.sha256 -cmatch '^[0-9a-f]{64}$') 'journal digest'
    Assert-True ($receipt.length -gt 0 -and $receipt.length -le 65536) 'bounded journal length'
    $bytes=[byte[]]$script:files[$script:target]
    Assert-True (-not($bytes.Length-ge3 -and $bytes[0]-eq0xef -and $bytes[1]-eq0xbb -and $bytes[2]-eq0xbf)) 'UTF-8 BOM forbidden'
    $text=[Text.UTF8Encoding]::new($false,$true).GetString($bytes)
    Assert-True (-not $text.Contains("`r")) 'journal canonical JSON has no CR'
    $record=$text|ConvertFrom-Json -Depth 40
    Assert-Equal $script:ApprovalId $record.approvalId 'record approval'
    Assert-Equal $script:PolicySha256 $record.policySha256 'record policy'
    Assert-Equal $script:PlanSha256 $record.planSha256 'record plan'
    Assert-Equal $script:snapshotSha256 $record.snapshotSha256 'record snapshot digest'
    Assert-Equal 'MSSQLSERVER' $record.preChangeSnapshot.instanceName 'record snapshot body'
}
Add-Case 'existing-approval-journal-is-never-overwritten' {
    Reset-Fake
    [void](Invoke-FakeJournal)
    Assert-ThrowsLike {Invoke-FakeJournal} '*already exists*' 'duplicate journal'
    Assert-Equal 1 $script:writeCalls 'no overwrite call'
}
Add-Case 'digest-mismatch-stops-before-write' {
    Reset-Fake
    Assert-ThrowsLike {Invoke-FakeJournal -SnapshotSha256 ('0'*64)} '*snapshot digest*' 'snapshot mismatch'
    Assert-Equal 0 $script:writeCalls 'no write'
}
Add-Case 'missing-or-reparse-runtime-directory-stops-before-write' {
    Reset-Fake;$script:items.Remove($script:State)
    Assert-ThrowsLike {Invoke-FakeJournal} '*directory*' 'missing state'
    Assert-Equal 0 $script:writeCalls 'missing state no write'
    Reset-Fake;$script:items[$script:State].Attributes=[IO.FileAttributes]::Directory -bor [IO.FileAttributes]::ReparsePoint
    Assert-ThrowsLike {Invoke-FakeJournal} '*directory*' 'reparse state'
    Assert-Equal 0 $script:writeCalls 'reparse state no write'
}
Add-Case 'private-acl-drift-stops-before-write' {
    Reset-Fake;$script:acls[$script:State].DaclProtected=$false
    Assert-ThrowsLike {Invoke-FakeJournal} '*ACL*' 'state ACL drift'
    Assert-Equal 0 $script:writeCalls 'ACL drift no write'
}
Add-Case 'write-failure-is-not-retried' {
    Reset-Fake;$script:writeFailure=$true
    Assert-ThrowsLike {Invoke-FakeJournal} '*durable write failure*' 'write failure'
    Assert-Equal 1 $script:writeCalls 'single write attempt'
    Assert-Equal 0 $script:readCalls 'no read after failed write'
}
Add-Case 'readback-corruption-fails-closed-without-rewrite' {
    Reset-Fake;$script:corruptRead=$true
    Assert-ThrowsLike {Invoke-FakeJournal} '*read-back*' 'corrupt readback'
    Assert-Equal 1 $script:writeCalls 'no rewrite'
    Assert-Equal 1 $script:readCalls 'one readback'
}
Add-Case 'receipt-validator-rejects-mismatched-hash-binding' {
    Reset-Fake;$receipt=Invoke-FakeJournal;$receipt.planSha256='0'*64
    Assert-ThrowsLike {Assert-LocalSqlLoopbackRecoveryJournalReceipt -Receipt $receipt -ApprovalId $script:ApprovalId -PolicySha256 $script:PolicySha256 -PlanSha256 $script:PlanSha256 -SnapshotSha256 $script:snapshotSha256} '*receipt*' 'receipt mismatch'
}
Add-Case 'production-source-uses-create-new-write-through-flush-and-no-layout-creation' {
    $source=[IO.File]::ReadAllText($script:ProductionScript)
    foreach($required in @('[IO.FileMode]::CreateNew','[IO.FileOptions]::WriteThrough','.Flush($true)','F:\kakou-agent-runtime\state','Get-LocalSqlLoopbackRollbackSnapshotDigest','ConvertTo-Json','ReadAllBytes')){
        Assert-True ($source-cmatch[regex]::Escape($required)) "required durable contract missing: $required"
    }
    foreach($forbidden in @('New-Item','Remove-Item','Move-Item','Copy-Item','Set-Content','Out-File','Add-Content','Export-Clixml')){
        Assert-True ($source-cnotmatch[regex]::Escape($forbidden)) "forbidden layout or fallback path: $forbidden"
    }
}

$failed=@($results|Where-Object{-not$_.passed})
[pscustomobject]@{mode='offline-injected-local-sql-recovery-journal';tests=$results.Count;failed=$failed.Count;results=$results;realWmiMutations=0;realServiceStops=0;realServiceStarts=0;registryWrites=0;sqlQueries=0;certificateAccesses=0;realOutputDirectoriesCreated=0}|ConvertTo-Json -Depth 10 -Compress
if($failed.Count){exit 1}