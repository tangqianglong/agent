#Requires -Version 7.0

# Explicit SQL Server WMI provider binding for the fixed local MSSQLSERVER loopback contract.
# Dot-sourcing and constructing this provider do not query or mutate the host. Live access begins
# only when a returned API scriptblock is invoked. No service restart or registry fallback exists.

Set-StrictMode -Version Latest

$script:LocalSqlLoopbackWmiNamespace = 'root/Microsoft/SqlServer/ComputerManagement16'
$script:LocalSqlLoopbackWmiInstanceName = 'MSSQLSERVER'
$script:LocalSqlLoopbackWmiInstanceId = 'MSSQL16.MSSQLSERVER'
$script:LocalSqlLoopbackWmiProtocolName = 'Tcp'

function New-LocalSqlLoopbackCimLowLevelApi {
    [CmdletBinding()]
    param()

    return @{
        QueryInstances = {
            param([string]$Namespace,[string]$ClassName,[string]$Filter)
            $parameters = @{
                Namespace = $Namespace
                ClassName = $ClassName
                OperationTimeoutSec = 10
                ErrorAction = 'Stop'
            }
            if (-not [string]::IsNullOrWhiteSpace($Filter)) { $parameters.Filter = $Filter }
            return @(Get-CimInstance @parameters)
        }
        InvokeInstanceMethod = {
            param([object]$InputObject,[string]$MethodName,[Collections.IDictionary]$Arguments)
            $parameters = @{
                InputObject = $InputObject
                MethodName = $MethodName
                OperationTimeoutSec = 10
                ErrorAction = 'Stop'
            }
            if ($null -ne $Arguments -and $Arguments.Count -gt 0) { $parameters.Arguments = $Arguments }
            return Invoke-CimMethod @parameters
        }
        ReadTcpListeners = {
            param([uint16]$LocalPort,[int]$Limit)
            if ($Limit -lt 1 -or $Limit -gt 2) { throw 'The TCP listener read limit must be between one and two.' }
            return @(Get-NetTCPConnection -State Listen -ErrorAction Stop |
                Where-Object { [uint16]$_.LocalPort -eq $LocalPort } |
                Select-Object -First $Limit)
        }
    }
}

function Assert-LocalSqlLoopbackWmiLowLevelApi {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$LowLevelApi)

    foreach ($name in @('QueryInstances','InvokeInstanceMethod','ReadTcpListeners')) {
        if (-not $LowLevelApi.Contains($name) -or $LowLevelApi[$name] -isnot [scriptblock]) {
            throw "The SQL WMI provider low-level API is missing the required scriptblock: $name"
        }
    }
}

function Get-LocalSqlLoopbackWmiInstances {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$LowLevelApi,
        [Parameter(Mandatory)][string]$Namespace,
        [Parameter(Mandatory)][string]$ClassName,
        [Parameter(Mandatory)][string]$Filter,
        [Parameter(Mandatory)][ValidateRange(1,512)][int]$MaximumCount
    )

    $values = @(& $LowLevelApi.QueryInstances $Namespace $ClassName $Filter)
    if ($values.Count -gt $MaximumCount) {
        throw "The SQL WMI $ClassName query exceeded the bounded result count of $MaximumCount."
    }
    return $values
}

function Get-LocalSqlLoopbackWmiRequiredMember {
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

function Get-LocalSqlLoopbackWmiPropertyKey {
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyString()][string]$IPAddressName,[Parameter(Mandatory)][string]$PropertyName)
    return $IPAddressName + '::' + $PropertyName
}

function Get-LocalSqlLoopbackWmiRequiredProperty {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$Properties,
        [Parameter(Mandatory)][AllowEmptyString()][string]$IPAddressName,
        [Parameter(Mandatory)][string]$PropertyName
    )

    $key = Get-LocalSqlLoopbackWmiPropertyKey -IPAddressName $IPAddressName -PropertyName $PropertyName
    if (-not $Properties.Contains($key)) {
        throw "The SQL WMI property inventory is missing $IPAddressName/$PropertyName."
    }
    return $Properties[$key]
}

function Get-LocalSqlLoopbackWmiNumericalValue {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Property,[Parameter(Mandatory)][string]$Context)

    $valueType = [int](Get-LocalSqlLoopbackWmiRequiredMember -Value $Property -Name 'PropertyValType' -Context $Context)
    if ($valueType -ne 4) { throw "$Context is not a numerical SQL WMI property." }
    $raw = Get-LocalSqlLoopbackWmiRequiredMember -Value $Property -Name 'PropertyNumVal' -Context $Context
    if ($null -eq $raw) { throw "$Context has no numerical value." }
    return [uint32]$raw
}

function Get-LocalSqlLoopbackWmiStringValue {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Property,[Parameter(Mandatory)][string]$Context)

    $valueType = [int](Get-LocalSqlLoopbackWmiRequiredMember -Value $Property -Name 'PropertyValType' -Context $Context)
    if ($valueType -ne 1) { throw "$Context is not a string SQL WMI property." }
    $raw = Get-LocalSqlLoopbackWmiRequiredMember -Value $Property -Name 'PropertyStrVal' -Context $Context
    return $(if ($null -eq $raw) { '' } else { [string]$raw })
}

function Get-LocalSqlLoopbackWmiInventory {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Collections.IDictionary]$LowLevelApi)

    $namespace = $script:LocalSqlLoopbackWmiNamespace
    $filter = "InstanceName='MSSQLSERVER' AND ProtocolName='Tcp'"
    $protocols = @(Get-LocalSqlLoopbackWmiInstances -LowLevelApi $LowLevelApi -Namespace $namespace -ClassName 'ServerNetworkProtocol' -Filter $filter -MaximumCount 2)
    if ($protocols.Count -ne 1) { throw 'The exact MSSQLSERVER/Tcp WMI protocol instance was not resolved uniquely.' }
    $protocolInstance = $protocols[0]
    if ([string](Get-LocalSqlLoopbackWmiRequiredMember $protocolInstance 'InstanceName' 'SQL WMI protocol') -cne $script:LocalSqlLoopbackWmiInstanceName -or
        [string](Get-LocalSqlLoopbackWmiRequiredMember $protocolInstance 'ProtocolName' 'SQL WMI protocol') -cne $script:LocalSqlLoopbackWmiProtocolName) {
        throw 'The SQL WMI protocol identity drifted from MSSQLSERVER/Tcp.'
    }
    $protocolEnabledRaw = Get-LocalSqlLoopbackWmiRequiredMember $protocolInstance 'Enabled' 'SQL WMI protocol'
    if ($protocolEnabledRaw -isnot [bool]) { throw 'The SQL WMI protocol Enabled value is not Boolean.' }

    $addressValues = @(Get-LocalSqlLoopbackWmiInstances -LowLevelApi $LowLevelApi -Namespace $namespace -ClassName 'ServerNetworkProtocolIPAddress' -Filter $filter -MaximumCount 33)
    if ($addressValues.Count -lt 2 -or $addressValues.Count -gt 33) {
        throw 'The SQL WMI IP-address inventory must contain IPAll and between one and 32 numbered entries.'
    }
    $addresses = @{}
    foreach ($addressValue in $addressValues) {
        if ([string](Get-LocalSqlLoopbackWmiRequiredMember $addressValue 'InstanceName' 'SQL WMI IP address') -cne $script:LocalSqlLoopbackWmiInstanceName -or
            [string](Get-LocalSqlLoopbackWmiRequiredMember $addressValue 'ProtocolName' 'SQL WMI IP address') -cne $script:LocalSqlLoopbackWmiProtocolName) {
            throw 'A SQL WMI IP-address instance has an unexpected protocol identity.'
        }
        $name = [string](Get-LocalSqlLoopbackWmiRequiredMember $addressValue 'IPAddressName' 'SQL WMI IP address')
        if ($name -cne 'IPAll' -and $name -cnotmatch '^IP(?:[1-9]|[12][0-9]|3[0-2])$') {
            throw "Unexpected SQL WMI IP-address name: $name"
        }
        if ($addresses.Contains($name)) { throw "Duplicate SQL WMI IP-address instance: $name" }
        $addresses[$name] = $addressValue
    }
    if (-not $addresses.Contains('IPAll') -or $addresses.Count -lt 2) {
        throw 'The SQL WMI IP-address inventory does not contain IPAll plus a numbered entry.'
    }

    $propertyValues = @(Get-LocalSqlLoopbackWmiInstances -LowLevelApi $LowLevelApi -Namespace $namespace -ClassName 'ServerNetworkProtocolProperty' -Filter $filter -MaximumCount 256)
    $properties = @{}
    foreach ($propertyValue in $propertyValues) {
        if ([string](Get-LocalSqlLoopbackWmiRequiredMember $propertyValue 'InstanceName' 'SQL WMI property') -cne $script:LocalSqlLoopbackWmiInstanceName -or
            [string](Get-LocalSqlLoopbackWmiRequiredMember $propertyValue 'ProtocolName' 'SQL WMI property') -cne $script:LocalSqlLoopbackWmiProtocolName) {
            throw 'A SQL WMI property has an unexpected protocol identity.'
        }
        $ipAddressName = [string](Get-LocalSqlLoopbackWmiRequiredMember $propertyValue 'IPAddressName' 'SQL WMI property')
        $propertyName = [string](Get-LocalSqlLoopbackWmiRequiredMember $propertyValue 'PropertyName' 'SQL WMI property')
        if ([string]::IsNullOrWhiteSpace($propertyName)) { throw 'A SQL WMI property has an empty property name.' }
        $key = Get-LocalSqlLoopbackWmiPropertyKey $ipAddressName $propertyName
        if ($properties.Contains($key)) { throw "Duplicate SQL WMI property: $ipAddressName/$propertyName" }
        $properties[$key] = $propertyValue
    }

    $protocolEnabledProperty = Get-LocalSqlLoopbackWmiRequiredProperty $properties '' 'Enabled'
    $protocolEnabled = Get-LocalSqlLoopbackWmiNumericalValue $protocolEnabledProperty 'SQL WMI protocol Enabled'
    if ($protocolEnabled -notin @(0,1) -or [bool]$protocolEnabled -ne [bool]$protocolEnabledRaw) {
        throw 'The SQL WMI protocol Enabled representations disagree or are non-Boolean.'
    }
    $listenProperty = Get-LocalSqlLoopbackWmiRequiredProperty $properties '' 'ListenOnAllIPs'
    $listenOnAllIPs = Get-LocalSqlLoopbackWmiNumericalValue $listenProperty 'SQL WMI ListenOnAllIPs'
    if ($listenOnAllIPs -notin @(0,1)) { throw 'SQL WMI ListenOnAllIPs is non-Boolean.' }
    $ipAllDynamicProperty = Get-LocalSqlLoopbackWmiRequiredProperty $properties 'IPAll' 'TcpDynamicPorts'
    $ipAllPortProperty = Get-LocalSqlLoopbackWmiRequiredProperty $properties 'IPAll' 'TcpPort'

    $entries = @()
    foreach ($name in @($addresses.Keys | Where-Object { [string]$_ -cne 'IPAll' } | Sort-Object)) {
        $addressInstance = $addresses[$name]
        $enabledRaw = Get-LocalSqlLoopbackWmiRequiredMember $addressInstance 'Enabled' "SQL WMI address $name"
        if ($enabledRaw -isnot [bool]) { throw "SQL WMI address $name Enabled is not Boolean." }
        $activeProperty = Get-LocalSqlLoopbackWmiRequiredProperty $properties $name 'Active'
        $enabledProperty = Get-LocalSqlLoopbackWmiRequiredProperty $properties $name 'Enabled'
        $addressProperty = Get-LocalSqlLoopbackWmiRequiredProperty $properties $name 'IpAddress'
        $dynamicProperty = Get-LocalSqlLoopbackWmiRequiredProperty $properties $name 'TcpDynamicPorts'
        $portProperty = Get-LocalSqlLoopbackWmiRequiredProperty $properties $name 'TcpPort'
        $active = Get-LocalSqlLoopbackWmiNumericalValue $activeProperty "SQL WMI $name/Active"
        $enabled = Get-LocalSqlLoopbackWmiNumericalValue $enabledProperty "SQL WMI $name/Enabled"
        if ($active -notin @(0,1) -or $enabled -notin @(0,1) -or [bool]$enabled -ne [bool]$enabledRaw) {
            throw "SQL WMI address $name has inconsistent or non-Boolean state."
        }
        $address = Get-LocalSqlLoopbackWmiStringValue $addressProperty "SQL WMI $name/IpAddress"
        if ([string]::IsNullOrWhiteSpace($address)) { throw "SQL WMI address $name is empty." }
        $entries += [pscustomobject]@{
            name=[string]$name
            address=$address
            active=[int]$active
            enabled=[int]$enabled
            tcpDynamicPorts=(Get-LocalSqlLoopbackWmiStringValue $dynamicProperty "SQL WMI $name/TcpDynamicPorts")
            tcpPort=(Get-LocalSqlLoopbackWmiStringValue $portProperty "SQL WMI $name/TcpPort")
        }
    }

    $configuration = [pscustomobject]@{
        protocol=[pscustomobject]@{
            instanceName=$script:LocalSqlLoopbackWmiInstanceName
            instanceId=$script:LocalSqlLoopbackWmiInstanceId
            protocolName=$script:LocalSqlLoopbackWmiProtocolName
            enabled=[int]$protocolEnabled
            listenOnAllIPs=[int]$listenOnAllIPs
            ipAllDynamicPorts=(Get-LocalSqlLoopbackWmiStringValue $ipAllDynamicProperty 'SQL WMI IPAll/TcpDynamicPorts')
            ipAllTcpPort=(Get-LocalSqlLoopbackWmiStringValue $ipAllPortProperty 'SQL WMI IPAll/TcpPort')
        }
        ipEntries=@($entries)
    }
    return [pscustomobject]@{
        protocolInstance=$protocolInstance
        addresses=$addresses
        properties=$properties
        configuration=$configuration
    }
}

function Assert-LocalSqlLoopbackWmiMethodSucceeded {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Result,[Parameter(Mandatory)][string]$Context)

    $property = $Result.PSObject.Properties['ReturnValue']
    if ($null -eq $property -or $null -eq $property.Value) {
        throw "$Context did not return a WMI ReturnValue."
    }
    $returnValue = [uint32]$property.Value
    if ($returnValue -ne 0) { throw "$Context failed with WMI ReturnValue $returnValue." }
}

function Invoke-LocalSqlLoopbackWmiMethod {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][Collections.IDictionary]$LowLevelApi,
        [Parameter(Mandatory)][object]$InputObject,
        [Parameter(Mandatory)][string]$MethodName,
        [Collections.IDictionary]$Arguments = @{},
        [Parameter(Mandatory)][string]$Context
    )

    $result = & $LowLevelApi.InvokeInstanceMethod $InputObject $MethodName $Arguments
    Assert-LocalSqlLoopbackWmiMethodSucceeded -Result $result -Context $Context
}

function New-LocalSqlLoopbackWmiProvider {
    [CmdletBinding()]
    param([Collections.IDictionary]$LowLevelApi)

    if ($null -eq $LowLevelApi) { $LowLevelApi = New-LocalSqlLoopbackCimLowLevelApi }
    Assert-LocalSqlLoopbackWmiLowLevelApi -LowLevelApi $LowLevelApi
    $capturedApi = $LowLevelApi

    $readConfiguration = {
        $inventory = Get-LocalSqlLoopbackWmiInventory -LowLevelApi $capturedApi
        return $inventory.configuration
    }.GetNewClosure()

    $readObservation = {
        $configuration = & $readConfiguration
        $services = @(Get-LocalSqlLoopbackWmiInstances -LowLevelApi $capturedApi -Namespace 'root/cimv2' -ClassName 'Win32_Service' -Filter "Name='MSSQLSERVER'" -MaximumCount 2)
        if ($services.Count -ne 1) { throw 'The exact MSSQLSERVER service instance was not resolved uniquely.' }
        $service = $services[0]
        if ([string](Get-LocalSqlLoopbackWmiRequiredMember $service 'Name' 'MSSQLSERVER service') -cne 'MSSQLSERVER') {
            throw 'The resolved SQL service identity is not MSSQLSERVER.'
        }
        $listeners = @(& $capturedApi.ReadTcpListeners ([uint16]1433) 2)
        if ($listeners.Count -gt 2) { throw 'The bounded TCP/1433 listener read returned more than two rows.' }
        $normalizedListeners = @($listeners | ForEach-Object {
            [pscustomobject]@{
                localAddress=[string](Get-LocalSqlLoopbackWmiRequiredMember $_ 'LocalAddress' 'TCP listener')
                localPort=[uint16](Get-LocalSqlLoopbackWmiRequiredMember $_ 'LocalPort' 'TCP listener')
                owningProcess=[uint32](Get-LocalSqlLoopbackWmiRequiredMember $_ 'OwningProcess' 'TCP listener')
            }
        })
        return [pscustomobject]@{
            sqlService=[pscustomobject]@{
                name='MSSQLSERVER'
                state=[string](Get-LocalSqlLoopbackWmiRequiredMember $service 'State' 'MSSQLSERVER service')
                startMode=[string](Get-LocalSqlLoopbackWmiRequiredMember $service 'StartMode' 'MSSQLSERVER service')
                processId=[uint32](Get-LocalSqlLoopbackWmiRequiredMember $service 'ProcessId' 'MSSQLSERVER service')
            }
            protocol=$configuration.protocol
            ipEntries=@($configuration.ipEntries)
            listeners=$normalizedListeners
        }
    }.GetNewClosure()

    $setProtocolEnabled = {
        param([int]$Enabled)
        if ($Enabled -notin @(0,1)) { throw 'SetProtocolEnabled accepts only zero or one.' }
        $inventory = Get-LocalSqlLoopbackWmiInventory -LowLevelApi $capturedApi
        if ([int]$inventory.configuration.protocol.enabled -eq $Enabled) { return }
        $method = $(if ($Enabled -eq 1) { 'SetEnable' } else { 'SetDisable' })
        Invoke-LocalSqlLoopbackWmiMethod -LowLevelApi $capturedApi -InputObject $inventory.protocolInstance -MethodName $method -Arguments @{} -Context "ServerNetworkProtocol.$method"
    }.GetNewClosure()

    $setIpEntry = {
        param([string]$Name,[string]$Address,[int]$Active,[int]$Enabled,[string]$Dynamic,[string]$Port)
        if ($Name -cnotmatch '^IP(?:[1-9]|[12][0-9]|3[0-2])$' -or [string]::IsNullOrWhiteSpace($Address) -or
            $Active -notin @(0,1) -or $Enabled -notin @(0,1)) {
            throw 'SetIpEntry received an invalid bounded entry identity or Boolean value.'
        }
        $inventory = Get-LocalSqlLoopbackWmiInventory -LowLevelApi $capturedApi
        $current = @($inventory.configuration.ipEntries | Where-Object { [string]$_.name -ceq $Name })
        if ($current.Count -ne 1 -or [string]$current[0].address -cne $Address -or [int]$current[0].active -ne $Active) {
            throw "SetIpEntry refused identity drift for $Name."
        }
        $addressInstance = $inventory.addresses[$Name]
        $dynamicProperty = Get-LocalSqlLoopbackWmiRequiredProperty $inventory.properties $Name 'TcpDynamicPorts'
        $portProperty = Get-LocalSqlLoopbackWmiRequiredProperty $inventory.properties $Name 'TcpPort'
        if ($Enabled -eq 0 -and [int]$current[0].enabled -ne 0) {
            Invoke-LocalSqlLoopbackWmiMethod $capturedApi $addressInstance 'SetDisable' @{} "ServerNetworkProtocolIPAddress[$Name].SetDisable"
        }
        if ([string]$current[0].tcpDynamicPorts -cne $Dynamic) {
            Invoke-LocalSqlLoopbackWmiMethod $capturedApi $dynamicProperty 'SetStringValue' @{StrValue=[string]$Dynamic} "ServerNetworkProtocolProperty[$Name/TcpDynamicPorts].SetStringValue"
        }
        if ([string]$current[0].tcpPort -cne $Port) {
            Invoke-LocalSqlLoopbackWmiMethod $capturedApi $portProperty 'SetStringValue' @{StrValue=[string]$Port} "ServerNetworkProtocolProperty[$Name/TcpPort].SetStringValue"
        }
        if ($Enabled -eq 1 -and [int]$current[0].enabled -ne 1) {
            Invoke-LocalSqlLoopbackWmiMethod $capturedApi $addressInstance 'SetEnable' @{} "ServerNetworkProtocolIPAddress[$Name].SetEnable"
        }
    }.GetNewClosure()

    $setListenOnAllIPs = {
        param([int]$Enabled)
        if ($Enabled -notin @(0,1)) { throw 'SetListenOnAllIPs accepts only zero or one.' }
        $inventory = Get-LocalSqlLoopbackWmiInventory -LowLevelApi $capturedApi
        if ([int]$inventory.configuration.protocol.listenOnAllIPs -eq $Enabled) { return }
        $property = Get-LocalSqlLoopbackWmiRequiredProperty $inventory.properties '' 'ListenOnAllIPs'
        Invoke-LocalSqlLoopbackWmiMethod $capturedApi $property 'SetNumericalValue' @{NumValue=[uint32]$Enabled} 'ServerNetworkProtocolProperty[ListenOnAllIPs].SetNumericalValue'
    }.GetNewClosure()

    $setIpAll = {
        param([string]$Dynamic,[string]$Port)
        $inventory = Get-LocalSqlLoopbackWmiInventory -LowLevelApi $capturedApi
        if ([string]$inventory.configuration.protocol.ipAllDynamicPorts -cne $Dynamic) {
            $property = Get-LocalSqlLoopbackWmiRequiredProperty $inventory.properties 'IPAll' 'TcpDynamicPorts'
            Invoke-LocalSqlLoopbackWmiMethod $capturedApi $property 'SetStringValue' @{StrValue=[string]$Dynamic} 'ServerNetworkProtocolProperty[IPAll/TcpDynamicPorts].SetStringValue'
        }
        if ([string]$inventory.configuration.protocol.ipAllTcpPort -cne $Port) {
            $property = Get-LocalSqlLoopbackWmiRequiredProperty $inventory.properties 'IPAll' 'TcpPort'
            Invoke-LocalSqlLoopbackWmiMethod $capturedApi $property 'SetStringValue' @{StrValue=[string]$Port} 'ServerNetworkProtocolProperty[IPAll/TcpPort].SetStringValue'
        }
    }.GetNewClosure()

    return @{
        ReadObservation=$readObservation
        ReadConfiguration=$readConfiguration
        SetProtocolEnabled=$setProtocolEnabled
        SetIpEntry=$setIpEntry
        SetListenOnAllIPs=$setListenOnAllIPs
        SetIpAll=$setIpAll
    }
}