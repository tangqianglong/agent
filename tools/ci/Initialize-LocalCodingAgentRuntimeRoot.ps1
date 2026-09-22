#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$Apply,
    [switch]$RecoverKnownEmptyRoot,
    [switch]$RecoverKnownPartialLayout
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:RuntimeRoot = 'F:\kakou-agent-runtime'
$script:Roles = @('disks', 'vm', 'media', 'state')
$script:SystemSid = 'S-1-5-18'
$script:AdministratorsSid = 'S-1-5-32-544'

function Test-FixedPathEqual {
    param([string]$Left, [string]$Right)
    return [string]::Equals($Left, $Right, [StringComparison]::OrdinalIgnoreCase)
}

function Assert-FixedDirectoryItem {
    param($Item, [string]$ExpectedPath)
    try {
        if ($null -eq $Item -or -not (Test-FixedPathEqual ([string]$Item.FullName) $ExpectedPath) -or
            -not [bool]$Item.PSIsContainer) {
            throw 'invalid'
        }
        $attributes = [IO.FileAttributes]$Item.Attributes
        if (($attributes -band [IO.FileAttributes]::Directory) -eq 0 -or
            ($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'invalid'
        }
    } catch {
        throw 'runtime-directory-invalid'
    }
}

function Assert-CallerSid {
    param([string]$CallerSid)
    try {
        $sid = New-Object Security.Principal.SecurityIdentifier($CallerSid)
        if ([string]$sid.Value -cne $CallerSid -or
            $CallerSid -ceq $script:SystemSid -or
            $CallerSid -ceq $script:AdministratorsSid) {
            throw 'invalid'
        }
        return $sid
    } catch {
        throw 'runtime-caller-identity-invalid'
    }
}

function New-PrivateDirectorySecurity {
    param([string]$CallerSid)
    $caller = Assert-CallerSid $CallerSid
    $security = New-Object Security.AccessControl.DirectorySecurity
    $security.SetAccessRuleProtection($true, $false)
    $security.SetOwner($caller)
    $inheritance = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
        [Security.AccessControl.InheritanceFlags]::ObjectInherit
    foreach ($sidValue in @($CallerSid, $script:SystemSid, $script:AdministratorsSid)) {
        $sid = New-Object Security.Principal.SecurityIdentifier($sidValue)
        $rule = New-Object Security.AccessControl.FileSystemAccessRule(
            $sid,
            [Security.AccessControl.FileSystemRights]::FullControl,
            $inheritance,
            [Security.AccessControl.PropagationFlags]::None,
            [Security.AccessControl.AccessControlType]::Allow)
        [void]$security.AddAccessRule($rule)
    }
    return $security
}

function Get-ExpectedPrivateRuleKeys {
    param([string]$CallerSid)
    $rights = [int64][Security.AccessControl.FileSystemRights]::FullControl
    $inheritance = [int][Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
        [int][Security.AccessControl.InheritanceFlags]::ObjectInherit
    return @($CallerSid, $script:SystemSid, $script:AdministratorsSid) |
        ForEach-Object { '{0}|{1}|Allow|False|{2}|0' -f $_, $rights, $inheritance } |
        Sort-Object -CaseSensitive
}

function Get-ExpectedInheritedPrivateRuleKeys {
    param([string]$CallerSid)
    $rights = [int64][Security.AccessControl.FileSystemRights]::FullControl
    $inheritance = [int][Security.AccessControl.InheritanceFlags]::ContainerInherit -bor
        [int][Security.AccessControl.InheritanceFlags]::ObjectInherit
    return @($CallerSid, $script:SystemSid, $script:AdministratorsSid) |
        ForEach-Object { '{0}|{1}|Allow|True|{2}|0' -f $_, $rights, $inheritance } |
        Sort-Object -CaseSensitive
}

function Assert-PrivateAclFacts {
    param($AclFacts, [string]$CallerSid)
    try {
        if ($null -eq $AclFacts -or [string]$AclFacts.OwnerSid -cne $CallerSid -or
            -not [bool]$AclFacts.DaclProtected) {
            throw 'invalid'
        }
        $actual = @($AclFacts.Rules | ForEach-Object {
            '{0}|{1}|{2}|{3}|{4}|{5}' -f
                [string]$_.Sid,
                [int64]$_.Rights,
                [string]$_.AccessType,
                [bool]$_.IsInherited,
                [int]$_.InheritanceFlags,
                [int]$_.PropagationFlags
        } | Sort-Object -CaseSensitive)
        $expected = @(Get-ExpectedPrivateRuleKeys $CallerSid)
        if ($actual.Count -ne $expected.Count -or
            ($actual -join "`n") -cne ($expected -join "`n")) {
            throw 'invalid'
        }
    } catch {
        throw 'runtime-private-acl-invalid'
    }
}

function Assert-InheritedPrivateAclFacts {
    param($AclFacts, [string]$CallerSid)
    try {
        $ownerSid = [string]$AclFacts.OwnerSid
        if ($null -eq $AclFacts -or
            ($ownerSid -cne $CallerSid -and $ownerSid -cne $script:AdministratorsSid) -or
            [bool]$AclFacts.DaclProtected) {
            throw 'invalid'
        }
        $actual = @($AclFacts.Rules | ForEach-Object {
            '{0}|{1}|{2}|{3}|{4}|{5}' -f
                [string]$_.Sid,
                [int64]$_.Rights,
                [string]$_.AccessType,
                [bool]$_.IsInherited,
                [int]$_.InheritanceFlags,
                [int]$_.PropagationFlags
        } | Sort-Object -CaseSensitive)
        $expected = @(Get-ExpectedInheritedPrivateRuleKeys $CallerSid)
        if ($actual.Count -ne $expected.Count -or
            ($actual -join "`n") -cne ($expected -join "`n")) {
            throw 'invalid'
        }
    } catch {
        throw 'runtime-inherited-private-acl-invalid'
    }
}

function Get-RuntimeItem {
    param([hashtable]$Api, [string]$Path, [string]$Failure)
    try { return & $Api.GetItem $Path }
    catch { throw $Failure }
}

function Get-RuntimeChildren {
    param([hashtable]$Api, [string]$Path, [string]$Failure)
    try { return @(& $Api.GetChildren $Path) }
    catch { throw $Failure }
}

function Get-RuntimeAclFacts {
    param([hashtable]$Api, [string]$Path, [string]$Failure)
    try { return & $Api.GetAclFacts $Path }
    catch { throw $Failure }
}

function Assert-EmptyDirectory {
    param([hashtable]$Api, [string]$Path, [string]$Failure)
    if (@(Get-RuntimeChildren $Api $Path $Failure).Count -ne 0) { throw $Failure }
}

function Assert-KnownEmptyRootRecoveryContract {
    param([hashtable]$Api, $RootItem, $AclFacts, [string]$CallerSid)
    Assert-FixedDirectoryItem $RootItem $script:RuntimeRoot
    try {
        if ([string]$AclFacts.OwnerSid -cne $CallerSid -or [bool]$AclFacts.DaclProtected) {
            throw 'invalid'
        }
        $rules = @($AclFacts.Rules)
        if ($rules.Count -eq 0 -or @($rules | Where-Object { -not [bool]$_.IsInherited }).Count -ne 0) {
            throw 'invalid'
        }
    } catch {
        throw 'runtime-known-empty-root-contract-invalid'
    }
    Assert-EmptyDirectory $Api $script:RuntimeRoot 'runtime-known-empty-root-contract-invalid'
}

function Assert-NewlyCreatedEmptyDirectory {
    param([hashtable]$Api, [string]$Path, [string]$CallerSid)
    $item = Get-RuntimeItem $Api $Path 'runtime-created-directory-query-failed-preserved-no-retry'
    Assert-FixedDirectoryItem $item $Path
    $facts = Get-RuntimeAclFacts $Api $Path 'runtime-created-directory-query-failed-preserved-no-retry'
    try {
        if ([string]$facts.OwnerSid -cne $CallerSid) { throw 'invalid' }
    } catch {
        throw 'runtime-created-directory-owner-invalid-preserved-no-retry'
    }
    Assert-EmptyDirectory $Api $Path 'runtime-created-directory-not-empty-preserved-no-retry'
}

function Assert-NewlyCreatedEmptyRoleDirectory {
    param([hashtable]$Api, [string]$Path)
    $item = Get-RuntimeItem $Api $Path 'runtime-created-directory-query-failed-preserved-no-retry'
    Assert-FixedDirectoryItem $item $Path
    # A child created by an elevated Windows process can transiently be owned by
    # Administrators even under the already-verified private parent. Do not adopt
    # any pre-existing path: the caller checked the exact namespace immediately
    # before NewDirectory. Require the new child to remain empty, then install and
    # verify the fixed caller/System/Administrators ACL before proceeding.
    Assert-EmptyDirectory $Api $Path 'runtime-created-directory-not-empty-preserved-no-retry'
}

function Assert-KnownPartialPrivateLayoutContract {
    param([hashtable]$Api, $RootItem, $RootAclFacts, [string]$CallerSid)
    try {
        Assert-FixedDirectoryItem $RootItem $script:RuntimeRoot
        Assert-PrivateAclFacts $RootAclFacts $CallerSid
        $children = @(Get-RuntimeChildren $Api $script:RuntimeRoot 'invalid')
        $actualPaths = @($children | ForEach-Object { [string]$_.FullName } | Sort-Object -CaseSensitive)
        $existingRoleCount = -1
        for ($count = 0; $count -le $script:Roles.Count; $count++) {
            $expectedPaths = @($script:Roles | Select-Object -First $count |
                ForEach-Object { $script:RuntimeRoot + '\' + $_ } | Sort-Object -CaseSensitive)
            if (($actualPaths -join "`n") -ceq ($expectedPaths -join "`n")) {
                $existingRoleCount = $count
                break
            }
        }
        if ($existingRoleCount -lt 0) { throw 'invalid' }

        $needsAcl = New-Object 'Collections.Generic.List[string]'
        for ($index = 0; $index -lt $existingRoleCount; $index++) {
            $path = $script:RuntimeRoot + '\' + $script:Roles[$index]
            $item = Get-RuntimeItem $Api $path 'invalid'
            Assert-FixedDirectoryItem $item $path
            Assert-EmptyDirectory $Api $path 'invalid'
            $facts = Get-RuntimeAclFacts $Api $path 'invalid'
            try {
                Assert-PrivateAclFacts $facts $CallerSid
            } catch {
                Assert-InheritedPrivateAclFacts $facts $CallerSid
                $needsAcl.Add($path)
            }
        }
        return [pscustomobject][ordered]@{
            existingRoleCount = $existingRoleCount
            needsAcl = @($needsAcl)
        }
    } catch {
        throw 'runtime-known-partial-layout-contract-invalid'
    }
}

function Set-AndVerifyPrivateAcl {
    param([hashtable]$Api, [string]$Path, [string]$CallerSid)
    try { & $Api.SetPrivateAcl $Path $CallerSid }
    catch { throw 'runtime-acl-apply-failed-preserved-no-retry' }
    $facts = Get-RuntimeAclFacts $Api $Path 'runtime-acl-verification-failed-preserved-no-retry'
    try { Assert-PrivateAclFacts $facts $CallerSid }
    catch { throw 'runtime-acl-verification-failed-preserved-no-retry' }
}

function Assert-ExactPrivateLayout {
    param([hashtable]$Api, [string]$CallerSid, [string]$Failure)
    try {
        $rootItem = Get-RuntimeItem $Api $script:RuntimeRoot $Failure
        Assert-FixedDirectoryItem $rootItem $script:RuntimeRoot
        Assert-PrivateAclFacts (Get-RuntimeAclFacts $Api $script:RuntimeRoot $Failure) $CallerSid

        $rootChildren = @(Get-RuntimeChildren $Api $script:RuntimeRoot $Failure)
        if ($rootChildren.Count -ne $script:Roles.Count) { throw 'invalid' }
        $actualPaths = @($rootChildren | ForEach-Object { [string]$_.FullName } | Sort-Object -CaseSensitive)
        $expectedPaths = @($script:Roles | ForEach-Object { $script:RuntimeRoot + '\' + $_ } |
            Sort-Object -CaseSensitive)
        if (($actualPaths -join "`n") -cne ($expectedPaths -join "`n")) { throw 'invalid' }

        foreach ($role in $script:Roles) {
            $path = $script:RuntimeRoot + '\' + $role
            $item = Get-RuntimeItem $Api $path $Failure
            Assert-FixedDirectoryItem $item $path
            Assert-PrivateAclFacts (Get-RuntimeAclFacts $Api $path $Failure) $CallerSid
            Assert-EmptyDirectory $Api $path $Failure
        }
    } catch {
        throw $Failure
    }
}

function New-RuntimeRootReceipt {
    param(
        [string]$Status,
        [bool]$CreatedRoot,
        [bool]$RecoveredKnownEmptyRoot,
        [bool]$RecoveredKnownPartialLayout
    )
    return [pscustomobject][ordered]@{
        schema = 'coding-agent-local-runtime-root/v1'
        status = $Status
        root = $script:RuntimeRoot
        roles = @($script:Roles)
        createdRoot = $CreatedRoot
        recoveredKnownEmptyRoot = $RecoveredKnownEmptyRoot
        recoveredKnownPartialLayout = $RecoveredKnownPartialLayout
        daclProtected = $true
        trustedPrincipalCount = 3
        cleanupAttempted = $false
        retryAttempted = $false
    }
}

function Assert-RuntimeRootApi {
    param([hashtable]$Api)
    if ($null -eq $Api) { throw 'runtime-api-invalid' }
    foreach ($name in @('GetCurrentCallerSid','GetItem','GetChildren','GetAclFacts','NewDirectory','SetPrivateAcl')) {
        if (-not $Api.ContainsKey($name) -or $Api[$name] -isnot [scriptblock]) {
            throw 'runtime-api-invalid'
        }
    }
}

function Invoke-LocalCodingAgentRuntimeRootCore {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][hashtable]$Api,
        [Parameter(Mandatory=$true)][bool]$Elevated,
        [Parameter(Mandatory=$true)][bool]$RecoveryAuthorized,
        [bool]$PartialRecoveryAuthorized = $false
    )

    if (-not $Elevated) { throw 'runtime-root-requires-elevation' }
    Assert-RuntimeRootApi $Api
    try { $callerSid = [string](& $Api.GetCurrentCallerSid) }
    catch { throw 'runtime-caller-identity-query-failed' }
    [void](Assert-CallerSid $callerSid)

    $rootItem = Get-RuntimeItem $Api $script:RuntimeRoot 'runtime-root-query-failed'
    $createdRoot = $false
    $recovered = $false
    $recoveredPartial = $false
    $existingRoleCount = 0
    $partialNeedsAcl = @()

    if ($null -eq $rootItem) {
        try { & $Api.NewDirectory $script:RuntimeRoot }
        catch { throw 'runtime-root-create-failed-preserved-no-retry' }
        $createdRoot = $true
        Assert-NewlyCreatedEmptyDirectory $Api $script:RuntimeRoot $callerSid
    } else {
        Assert-FixedDirectoryItem $rootItem $script:RuntimeRoot
        $rootAcl = Get-RuntimeAclFacts $Api $script:RuntimeRoot 'runtime-root-query-failed'
        if ([bool]$rootAcl.DaclProtected) {
            try {
                Assert-ExactPrivateLayout $Api $callerSid 'runtime-existing-private-layout-invalid'
                return New-RuntimeRootReceipt 'already-initialized' $false $false $false
            } catch {
                if (-not $PartialRecoveryAuthorized) { throw 'runtime-existing-private-layout-invalid' }
            }
            $partial = Assert-KnownPartialPrivateLayoutContract $Api $rootItem $rootAcl $callerSid
            $existingRoleCount = [int]$partial.existingRoleCount
            $partialNeedsAcl = @($partial.needsAcl)
            $recoveredPartial = $true
        } else {
            if (-not $RecoveryAuthorized) { throw 'runtime-known-empty-root-recovery-flag-required' }
            Assert-KnownEmptyRootRecoveryContract $Api $rootItem $rootAcl $callerSid
            $recovered = $true
        }
    }

    if (-not $recoveredPartial) {
        Set-AndVerifyPrivateAcl $Api $script:RuntimeRoot $callerSid
    } else {
        foreach ($path in $partialNeedsAcl) {
            Set-AndVerifyPrivateAcl $Api $path $callerSid
        }
    }

    for ($roleIndex = $existingRoleCount; $roleIndex -lt $script:Roles.Count; $roleIndex++) {
        $role = $script:Roles[$roleIndex]
        $path = $script:RuntimeRoot + '\' + $role
        $knownPaths = @($script:Roles | Select-Object -First $roleIndex |
            ForEach-Object { $script:RuntimeRoot + '\' + $_ } | Sort-Object -CaseSensitive)
        $currentPaths = @(Get-RuntimeChildren $Api $script:RuntimeRoot 'runtime-root-layout-query-failed-preserved-no-retry' |
            ForEach-Object { [string]$_.FullName } | Sort-Object -CaseSensitive)
        if (($currentPaths -join "`n") -cne ($knownPaths -join "`n")) {
            throw 'runtime-root-layout-drift-preserved-no-retry'
        }
        try { & $Api.NewDirectory $path }
        catch { throw 'runtime-role-create-failed-preserved-no-retry' }
        Assert-NewlyCreatedEmptyRoleDirectory $Api $path
        Set-AndVerifyPrivateAcl $Api $path $callerSid
    }

    Assert-ExactPrivateLayout $Api $callerSid 'runtime-final-layout-invalid-preserved-no-retry'
    return New-RuntimeRootReceipt 'initialized' $createdRoot $recovered $recoveredPartial
}

function Test-LocalAdministratorToken {
    try {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = New-Object Security.Principal.WindowsPrincipal($identity)
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } catch {
        return $false
    }
}

function New-LocalCodingAgentRuntimeRootApi {
    return @{
        GetCurrentCallerSid = {
            $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
            if ($null -eq $identity.User) { throw 'identity unavailable' }
            [string]$identity.User.Value
        }
        GetItem = {
            param([string]$LiteralPath)
            try {
                Microsoft.PowerShell.Management\Get-Item -LiteralPath $LiteralPath -Force -ErrorAction Stop
            } catch {
                if ($_.Exception -is [System.Management.Automation.ItemNotFoundException]) { return $null }
                throw
            }
        }
        GetChildren = {
            param([string]$LiteralPath)
            @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $LiteralPath -Force -ErrorAction Stop)
        }
        GetAclFacts = {
            param([string]$LiteralPath)
            $acl = Microsoft.PowerShell.Security\Get-Acl -LiteralPath $LiteralPath -ErrorAction Stop
            $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier])
            $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) |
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
            [pscustomobject]@{
                OwnerSid = [string]$owner.Value
                DaclProtected = [bool]$acl.AreAccessRulesProtected
                Rules = $rules
            }
        }
        NewDirectory = {
            param([string]$LiteralPath)
            [void](Microsoft.PowerShell.Management\New-Item -Path $LiteralPath -ItemType Directory -ErrorAction Stop)
        }
        SetPrivateAcl = {
            param([string]$LiteralPath, [string]$CallerSid)
            $security = New-PrivateDirectorySecurity $CallerSid
            Microsoft.PowerShell.Security\Set-Acl -LiteralPath $LiteralPath -AclObject $security -ErrorAction Stop
        }
    }
}

function Invoke-LocalCodingAgentRuntimeRootInitialization {
    [CmdletBinding()]
    param(
        [bool]$RecoveryAuthorized,
        [bool]$PartialRecoveryAuthorized
    )
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        throw 'runtime-root-windows-only'
    }
    Invoke-LocalCodingAgentRuntimeRootCore -Api (New-LocalCodingAgentRuntimeRootApi) `
        -Elevated (Test-LocalAdministratorToken) -RecoveryAuthorized $RecoveryAuthorized `
        -PartialRecoveryAuthorized $PartialRecoveryAuthorized
}

if ($MyInvocation.InvocationName -ne '.') {
    [Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
    if (-not $Apply) {
        [Console]::WriteLine('{"schema":"coding-agent-local-runtime-root/v1","status":"apply-flag-required"}')
        exit 2
    }
    try {
        $result = Invoke-LocalCodingAgentRuntimeRootInitialization `
            -RecoveryAuthorized ([bool]$RecoverKnownEmptyRoot) `
            -PartialRecoveryAuthorized ([bool]$RecoverKnownPartialLayout)
        [Console]::WriteLine(($result | ConvertTo-Json -Depth 4 -Compress))
        exit 0
    } catch {
        $fixed = [string]$_.Exception.Message
        if ($fixed -notmatch '^[a-z0-9-]+$') { $fixed = 'runtime-root-unclassified-failure' }
        [Console]::WriteLine(([ordered]@{
            schema='coding-agent-local-runtime-root/v1'
            status='failed-stopped-no-retry'
            error=$fixed
        } | ConvertTo-Json -Compress))
        exit 1
    }
}
