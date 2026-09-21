#Requires -Version 5.1
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$initializer = Join-Path $PSScriptRoot 'Initialize-LocalCodingAgentRuntimeRoot.ps1'
if (-not [IO.File]::Exists($initializer)) {
    throw 'runtime-root-validator-initializer-missing'
}
. $initializer

function Assert-LocalCodingAgentRuntimeRootReadApi {
    param([hashtable]$Api)
    if ($null -eq $Api) { throw 'runtime-read-api-invalid' }
    foreach ($name in @('GetCurrentCallerSid','GetItem','GetChildren','GetAclFacts')) {
        if (-not $Api.ContainsKey($name) -or $Api[$name] -isnot [scriptblock]) {
            throw 'runtime-read-api-invalid'
        }
    }
}

function Invoke-LocalCodingAgentRuntimeRootValidationCore {
    [CmdletBinding()]
    param([Parameter(Mandatory=$true)][hashtable]$Api)

    Assert-LocalCodingAgentRuntimeRootReadApi $Api
    try { $callerSid = [string](& $Api.GetCurrentCallerSid) }
    catch { throw 'runtime-caller-identity-query-failed' }
    [void](Assert-CallerSid $callerSid)
    Assert-ExactPrivateLayout $Api $callerSid 'runtime-private-layout-invalid'

    return [pscustomobject][ordered]@{
        schema = 'coding-agent-local-runtime-root-validation/v1'
        status = 'valid'
        root = $script:RuntimeRoot
        roles = @($script:Roles)
        daclProtected = $true
        trustedPrincipalCount = 3
        emptyRoleCount = $script:Roles.Count
        mutationAttempted = $false
    }
}

function Invoke-LocalCodingAgentRuntimeRootValidation {
    [CmdletBinding()]
    param()
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        throw 'runtime-root-validator-windows-only'
    }
    return Invoke-LocalCodingAgentRuntimeRootValidationCore -Api (New-LocalCodingAgentRuntimeRootApi)
}

if ($MyInvocation.InvocationName -ne '.') {
    [Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)
    try {
        $result = Invoke-LocalCodingAgentRuntimeRootValidation
        [Console]::WriteLine(($result | ConvertTo-Json -Depth 4 -Compress))
        exit 0
    } catch {
        $fixed = [string]$_.Exception.Message
        if ($fixed -notmatch '^[a-z0-9-]+$') { $fixed = 'runtime-root-validation-unclassified-failure' }
        [Console]::WriteLine(([ordered]@{
            schema='coding-agent-local-runtime-root-validation/v1'
            status='invalid'
            error=$fixed
            mutationAttempted=$false
        } | ConvertTo-Json -Compress))
        exit 1
    }
}
