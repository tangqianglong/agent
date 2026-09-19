# Offline contract tests. All filesystem and Hyper-V operations are injected.
# No UAC, live service query, VM mutation, output directory or file write occurs.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:Root = 'F:\kakou-agent-runtime'
$script:Iso = $script:Root + '\media\ubuntu-24.04.5-live-server-amd64.iso'
$script:ExpectedIsoLength = 4080486400
$script:ExpectedIsoSha256 = '97f3d7ffb032c3eb3b23d2c8be9cc76e60c2c1f2c0146ba5ba9fe01cafae0fd8'
$script:ProductionScript = Join-Path (Split-Path -Path $PSScriptRoot -Parent) 'Initialize-LocalCodingAgentVm.ps1'

function Assert-Equal($Expected, $Actual, [string]$Reason) {
    if ($Expected -cne $Actual) { throw "$Reason expected=[$Expected] actual=[$Actual]" }
}
function Assert-True([bool]$Value, [string]$Reason) {
    if (-not $Value) { throw $Reason }
}
function New-FsItem([string]$Path, [bool]$Directory, [long]$Length = 0, [bool]$Reparse = $false) {
    $attributes = if ($Directory) { [IO.FileAttributes]::Directory } else { [IO.FileAttributes]::Normal }
    if ($Reparse) { $attributes = $attributes -bor [IO.FileAttributes]::ReparsePoint }
    [pscustomobject]@{
        FullName = $Path
        Name = [IO.Path]::GetFileName($Path)
        PSIsContainer = $Directory
        Attributes = $attributes
        Length = $Length
    }
}
function Reset-Case {
    $script:Case = 'success'
    $script:Calls = [Collections.Generic.List[object]]::new()
    $script:Items = @{}
    $script:Children = @{}
    $script:Items[$script:Root] = New-FsItem $script:Root $true
    $rootChildren = @()
    foreach ($role in @('disks', 'vm', 'media', 'state')) {
        $path = $script:Root + '\' + $role
        $item = New-FsItem $path $true
        $script:Items[$path] = $item
        $script:Children[$path] = @()
        $rootChildren += $item
    }
    $script:Items[$script:Iso] = New-FsItem $script:Iso $false $script:ExpectedIsoLength
    $script:Children[$script:Root + '\media'] = @($script:Items[$script:Iso])
    $script:Children[$script:Root] = $rootChildren
}
function Add-Call([string]$Name, $Arguments = $null) {
    $script:Calls.Add([pscustomobject]@{ Name = $Name; Arguments = $Arguments })
}
function New-PreparedMediaReceipt {
    [pscustomobject][ordered]@{
        schema = 'coding-agent-prepared-media/v1'
        status = 'passed'
        path = $script:Iso
        bytes = [long]$script:ExpectedIsoLength
        sha256 = $script:ExpectedIsoSha256
        volumeSerial = 1234
        fileId = 5678
    }
}
function Assert-NoHyperVCalls([string]$Reason) {
    $count = @($script:Calls | Where-Object Name -In @(
        'ListVMs','ListSwitches','NewVM','SetVM','AddDvd','SetFirmware','StartVM')).Count
    Assert-Equal 0 $count $Reason
}
function New-FakeApi {
    @{
        GetItem = {
            param([string]$LiteralPath)
            Add-Call 'GetItem' $LiteralPath
            if (-not $script:Items.ContainsKey($LiteralPath)) { throw 'fixture missing item' }
            $script:Items[$LiteralPath]
        }
        GetChildren = {
            param([string]$LiteralPath)
            Add-Call 'GetChildren' $LiteralPath
            if (-not $script:Children.ContainsKey($LiteralPath)) { throw 'fixture missing children' }
            @($script:Children[$LiteralPath])
        }
        ValidateMedia = {
            Add-Call 'ValidateMedia'
            if ($script:Case -eq 'validator-error') { throw 'fixture validator failure with private text' }
            if ($script:Case -eq 'malformed-receipt') { return 'fixture private malformed output' }
            $receipt = New-PreparedMediaReceipt
            if ($script:Case -eq 'bad-media-schema') { $receipt.schema = 'wrong-schema' }
            if ($script:Case -eq 'bad-media-status') { $receipt.status = 'failed-stopped-no-retry' }
            if ($script:Case -eq 'bad-media-path') { $receipt.path = 'F:\private\other.iso' }
            if ($script:Case -eq 'bad-media-length') { $receipt.bytes = [long]1 }
            if ($script:Case -eq 'bad-media-hash') { $receipt.sha256 = '0' * 64 }
            $receipt
        }
        ListVMs = {
            Add-Call 'ListVMs'
            if ($script:Case -eq 'vm-query-error') { throw 'fixture VM query failure with private text' }
            if ($script:Case -eq 'existing-vm') { return @([pscustomobject]@{Name='CodingAgentLocal'; State='Off'}) }
            @([pscustomobject]@{Name='UnrelatedFixtureVm'; State='Off'})
        }
        ListSwitches = {
            Add-Call 'ListSwitches'
            if ($script:Case -eq 'switch-query-error') { throw 'fixture switch query failure with private text' }
            if ($script:Case -eq 'missing-switch') { return @() }
            if ($script:Case -eq 'ambiguous-switch') {
                return @([pscustomobject]@{Name='Default Switch'; SwitchType='Internal'}, [pscustomobject]@{Name='Default Switch'; SwitchType='Internal'})
            }
            if ($script:Case -eq 'external-switch') { return @([pscustomobject]@{Name='Default Switch'; SwitchType='External'}) }
            @([pscustomobject]@{Name='Default Switch'; SwitchType='Internal'})
        }
        NewVM = {
            param([hashtable]$Parameters)
            Add-Call 'NewVM' $Parameters
            if ($script:Case -eq 'new-vm-error') { throw 'fixture create failure with private text' }
            [pscustomobject]@{Name='CodingAgentLocal'; State='Off'; Id=[guid]'11111111-2222-3333-4444-555555555555'}
        }
        SetVM = {
            param($Vm, [hashtable]$Parameters)
            Add-Call 'SetVM' $Parameters
            if ($script:Case -eq 'set-vm-error') { throw 'fixture configure failure with private text' }
        }
        AddDvd = {
            param($Vm, [string]$Path)
            Add-Call 'AddDvd' $Path
            if ($script:Case -eq 'dvd-error') { throw 'fixture DVD failure with private text' }
            [pscustomobject]@{Path=$Path; ControllerNumber=0; ControllerLocation=1}
        }
        SetFirmware = {
            param($Vm, $Dvd, [hashtable]$Parameters)
            Add-Call 'SetFirmware' $Parameters
            if ($script:Case -eq 'firmware-error') { throw 'fixture firmware failure with private text' }
        }
        StartVM = {
            param($Vm)
            Add-Call 'StartVM'
            if ($script:Case -eq 'start-error') { throw 'fixture start failure with private text' }
            [pscustomobject]@{Name='CodingAgentLocal'; State='Running'; Id=$Vm.Id}
        }
    }
}
function Invoke-FrozenCase([string]$Name, [scriptblock]$Arrange, [string]$ExpectedStage, [int]$ExpectedMutations) {
    Reset-Case
    & $Arrange
    $thrown = $null
    try { Invoke-LocalCodingAgentVmBootstrapCore -Api (New-FakeApi) -Elevated $true | Out-Null }
    catch { $thrown = $_.Exception.Message }
    Assert-True ($null -ne $thrown) "$Name must fail closed"
    Assert-Equal $ExpectedStage $thrown "$Name fixed error"
    $mutations = @($script:Calls | Where-Object Name -In @('NewVM','SetVM','AddDvd','SetFirmware','StartVM')).Count
    Assert-Equal $ExpectedMutations $mutations "$Name mutation boundary"
    Assert-True (-not $thrown.Contains('private')) "$Name must not expose provider text"
}

# Frozen RED: this must fail until the production entrypoint exists.
. $script:ProductionScript

$results = [Collections.Generic.List[object]]::new()
function Run-Test([string]$Name, [scriptblock]$Body) {
    try { & $Body; $results.Add([pscustomobject]@{name=$Name;passed=$true}) }
    catch { $results.Add([pscustomobject]@{name=$Name;passed=$false;error=$_.Exception.Message}) }
}

Run-Test 'production validator invocation is fixed and isolated' {
    Assert-Equal 'C:\Users\wands\AppData\Local\Programs\Python\Python312\python.exe' $script:PythonExe 'fixed Python'
    Assert-Equal '-B -S -W error -X utf8 -m tools.ci.local_runtime_prepare --validate-prepared-for-vm' $script:ValidatorArguments 'fixed validator argv'
    Assert-Equal 'F:\kakou' $script:ProjectRoot 'fixed validator cwd'
    Assert-True ($script:ValidatorTimeoutMilliseconds -gt 1800000) 'bridge timeout must exceed validator deadline'
}
Run-Test 'validator output parser accepts one bounded JSON receipt' {
    $json = (New-PreparedMediaReceipt | ConvertTo-Json -Compress) + "`n"
    $parsed = ConvertFrom-PreparedMediaValidatorOutput -ExitCode 0 -Stdout $json -Stderr ''
    [void](Assert-PreparedMediaReceipt -Receipt $parsed -ExpectedPath $script:Iso)
}
foreach ($parserCase in @(
    @{Name='nonzero';ExitCode=1;Stdout='{}';Stderr=''},
    @{Name='stderr';ExitCode=0;Stdout='{}';Stderr='private provider text'},
    @{Name='extra-line';ExitCode=0;Stdout="{} `nprivate";Stderr=''})) {
    Run-Test ("validator output parser rejects {0} without leaking" -f $parserCase.Name) {
        $message = $null
        try {
            ConvertFrom-PreparedMediaValidatorOutput -ExitCode $parserCase.ExitCode `
                -Stdout $parserCase.Stdout -Stderr $parserCase.Stderr | Out-Null
        } catch { $message = $_.Exception.Message }
        Assert-Equal 'runtime-media-preflight-failed' $message ("parser {0} fixed error" -f $parserCase.Name)
        Assert-True (-not $message.Contains('private')) ("parser {0} no provider text" -f $parserCase.Name)
    }
}

Run-Test 'success uses exact fixed scope and order' {
    Reset-Case
    $receipt = Invoke-LocalCodingAgentVmBootstrapCore -Api (New-FakeApi) -Elevated $true
    Assert-Equal 'vm-started-installation-pending' $receipt.status 'receipt status'
    Assert-Equal 'CodingAgentLocal' $receipt.vmName 'receipt VM'
    Assert-Equal $false $receipt.agentServiceStarted 'service boundary'
    Assert-Equal $false $receipt.sqlChanged 'SQL boundary'
    $mutationNames = @($script:Calls | Where-Object Name -In @('NewVM','SetVM','AddDvd','SetFirmware','StartVM') | ForEach-Object Name)
    Assert-Equal 'NewVM,SetVM,AddDvd,SetFirmware,StartVM' ($mutationNames -join ',') 'mutation order'
    $new = @($script:Calls | Where-Object Name -eq 'NewVM')[0].Arguments
    Assert-Equal 2 $new.Generation 'generation'
    Assert-Equal ([long](8GB)) $new.MemoryStartupBytes 'memory'
    Assert-Equal ([long](24GB)) $new.NewVHDSizeBytes 'VHD size'
    Assert-Equal ($script:Root + '\disks\agent.vhdx') $new.NewVHDPath 'VHD path'
    Assert-Equal ($script:Root + '\vm') $new.Path 'VM path'
    Assert-Equal 'Default Switch' $new.SwitchName 'switch'
    $set = @($script:Calls | Where-Object Name -eq 'SetVM')[0].Arguments
    Assert-Equal 4 $set.ProcessorCount 'CPU count'
    Assert-Equal 'Nothing' $set.AutomaticStartAction 'no autostart'
    Assert-Equal 'ShutDown' $set.AutomaticStopAction 'clean host stop'
    Assert-Equal $false $set.AutomaticCheckpointsEnabled 'no automatic checkpoints'
    Assert-Equal 'Disabled' $set.CheckpointType 'checkpoints disabled'
    Assert-Equal $script:Iso (@($script:Calls | Where-Object Name -eq 'AddDvd')[0].Arguments) 'fixed ISO'
    $callNames = @($script:Calls | ForEach-Object Name)
    Assert-Equal 1 @($callNames | Where-Object { $_ -eq 'ValidateMedia' }).Count 'one strong media validation'
    Assert-True ([array]::IndexOf($callNames, 'ValidateMedia') -lt [array]::IndexOf($callNames, 'ListVMs')) 'media validation precedes Hyper-V'
}
Run-Test 'non-elevated fails before observation' {
    Reset-Case
    $message = $null
    try { Invoke-LocalCodingAgentVmBootstrapCore -Api (New-FakeApi) -Elevated $false | Out-Null } catch { $message=$_.Exception.Message }
    Assert-Equal 'vm-bootstrap-requires-elevation' $message 'elevation error'
    Assert-Equal 0 $script:Calls.Count 'no calls before elevation'
}
Run-Test 'unexpected root member fails before Hyper-V' {
    Invoke-FrozenCase 'unknown root' { $script:Children[$script:Root] += New-FsItem ($script:Root+'\unexpected') $false 0 } 'runtime-root-layout-invalid' 0
}
Run-Test 'nonempty disks role fails before Hyper-V' {
    Invoke-FrozenCase 'nonempty disks' { $script:Children[$script:Root+'\disks'] = @(New-FsItem ($script:Root+'\disks\old.vhdx') $false 1) } 'runtime-role-not-empty' 0
}
Run-Test 'reparse directory fails before Hyper-V' {
    Invoke-FrozenCase 'reparse root' { $script:Items[$script:Root] = New-FsItem $script:Root $true 0 $true } 'runtime-item-invalid' 0
}
Run-Test 'media length mismatch fails before Hyper-V' {
    Invoke-FrozenCase 'bad length' { $script:Items[$script:Iso] = New-FsItem $script:Iso $false 1; $script:Children[$script:Root+'\media'] = @($script:Items[$script:Iso]) } 'runtime-media-invalid' 0
}
Run-Test 'validator failure is fixed and stops before Hyper-V' {
    Invoke-FrozenCase 'validator failure' { $script:Case='validator-error' } 'runtime-media-preflight-failed' 0
    Assert-NoHyperVCalls 'validator failure Hyper-V boundary'
}
Run-Test 'malformed validator receipt stops before Hyper-V' {
    Invoke-FrozenCase 'malformed receipt' { $script:Case='malformed-receipt' } 'runtime-media-preflight-failed' 0
    Assert-NoHyperVCalls 'malformed receipt Hyper-V boundary'
}
foreach ($badReceipt in @(
    @{Name='schema';Case='bad-media-schema'},
    @{Name='status';Case='bad-media-status'},
    @{Name='path';Case='bad-media-path'},
    @{Name='length';Case='bad-media-length'},
    @{Name='hash';Case='bad-media-hash'})) {
    Run-Test ("validator receipt {0} mismatch stops before Hyper-V" -f $badReceipt.Name) {
        Invoke-FrozenCase ("bad receipt {0}" -f $badReceipt.Name) { $script:Case=$badReceipt.Case } 'runtime-media-preflight-failed' 0
        Assert-NoHyperVCalls ("bad receipt {0} Hyper-V boundary" -f $badReceipt.Name)
    }
}
Run-Test 'provider errors are fixed and do not mutate' {
    Invoke-FrozenCase 'vm query' { $script:Case='vm-query-error' } 'vm-inventory-query-failed' 0
}
Run-Test 'existing VM is never adopted or overwritten' {
    Invoke-FrozenCase 'existing VM' { $script:Case='existing-vm' } 'vm-already-exists' 0
}
Run-Test 'missing switch fails before mutation' {
    Invoke-FrozenCase 'missing switch' { $script:Case='missing-switch' } 'default-switch-not-unique' 0
}
Run-Test 'ambiguous switch fails before mutation' {
    Invoke-FrozenCase 'ambiguous switch' { $script:Case='ambiguous-switch' } 'default-switch-not-unique' 0
}
Run-Test 'wrong switch type fails before mutation' {
    Invoke-FrozenCase 'external switch' { $script:Case='external-switch' } 'default-switch-type-invalid' 0
}
Run-Test 'new VM failure stops immediately' {
    Invoke-FrozenCase 'new VM error' { $script:Case='new-vm-error' } 'vm-create-failed-preserved-no-retry' 1
}
Run-Test 'VM configuration failure preserves and does not start' {
    Invoke-FrozenCase 'set VM error' { $script:Case='set-vm-error' } 'vm-configure-failed-preserved-no-retry' 2
}
Run-Test 'DVD failure preserves and does not start' {
    Invoke-FrozenCase 'DVD error' { $script:Case='dvd-error' } 'vm-dvd-failed-preserved-no-retry' 3
}
Run-Test 'firmware failure preserves and does not start' {
    Invoke-FrozenCase 'firmware error' { $script:Case='firmware-error' } 'vm-firmware-failed-preserved-no-retry' 4
}
Run-Test 'start failure is not retried or treated ready' {
    Invoke-FrozenCase 'start error' { $script:Case='start-error' } 'vm-start-failed-preserved-no-retry' 5
}

$failed = @($results | Where-Object { -not $_.passed }).Count
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::WriteLine(([ordered]@{
    mode='offline-mocked-only'; tests=$results.Count; failed=$failed; results=$results
    uacInvoked=$false; liveServiceQueries=0; vmMutations=0; outputDirectoriesCreated=0
} | ConvertTo-Json -Depth 6 -Compress))
if ($failed -ne 0) { exit 1 }
exit 0
