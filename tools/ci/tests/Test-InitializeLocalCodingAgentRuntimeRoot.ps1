# Offline contract tests. All identity, filesystem and ACL operations are injected.
# No UAC, live ACL mutation, directory creation, deletion or output file occurs.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:Root = 'F:\kakou-agent-runtime'
$script:Roles = @('disks', 'vm', 'media', 'state')
$script:CallerSid = 'S-1-5-21-111-222-333-1001'
$script:SystemSid = 'S-1-5-18'
$script:AdministratorsSid = 'S-1-5-32-544'
$script:ProductionScript = Join-Path (Split-Path -Path $PSScriptRoot -Parent) 'Initialize-LocalCodingAgentRuntimeRoot.ps1'
$script:ValidationScript = Join-Path (Split-Path -Path $PSScriptRoot -Parent) 'Test-LocalCodingAgentRuntimeRoot.ps1'

function Assert-Equal($Expected, $Actual, [string]$Reason) {
    if ($Expected -cne $Actual) { throw "$Reason expected=[$Expected] actual=[$Actual]" }
}
function Assert-True([bool]$Value, [string]$Reason) {
    if (-not $Value) { throw $Reason }
}
function Assert-False([bool]$Value, [string]$Reason) {
    if ($Value) { throw $Reason }
}
function Add-Call([string]$Name, $Arguments = $null) {
    $script:Calls.Add([pscustomobject]@{ Name = $Name; Arguments = $Arguments })
}
function New-DirectoryItem([string]$Path, [bool]$Reparse = $false) {
    $attributes = [IO.FileAttributes]::Directory
    if ($Reparse) { $attributes = $attributes -bor [IO.FileAttributes]::ReparsePoint }
    return [pscustomobject]@{
        FullName = $Path
        Name = [IO.Path]::GetFileName($Path)
        PSIsContainer = $true
        Attributes = $attributes
    }
}
function New-FileItem([string]$Path) {
    return [pscustomobject]@{
        FullName = $Path
        Name = [IO.Path]::GetFileName($Path)
        PSIsContainer = $false
        Attributes = [IO.FileAttributes]::Normal
    }
}
function New-AclRule(
    [string]$Sid,
    [long]$Rights,
    [string]$AccessType,
    [bool]$IsInherited,
    [int]$InheritanceFlags,
    [int]$PropagationFlags
) {
    return [pscustomobject]@{
        Sid = $Sid
        Rights = [int64]$Rights
        AccessType = $AccessType
        IsInherited = $IsInherited
        InheritanceFlags = $InheritanceFlags
        PropagationFlags = $PropagationFlags
    }
}
function New-InheritedAcl([string]$OwnerSid = $script:CallerSid) {
    return [pscustomobject]@{
        OwnerSid = $OwnerSid
        DaclProtected = $false
        Rules = @(
            (New-AclRule 'S-1-5-32-545' 1179817 'Allow' $true 0 0),
            (New-AclRule $script:SystemSid 2032127 'Allow' $true 0 0)
        )
    }
}
function New-InheritedPrivateAcl([string]$OwnerSid = $script:AdministratorsSid) {
    $inheritance = [int][Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
        [int][Security.AccessControl.InheritanceFlags]::ObjectInherit
    $rights = [int64][Security.AccessControl.FileSystemRights]::FullControl
    return [pscustomobject]@{
        OwnerSid = $OwnerSid
        DaclProtected = $false
        Rules = @(
            (New-AclRule $script:CallerSid $rights 'Allow' $true $inheritance 0),
            (New-AclRule $script:SystemSid $rights 'Allow' $true $inheritance 0),
            (New-AclRule $script:AdministratorsSid $rights 'Allow' $true $inheritance 0)
        )
    }
}

function New-PrivateAcl([string]$OwnerSid = $script:CallerSid) {
    $inheritance = [int][Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
        [int][Security.AccessControl.InheritanceFlags]::ObjectInherit
    $rights = [int64][Security.AccessControl.FileSystemRights]::FullControl
    return [pscustomobject]@{
        OwnerSid = $OwnerSid
        DaclProtected = $true
        Rules = @(
            (New-AclRule $script:CallerSid $rights 'Allow' $false $inheritance 0),
            (New-AclRule $script:SystemSid $rights 'Allow' $false $inheritance 0),
            (New-AclRule $script:AdministratorsSid $rights 'Allow' $false $inheritance 0)
        )
    }
}
function Add-DirectoryState([string]$Path, $Acl) {
    $item = New-DirectoryItem $Path
    $script:Items[$Path] = $item
    $script:Children[$Path] = @()
    $script:Acls[$Path] = $Acl
    return $item
}
function Add-RecoverableRoot {
    [void](Add-DirectoryState $script:Root (New-InheritedAcl))
}
function Add-PrivateLayout {
    [void](Add-DirectoryState $script:Root (New-PrivateAcl))
    $children = @()
    foreach ($role in $script:Roles) {
        $path = $script:Root + '\' + $role
        $children += Add-DirectoryState $path (New-PrivateAcl)
    }
    $script:Children[$script:Root] = $children
}
function Add-KnownPartialPrivateLayout([int]$RoleCount) {
    if ($RoleCount -lt 0 -or $RoleCount -gt $script:Roles.Count) { throw 'invalid fixture role count' }
    [void](Add-DirectoryState $script:Root (New-PrivateAcl))
    $children = @()
    for ($index = 0; $index -lt $RoleCount; $index++) {
        $role = $script:Roles[$index]
        $path = $script:Root + '\' + $role
        $acl = if ($index -eq ($RoleCount - 1)) { New-InheritedPrivateAcl } else { New-PrivateAcl }
        $children += Add-DirectoryState $path $acl
    }
    $script:Children[$script:Root] = $children
}
function Reset-Case {
    $script:Case = 'success'
    $script:Calls = New-Object 'Collections.Generic.List[object]'
    $script:Items = @{}
    $script:Children = @{}
    $script:Acls = @{}
}
function Get-MutationCalls {
    return @($script:Calls | Where-Object Name -In @('NewDirectory','SetPrivateAcl'))
}
function Assert-NoMutations([string]$Reason) {
    Assert-Equal 0 @(Get-MutationCalls).Count $Reason
}
function New-FakeApi {
    return @{
        GetCurrentCallerSid = {
            Add-Call 'GetCurrentCallerSid'
            if ($script:Case -eq 'identity-query-error') { throw 'fixture private identity failure' }
            if ($script:Case -eq 'identity-invalid') { return 'not-a-sid' }
            return $script:CallerSid
        }
        GetItem = {
            param([string]$LiteralPath)
            Add-Call 'GetItem' $LiteralPath
            if ($script:Case -eq 'root-query-error' -and $LiteralPath -ceq $script:Root) {
                throw 'fixture private root query failure'
            }
            if ($script:Items.ContainsKey($LiteralPath)) { return $script:Items[$LiteralPath] }
            return $null
        }
        GetChildren = {
            param([string]$LiteralPath)
            Add-Call 'GetChildren' $LiteralPath
            if ($script:Case -eq 'children-query-error') { throw 'fixture private child query failure' }
            if (-not $script:Children.ContainsKey($LiteralPath)) { throw 'fixture missing children' }
            return @($script:Children[$LiteralPath])
        }
        GetAclFacts = {
            param([string]$LiteralPath)
            Add-Call 'GetAclFacts' $LiteralPath
            if ($script:Case -eq 'acl-query-error') { throw 'fixture private ACL query failure' }
            if (-not $script:Acls.ContainsKey($LiteralPath)) { throw 'fixture missing ACL' }
            return $script:Acls[$LiteralPath]
        }
        NewDirectory = {
            param([string]$LiteralPath)
            Add-Call 'NewDirectory' $LiteralPath
            if (($script:Case -eq 'root-create-error' -and $LiteralPath -ceq $script:Root) -or
                ($script:Case -eq 'role-create-error' -and $LiteralPath -ceq ($script:Root + '\disks'))) {
                throw 'fixture private create failure'
            }
            if ($script:Items.ContainsKey($LiteralPath)) { throw 'fixture collision' }
            $initialOwner = if ($LiteralPath -ceq $script:Root) {
                $script:CallerSid
            } else {
                # An elevated Windows process can create a child owned by Administrators even
                # when the protected parent grants the caller full control. Production must
                # normalize this transient owner rather than reject its own secure child.
                $script:AdministratorsSid
            }
            $item = Add-DirectoryState $LiteralPath (New-InheritedAcl $initialOwner)
            if ($LiteralPath -cne $script:Root) {
                $script:Children[$script:Root] = @($script:Children[$script:Root]) + $item
            }
            if ($script:Case -eq 'created-root-owner-drift' -and $LiteralPath -ceq $script:Root) {
                $script:Acls[$LiteralPath] = New-InheritedAcl 'S-1-5-21-9-9-9-9'
            }
        }
        SetPrivateAcl = {
            param([string]$LiteralPath, [string]$CallerSid)
            Add-Call 'SetPrivateAcl' ([pscustomobject]@{ Path=$LiteralPath; CallerSid=$CallerSid })
            if (($script:Case -eq 'root-acl-error' -and $LiteralPath -ceq $script:Root) -or
                ($script:Case -eq 'role-acl-error' -and $LiteralPath -ceq ($script:Root + '\disks'))) {
                throw 'fixture private ACL mutation failure'
            }
            $script:Acls[$LiteralPath] = New-PrivateAcl $CallerSid
            if ($script:Case -eq 'root-acl-verification-drift' -and $LiteralPath -ceq $script:Root) {
                $script:Acls[$LiteralPath].Rules += New-AclRule 'S-1-5-32-545' 1179817 'Allow' $false 0 0
            }
            if ($script:Case -eq 'root-layout-drift' -and $LiteralPath -ceq $script:Root) {
                $unexpected = Add-DirectoryState ($script:Root + '\unexpected') (New-PrivateAcl)
                $script:Children[$script:Root] = @($unexpected)
            }
            if ($script:Case -eq 'final-extra-root-member' -and $LiteralPath -ceq ($script:Root + '\state')) {
                $unexpected = Add-DirectoryState ($script:Root + '\unexpected') (New-PrivateAcl)
                $script:Children[$script:Root] = @($script:Children[$script:Root]) + $unexpected
            }
            if ($script:Case -eq 'final-nonempty-role' -and $LiteralPath -ceq ($script:Root + '\state')) {
                $script:Children[$script:Root + '\media'] = @(New-FileItem ($script:Root + '\media\unexpected.iso'))
            }
        }
    }
}
function Invoke-Core(
    [bool]$Elevated,
    [bool]$RecoveryAuthorized,
    [bool]$PartialRecoveryAuthorized = $false
) {
    return Invoke-LocalCodingAgentRuntimeRootCore -Api (New-FakeApi) `
        -Elevated $Elevated -RecoveryAuthorized $RecoveryAuthorized `
        -PartialRecoveryAuthorized $PartialRecoveryAuthorized
}
function Invoke-ExpectedFailure(
    [string]$Expected,
    [bool]$Elevated = $true,
    [bool]$RecoveryAuthorized = $false,
    [bool]$PartialRecoveryAuthorized = $false
) {
    $message = $null
    try { Invoke-Core $Elevated $RecoveryAuthorized $PartialRecoveryAuthorized | Out-Null }
    catch { $message = [string]$_.Exception.Message }
    Assert-Equal $Expected $message 'fixed failure'
    Assert-False ($message -match 'fixture') 'provider detail leaked'
}

. $script:ProductionScript
. $script:ValidationScript

function Invoke-ValidationCore {
    return Invoke-LocalCodingAgentRuntimeRootValidationCore -Api (New-FakeApi)
}
function Invoke-ValidationExpectedFailure([string]$Expected) {
    $message = $null
    try { Invoke-ValidationCore | Out-Null }
    catch { $message = [string]$_.Exception.Message }
    Assert-Equal $Expected $message 'fixed validation failure'
    Assert-False ($message -match 'fixture') 'validation provider detail leaked'
}

$results = New-Object 'Collections.Generic.List[object]'
function Run-Test([string]$Name, [scriptblock]$Body) {
    try {
        & $Body
        $results.Add([pscustomobject]@{ name=$Name; passed=$true; error=$null })
    } catch {
        $results.Add([pscustomobject]@{ name=$Name; passed=$false; error=$_.Exception.Message })
    }
}

Run-Test 'production ACL descriptor contains only the three trusted full-control rules' {
    $security = New-PrivateDirectorySecurity $script:CallerSid
    $owner = $security.GetOwner([Security.Principal.SecurityIdentifier])
    $facts = [pscustomobject]@{
        OwnerSid = [string]$owner.Value
        DaclProtected = [bool]$security.AreAccessRulesProtected
        Rules = @($security.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) |
            ForEach-Object {
                [pscustomobject]@{
                    Sid = [string]$_.IdentityReference.Value
                    Rights = [int64]$_.FileSystemRights
                    AccessType = [string]$_.AccessControlType
                    IsInherited = [bool]$_.IsInherited
                    InheritanceFlags = [int]$_.InheritanceFlags
                    PropagationFlags = [int]$_.PropagationFlags
                }
            })
    }
    Assert-PrivateAclFacts $facts $script:CallerSid
}
Run-Test 'absent root creates exact private skeleton' {
    Reset-Case
    $receipt = Invoke-Core $true $false
    Assert-Equal 'coding-agent-local-runtime-root/v1' $receipt.schema 'schema'
    Assert-Equal 'initialized' $receipt.status 'status'
    Assert-True $receipt.createdRoot 'created root receipt'
    Assert-False $receipt.recoveredKnownEmptyRoot 'not empty-root recovery'
    Assert-False $receipt.recoveredKnownPartialLayout 'not partial-layout recovery'
    Assert-True $receipt.daclProtected 'protected receipt'
    Assert-Equal 3 $receipt.trustedPrincipalCount 'trusted count'
    Assert-False $receipt.cleanupAttempted 'no cleanup'
    Assert-False $receipt.retryAttempted 'no retry'
    Assert-Equal ($script:Roles -join ',') (@($receipt.roles) -join ',') 'roles'
    Assert-Equal 5 @($script:Calls | Where-Object Name -eq 'NewDirectory').Count 'directory creates'
    Assert-Equal 5 @($script:Calls | Where-Object Name -eq 'SetPrivateAcl').Count 'ACL writes'
    Assert-Equal 0 @($receipt | ConvertTo-Json -Depth 4 | Select-String 'S-1-5-').Count 'receipt hides SIDs'
}
Run-Test 'elevated role creation normalizes the transient Administrators owner' {
    Reset-Case
    $receipt = Invoke-Core $true $false
    Assert-Equal 'initialized' $receipt.status 'status'
    foreach ($role in $script:Roles) {
        $path = $script:Root + '\' + $role
        Assert-Equal $script:CallerSid $script:Acls[$path].OwnerSid "normalized owner $role"
        Assert-True $script:Acls[$path].DaclProtected "protected role $role"
    }
}
Run-Test 'explicit recovery switch does not change absent-root semantics' {
    Reset-Case
    $receipt = Invoke-Core $true $true
    Assert-Equal 'initialized' $receipt.status 'status'
    Assert-True $receipt.createdRoot 'created root'
    Assert-False $receipt.recoveredKnownEmptyRoot 'no recovery occurred'
}
Run-Test 'known empty root requires explicit recovery flag' {
    Reset-Case
    Add-RecoverableRoot
    Invoke-ExpectedFailure 'runtime-known-empty-root-recovery-flag-required'
    Assert-NoMutations 'recovery flag boundary'
}
Run-Test 'explicitly authorized known empty root is recovered narrowly' {
    Reset-Case
    Add-RecoverableRoot
    $receipt = Invoke-Core $true $true
    Assert-Equal 'initialized' $receipt.status 'status'
    Assert-False $receipt.createdRoot 'root already existed'
    Assert-True $receipt.recoveredKnownEmptyRoot 'recovery receipt'
    Assert-Equal 4 @($script:Calls | Where-Object Name -eq 'NewDirectory').Count 'only role creates'
    Assert-Equal 5 @($script:Calls | Where-Object Name -eq 'SetPrivateAcl').Count 'root and role ACL writes'
}
Run-Test 'exact initialized layout is read-only idempotent validation' {
    Reset-Case
    Add-PrivateLayout
    $receipt = Invoke-Core $true $false
    Assert-Equal 'already-initialized' $receipt.status 'status'
    Assert-False $receipt.createdRoot 'created root'
    Assert-False $receipt.recoveredKnownEmptyRoot 'recovered root'
    Assert-NoMutations 'idempotent validation'
}
Run-Test 'protected partial prefix requires an explicit partial-recovery flag' {
    Reset-Case
    Add-KnownPartialPrivateLayout 1
    Invoke-ExpectedFailure 'runtime-existing-private-layout-invalid'
    Assert-NoMutations 'partial recovery flag boundary'
}
Run-Test 'explicit partial recovery normalizes the inherited role and completes the skeleton' {
    Reset-Case
    Add-KnownPartialPrivateLayout 1
    $receipt = Invoke-Core $true $false $true
    Assert-Equal 'initialized' $receipt.status 'status'
    Assert-False $receipt.createdRoot 'existing root'
    Assert-False $receipt.recoveredKnownEmptyRoot 'not empty-root recovery'
    Assert-True $receipt.recoveredKnownPartialLayout 'partial recovery receipt'
    Assert-Equal 3 @($script:Calls | Where-Object Name -eq 'NewDirectory').Count 'remaining role creates'
    Assert-Equal 4 @($script:Calls | Where-Object Name -eq 'SetPrivateAcl').Count 'one normalization plus three new ACLs'
    foreach ($role in $script:Roles) {
        $path = $script:Root + '\' + $role
        Assert-PrivateAclFacts $script:Acls[$path] $script:CallerSid
        Assert-Equal 0 @($script:Children[$path]).Count "empty recovered role $role"
    }
}
Run-Test 'partial recovery resumes after multiple already-private prefix roles' {
    Reset-Case
    Add-KnownPartialPrivateLayout 3
    $receipt = Invoke-Core $true $false $true
    Assert-True $receipt.recoveredKnownPartialLayout 'partial recovery receipt'
    Assert-Equal 1 @($script:Calls | Where-Object Name -eq 'NewDirectory').Count 'only final role created'
    Assert-Equal 2 @($script:Calls | Where-Object Name -eq 'SetPrivateAcl').Count 'last inherited role and final role normalized'
}
Run-Test 'partial recovery rejects a non-prefix namespace without mutation' {
    Reset-Case
    [void](Add-DirectoryState $script:Root (New-PrivateAcl))
    $unexpected = Add-DirectoryState ($script:Root + '\vm') (New-InheritedPrivateAcl)
    $script:Children[$script:Root] = @($unexpected)
    Invoke-ExpectedFailure 'runtime-known-partial-layout-contract-invalid' $true $false $true
    Assert-NoMutations 'non-prefix partial layout'
}
Run-Test 'partial recovery rejects content inside an existing role without mutation' {
    Reset-Case
    Add-KnownPartialPrivateLayout 1
    $script:Children[$script:Root + '\disks'] = @(
        New-FileItem ($script:Root + '\disks\unexpected.vhdx'))
    Invoke-ExpectedFailure 'runtime-known-partial-layout-contract-invalid' $true $false $true
    Assert-NoMutations 'nonempty partial role'
}
Run-Test 'partial recovery rejects an untrusted inherited ACL without mutation' {
    Reset-Case
    Add-KnownPartialPrivateLayout 1
    $script:Acls[$script:Root + '\disks'].Rules +=
        New-AclRule 'S-1-5-32-545' 1179817 'Allow' $true 0 0
    Invoke-ExpectedFailure 'runtime-known-partial-layout-contract-invalid' $true $false $true
    Assert-NoMutations 'foreign inherited partial ACL'
}
Run-Test 'non-elevated fails before identity or filesystem calls' {
    Reset-Case
    Invoke-ExpectedFailure 'runtime-root-requires-elevation' $false $false
    Assert-Equal 0 $script:Calls.Count 'no API calls'
}
Run-Test 'invalid API is rejected before identity or filesystem calls' {
    Reset-Case
    $message = $null
    try { Invoke-LocalCodingAgentRuntimeRootCore -Api @{} -Elevated $true -RecoveryAuthorized $false | Out-Null }
    catch { $message = $_.Exception.Message }
    Assert-Equal 'runtime-api-invalid' $message 'API error'
    Assert-Equal 0 $script:Calls.Count 'no calls'
}
Run-Test 'identity provider failure is sanitized' {
    Reset-Case
    $script:Case = 'identity-query-error'
    Invoke-ExpectedFailure 'runtime-caller-identity-query-failed'
    Assert-NoMutations 'identity query boundary'
}
Run-Test 'invalid caller SID is rejected before filesystem observation' {
    Reset-Case
    $script:Case = 'identity-invalid'
    Invoke-ExpectedFailure 'runtime-caller-identity-invalid'
    Assert-Equal 0 @($script:Calls | Where-Object Name -ne 'GetCurrentCallerSid').Count 'identity-only calls'
}
Run-Test 'root query failure is sanitized without mutation' {
    Reset-Case
    $script:Case = 'root-query-error'
    Invoke-ExpectedFailure 'runtime-root-query-failed'
    Assert-NoMutations 'root query boundary'
}
Run-Test 'existing file is never adopted as the root' {
    Reset-Case
    $script:Items[$script:Root] = New-FileItem $script:Root
    Invoke-ExpectedFailure 'runtime-directory-invalid' $true $true
    Assert-NoMutations 'file root boundary'
}
Run-Test 'existing reparse directory is never adopted' {
    Reset-Case
    $script:Items[$script:Root] = New-DirectoryItem $script:Root $true
    Invoke-ExpectedFailure 'runtime-directory-invalid' $true $true
    Assert-NoMutations 'reparse boundary'
}
Run-Test 'wrong-owner empty root is not recovered' {
    Reset-Case
    Add-RecoverableRoot
    $script:Acls[$script:Root] = New-InheritedAcl 'S-1-5-21-9-9-9-9'
    Invoke-ExpectedFailure 'runtime-known-empty-root-contract-invalid' $true $true
    Assert-NoMutations 'owner boundary'
}
Run-Test 'explicit ACE prevents recovery takeover' {
    Reset-Case
    Add-RecoverableRoot
    $script:Acls[$script:Root].Rules += New-AclRule $script:CallerSid 2032127 'Allow' $false 0 0
    Invoke-ExpectedFailure 'runtime-known-empty-root-contract-invalid' $true $true
    Assert-NoMutations 'explicit ACE boundary'
}
Run-Test 'nonempty root prevents recovery takeover' {
    Reset-Case
    Add-RecoverableRoot
    $file = New-FileItem ($script:Root + '\unknown.bin')
    $script:Items[$file.FullName] = $file
    $script:Children[$script:Root] = @($file)
    Invoke-ExpectedFailure 'runtime-known-empty-root-contract-invalid' $true $true
    Assert-NoMutations 'nonempty boundary'
}
Run-Test 'protected but malformed root is not reclassified as recoverable' {
    Reset-Case
    [void](Add-DirectoryState $script:Root (New-PrivateAcl))
    Invoke-ExpectedFailure 'runtime-existing-private-layout-invalid' $true $true
    Assert-NoMutations 'protected root boundary'
}
Run-Test 'root creation failure stops without cleanup or retry' {
    Reset-Case
    $script:Case = 'root-create-error'
    Invoke-ExpectedFailure 'runtime-root-create-failed-preserved-no-retry'
    Assert-Equal 1 @(Get-MutationCalls).Count 'single create attempt'
}
Run-Test 'new root owner drift stops before ACL mutation' {
    Reset-Case
    $script:Case = 'created-root-owner-drift'
    Invoke-ExpectedFailure 'runtime-created-directory-owner-invalid-preserved-no-retry'
    Assert-Equal 1 @($script:Calls | Where-Object Name -eq 'NewDirectory').Count 'root created once'
    Assert-Equal 0 @($script:Calls | Where-Object Name -eq 'SetPrivateAcl').Count 'no ACL mutation'
}
Run-Test 'root ACL failure preserves root and creates no roles' {
    Reset-Case
    $script:Case = 'root-acl-error'
    Invoke-ExpectedFailure 'runtime-acl-apply-failed-preserved-no-retry'
    Assert-Equal 1 @($script:Calls | Where-Object Name -eq 'NewDirectory').Count 'root only create'
    Assert-Equal 1 @($script:Calls | Where-Object Name -eq 'SetPrivateAcl').Count 'single ACL attempt'
}
Run-Test 'root ACL verification drift stops before role creation' {
    Reset-Case
    $script:Case = 'root-acl-verification-drift'
    Invoke-ExpectedFailure 'runtime-acl-verification-failed-preserved-no-retry'
    Assert-Equal 1 @($script:Calls | Where-Object Name -eq 'NewDirectory').Count 'root only create'
}
Run-Test 'root namespace drift stops before role creation' {
    Reset-Case
    $script:Case = 'root-layout-drift'
    Invoke-ExpectedFailure 'runtime-root-layout-drift-preserved-no-retry'
    Assert-Equal 1 @($script:Calls | Where-Object Name -eq 'NewDirectory').Count 'root only create'
}
Run-Test 'role creation failure is single-attempt and preserved' {
    Reset-Case
    $script:Case = 'role-create-error'
    Invoke-ExpectedFailure 'runtime-role-create-failed-preserved-no-retry'
    Assert-Equal 2 @($script:Calls | Where-Object Name -eq 'NewDirectory').Count 'root plus role attempt'
    Assert-Equal 1 @($script:Calls | Where-Object Name -eq 'SetPrivateAcl').Count 'root ACL only'
}
Run-Test 'role ACL failure is single-attempt and preserved' {
    Reset-Case
    $script:Case = 'role-acl-error'
    Invoke-ExpectedFailure 'runtime-acl-apply-failed-preserved-no-retry'
    Assert-Equal 2 @($script:Calls | Where-Object Name -eq 'NewDirectory').Count 'root and role created'
    Assert-Equal 2 @($script:Calls | Where-Object Name -eq 'SetPrivateAcl').Count 'root and role ACL attempts'
}
Run-Test 'final unexpected root member is rejected' {
    Reset-Case
    $script:Case = 'final-extra-root-member'
    Invoke-ExpectedFailure 'runtime-final-layout-invalid-preserved-no-retry'
    Assert-Equal 5 @($script:Calls | Where-Object Name -eq 'NewDirectory').Count 'fixed creates completed'
}
Run-Test 'final nonempty role is rejected' {
    Reset-Case
    $script:Case = 'final-nonempty-role'
    Invoke-ExpectedFailure 'runtime-final-layout-invalid-preserved-no-retry'
}
Run-Test 'private ACL with foreign principal is rejected' {
    Reset-Case
    Add-PrivateLayout
    $script:Acls[$script:Root + '\media'].Rules += New-AclRule 'S-1-5-32-545' 1179817 'Allow' $false 0 0
    Invoke-ExpectedFailure 'runtime-existing-private-layout-invalid'
    Assert-NoMutations 'foreign principal boundary'
}
Run-Test 'private role reparse point is rejected' {
    Reset-Case
    Add-PrivateLayout
    $script:Items[$script:Root + '\vm'] = New-DirectoryItem ($script:Root + '\vm') $true
    Invoke-ExpectedFailure 'runtime-existing-private-layout-invalid'
    Assert-NoMutations 'reparse role boundary'
}
Run-Test 'provider ACL query failure is sanitized' {
    Reset-Case
    Add-RecoverableRoot
    $script:Case = 'acl-query-error'
    Invoke-ExpectedFailure 'runtime-root-query-failed' $true $true
    Assert-NoMutations 'ACL query boundary'
}
Run-Test 'provider child query failure is sanitized' {
    Reset-Case
    Add-RecoverableRoot
    $script:Case = 'children-query-error'
    Invoke-ExpectedFailure 'runtime-known-empty-root-contract-invalid' $true $true
    Assert-NoMutations 'child query boundary'
}
Run-Test 'production source never launches UAC or deletes paths' {
    $source = [IO.File]::ReadAllText($script:ProductionScript)
    Assert-False ($source -match '(?i)Start-Process|\bRunAs\b|Remove-Item|Directory\.Delete|File\.Delete') 'forbidden operation in source'
    Assert-True ($source -match [regex]::Escape("`$script:RuntimeRoot = 'F:\kakou-agent-runtime'")) 'fixed root missing'
    Assert-True ($source.IndexOf("`$script:Roles = @('disks', 'vm', 'media', 'state')", [StringComparison]::Ordinal) -ge 0) 'fixed roles missing'
}

Run-Test 'read-only validator accepts only the exact private empty layout' {
    Reset-Case
    Add-PrivateLayout
    $receipt = Invoke-ValidationCore
    Assert-Equal 'coding-agent-local-runtime-root-validation/v1' $receipt.schema 'validation schema'
    Assert-Equal 'valid' $receipt.status 'validation status'
    Assert-Equal $script:Root $receipt.root 'validation root'
    Assert-Equal 4 $receipt.emptyRoleCount 'empty role count'
    Assert-Equal 3 $receipt.trustedPrincipalCount 'trusted count'
    Assert-False $receipt.mutationAttempted 'validation mutation receipt'
    Assert-NoMutations 'read-only validation'
}
Run-Test 'read-only validator rejects an absent root without mutation' {
    Reset-Case
    Invoke-ValidationExpectedFailure 'runtime-private-layout-invalid'
    Assert-NoMutations 'absent validation root'
}
Run-Test 'read-only validator rejects the inherited recoverable root without mutation' {
    Reset-Case
    Add-RecoverableRoot
    Invoke-ValidationExpectedFailure 'runtime-private-layout-invalid'
    Assert-NoMutations 'recoverable root is not valid'
}
Run-Test 'read-only validator rejects wrong private owner without mutation' {
    Reset-Case
    Add-PrivateLayout
    $script:Acls[$script:Root] = New-PrivateAcl 'S-1-5-21-9-9-9-9'
    Invoke-ValidationExpectedFailure 'runtime-private-layout-invalid'
    Assert-NoMutations 'wrong owner validation'
}
Run-Test 'read-only validator rejects a foreign ACL rule without mutation' {
    Reset-Case
    Add-PrivateLayout
    $script:Acls[$script:Root + '\state'].Rules +=
        New-AclRule 'S-1-5-32-545' 1179817 'Allow' $false 0 0
    Invoke-ValidationExpectedFailure 'runtime-private-layout-invalid'
    Assert-NoMutations 'foreign rule validation'
}
Run-Test 'read-only validator rejects a nonempty role without mutation' {
    Reset-Case
    Add-PrivateLayout
    $script:Children[$script:Root + '\media'] = @(New-FileItem ($script:Root + '\media\unexpected.iso'))
    Invoke-ValidationExpectedFailure 'runtime-private-layout-invalid'
    Assert-NoMutations 'nonempty role validation'
}
Run-Test 'read-only validator rejects a role reparse point without mutation' {
    Reset-Case
    Add-PrivateLayout
    $script:Items[$script:Root + '\vm'] = New-DirectoryItem ($script:Root + '\vm') $true
    Invoke-ValidationExpectedFailure 'runtime-private-layout-invalid'
    Assert-NoMutations 'reparse role validation'
}
Run-Test 'read-only validator rejects an incomplete API before provider calls' {
    Reset-Case
    $message = $null
    try { Invoke-LocalCodingAgentRuntimeRootValidationCore -Api @{ GetItem = {} } | Out-Null }
    catch { $message = [string]$_.Exception.Message }
    Assert-Equal 'runtime-read-api-invalid' $message 'read API contract'
    Assert-Equal 0 $script:Calls.Count 'no provider calls'
}
Run-Test 'read-only validator sanitizes identity provider failure' {
    Reset-Case
    $script:Case = 'identity-query-error'
    Invoke-ValidationExpectedFailure 'runtime-caller-identity-query-failed'
    Assert-NoMutations 'identity validation boundary'
}
Run-Test 'read-only validator source has no mutation elevation or cleanup path' {
    $source = [IO.File]::ReadAllText($script:ValidationScript)
    Assert-False ($source -match '(?i)Start-Process|\bRunAs\b|Set-Acl|New-Item|Remove-Item|Directory\.Delete|File\.Delete') 'forbidden validator operation'
    Assert-True ($source -match [regex]::Escape("'Initialize-LocalCodingAgentRuntimeRoot.ps1'")) 'initializer contract import missing'
    Assert-True ($source -match 'mutationAttempted\s*=\s*\$false') 'read-only receipt missing'
}
$failed = @($results | Where-Object { -not $_.passed }).Count
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
[Console]::WriteLine(([ordered]@{
    mode='offline-mocked-only'
    tests=$results.Count
    failed=$failed
    results=$results
    uacInvoked=$false
    liveFilesystemQueries=0
    liveAclMutations=0
    outputDirectoriesCreated=0
    cleanupAttempts=0
} | ConvertTo-Json -Depth 6 -Compress))
if ($failed -ne 0) { exit 1 }
exit 0
