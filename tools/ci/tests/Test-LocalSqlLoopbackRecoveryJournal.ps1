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
$script:OtherApprovalId = '87654321-4321-4321-4321-ba0987654321'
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
function New-Baseline([object]$Configuration=(New-Snapshot)) {
    return [ordered]@{
        configuration=$Configuration
        service=[ordered]@{name='MSSQLSERVER';state='Running';startMode='Auto'}
        listeners=@([ordered]@{localAddress='127.0.0.1';localPort=[uint16]1433;ownedBySqlService=$true})
    }
}
function Copy-Bytes([byte[]]$Bytes){$copy=[byte[]]::new($Bytes.Length);[Array]::Copy($Bytes,$copy,$Bytes.Length);return ,$copy}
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
function New-DirectoryItem([string]$Path){return [pscustomobject]@{FullName=$Path;PSIsContainer=$true;Attributes=[IO.FileAttributes]::Directory;Length=0}}
function New-FileItem([string]$Path,[int64]$Length,[IO.FileAttributes]$Attributes=[IO.FileAttributes]::Normal){return [pscustomobject]@{FullName=$Path;PSIsContainer=$false;Attributes=$Attributes;Length=$Length}}

function Reset-Fake {
    $script:snapshot=New-Snapshot
    $script:snapshotSha256=Get-LocalSqlLoopbackRollbackSnapshotDigest -Snapshot $script:snapshot
    $script:baseline=New-Baseline -Configuration $script:snapshot
    $script:baselineSha256=Get-LocalSqlLoopbackRecoveryBaselineObservationDigest -Observation $script:baseline
    $script:target=Get-LocalSqlLoopbackRecoveryJournalPath -ApprovalId $script:ApprovalId
    $script:items=@{$script:Root=(New-DirectoryItem $script:Root);$script:State=(New-DirectoryItem $script:State)}
    $script:itemOverrides=@{}
    $script:acls=@{$script:Root=(New-PrivateAclFacts);$script:State=(New-PrivateAclFacts)}
    $script:files=@{}
    $script:writeCalls=0;$script:readCalls=0;$script:writeFailure=$false;$script:corruptRead=$false
    $script:api=@{
        GetCurrentCallerSid={return $script:CallerSid}
        GetItem={
            param([string]$LiteralPath)
            if($script:itemOverrides.ContainsKey($LiteralPath)){return $script:itemOverrides[$LiteralPath]}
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
            $script:files[$LiteralPath]=Copy-Bytes $Bytes
        }
        ReadAllBytes={
            param([string]$LiteralPath)
            $script:readCalls++
            if(-not $script:files.ContainsKey($LiteralPath)){throw 'target missing'}
            $copy=Copy-Bytes ([byte[]]$script:files[$LiteralPath])
            if($script:corruptRead -and $copy.Length -gt 0){$copy[0]=$copy[0]-bxor 1}
            return ,$copy
        }
    }
}
function Invoke-FakeJournal {
    param(
        [string]$ApprovalId=$script:ApprovalId,
        [string]$PolicySha256=$script:PolicySha256,
        [string]$PlanSha256=$script:PlanSha256,
        [string]$SnapshotSha256=$script:snapshotSha256,
        [object]$Snapshot=$script:snapshot,
        [string]$BaselineSha256=$script:baselineSha256,
        [object]$Baseline=$script:baseline
    )
    return New-LocalSqlLoopbackRecoveryJournalCore -ApprovalId $ApprovalId -PolicySha256 $PolicySha256 `
        -PlanSha256 $PlanSha256 -ExpectedSnapshotSha256 $SnapshotSha256 -PreChangeSnapshot $Snapshot `
        -ExpectedBaselineObservationSha256 $BaselineSha256 -BaselineObservation $Baseline -Api $script:api
}
function Invoke-FakeRead([string]$ApprovalId=$script:ApprovalId,[string]$ExpectedSha256=''){
    return Read-LocalSqlLoopbackRecoveryJournalCore -ApprovalId $ApprovalId -ExpectedJournalSha256 $ExpectedSha256 -Api $script:api
}
function Set-FakeRecord([object]$Record,[string]$Path=$script:target){
    $script:files[$Path]=[Text.UTF8Encoding]::new($false,$true).GetBytes(($Record|ConvertTo-Json -Depth 40 -Compress))
}

Add-Case 'writes-one-bounded-canonical-v2-journal' {
    Reset-Fake;$receipt=Invoke-FakeJournal
    Assert-Equal 1 $script:writeCalls 'write calls';Assert-Equal 1 $script:readCalls 'read calls';Assert-Equal $true $receipt.prepared 'prepared'
    Assert-Equal 'coding-agent-local-sql-loopback-recovery-journal-receipt/v2' $receipt.schema 'receipt schema'
    Assert-Equal 'recovery-journal-prepared' $receipt.status 'status';Assert-Equal $script:target $receipt.path 'target path'
    Assert-Equal $script:snapshotSha256 $receipt.snapshotSha256 'snapshot digest';Assert-Equal $script:baselineSha256 $receipt.baselineObservationSha256 'baseline digest'
    Assert-True ($receipt.sha256 -cmatch '^[0-9a-f]{64}$') 'journal digest';Assert-True ($receipt.length -gt 0 -and $receipt.length -le 65536) 'bounded length'
    $bytes=[byte[]]$script:files[$script:target];Assert-True (-not($bytes.Length-ge3 -and $bytes[0]-eq0xef -and $bytes[1]-eq0xbb -and $bytes[2]-eq0xbf)) 'UTF-8 BOM forbidden'
    $text=[Text.UTF8Encoding]::new($false,$true).GetString($bytes);Assert-True (-not $text.Contains("`r")) 'canonical JSON has no CR'
    $record=$text|ConvertFrom-Json -Depth 40;Assert-Equal 'coding-agent-local-sql-loopback-recovery-journal/v2' $record.schema 'record schema'
    Assert-Equal $script:ApprovalId $record.approvalId 'record approval';Assert-Equal $script:baselineSha256 $record.baselineObservationSha256 'record baseline digest'
    Assert-Equal 'MSSQLSERVER' $record.preChangeSnapshot.instanceName 'record snapshot body';Assert-Equal 'Running' $record.baselineObservation.service.state 'record baseline body'
}
Add-Case 'reader-verifies-hash-path-canonical-record-and-bindings' {
    Reset-Fake;$receipt=Invoke-FakeJournal;$read=Invoke-FakeRead -ExpectedSha256 $receipt.sha256
    Assert-Equal 'coding-agent-local-sql-loopback-recovery-journal-read/v1' $read.schema 'reader schema';Assert-Equal 'recovery-journal-verified' $read.status 'reader status'
    Assert-Equal $receipt.sha256 $read.sha256 'reader journal digest';Assert-Equal $script:snapshotSha256 $read.snapshotSha256 'reader snapshot';Assert-Equal $script:baselineSha256 $read.baselineObservationSha256 'reader baseline'
    Assert-Equal $script:ApprovalId $read.record.approvalId 'reader record approval';Assert-Equal 'pending' $read.liveProductionAcceptance 'reader acceptance'
}
Add-Case 'existing-approval-journal-is-never-overwritten' {Reset-Fake;[void](Invoke-FakeJournal);Assert-ThrowsLike {Invoke-FakeJournal} '*already exists*' 'duplicate journal';Assert-Equal 1 $script:writeCalls 'no overwrite'}
Add-Case 'snapshot-or-baseline-digest-mismatch-stops-before-write' {
    Reset-Fake;Assert-ThrowsLike {Invoke-FakeJournal -SnapshotSha256 ('0'*64)} '*snapshot digest*' 'snapshot mismatch';Assert-Equal 0 $script:writeCalls 'snapshot no write'
    Reset-Fake;Assert-ThrowsLike {Invoke-FakeJournal -BaselineSha256 ('0'*64)} '*baseline observation digest*' 'baseline mismatch';Assert-Equal 0 $script:writeCalls 'baseline no write'
}
Add-Case 'baseline-configuration-must-be-snapshot-bound' {
    Reset-Fake;$other=New-Snapshot;$other.enabled=1;$baseline=New-Baseline -Configuration $other;$digest=Get-LocalSqlLoopbackRecoveryBaselineObservationDigest -Observation $baseline
    Assert-ThrowsLike {Invoke-FakeJournal -BaselineSha256 $digest -Baseline $baseline} '*not snapshot-bound*' 'configuration binding';Assert-Equal 0 $script:writeCalls 'binding no write'
}
Add-Case 'baseline-contract-rejects-service-listener-and-member-drift' {
    Reset-Fake;$bad=New-Baseline -Configuration $script:snapshot;$bad.service.state='Stopped';Assert-ThrowsLike {Get-LocalSqlLoopbackRecoveryBaselineObservationDigest -Observation $bad} '*service*' 'service drift'
    $bad=New-Baseline -Configuration $script:snapshot;$bad.listeners[0].localPort=[uint16]1434;Assert-ThrowsLike {Get-LocalSqlLoopbackRecoveryBaselineObservationDigest -Observation $bad} '*TCP/1433*' 'listener drift'
    $bad=New-Baseline -Configuration $script:snapshot;$bad.extra='unexpected';Assert-ThrowsLike {Get-LocalSqlLoopbackRecoveryBaselineObservationDigest -Observation $bad} '*member set*' 'member drift'
}
Add-Case 'missing-or-reparse-runtime-directory-stops-before-write' {
    Reset-Fake;$script:items.Remove($script:State);Assert-ThrowsLike {Invoke-FakeJournal} '*directory*' 'missing state';Assert-Equal 0 $script:writeCalls 'missing no write'
    Reset-Fake;$script:items[$script:State].Attributes=[IO.FileAttributes]::Directory -bor [IO.FileAttributes]::ReparsePoint;Assert-ThrowsLike {Invoke-FakeJournal} '*directory*' 'reparse state';Assert-Equal 0 $script:writeCalls 'reparse no write'
}
Add-Case 'private-acl-drift-stops-writer-and-reader' {
    Reset-Fake;$script:acls[$script:State].DaclProtected=$false;Assert-ThrowsLike {Invoke-FakeJournal} '*ACL*' 'writer ACL drift';Assert-Equal 0 $script:writeCalls 'ACL no write'
    Reset-Fake;$receipt=Invoke-FakeJournal;$script:acls[$script:State].DaclProtected=$false;Assert-ThrowsLike {Invoke-FakeRead -ExpectedSha256 $receipt.sha256} '*ACL*' 'reader ACL drift'
}
Add-Case 'write-failure-is-not-retried' {Reset-Fake;$script:writeFailure=$true;Assert-ThrowsLike {Invoke-FakeJournal} '*durable write failure*' 'write failure';Assert-Equal 1 $script:writeCalls 'single write';Assert-Equal 0 $script:readCalls 'no read'}
Add-Case 'readback-corruption-fails-closed-without-rewrite' {Reset-Fake;$script:corruptRead=$true;Assert-ThrowsLike {Invoke-FakeJournal} '*read-back*' 'corrupt readback';Assert-Equal 1 $script:writeCalls 'no rewrite';Assert-Equal 1 $script:readCalls 'one read'}
Add-Case 'receipt-validator-rejects-plan-and-baseline-mismatch' {
    Reset-Fake;$receipt=Invoke-FakeJournal;$receipt.planSha256='0'*64
    Assert-ThrowsLike {Assert-LocalSqlLoopbackRecoveryJournalReceipt -Receipt $receipt -ApprovalId $script:ApprovalId -PolicySha256 $script:PolicySha256 -PlanSha256 $script:PlanSha256 -SnapshotSha256 $script:snapshotSha256 -BaselineObservationSha256 $script:baselineSha256} '*receipt*' 'plan mismatch'
    Reset-Fake;$receipt=Invoke-FakeJournal;$receipt.baselineObservationSha256='0'*64
    Assert-ThrowsLike {Assert-LocalSqlLoopbackRecoveryJournalReceipt -Receipt $receipt -ApprovalId $script:ApprovalId -PolicySha256 $script:PolicySha256 -PlanSha256 $script:PlanSha256 -SnapshotSha256 $script:snapshotSha256 -BaselineObservationSha256 $script:baselineSha256} '*receipt*' 'baseline mismatch'
}
Add-Case 'reader-rejects-wrong-approved-journal-digest' {Reset-Fake;[void](Invoke-FakeJournal);Assert-ThrowsLike {Invoke-FakeRead -ExpectedSha256 ('0'*64)} '*approved digest*' 'journal hash mismatch'}
Add-Case 'reader-rejects-reparse-file-and-length-drift' {
    Reset-Fake;$receipt=Invoke-FakeJournal;$script:itemOverrides[$script:target]=New-FileItem $script:target $receipt.length ([IO.FileAttributes]::ReparsePoint);Assert-ThrowsLike {Invoke-FakeRead -ExpectedSha256 $receipt.sha256} '*file identity or length*' 'reparse file'
    Reset-Fake;$receipt=Invoke-FakeJournal;$script:itemOverrides[$script:target]=New-FileItem $script:target ($receipt.length+1);Assert-ThrowsLike {Invoke-FakeRead -ExpectedSha256 $receipt.sha256} '*file identity or length*' 'length drift'
}
Add-Case 'reader-rejects-tampered-baseline-and-noncanonical-json' {
    Reset-Fake;[void](Invoke-FakeJournal);$record=([Text.UTF8Encoding]::new($false,$true).GetString([byte[]]$script:files[$script:target])|ConvertFrom-Json -Depth 40);$record.baselineObservation.service.startMode='Manual';Set-FakeRecord $record
    Assert-ThrowsLike {Invoke-FakeRead} '*baseline*' 'baseline tamper'
    Reset-Fake;[void](Invoke-FakeJournal);$script:files[$script:target]=[byte[]](@([byte[]]$script:files[$script:target])+[byte[]]@(10));Assert-ThrowsLike {Invoke-FakeRead} '*canonical*' 'noncanonical JSON'
}
Add-Case 'reader-rejects-approval-to-path-substitution' {
    Reset-Fake;[void](Invoke-FakeJournal);$otherPath=Get-LocalSqlLoopbackRecoveryJournalPath -ApprovalId $script:OtherApprovalId;$script:files[$otherPath]=Copy-Bytes ([byte[]]$script:files[$script:target])
    Assert-ThrowsLike {Invoke-FakeRead -ApprovalId $script:OtherApprovalId} '*approval identity*' 'path substitution'
}
Add-Case 'production-source-uses-durable-create-new-strict-reader-and-no-layout-creation' {
    $source=[IO.File]::ReadAllText($script:ProductionScript)
    foreach($required in @('[IO.FileMode]::CreateNew','[IO.FileOptions]::WriteThrough','.Flush($true)','F:\kakou-agent-runtime\state','Get-LocalSqlLoopbackRollbackSnapshotDigest','Get-LocalSqlLoopbackRecoveryBaselineObservationDigest','Read-LocalSqlLoopbackRecoveryJournal','ReadAllBytes')){Assert-True ($source-cmatch[regex]::Escape($required)) "required durable contract missing: $required"}
    foreach($forbidden in @('New-Item','Remove-Item','Move-Item','Copy-Item','Set-Content','Out-File','Add-Content','Export-Clixml')){Assert-True ($source-cnotmatch[regex]::Escape($forbidden)) "forbidden layout or fallback path: $forbidden"}
}

$failed=@($results|Where-Object{-not$_.passed})
[pscustomobject]@{mode='offline-injected-local-sql-recovery-journal-v2';tests=$results.Count;failed=$failed.Count;results=$results;realWmiMutations=0;realServiceStops=0;realServiceStarts=0;registryWrites=0;sqlQueries=0;certificateAccesses=0;realOutputDirectoriesCreated=0}|ConvertTo-Json -Depth 10 -Compress
if($failed.Count){exit 1}
