#Requires -Version 7.0

# Exact, bounded Win32_Service adapter for the fixed local MSSQLSERVER restart boundary.
# Constructing the adapter is side-effect free. Live service access begins only when a
# returned RestartSqlService or StartSqlService scriptblock is invoked. There is no alternate service,
# registry, executable, remoting, SQL, certificate, retry, or fallback path.

Set-StrictMode -Version Latest

$script:LocalSqlLoopbackServiceName = 'MSSQLSERVER'
$script:LocalSqlLoopbackServiceReceiptSchema = 'coding-agent-local-sql-service-restart-receipt/v1'
$script:LocalSqlLoopbackServiceStartReceiptSchema = 'coding-agent-local-sql-service-start-receipt/v1'

function New-LocalSqlLoopbackServiceControlCimLowLevelApi {
    [CmdletBinding()]
    param()

    return @{
        QueryExactService = {
            return @(Get-CimInstance -Namespace 'root/cimv2' -ClassName 'Win32_Service' `
                -Filter "Name='MSSQLSERVER'" -Property Name,State,StartMode,ProcessId `
                -OperationTimeoutSec 10 -ErrorAction Stop)
        }
        InvokeServiceMethod = {
            param([object]$InputObject,[string]$MethodName)
            return Invoke-CimMethod -InputObject $InputObject -MethodName $MethodName `
                -OperationTimeoutSec 10 -ErrorAction Stop
        }
        Delay = {
            param([int]$Milliseconds)
            Start-Sleep -Milliseconds $Milliseconds
        }
    }
}

function Assert-LocalSqlLoopbackServiceControlLowLevelApi {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$LowLevelApi)

    foreach ($name in @('QueryExactService','InvokeServiceMethod','Delay')) {
        if (-not $LowLevelApi.Contains($name) -or $LowLevelApi[$name] -isnot [scriptblock]) {
            throw "The SQL service-control low-level API is missing the required scriptblock: $name"
        }
    }
}

function Get-LocalSqlLoopbackServiceRequiredMember {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Value,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Context
    )

    $property = $Value.PSObject.Properties[$Name]
    if ($null -eq $property) { throw "$Context is missing the required member $Name." }
    return $property.Value
}

function Get-LocalSqlLoopbackExactServiceObservation {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$LowLevelApi)

    $services = @(& $LowLevelApi.QueryExactService)
    if ($services.Count -ne 1) {
        throw 'The exact MSSQLSERVER service instance was not resolved uniquely.'
    }

    $instance = $services[0]
    $name = [string](Get-LocalSqlLoopbackServiceRequiredMember -Value $instance -Name 'Name' -Context 'SQL service')
    $state = [string](Get-LocalSqlLoopbackServiceRequiredMember -Value $instance -Name 'State' -Context 'MSSQLSERVER service')
    $startMode = [string](Get-LocalSqlLoopbackServiceRequiredMember -Value $instance -Name 'StartMode' -Context 'MSSQLSERVER service')
    $processId = [uint32](Get-LocalSqlLoopbackServiceRequiredMember -Value $instance -Name 'ProcessId' -Context 'MSSQLSERVER service')

    if ($name -cne $script:LocalSqlLoopbackServiceName) {
        throw 'The resolved SQL service identity is not MSSQLSERVER.'
    }
    if ($startMode -cne 'Auto') {
        throw 'The MSSQLSERVER start mode is not the admitted Auto state.'
    }
    if ($state -cnotin @('Running','Stopped','Stop Pending','Start Pending')) {
        throw "The MSSQLSERVER state is outside the admitted restart state machine: $state"
    }
    if ($state -ceq 'Running' -and $processId -eq 0) {
        throw 'The running MSSQLSERVER observation has no process identity.'
    }
    if ($state -ceq 'Stopped' -and $processId -ne 0) {
        throw 'The stopped MSSQLSERVER observation retained a process identity.'
    }

    return [pscustomobject]@{
        instance=$instance
        name=$name
        state=$state
        startMode=$startMode
        processId=$processId
    }
}

function Assert-LocalSqlLoopbackServiceMethodSucceeded {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object[]]$Results,[Parameter(Mandatory)][string]$Context)

    if ($Results.Count -ne 1) { throw "$Context did not return one exact WMI result." }
    $property = $Results[0].PSObject.Properties['ReturnValue']
    if ($null -eq $property) { throw "$Context did not return a WMI ReturnValue." }
    $returnValue = [uint32]$property.Value
    if ($returnValue -ne 0) { throw "$Context failed with WMI ReturnValue $returnValue." }
}

function Invoke-LocalSqlLoopbackServiceMethod {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$LowLevelApi,
        [Parameter(Mandatory)][object]$InputObject,
        [Parameter(Mandatory)][ValidateSet('StopService','StartService')][string]$MethodName
    )

    $results = @(& $LowLevelApi.InvokeServiceMethod $InputObject $MethodName)
    Assert-LocalSqlLoopbackServiceMethodSucceeded -Results $results -Context "Win32_Service.$MethodName"
}

function Wait-LocalSqlLoopbackServiceTerminalState {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$LowLevelApi,
        [Parameter(Mandatory)][ValidateSet('Stopped','Running')][string]$TargetState,
        [Parameter(Mandatory)][uint32]$PreviousProcessId,
        [Parameter(Mandatory)][ValidateRange(2,300)][int]$MaximumPolls,
        [Parameter(Mandatory)][ValidateRange(1,60000)][int]$PollIntervalMilliseconds,
        [Parameter(Mandatory)][ValidateRange(2,5)][int]$RequiredStableReads
    )

    $stableReads = 0
    [uint32]$terminalProcessId = 0
    for ($poll = 1; $poll -le $MaximumPolls; $poll++) {
        $observation = Get-LocalSqlLoopbackExactServiceObservation -LowLevelApi $LowLevelApi

        if ($TargetState -ceq 'Stopped') {
            if ($observation.state -ceq 'Stopped') {
                $stableReads++
            }
            elseif ($observation.state -cin @('Running','Stop Pending')) {
                if ($stableReads -gt 0) { throw 'MSSQLSERVER left the observed Stopped terminal state.' }
                if ($observation.state -ceq 'Running' -and $observation.processId -ne $PreviousProcessId) {
                    throw 'MSSQLSERVER changed process identity before reaching Stopped.'
                }
                if ($observation.state -ceq 'Stop Pending' -and
                    $observation.processId -notin @([uint32]0,$PreviousProcessId)) {
                    throw 'MSSQLSERVER changed process identity while stopping.'
                }
            }
            else {
                throw "MSSQLSERVER entered an invalid state while stopping: $($observation.state)"
            }
        }
        else {
            if ($observation.state -ceq 'Running') {
                if ($observation.processId -eq $PreviousProcessId) {
                    throw 'MSSQLSERVER reused the pre-restart process identity.'
                }
                if ($terminalProcessId -eq 0) { $terminalProcessId = $observation.processId }
                elseif ($observation.processId -ne $terminalProcessId) {
                    throw 'MSSQLSERVER changed process identity during terminal Running verification.'
                }
                $stableReads++
            }
            elseif ($observation.state -cin @('Stopped','Start Pending')) {
                if ($stableReads -gt 0) { throw 'MSSQLSERVER left the observed Running terminal state.' }
                if ($observation.state -ceq 'Start Pending' -and $observation.processId -ne 0) {
                    if ($observation.processId -eq $PreviousProcessId) {
                        throw 'MSSQLSERVER exposed the pre-restart process identity while starting.'
                    }
                    if ($terminalProcessId -eq 0) { $terminalProcessId = $observation.processId }
                    elseif ($observation.processId -ne $terminalProcessId) {
                        throw 'MSSQLSERVER changed process identity while starting.'
                    }
                }
            }
            else {
                throw "MSSQLSERVER entered an invalid state while starting: $($observation.state)"
            }
        }

        if ($stableReads -ge $RequiredStableReads) { return $observation }
        if ($poll -lt $MaximumPolls) { & $LowLevelApi.Delay $PollIntervalMilliseconds }
    }

    throw "MSSQLSERVER did not reach a stable $TargetState state within $MaximumPolls bounded polls."
}

function New-LocalSqlLoopbackServiceControlAdapter {
    [CmdletBinding()]
    param(
        [Collections.IDictionary]$LowLevelApi,
        [ValidateRange(2,300)][int]$MaximumPolls = 60,
        [ValidateRange(1,60000)][int]$PollIntervalMilliseconds = 1000,
        [ValidateRange(2,5)][int]$RequiredStableReads = 2
    )

    if ($null -eq $LowLevelApi) { $LowLevelApi = New-LocalSqlLoopbackServiceControlCimLowLevelApi }
    Assert-LocalSqlLoopbackServiceControlLowLevelApi -LowLevelApi $LowLevelApi

    $capturedApi = $LowLevelApi
    $capturedMaximumPolls = $MaximumPolls
    $capturedPollIntervalMilliseconds = $PollIntervalMilliseconds
    $capturedRequiredStableReads = $RequiredStableReads
    $capturedServiceName = $script:LocalSqlLoopbackServiceName
    $capturedReceiptSchema = $script:LocalSqlLoopbackServiceReceiptSchema
    $capturedStartReceiptSchema = $script:LocalSqlLoopbackServiceStartReceiptSchema

    $startSqlService = {
        param([int]$Attempt)
        if ($Attempt -ne 1) { throw 'StartSqlService accepts only controlled attempt one.' }

        $before = Get-LocalSqlLoopbackExactServiceObservation -LowLevelApi $capturedApi
        if ($before.state -cne 'Stopped' -or $before.processId -ne 0) {
            throw 'MSSQLSERVER is not in the admitted stopped pre-start state.'
        }

        Invoke-LocalSqlLoopbackServiceMethod -LowLevelApi $capturedApi -InputObject $before.instance -MethodName 'StartService'
        $after = Wait-LocalSqlLoopbackServiceTerminalState -LowLevelApi $capturedApi -TargetState 'Running' `
            -PreviousProcessId ([uint32]0) -MaximumPolls $capturedMaximumPolls `
            -PollIntervalMilliseconds $capturedPollIntervalMilliseconds -RequiredStableReads $capturedRequiredStableReads

        return [pscustomobject][ordered]@{
            schema=$capturedStartReceiptSchema
            status='start-complete'
            serviceName=$capturedServiceName
            attempt=$Attempt
            previousState='Stopped'
            previousProcessId=[uint32]0
            currentProcessId=[uint32]$after.processId
            state='Running'
            startMode='Auto'
        }
    }.GetNewClosure()

    $restartSqlService = {
        param([int]$Attempt)
        if ($Attempt -notin @(1,2)) { throw 'RestartSqlService accepts only controlled attempt one or two.' }

        $before = Get-LocalSqlLoopbackExactServiceObservation -LowLevelApi $capturedApi
        if ($before.state -cne 'Running' -or $before.processId -eq 0) {
            throw 'MSSQLSERVER is not in the admitted running pre-restart state.'
        }

        Invoke-LocalSqlLoopbackServiceMethod -LowLevelApi $capturedApi -InputObject $before.instance -MethodName 'StopService'
        $stopped = Wait-LocalSqlLoopbackServiceTerminalState -LowLevelApi $capturedApi -TargetState 'Stopped' `
            -PreviousProcessId $before.processId -MaximumPolls $capturedMaximumPolls `
            -PollIntervalMilliseconds $capturedPollIntervalMilliseconds -RequiredStableReads $capturedRequiredStableReads

        Invoke-LocalSqlLoopbackServiceMethod -LowLevelApi $capturedApi -InputObject $stopped.instance -MethodName 'StartService'
        $after = Wait-LocalSqlLoopbackServiceTerminalState -LowLevelApi $capturedApi -TargetState 'Running' `
            -PreviousProcessId $before.processId -MaximumPolls $capturedMaximumPolls `
            -PollIntervalMilliseconds $capturedPollIntervalMilliseconds -RequiredStableReads $capturedRequiredStableReads

        return [pscustomobject][ordered]@{
            schema=$capturedReceiptSchema
            status='restart-complete'
            serviceName=$capturedServiceName
            attempt=$Attempt
            previousProcessId=[uint32]$before.processId
            currentProcessId=[uint32]$after.processId
            state='Running'
            startMode='Auto'
        }
    }.GetNewClosure()

    return @{
        RestartSqlService=$restartSqlService
        StartSqlService=$startSqlService
    }
}
