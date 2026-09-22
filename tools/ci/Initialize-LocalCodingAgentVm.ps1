#Requires -Version 5.1
[CmdletBinding()]
param([switch]$Apply)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:RuntimeRoot = 'F:\kakou-agent-runtime'
$script:VmName = 'CodingAgentLocal'
$script:SwitchName = 'Default Switch'
$script:IsoLeaf = 'ubuntu-24.04.5-live-server-amd64.iso'
$script:IsoLength = [long]4080486400
$script:IsoSha256 = '97f3d7ffb032c3eb3b23d2c8be9cc76e60c2c1f2c0146ba5ba9fe01cafae0fd8'
$script:Roles = @('disks', 'vm', 'media', 'state')
$script:ProjectRoot = 'F:\kakou'
$script:PythonExe = 'C:\Users\wands\AppData\Local\Programs\Python\Python312\python.exe'
$script:ValidatorArguments = '-B -S -W error -X utf8 -m tools.ci.local_runtime_prepare --validate-prepared-for-vm'
$script:ValidatorTimeoutMilliseconds = 1860000
$script:ValidatorStdoutLimit = 8192
$script:ValidatorStderrLimit = 4096
$script:BudgetValidatorArgumentsPrefix = '-B -S -W error -X utf8 -m tools.ci.local_runtime_budget --phase'
$script:BudgetValidatorTimeoutMilliseconds = 30000
$script:RuntimeBudgetBytes = [long](44GB)
$script:RuntimeStopBytes = [long](40GB)
$script:RuntimeHostReserveBytes = [long](12GB)
$script:RuntimeRoleLimits = [ordered]@{
    disks = [long](25GB)
    vm = [long](9GB)
    media = [long](4GB)
    state = [long](4GB)
}
$script:RuntimeRoleCommitments = [ordered]@{
    disks = [long](24GB)
    vm = [long](8GB)
    media = [long]0
    state = [long]0
}

function Test-FixedPathEqual {
    param([string]$Left, [string]$Right)
    return [string]::Equals($Left, $Right, [StringComparison]::OrdinalIgnoreCase)
}

function Assert-FixedRuntimeItem {
    param($Item, [string]$ExpectedPath, [bool]$Directory)
    try {
        if ($null -eq $Item -or -not (Test-FixedPathEqual ([string]$Item.FullName) $ExpectedPath)) {
            throw 'invalid'
        }
        if ([bool]$Item.PSIsContainer -ne $Directory) { throw 'invalid' }
        $attributes = [IO.FileAttributes]$Item.Attributes
        if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'invalid' }
        if ($Directory -and (($attributes -band [IO.FileAttributes]::Directory) -eq 0)) { throw 'invalid' }
        if (-not $Directory -and (($attributes -band [IO.FileAttributes]::Directory) -ne 0)) { throw 'invalid' }
    } catch {
        throw 'runtime-item-invalid'
    }
}

function ConvertFrom-PreparedMediaValidatorOutput {
    param(
        [Parameter(Mandatory=$true)][int]$ExitCode,
        [AllowEmptyString()][string]$Stdout,
        [AllowEmptyString()][string]$Stderr
    )
    try {
        if ($ExitCode -ne 0 -or $null -eq $Stdout -or $null -eq $Stderr) { throw 'invalid' }
        if ($Stdout.Length -gt $script:ValidatorStdoutLimit -or
            $Stderr.Length -gt $script:ValidatorStderrLimit -or $Stderr.Length -ne 0) { throw 'invalid' }
        if ($Stdout -notmatch '\A[^\r\n]{1,8192}\r?\n?\z') { throw 'invalid' }
        $json = $Stdout.TrimEnd("`r", "`n")
        $receipt = $json | Microsoft.PowerShell.Utility\ConvertFrom-Json -ErrorAction Stop
        if ($null -eq $receipt -or $receipt -is [string] -or $receipt -is [array]) { throw 'invalid' }
        return $receipt
    } catch {
        throw 'runtime-media-preflight-failed'
    }
}

function Assert-PreparedMediaReceipt {
    param($Receipt, [string]$ExpectedPath)
    try {
        if ($null -eq $Receipt -or $Receipt -is [string] -or $Receipt -is [array]) { throw 'invalid' }
        $expectedProperties = @('bytes','fileId','path','schema','sha256','status','volumeSerial')
        $actualProperties = @($Receipt.PSObject.Properties.Name | Sort-Object -CaseSensitive)
        if (($actualProperties -join "`n") -cne ($expectedProperties -join "`n")) { throw 'invalid' }
        if ([string]$Receipt.schema -cne 'coding-agent-prepared-media/v1' -or
            [string]$Receipt.status -cne 'passed' -or
            -not (Test-FixedPathEqual ([string]$Receipt.path) $ExpectedPath) -or
            $Receipt.bytes -isnot [long] -or [long]$Receipt.bytes -ne $script:IsoLength -or
            [string]$Receipt.sha256 -cne $script:IsoSha256 -or
            ($Receipt.volumeSerial -isnot [int] -and $Receipt.volumeSerial -isnot [long]) -or
            [long]$Receipt.volumeSerial -lt 0 -or [long]$Receipt.volumeSerial -gt [uint32]::MaxValue -or
            ($Receipt.fileId -isnot [int] -and $Receipt.fileId -isnot [long]) -or [long]$Receipt.fileId -le 0) {
            throw 'invalid'
        }
        return $Receipt
    } catch {
        throw 'runtime-media-preflight-failed'
    }
}

function Invoke-FixedPreparedMediaValidator {
    $process = New-Object System.Diagnostics.Process
    $started = $false
    try {
        $startInfo = New-Object System.Diagnostics.ProcessStartInfo
        $startInfo.FileName = $script:PythonExe
        $startInfo.Arguments = $script:ValidatorArguments
        $startInfo.WorkingDirectory = $script:ProjectRoot
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        foreach ($name in @('PYTHONHOME','PYTHONPATH','PYTHONSTARTUP','PYTHONINSPECT')) {
            [void]$startInfo.EnvironmentVariables.Remove($name)
        }
        $startInfo.EnvironmentVariables['PYTHONNOUSERSITE'] = '1'
        $process.StartInfo = $startInfo
        if (-not $process.Start()) { throw 'start failed' }
        $started = $true

        $stdout = New-Object System.Text.StringBuilder
        $stderr = New-Object System.Text.StringBuilder
        $stdoutBuffer = New-Object char[] 1024
        $stderrBuffer = New-Object char[] 1024
        $stdoutClosed = $false
        $stderrClosed = $false
        $stdoutTask = $process.StandardOutput.ReadAsync($stdoutBuffer, 0, $stdoutBuffer.Length)
        $stderrTask = $process.StandardError.ReadAsync($stderrBuffer, 0, $stderrBuffer.Length)
        $timer = [Diagnostics.Stopwatch]::StartNew()

        while (-not ($process.HasExited -and $stdoutClosed -and $stderrClosed)) {
            if ($timer.ElapsedMilliseconds -ge $script:ValidatorTimeoutMilliseconds) {
                try { $process.Kill() } catch { }
                throw 'timeout'
            }
            $progress = $false
            if (-not $stdoutClosed -and $stdoutTask.IsCompleted) {
                $read = $stdoutTask.GetAwaiter().GetResult()
                if ($read -eq 0) { $stdoutClosed = $true }
                else {
                    [void]$stdout.Append($stdoutBuffer, 0, $read)
                    if ($stdout.Length -gt $script:ValidatorStdoutLimit) {
                        try { $process.Kill() } catch { }
                        throw 'stdout bound'
                    }
                    $stdoutTask = $process.StandardOutput.ReadAsync($stdoutBuffer, 0, $stdoutBuffer.Length)
                }
                $progress = $true
            }
            if (-not $stderrClosed -and $stderrTask.IsCompleted) {
                $read = $stderrTask.GetAwaiter().GetResult()
                if ($read -eq 0) { $stderrClosed = $true }
                else {
                    [void]$stderr.Append($stderrBuffer, 0, $read)
                    if ($stderr.Length -gt $script:ValidatorStderrLimit) {
                        try { $process.Kill() } catch { }
                        throw 'stderr bound'
                    }
                    $stderrTask = $process.StandardError.ReadAsync($stderrBuffer, 0, $stderrBuffer.Length)
                }
                $progress = $true
            }
            if (-not $progress) { Start-Sleep -Milliseconds 10 }
        }
        $process.WaitForExit()
        return ConvertFrom-PreparedMediaValidatorOutput -ExitCode $process.ExitCode `
            -Stdout $stdout.ToString() -Stderr $stderr.ToString()
    } catch {
        throw 'runtime-media-preflight-failed'
    } finally {
        if ($started) {
            try { if (-not $process.HasExited) { $process.Kill() } } catch { }
        }
        $process.Dispose()
    }
}

function Test-JsonInteger {
    param($Value)
    return ($Value -is [byte] -or $Value -is [sbyte] -or $Value -is [int16] -or
        $Value -is [uint16] -or $Value -is [int] -or $Value -is [uint32] -or
        $Value -is [long])
}

function ConvertFrom-RuntimeBudgetValidatorOutput {
    param(
        [Parameter(Mandatory=$true)][int]$ExitCode,
        [AllowEmptyString()][string]$Stdout,
        [AllowEmptyString()][string]$Stderr
    )
    try {
        if ($ExitCode -ne 0 -or $null -eq $Stdout -or $null -eq $Stderr) { throw 'invalid' }
        if ($Stdout.Length -gt $script:ValidatorStdoutLimit -or
            $Stderr.Length -gt $script:ValidatorStderrLimit -or $Stderr.Length -ne 0) { throw 'invalid' }
        if ($Stdout -notmatch '\A[^\r\n]{1,8192}\r?\n?\z') { throw 'invalid' }
        $receipt = $Stdout.TrimEnd("`r", "`n") |
            Microsoft.PowerShell.Utility\ConvertFrom-Json -ErrorAction Stop
        if ($null -eq $receipt -or $receipt -is [string] -or $receipt -is [array]) { throw 'invalid' }
        return $receipt
    } catch {
        throw 'runtime-budget-preflight-failed'
    }
}

function Assert-RuntimeBudgetReceipt {
    param($Receipt, [string]$ExpectedPhase)
    try {
        if ($ExpectedPhase -cnotin @('pre-create','pre-start','post-start') -or
            $null -eq $Receipt -or $Receipt -is [string] -or $Receipt -is [array]) { throw 'invalid' }
        $expectedProperties = @(
            'aggregateBytes','availableBytes','phase','projectedAggregateBytes',
            'requiredAvailableBytes','roles','schema','status','stopAtBytes','volumeSerial')
        $actualProperties = @($Receipt.PSObject.Properties.Name | Sort-Object -CaseSensitive)
        if (($actualProperties -join "`n") -cne (($expectedProperties | Sort-Object -CaseSensitive) -join "`n")) {
            throw 'invalid'
        }
        foreach ($name in @('aggregateBytes','availableBytes','projectedAggregateBytes',
                'requiredAvailableBytes','stopAtBytes','volumeSerial')) {
            if (-not (Test-JsonInteger $Receipt.$name) -or [long]$Receipt.$name -lt 0) { throw 'invalid' }
        }
        if ([string]$Receipt.schema -cne 'coding-agent-runtime-budget/v1' -or
            [string]$Receipt.status -cne 'passed' -or
            [string]$Receipt.phase -cne $ExpectedPhase -or
            [long]$Receipt.stopAtBytes -ne $script:RuntimeStopBytes -or
            [long]$Receipt.aggregateBytes -ge $script:RuntimeStopBytes -or
            [long]$Receipt.projectedAggregateBytes -lt [long]$Receipt.aggregateBytes -or
            [long]$Receipt.projectedAggregateBytes -ge $script:RuntimeStopBytes -or
            [long]$Receipt.availableBytes -lt [long]$Receipt.requiredAvailableBytes -or
            [long]$Receipt.volumeSerial -gt [uint32]::MaxValue -or
            $null -eq $Receipt.roles -or $Receipt.roles -is [string] -or $Receipt.roles -is [array]) {
            throw 'invalid'
        }
        $roleNames = @($Receipt.roles.PSObject.Properties.Name | Sort-Object -CaseSensitive)
        $expectedRoles = @($script:RuntimeRoleLimits.Keys | Sort-Object -CaseSensitive)
        if (($roleNames -join "`n") -cne ($expectedRoles -join "`n")) { throw 'invalid' }
        [long]$observedSum = 0
        [long]$projectedSum = 0
        foreach ($role in $expectedRoles) {
            $row = $Receipt.roles.$role
            if ($null -eq $row -or $row -is [string] -or $row -is [array]) { throw 'invalid' }
            $rowNames = @($row.PSObject.Properties.Name | Sort-Object -CaseSensitive)
            if (($rowNames -join "`n") -cne "observedBytes`nprojectedBytes`nstopAtBytes") { throw 'invalid' }
            foreach ($name in @('observedBytes','projectedBytes','stopAtBytes')) {
                if (-not (Test-JsonInteger $row.$name) -or [long]$row.$name -lt 0) { throw 'invalid' }
            }
            [long]$expectedProjection = [Math]::Max(
                [long]$row.observedBytes, [long]$script:RuntimeRoleCommitments[$role])
            if ([long]$row.stopAtBytes -ne [long]$script:RuntimeRoleLimits[$role] -or
                [long]$row.projectedBytes -ne $expectedProjection -or
                [long]$row.projectedBytes -ge [long]$row.stopAtBytes) { throw 'invalid' }
            $observedSum += [long]$row.observedBytes
            $projectedSum += [long]$row.projectedBytes
        }
        [long]$observedOverhead = [long]$Receipt.aggregateBytes - $observedSum
        [long]$projectedOverhead = [long]$Receipt.projectedAggregateBytes - $projectedSum
        [long]$remainingBudget = $script:RuntimeBudgetBytes - [long]$Receipt.aggregateBytes
        if ($remainingBudget -lt 0) { $remainingBudget = 0 }
        [long]$expectedRequiredAvailable = $remainingBudget + $script:RuntimeHostReserveBytes
        if ($observedOverhead -lt 0 -or $observedOverhead -ne $projectedOverhead -or
            [long]$Receipt.requiredAvailableBytes -ne $expectedRequiredAvailable) { throw 'invalid' }
        return $Receipt
    } catch {
        throw 'runtime-budget-preflight-failed'
    }
}

function Invoke-FixedRuntimeBudgetValidator {
    param([Parameter(Mandatory=$true)][string]$Phase)
    if ($Phase -cnotin @('pre-create','pre-start','post-start')) {
        throw 'runtime-budget-preflight-failed'
    }
    $process = New-Object System.Diagnostics.Process
    $started = $false
    try {
        $startInfo = New-Object System.Diagnostics.ProcessStartInfo
        $startInfo.FileName = $script:PythonExe
        $startInfo.Arguments = $script:BudgetValidatorArgumentsPrefix + ' ' + $Phase
        $startInfo.WorkingDirectory = $script:ProjectRoot
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.RedirectStandardOutput = $true
        $startInfo.RedirectStandardError = $true
        foreach ($name in @('PYTHONHOME','PYTHONPATH','PYTHONSTARTUP','PYTHONINSPECT')) {
            [void]$startInfo.EnvironmentVariables.Remove($name)
        }
        $startInfo.EnvironmentVariables['PYTHONNOUSERSITE'] = '1'
        $process.StartInfo = $startInfo
        if (-not $process.Start()) { throw 'start failed' }
        $started = $true

        $stdout = New-Object System.Text.StringBuilder
        $stderr = New-Object System.Text.StringBuilder
        $stdoutBuffer = New-Object char[] 1024
        $stderrBuffer = New-Object char[] 1024
        $stdoutClosed = $false
        $stderrClosed = $false
        $stdoutTask = $process.StandardOutput.ReadAsync($stdoutBuffer, 0, $stdoutBuffer.Length)
        $stderrTask = $process.StandardError.ReadAsync($stderrBuffer, 0, $stderrBuffer.Length)
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while (-not ($process.HasExited -and $stdoutClosed -and $stderrClosed)) {
            if ($timer.ElapsedMilliseconds -ge $script:BudgetValidatorTimeoutMilliseconds) {
                try { $process.Kill() } catch { }
                throw 'timeout'
            }
            $progress = $false
            if (-not $stdoutClosed -and $stdoutTask.IsCompleted) {
                $read = $stdoutTask.GetAwaiter().GetResult()
                if ($read -eq 0) { $stdoutClosed = $true }
                else {
                    [void]$stdout.Append($stdoutBuffer, 0, $read)
                    if ($stdout.Length -gt $script:ValidatorStdoutLimit) {
                        try { $process.Kill() } catch { }
                        throw 'stdout bound'
                    }
                    $stdoutTask = $process.StandardOutput.ReadAsync($stdoutBuffer, 0, $stdoutBuffer.Length)
                }
                $progress = $true
            }
            if (-not $stderrClosed -and $stderrTask.IsCompleted) {
                $read = $stderrTask.GetAwaiter().GetResult()
                if ($read -eq 0) { $stderrClosed = $true }
                else {
                    [void]$stderr.Append($stderrBuffer, 0, $read)
                    if ($stderr.Length -gt $script:ValidatorStderrLimit) {
                        try { $process.Kill() } catch { }
                        throw 'stderr bound'
                    }
                    $stderrTask = $process.StandardError.ReadAsync($stderrBuffer, 0, $stderrBuffer.Length)
                }
                $progress = $true
            }
            if (-not $progress) { Start-Sleep -Milliseconds 10 }
        }
        $process.WaitForExit()
        $receipt = ConvertFrom-RuntimeBudgetValidatorOutput -ExitCode $process.ExitCode `
            -Stdout $stdout.ToString() -Stderr $stderr.ToString()
        return Assert-RuntimeBudgetReceipt -Receipt $receipt -ExpectedPhase $Phase
    } catch {
        throw 'runtime-budget-preflight-failed'
    } finally {
        if ($started) {
            try { if (-not $process.HasExited) { $process.Kill() } } catch { }
        }
        $process.Dispose()
    }
}

function Assert-RuntimeBudgetPhase {
    param([hashtable]$Api, [string]$Phase, [string]$Failure)
    try {
        $receipts = @(& $Api.ValidateBudget $Phase)
        if ($receipts.Count -ne 1) { throw 'invalid' }
        [void](Assert-RuntimeBudgetReceipt -Receipt $receipts[0] -ExpectedPhase $Phase)
    } catch {
        throw $Failure
    }
}

function Invoke-LocalCodingAgentVmBootstrapCore {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][hashtable]$Api,
        [Parameter(Mandatory=$true)][bool]$Elevated
    )

    if (-not $Elevated) { throw 'vm-bootstrap-requires-elevation' }
    $requiredOperations = @(
        'GetItem', 'GetChildren', 'ValidateMedia', 'ValidateBudget', 'ListVMs', 'ListSwitches',
        'NewVM', 'SetVM', 'AddDvd', 'SetFirmware', 'StartVM')
    foreach ($name in $requiredOperations) {
        if (-not $Api.ContainsKey($name) -or $Api[$name] -isnot [scriptblock]) {
            throw 'vm-bootstrap-api-invalid'
        }
    }

    $root = $script:RuntimeRoot
    $iso = $root + '\media\' + $script:IsoLeaf
    $items = @{}
    try {
        $items[$root] = & $Api.GetItem $root
        foreach ($role in $script:Roles) {
            $path = $root + '\' + $role
            $items[$path] = & $Api.GetItem $path
        }
        $items[$iso] = & $Api.GetItem $iso
    } catch {
        throw 'runtime-layout-query-failed'
    }

    Assert-FixedRuntimeItem $items[$root] $root $true
    foreach ($role in $script:Roles) {
        $path = $root + '\' + $role
        Assert-FixedRuntimeItem $items[$path] $path $true
    }
    Assert-FixedRuntimeItem $items[$iso] $iso $false

    try { $rootChildren = @(& $Api.GetChildren $root) }
    catch { throw 'runtime-layout-query-failed' }
    if ($rootChildren.Count -ne $script:Roles.Count) { throw 'runtime-root-layout-invalid' }
    $rootNames = @($rootChildren | ForEach-Object { [string]$_.Name } | Sort-Object -CaseSensitive)
    $expectedNames = @($script:Roles | Sort-Object -CaseSensitive)
    if (($rootNames -join "`n") -cne ($expectedNames -join "`n")) { throw 'runtime-root-layout-invalid' }
    foreach ($child in $rootChildren) {
        $expected = $root + '\' + [string]$child.Name
        Assert-FixedRuntimeItem $child $expected $true
    }

    foreach ($role in @('disks', 'vm', 'state')) {
        try { $children = @(& $Api.GetChildren ($root + '\' + $role)) }
        catch { throw 'runtime-layout-query-failed' }
        if ($children.Count -ne 0) { throw 'runtime-role-not-empty' }
    }
    try { $mediaChildren = @(& $Api.GetChildren ($root + '\media')) }
    catch { throw 'runtime-layout-query-failed' }
    if ($mediaChildren.Count -ne 1) { throw 'runtime-media-invalid' }
    Assert-FixedRuntimeItem $mediaChildren[0] $iso $false
    try { $length = [long]$items[$iso].Length }
    catch { throw 'runtime-media-invalid' }
    if ($length -ne $script:IsoLength) { throw 'runtime-media-invalid' }
    try {
        $mediaReceipts = @(& $Api.ValidateMedia)
        if ($mediaReceipts.Count -ne 1) { throw 'invalid' }
        [void](Assert-PreparedMediaReceipt -Receipt $mediaReceipts[0] -ExpectedPath $iso)
    } catch {
        throw 'runtime-media-preflight-failed'
    }
    Assert-RuntimeBudgetPhase -Api $Api -Phase 'pre-create' -Failure 'runtime-budget-pre-create-failed'

    try { $vms = @(& $Api.ListVMs) }
    catch { throw 'vm-inventory-query-failed' }
    if ($vms.Count -gt 128) { throw 'vm-inventory-bound-exceeded' }
    $matches = @($vms | Where-Object {
        try { [string]::Equals([string]$_.Name, $script:VmName, [StringComparison]::OrdinalIgnoreCase) }
        catch { $false }
    })
    if ($matches.Count -ne 0) { throw 'vm-already-exists' }

    try { $switches = @(& $Api.ListSwitches) }
    catch { throw 'switch-inventory-query-failed' }
    if ($switches.Count -gt 64) { throw 'switch-inventory-bound-exceeded' }
    $switchMatches = @($switches | Where-Object {
        try { [string]::Equals([string]$_.Name, $script:SwitchName, [StringComparison]::Ordinal) }
        catch { $false }
    })
    if ($switchMatches.Count -ne 1) { throw 'default-switch-not-unique' }
    try { $switchType = [string]$switchMatches[0].SwitchType }
    catch { throw 'default-switch-type-invalid' }
    if ($switchType -cne 'Internal') { throw 'default-switch-type-invalid' }

    $newParameters = @{
        Name = $script:VmName
        Generation = 2
        MemoryStartupBytes = [long](8GB)
        NewVHDPath = $root + '\disks\agent.vhdx'
        NewVHDSizeBytes = [long](24GB)
        Path = $root + '\vm'
        SwitchName = $script:SwitchName
    }
    try {
        $created = @(& $Api.NewVM $newParameters)
        if ($created.Count -ne 1 -or
            -not [string]::Equals([string]$created[0].Name, $script:VmName, [StringComparison]::Ordinal) -or
            [string]$created[0].State -cne 'Off' -or [guid]$created[0].Id -eq [guid]::Empty) {
            throw 'invalid result'
        }
        $vm = $created[0]
    } catch {
        throw 'vm-create-failed-preserved-no-retry'
    }

    $setParameters = @{
        ProcessorCount = 4
        StaticMemory = $true
        AutomaticStartAction = 'Nothing'
        AutomaticStopAction = 'ShutDown'
        AutomaticCheckpointsEnabled = $false
        CheckpointType = 'Disabled'
        SnapshotFileLocation = $root + '\vm'
        SmartPagingFilePath = $root + '\vm'
    }
    try { & $Api.SetVM $vm $setParameters }
    catch { throw 'vm-configure-failed-preserved-no-retry' }

    try {
        $dvdItems = @(& $Api.AddDvd $vm $iso)
        if ($dvdItems.Count -ne 1 -or
            -not [string]::Equals([string]$dvdItems[0].Path, $iso, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'invalid result'
        }
        $dvd = $dvdItems[0]
    } catch {
        throw 'vm-dvd-failed-preserved-no-retry'
    }

    $firmwareParameters = @{
        EnableSecureBoot = 'On'
        SecureBootTemplate = 'MicrosoftUEFICertificateAuthority'
    }
    try { & $Api.SetFirmware $vm $dvd $firmwareParameters }
    catch { throw 'vm-firmware-failed-preserved-no-retry' }

    Assert-RuntimeBudgetPhase -Api $Api -Phase 'pre-start' `
        -Failure 'runtime-budget-pre-start-failed-preserved-no-retry'

    try {
        $started = @(& $Api.StartVM $vm)
        if ($started.Count -ne 1 -or
            -not [string]::Equals([string]$started[0].Name, $script:VmName, [StringComparison]::Ordinal) -or
            [string]$started[0].State -cne 'Running' -or [guid]$started[0].Id -ne [guid]$vm.Id) {
            throw 'invalid result'
        }
    } catch {
        throw 'vm-start-failed-preserved-no-retry'
    }

    Assert-RuntimeBudgetPhase -Api $Api -Phase 'post-start' `
        -Failure 'runtime-budget-post-start-failed-vm-running-no-retry'

    return [pscustomobject][ordered]@{
        schema = 'coding-agent-local-vm-bootstrap/v1'
        status = 'vm-started-installation-pending'
        vmName = $script:VmName
        vmId = ([guid]$vm.Id).ToString('D')
        switchName = $script:SwitchName
        mediaSha256 = $script:IsoSha256
        agentServiceStarted = $false
        sqlChanged = $false
        certificateStoreChanged = $false
        cleanupAttempted = $false
        retryAttempted = $false
    }
}

function Test-LocalAdministratorToken {
    try {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } catch {
        return $false
    }
}

function New-LocalCodingAgentVmApi {
    return @{
        GetItem = {
            param([string]$LiteralPath)
            Microsoft.PowerShell.Management\Get-Item -LiteralPath $LiteralPath -Force -ErrorAction Stop
        }
        GetChildren = {
            param([string]$LiteralPath)
            @(Microsoft.PowerShell.Management\Get-ChildItem -LiteralPath $LiteralPath -Force -ErrorAction Stop)
        }
        ValidateMedia = { Invoke-FixedPreparedMediaValidator }
        ValidateBudget = {
            param([string]$Phase)
            Invoke-FixedRuntimeBudgetValidator -Phase $Phase
        }
        ListVMs = { @(Hyper-V\Get-VM -ErrorAction Stop) }
        ListSwitches = { @(Hyper-V\Get-VMSwitch -ErrorAction Stop) }
        NewVM = {
            param([hashtable]$Parameters)
            Hyper-V\New-VM @Parameters -ErrorAction Stop
        }
        SetVM = {
            param($Vm, [hashtable]$Parameters)
            Hyper-V\Set-VM -VM $Vm @Parameters -ErrorAction Stop
        }
        AddDvd = {
            param($Vm, [string]$Path)
            Hyper-V\Add-VMDvdDrive -VM $Vm -Path $Path -Passthru -ErrorAction Stop
        }
        SetFirmware = {
            param($Vm, $Dvd, [hashtable]$Parameters)
            Hyper-V\Set-VMFirmware -VM $Vm @Parameters -FirstBootDevice $Dvd -ErrorAction Stop
        }
        StartVM = {
            param($Vm)
            Hyper-V\Start-VM -VM $Vm -Passthru -ErrorAction Stop
        }
    }
}

function Invoke-LocalCodingAgentVmBootstrap {
    [CmdletBinding()]
    param()
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
        throw 'vm-bootstrap-windows-only'
    }
    Invoke-LocalCodingAgentVmBootstrapCore -Api (New-LocalCodingAgentVmApi) -Elevated (Test-LocalAdministratorToken)
}

if ($MyInvocation.InvocationName -ne '.') {
    [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
    if (-not $Apply) {
        [Console]::WriteLine('{"schema":"coding-agent-local-vm-bootstrap/v1","status":"apply-flag-required"}')
        exit 2
    }
    try {
        $result = Invoke-LocalCodingAgentVmBootstrap
        [Console]::WriteLine(($result | ConvertTo-Json -Depth 4 -Compress))
        exit 0
    } catch {
        $fixed = [string]$_.Exception.Message
        if ($fixed -notmatch '^[a-z0-9-]+$') { $fixed = 'vm-bootstrap-unclassified-failure' }
        [Console]::WriteLine(([ordered]@{
            schema='coding-agent-local-vm-bootstrap/v1'; status='failed-stopped-no-retry'; error=$fixed
        } | ConvertTo-Json -Compress))
        exit 1
    }
}
