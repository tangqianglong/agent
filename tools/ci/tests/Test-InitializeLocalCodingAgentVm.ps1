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
    $script:RecoveryCase = 'exact'
    $script:RecoveryStarted = $false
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
function New-RuntimeBudgetReceipt([string]$Phase) {
    [long]$aggregate = $script:ExpectedIsoLength
    [long]$projected = [long](24GB) + [long](8GB) + $script:ExpectedIsoLength
    [pscustomobject][ordered]@{
        schema = 'coding-agent-runtime-budget/v1'
        status = 'passed'
        phase = $Phase
        volumeSerial = 1234
        aggregateBytes = $aggregate
        projectedAggregateBytes = $projected
        stopAtBytes = [long](40GB)
        availableBytes = [long](100GB)
        requiredAvailableBytes = [long](44GB) - $aggregate + [long](12GB)
        roles = [pscustomobject][ordered]@{
            disks = [pscustomobject][ordered]@{observedBytes=[long]0;projectedBytes=[long](24GB);stopAtBytes=[long](25GB)}
            vm = [pscustomobject][ordered]@{observedBytes=[long]0;projectedBytes=[long](8GB);stopAtBytes=[long](9GB)}
            media = [pscustomobject][ordered]@{observedBytes=[long]$script:ExpectedIsoLength;projectedBytes=[long]$script:ExpectedIsoLength;stopAtBytes=[long](4GB)}
            state = [pscustomobject][ordered]@{observedBytes=[long]0;projectedBytes=[long]0;stopAtBytes=[long](4GB)}
        }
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
        ValidateBudget = {
            param([string]$Phase, [AllowNull()][string]$VmId)
            Add-Call 'ValidateBudget' ([pscustomobject]@{Phase=$Phase;VmId=$VmId})
            if ($script:Case -eq ('budget-' + $Phase + '-error')) {
                throw 'fixture runtime budget failure with private text'
            }
            if ($script:Case -eq ('budget-' + $Phase + '-malformed')) {
                return 'fixture private malformed budget output'
            }
            $receipt = New-RuntimeBudgetReceipt $Phase
            if ($script:Case -eq ('budget-' + $Phase + '-bad-schema')) { $receipt.schema = 'wrong-schema' }
            if ($script:Case -eq ('budget-' + $Phase + '-bad-projection')) {
                $receipt.projectedAggregateBytes = [long](40GB)
            }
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
function New-RecoveryVm([string]$State = 'Off') {
    [pscustomobject]@{
        Name = 'CodingAgentLocal'
        State = $State
        Id = [guid]'11111111-2222-3333-4444-555555555555'
        Generation = 2
        MemoryStartup = [long](8GB)
        ProcessorCount = if ($script:RecoveryCase -eq 'created-only') { 1 } else { 4 }
        DynamicMemoryEnabled = $false
        AutomaticStartAction = 'Nothing'
        AutomaticStopAction = 'ShutDown'
        AutomaticCheckpointsEnabled = $false
        CheckpointType = 'Disabled'
        Path = if ($script:RecoveryCase -eq 'wrong-vm-path') { $script:Root + '\vm' } `
            else { $script:Root + '\vm\CodingAgentLocal' }
        SnapshotFileLocation = $script:Root + '\vm'
        SmartPagingFilePath = $script:Root + '\vm'
    }
}
function New-RecoveryFakeApi {
    @{
        ValidateBudget = {
            param([string]$Phase, [AllowNull()][string]$VmId)
            Add-Call 'ValidateBudget' ([pscustomobject]@{Phase=$Phase;VmId=$VmId})
            if ($script:RecoveryCase -eq ('budget-' + $Phase + '-error')) {
                throw 'fixture private recovery budget text'
            }
            if ($script:RecoveryCase -eq ('budget-' + $Phase + '-malformed')) {
                return 'fixture private malformed recovery budget output'
            }
            New-RuntimeBudgetReceipt $Phase
        }
        ListVMs = {
            Add-Call 'ListVMs'
            if ($script:RecoveryCase -eq 'inventory-error') { throw 'fixture private inventory text' }
            if ($script:RecoveryCase -eq 'post-start-inventory-error' -and $script:RecoveryStarted) {
                throw 'fixture private post-start inventory text'
            }
            $listCall = @($script:Calls | Where-Object Name -eq 'ListVMs').Count
            if ($script:RecoveryCase -eq 'inventory-drift' -and $listCall -gt 1) { return @() }
            if ($script:RecoveryCase -eq 'absent') {
                return @([pscustomobject]@{Name='UnrelatedFixtureVm';State='Off'})
            }
            $state = if ($script:RecoveryCase -eq 'running' -or $script:RecoveryStarted) { 'Running' } `
                elseif ($script:RecoveryCase -eq 'other-power') { 'Saved' } else { 'Off' }
            if ($script:RecoveryCase -eq 'post-start-state-off' -and $script:RecoveryStarted) {
                $state = 'Off'
            }
            $vm = New-RecoveryVm $state
            if ($script:RecoveryCase -eq 'configuration-drift' -and $listCall -gt 1) {
                $vm.ProcessorCount = 2
            }
            if ($script:RecoveryCase -eq 'ambiguous') { return @($vm, (New-RecoveryVm $state)) }
            @($vm)
        }
        GetHardDisks = {
            param($Vm)
            Add-Call 'GetHardDisks'
            if ($script:RecoveryCase -eq 'component-error') { throw 'fixture private component text' }
            if ($script:RecoveryCase -eq 'post-start-component-error' -and $script:RecoveryStarted) {
                throw 'fixture private post-start component text'
            }
            $path = if ($script:RecoveryCase -eq 'wrong-vhd-path') { 'F:\user\other.vhdx' } `
                else { $script:Root + '\disks\agent.vhdx' }
            @([pscustomobject]@{
                Path=$path;ControllerType='SCSI';ControllerNumber=0;ControllerLocation=0
            })
        }
        InspectVhd = {
            param([string]$Path)
            Add-Call 'InspectVhd' $Path
            if ($script:RecoveryCase -eq 'vhd-error') { throw 'fixture private VHD text' }
            if ($script:RecoveryCase -eq 'vhd-empty') { return @() }
            if ($script:RecoveryCase -eq 'vhd-multiple') {
                return @([pscustomobject]@{Path=$Path;Size=[long](24GB);VhdFormat='VHDX';VhdType='Dynamic'},
                    [pscustomobject]@{Path=$Path;Size=[long](24GB);VhdFormat='VHDX';VhdType='Dynamic'})
            }
            @([pscustomobject]@{
                Path=$Path;Size=[long](24GB);VhdFormat='VHDX';VhdType='Dynamic'
            })
        }
        GetDvds = {
            param($Vm)
            Add-Call 'GetDvds'
            if ($script:RecoveryCase -eq 'no-dvd') { return @() }
            @([pscustomobject]@{
                Path=$script:Iso;ControllerType='SCSI';ControllerNumber=0;ControllerLocation=1
            })
        }
        GetFirmware = {
            param($Vm)
            Add-Call 'GetFirmware'
            $secureBoot = if ($script:RecoveryCase -eq 'firmware-mismatch') { 'Off' } else { 'On' }
            @([pscustomobject]@{
                SecureBoot=$secureBoot
                SecureBootTemplate='MicrosoftUEFICertificateAuthority'
                BootOrder=@([pscustomobject]@{Device=[pscustomobject]@{Path=$script:Iso}})
            })
        }
        GetNetworkAdapters = {
            param($Vm)
            Add-Call 'GetNetworkAdapters'
            $adapterCall = @($script:Calls | Where-Object Name -eq 'GetNetworkAdapters').Count
            $switchName = if ($script:RecoveryCase -eq 'component-drift' -and $adapterCall -gt 1) {
                'Unexpected Switch'
            } else {
                'Default Switch'
            }
            @([pscustomobject]@{SwitchName=$switchName})
        }
        StartVM = {
            param($Vm)
            Add-Call 'StartVM' ([pscustomobject]@{Name=$Vm.Name;Id=[guid]$Vm.Id})
            if ($script:RecoveryCase -eq 'start-error') { throw 'fixture private start text' }
            if ($script:RecoveryCase -eq 'start-invalid-result') {
                return [pscustomobject]@{Name='CodingAgentLocal';State='Off';Id=$Vm.Id}
            }
            if ($script:RecoveryCase -eq 'start-multiple-results') {
                return @(
                    [pscustomobject]@{Name='CodingAgentLocal';State='Running';Id=$Vm.Id},
                    [pscustomobject]@{Name='CodingAgentLocal';State='Running';Id=$Vm.Id})
            }
            $script:RecoveryStarted = $true
            [pscustomobject]@{Name='CodingAgentLocal';State='Running';Id=$Vm.Id}
        }
    }
}
function Assert-NoRecoveryMutations([string]$Reason) {
    $count = @($script:Calls | Where-Object Name -In @(
        'NewVM','SetVM','AddDvd','SetFirmware','StartVM','StopVM','RemoveVM')).Count
    Assert-Equal 0 $count $Reason
}
function Invoke-RecoveryFailure([string]$Case, [string]$Expected) {
    Reset-Case
    $script:RecoveryCase = $Case
    $message = $null
    try {
        Invoke-LocalCodingAgentVmRecoveryInspectionCore -Api (New-RecoveryFakeApi) `
            -Elevated $true | Out-Null
    } catch { $message = $_.Exception.Message }
    Assert-Equal $Expected $message ("recovery {0} fixed error" -f $Case)
    Assert-True (-not $message.Contains('private')) ("recovery {0} redacts provider text" -f $Case)
    Assert-NoRecoveryMutations ("recovery {0} mutation boundary" -f $Case)
}

function Invoke-StartExistingFailure(
    [string]$Case,
    [string]$Expected,
    [int]$ExpectedStartCalls = 0,
    [bool]$Elevated = $true
) {
    Reset-Case
    $script:RecoveryCase = $Case
    $message = $null
    try {
        Invoke-LocalCodingAgentVmStartExistingCore -Api (New-RecoveryFakeApi) `
            -Elevated $Elevated | Out-Null
    } catch { $message = $_.Exception.Message }
    Assert-Equal $Expected $message ("start-existing {0} fixed error" -f $Case)
    Assert-True (-not $message.Contains('private')) ("start-existing {0} redacts provider text" -f $Case)
    Assert-Equal $ExpectedStartCalls `
        @($script:Calls | Where-Object Name -eq 'StartVM').Count `
        ("start-existing {0} exact start count" -f $Case)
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
    Assert-Equal '-B -S -W error -X utf8 -m tools.ci.local_runtime_budget --phase' $script:BudgetValidatorArgumentsPrefix 'fixed budget argv'
    Assert-Equal 'F:\kakou' $script:ProjectRoot 'fixed validator cwd'
    Assert-True ($script:ValidatorTimeoutMilliseconds -gt 1800000) 'bridge timeout must exceed validator deadline'
    Assert-True ($script:BudgetValidatorTimeoutMilliseconds -gt 10000) 'budget bridge timeout must exceed scan deadline'
}
Run-Test 'validator output parser accepts one bounded JSON receipt' {
    $json = (New-PreparedMediaReceipt | ConvertTo-Json -Compress) + "`n"
    $parsed = ConvertFrom-PreparedMediaValidatorOutput -ExitCode 0 -Stdout $json -Stderr ''
    [void](Assert-PreparedMediaReceipt -Receipt $parsed -ExpectedPath $script:Iso)
}
Run-Test 'runtime budget parser accepts exact bounded receipt' {
    foreach ($phase in @('pre-create','pre-start','post-start')) {
        $json = (New-RuntimeBudgetReceipt $phase | ConvertTo-Json -Depth 6 -Compress) + "`n"
        $parsed = ConvertFrom-RuntimeBudgetValidatorOutput -ExitCode 0 -Stdout $json -Stderr ''
        [void](Assert-RuntimeBudgetReceipt -Receipt $parsed -ExpectedPhase $phase)
    }
}
Run-Test 'runtime budget parser rejects malformed or unsafe receipts' {
    foreach ($case in @(
            'schema','phase','projection','role-projection','aggregate-overhead',
            'required-available','stderr','extra-line')) {
        $receipt = New-RuntimeBudgetReceipt 'pre-create'
        $stdout = $receipt | ConvertTo-Json -Depth 6 -Compress
        $stderr = ''
        if ($case -eq 'schema') { $receipt.schema='wrong'; $stdout=$receipt | ConvertTo-Json -Depth 6 -Compress }
        if ($case -eq 'phase') { $receipt.phase='pre-start'; $stdout=$receipt | ConvertTo-Json -Depth 6 -Compress }
        if ($case -eq 'projection') { $receipt.projectedAggregateBytes=[long](40GB); $stdout=$receipt | ConvertTo-Json -Depth 6 -Compress }
        if ($case -eq 'role-projection') { $receipt.roles.disks.projectedBytes=[long](23GB); $stdout=$receipt | ConvertTo-Json -Depth 6 -Compress }
        if ($case -eq 'aggregate-overhead') { $receipt.aggregateBytes += 1; $stdout=$receipt | ConvertTo-Json -Depth 6 -Compress }
        if ($case -eq 'required-available') { $receipt.requiredAvailableBytes -= 1; $stdout=$receipt | ConvertTo-Json -Depth 6 -Compress }
        if ($case -eq 'stderr') { $stderr='private provider text' }
        if ($case -eq 'extra-line') { $stdout += "`nprivate" }
        $message = $null
        try {
            $parsed = ConvertFrom-RuntimeBudgetValidatorOutput -ExitCode 0 -Stdout $stdout -Stderr $stderr
            [void](Assert-RuntimeBudgetReceipt -Receipt $parsed -ExpectedPhase 'pre-create')
        } catch { $message=$_.Exception.Message }
        Assert-Equal 'runtime-budget-preflight-failed' $message ("budget parser {0}" -f $case)
        Assert-True (-not $message.Contains('private')) ("budget parser {0} redacts" -f $case)
    }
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

Run-Test 'recovery inspection reports absence without claiming rerun safety' {
    Reset-Case
    $script:RecoveryCase = 'absent'
    $receipt = Invoke-LocalCodingAgentVmRecoveryInspectionCore -Api (New-RecoveryFakeApi) -Elevated $true
    Assert-Equal 'coding-agent-local-vm-recovery-inspection/v1' $receipt.schema 'recovery schema'
    Assert-Equal 'no-existing-vm' $receipt.status 'absence status'
    Assert-Equal 'absent' $receipt.classification 'absence classification'
    Assert-Equal $false $receipt.safeToRerunBootstrap 'absence alone never proves bootstrap preconditions'
    Assert-Equal $false $receipt.ownershipProven 'absence ownership proof'
    Assert-Equal 'ListVMs' (($script:Calls | ForEach-Object Name) -join ',') 'absence bounded query'
    Assert-NoRecoveryMutations 'absence read-only'
}
Run-Test 'recovery inspection classifies configured off VM for manual disposition only' {
    Reset-Case
    $script:RecoveryCase = 'exact'
    $receipt = Invoke-LocalCodingAgentVmRecoveryInspectionCore -Api (New-RecoveryFakeApi) -Elevated $true
    Assert-Equal 'manual-disposition-required' $receipt.status 'existing status'
    $expectedReceiptProperties = @(
        'schema','status','classification','vmName','vmId','powerState','hardDiskCount','dvdCount',
        'networkAdapterCount','creationShapeExact','configurationShapeExact','dvdShapeExact',
        'firmwareShapeExact','ownershipProven','safeToRerunBootstrap','automaticAdoptionAllowed',
        'mutationAttempted','cleanupAttempted','retryAttempted')
    Assert-Equal ($expectedReceiptProperties -join ',') `
        (@($receipt.PSObject.Properties.Name) -join ',') 'recovery receipt exact schema'
    Assert-Equal 'configured-off-before-start-or-start-failed' $receipt.classification 'off classification'
    Assert-Equal 'off' $receipt.powerState 'off normalized state'
    Assert-Equal $true $receipt.creationShapeExact 'creation shape'
    Assert-Equal $true $receipt.configurationShapeExact 'configuration shape'
    Assert-Equal $true $receipt.dvdShapeExact 'DVD shape'
    Assert-Equal $true $receipt.firmwareShapeExact 'firmware shape'
    Assert-Equal $false $receipt.ownershipProven 'shape is not ownership proof'
    Assert-Equal $false $receipt.automaticAdoptionAllowed 'no automatic adoption'
    Assert-Equal $false $receipt.safeToRerunBootstrap 'existing VM blocks rerun'
    Assert-NoRecoveryMutations 'exact shape read-only'
}
Run-Test 'recovery inspection classifies running VM without stop or retry' {
    Reset-Case
    $script:RecoveryCase = 'running'
    $receipt = Invoke-LocalCodingAgentVmRecoveryInspectionCore -Api (New-RecoveryFakeApi) -Elevated $true
    Assert-Equal 'running-before-or-after-post-start-validation' $receipt.classification 'running classification'
    Assert-Equal 'running' $receipt.powerState 'running normalized state'
    Assert-Equal $false $receipt.mutationAttempted 'running VM not mutated'
    Assert-Equal $false $receipt.retryAttempted 'running VM not retried'
    Assert-NoRecoveryMutations 'running inspection read-only'
}
Run-Test 'recovery inspection distinguishes configuration and DVD partial states' {
    Reset-Case
    $script:RecoveryCase = 'created-only'
    $created = Invoke-LocalCodingAgentVmRecoveryInspectionCore -Api (New-RecoveryFakeApi) -Elevated $true
    Assert-Equal 'created-before-or-during-configuration' $created.classification 'created classification'
    Assert-Equal $true $created.creationShapeExact 'created base shape'
    Assert-Equal $false $created.configurationShapeExact 'created config incomplete'
    Reset-Case
    $script:RecoveryCase = 'no-dvd'
    $configured = Invoke-LocalCodingAgentVmRecoveryInspectionCore -Api (New-RecoveryFakeApi) -Elevated $true
    Assert-Equal 'configured-before-dvd' $configured.classification 'no DVD classification'
    Assert-Equal 0 $configured.dvdCount 'no DVD count'
    Assert-NoRecoveryMutations 'partial inspections read-only'
}
Run-Test 'recovery inspection distinguishes firmware partial state' {
    Reset-Case
    $script:RecoveryCase = 'firmware-mismatch'
    $receipt = Invoke-LocalCodingAgentVmRecoveryInspectionCore -Api (New-RecoveryFakeApi) -Elevated $true
    Assert-Equal 'dvd-attached-before-or-during-firmware' $receipt.classification 'firmware classification'
    Assert-Equal $true $receipt.dvdShapeExact 'firmware case DVD exact'
    Assert-Equal $false $receipt.firmwareShapeExact 'firmware mismatch'
    Assert-NoRecoveryMutations 'firmware inspection read-only'
}
Run-Test 'recovery inspection rejects the parent directory as the VM configuration path' {
    Reset-Case
    $script:RecoveryCase = 'wrong-vm-path'
    $receipt = Invoke-LocalCodingAgentVmRecoveryInspectionCore -Api (New-RecoveryFakeApi) -Elevated $true
    Assert-Equal 'unverified-shape' $receipt.classification 'parent VM path classification'
    Assert-Equal $false $receipt.creationShapeExact 'parent VM path must not match created VM shape'
    Assert-NoRecoveryMutations 'wrong VM path read-only'
}
Run-Test 'recovery inspection never opens an unexpected VHD path' {
    Reset-Case
    $script:RecoveryCase = 'wrong-vhd-path'
    $receipt = Invoke-LocalCodingAgentVmRecoveryInspectionCore -Api (New-RecoveryFakeApi) -Elevated $true
    Assert-Equal 'unverified-shape' $receipt.classification 'unexpected disk classification'
    Assert-Equal 0 @($script:Calls | Where-Object Name -eq 'InspectVhd').Count 'unexpected VHD must not be opened'
    Assert-NoRecoveryMutations 'unexpected VHD read-only'
}
Run-Test 'recovery inspection rejects configuration and component drift with stable VM identity' {
    Invoke-RecoveryFailure 'configuration-drift' 'vm-recovery-observation-drift'
    Invoke-RecoveryFailure 'component-drift' 'vm-recovery-observation-drift'
}
Run-Test 'recovery inspection provider failures are fixed and redacted' {
    Invoke-RecoveryFailure 'inventory-error' 'vm-recovery-inventory-query-failed'
    Invoke-RecoveryFailure 'component-error' 'vm-recovery-component-query-failed'
    Invoke-RecoveryFailure 'vhd-error' 'vm-recovery-vhd-query-failed'
    Invoke-RecoveryFailure 'vhd-empty' 'vm-recovery-vhd-query-invalid'
    Invoke-RecoveryFailure 'vhd-multiple' 'vm-recovery-vhd-query-invalid'
    Invoke-RecoveryFailure 'ambiguous' 'vm-recovery-name-not-unique'
    Invoke-RecoveryFailure 'inventory-drift' 'vm-recovery-observation-drift'
}
Run-Test 'recovery inspection requires elevation before any query' {
    Reset-Case
    $script:RecoveryCase = 'exact'
    $message = $null
    try {
        Invoke-LocalCodingAgentVmRecoveryInspectionCore -Api (New-RecoveryFakeApi) `
            -Elevated $false | Out-Null
    } catch { $message = $_.Exception.Message }
    Assert-Equal 'vm-recovery-inspection-requires-elevation' $message 'recovery elevation boundary'
    Assert-Equal 0 $script:Calls.Count 'non-elevated recovery performs no query'
}

Run-Test 'start-existing success validates exact shape and budget around one start' {
    Reset-Case
    $script:RecoveryCase = 'exact'
    $receipt = Invoke-LocalCodingAgentVmStartExistingCore -Api (New-RecoveryFakeApi) -Elevated $true
    Assert-Equal 'coding-agent-local-vm-start-existing/v1' $receipt.schema 'start-existing schema'
    Assert-Equal 'vm-started-installation-pending' $receipt.status 'start-existing status'
    Assert-Equal '11111111-2222-3333-4444-555555555555' $receipt.vmId 'start-existing VM identity'
    Assert-Equal 'running' $receipt.powerState 'start-existing running state'
    Assert-Equal $true $receipt.mutationAttempted 'start-existing mutation receipt'
    Assert-Equal $false $receipt.cleanupAttempted 'start-existing cleanup boundary'
    Assert-Equal $false $receipt.retryAttempted 'start-existing retry boundary'
    Assert-Equal 1 @($script:Calls | Where-Object Name -eq 'StartVM').Count 'exactly one start'
    $budgetCalls = @($script:Calls | Where-Object Name -eq 'ValidateBudget' | ForEach-Object Arguments)
    Assert-Equal 'pre-start,post-start' (($budgetCalls | ForEach-Object Phase) -join ',') 'start-existing budget order'
    Assert-Equal '11111111-2222-3333-4444-555555555555,11111111-2222-3333-4444-555555555555' `
        (($budgetCalls | ForEach-Object VmId) -join ',') 'start-existing budget identity'
    $callNames = @($script:Calls | ForEach-Object Name)
    $startIndex = [array]::IndexOf($callNames, 'StartVM')
    $firstBudgetIndex = [array]::IndexOf($callNames, 'ValidateBudget')
    $lastBudgetIndex = [array]::LastIndexOf($callNames, 'ValidateBudget')
    Assert-True ($firstBudgetIndex -gt [array]::IndexOf($callNames, 'GetFirmware')) 'pre-start budget follows exact observation'
    Assert-True ($startIndex -gt $firstBudgetIndex) 'start follows pre-start budget and stability check'
    Assert-True ($lastBudgetIndex -gt $startIndex) 'post-start budget follows running observation'
}
Run-Test 'start-existing requires elevation before any query' {
    Invoke-StartExistingFailure 'exact' 'vm-start-existing-requires-elevation' 0 $false
    Assert-Equal 0 $script:Calls.Count 'start-existing non-elevated no calls'
}
Run-Test 'start-existing rejects inexact or non-off VM without starting' {
    Invoke-StartExistingFailure 'wrong-vm-path' 'vm-start-existing-shape-not-exact'
    Invoke-StartExistingFailure 'running' 'vm-start-existing-not-off'
}
Run-Test 'start-existing pre-start budget failure preserves off VM' {
    Invoke-StartExistingFailure 'budget-pre-start-error' `
        'runtime-budget-pre-start-failed-preserved-no-retry'
    Assert-Equal 1 @($script:Calls | Where-Object Name -eq 'ValidateBudget').Count 'one failed pre-start budget check'
}
Run-Test 'start-existing rejects observation drift before mutation' {
    Invoke-StartExistingFailure 'configuration-drift' 'vm-start-existing-observation-drift'
}
Run-Test 'start-existing provider or result failure is never retried' {
    Invoke-StartExistingFailure 'start-error' 'vm-start-existing-failed-preserved-no-retry' 1
    Invoke-StartExistingFailure 'start-invalid-result' 'vm-start-existing-failed-preserved-no-retry' 1
    Invoke-StartExistingFailure 'start-multiple-results' 'vm-start-existing-failed-preserved-no-retry' 1
}
Run-Test 'start-existing post-start uncertainty reports possible running VM without retry' {
    Invoke-StartExistingFailure 'post-start-inventory-error' `
        'vm-start-existing-post-start-unverified-vm-running-no-retry' 1
    Invoke-StartExistingFailure 'post-start-component-error' `
        'vm-start-existing-post-start-unverified-vm-running-no-retry' 1
    Invoke-StartExistingFailure 'post-start-state-off' `
        'vm-start-existing-post-start-unverified-vm-running-no-retry' 1
}
Run-Test 'start-existing post-start budget failure reports running VM without retry' {
    Invoke-StartExistingFailure 'budget-post-start-error' `
        'runtime-budget-post-start-failed-vm-running-no-retry' 1
    $budgetCalls = @($script:Calls | Where-Object Name -eq 'ValidateBudget' | ForEach-Object Arguments)
    Assert-Equal 'pre-start,post-start' (($budgetCalls | ForEach-Object Phase) -join ',') 'post-start failure budget order'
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
    $budgetCalls = @($script:Calls | Where-Object Name -eq 'ValidateBudget' | ForEach-Object Arguments)
    Assert-Equal 'pre-create,pre-start,post-start' (($budgetCalls | ForEach-Object Phase) -join ',') 'three lifecycle budget guards'
    Assert-True ([string]::IsNullOrEmpty([string]$budgetCalls[0].VmId)) 'pre-create budget has no VM identity'
    Assert-Equal '11111111-2222-3333-4444-555555555555' ([string]$budgetCalls[1].VmId) 'pre-start budget VM identity'
    Assert-Equal '11111111-2222-3333-4444-555555555555' ([string]$budgetCalls[2].VmId) 'post-start budget VM identity'
    Assert-True ([array]::IndexOf($callNames, 'ValidateMedia') -lt [array]::IndexOf($callNames, 'ValidateBudget')) 'media validation precedes budget'
    Assert-True ([array]::IndexOf($callNames, 'ValidateBudget') -lt [array]::IndexOf($callNames, 'ListVMs')) 'pre-create budget precedes Hyper-V'
    $startIndex = [array]::IndexOf($callNames, 'StartVM')
    $lastBudgetIndex = [array]::LastIndexOf($callNames, 'ValidateBudget')
    Assert-True ($lastBudgetIndex -gt $startIndex) 'post-start budget follows start'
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
Run-Test 'pre-create budget failure stops before Hyper-V' {
    Invoke-FrozenCase 'pre-create budget' { $script:Case='budget-pre-create-error' } 'runtime-budget-pre-create-failed' 0
    Assert-NoHyperVCalls 'pre-create budget Hyper-V boundary'
}
Run-Test 'malformed pre-create budget receipt stops before Hyper-V' {
    Invoke-FrozenCase 'pre-create budget malformed' { $script:Case='budget-pre-create-malformed' } 'runtime-budget-pre-create-failed' 0
    Assert-NoHyperVCalls 'malformed pre-create budget Hyper-V boundary'
}
Run-Test 'unsafe pre-create budget projection stops before Hyper-V' {
    Invoke-FrozenCase 'pre-create budget projection' { $script:Case='budget-pre-create-bad-projection' } 'runtime-budget-pre-create-failed' 0
    Assert-NoHyperVCalls 'unsafe pre-create projection Hyper-V boundary'
}
Run-Test 'pre-start budget failure preserves VM and never starts it' {
    Invoke-FrozenCase 'pre-start budget' { $script:Case='budget-pre-start-error' } 'runtime-budget-pre-start-failed-preserved-no-retry' 4
}
Run-Test 'post-start budget failure reports running VM and never retries' {
    Invoke-FrozenCase 'post-start budget' { $script:Case='budget-post-start-error' } 'runtime-budget-post-start-failed-vm-running-no-retry' 5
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
