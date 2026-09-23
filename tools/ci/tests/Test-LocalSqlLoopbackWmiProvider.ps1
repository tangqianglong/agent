#Requires -Version 7.0

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\New-LocalSqlLoopbackWmiProvider.ps1')
. (Join-Path $PSScriptRoot '..\Get-LocalSqlLoopbackConfigurationPlan.ps1')
. (Join-Path $PSScriptRoot '..\Invoke-LocalSqlLoopbackConfigurationApply.ps1')
. (Join-Path $PSScriptRoot '..\Invoke-LocalSqlLoopbackSnapshotRollback.ps1')

$results = @()
function Assert-Equal($Expected,$Actual,[string]$Message){if($Expected-ne$Actual){throw "$Message expected=[$Expected] actual=[$Actual]"}}
function Assert-True([bool]$Value,[string]$Message){if(-not$Value){throw $Message}}
function Assert-Sequence($Expected,$Actual,[string]$Message){$e=@($Expected)-join "`n";$a=@($Actual)-join "`n";if($e-cne$a){throw "$Message expected=[$(@($Expected)-join ',')] actual=[$(@($Actual)-join ',')]"}}
function Assert-Members($Value,[string[]]$Expected,[string]$Message){$a=@($Value.PSObject.Properties.Name|Sort-Object)-join "`n";$e=@($Expected|Sort-Object)-join "`n";if($a-cne$e){throw "$Message expected=[$($Expected-join ',')] actual=[$($Value.PSObject.Properties.Name-join ',')]"}}
function Assert-Throws([scriptblock]$Action,[string]$Pattern,[string]$Message){try{&$Action;throw "$Message did not throw"}catch{if($_.Exception.Message-cnotmatch$Pattern){throw "$Message wrong error: $($_.Exception.Message)"}}}
function Add-Case([string]$Name,[scriptblock]$Action){try{&$Action;$script:results+=@{name=$Name;passed=$true}}catch{$script:results+=@{name=$Name;passed=$false;error=$_.Exception.Message}}}
function Copy-Value($Value){return ($Value|ConvertTo-Json -Depth 30|ConvertFrom-Json -Depth 30)}

function New-NumericProperty([string]$IpName,[string]$Name,[uint32]$Value){
    return [pscustomobject]@{Kind='property';InstanceName='MSSQLSERVER';ProtocolName='Tcp';IPAddressName=$IpName;PropertyName=$Name;PropertyNumVal=$Value;PropertyStrVal=$null;PropertyType=0;PropertyValType=4}
}
function New-StringProperty([string]$IpName,[string]$Name,[string]$Value){
    return [pscustomobject]@{Kind='property';InstanceName='MSSQLSERVER';ProtocolName='Tcp';IPAddressName=$IpName;PropertyName=$Name;PropertyNumVal=[uint32]0;PropertyStrVal=$Value;PropertyType=1;PropertyValType=1}
}
function Get-FakeProperty([string]$IpName,[string]$Name){
    return @($script:wmiState.properties|Where-Object{[string]$_.IPAddressName-ceq$IpName-and[string]$_.PropertyName-ceq$Name})[0]
}
function New-FakeState {
    $addresses=@(
        [pscustomobject]@{Kind='address';InstanceName='MSSQLSERVER';ProtocolName='Tcp';IPAddressName='IP1';Enabled=$true},
        [pscustomobject]@{Kind='address';InstanceName='MSSQLSERVER';ProtocolName='Tcp';IPAddressName='IP2';Enabled=$true},
        [pscustomobject]@{Kind='address';InstanceName='MSSQLSERVER';ProtocolName='Tcp';IPAddressName='IP3';Enabled=$true},
        [pscustomobject]@{Kind='address';InstanceName='MSSQLSERVER';ProtocolName='Tcp';IPAddressName='IP4';Enabled=$true},
        [pscustomobject]@{Kind='address';InstanceName='MSSQLSERVER';ProtocolName='Tcp';IPAddressName='IP5';Enabled=$false},
        [pscustomobject]@{Kind='address';InstanceName='MSSQLSERVER';ProtocolName='Tcp';IPAddressName='IPAll';Enabled=$null}
    )
    $definitions=@(
        @('IP1','fe80::1',1,1,'','1433'),
        @('IP2','26.26.26.1',1,1,'','1433'),
        @('IP3','192.168.0.21',1,1,'','1433'),
        @('IP4','::1',1,1,'','1433'),
        @('IP5','127.0.0.1',1,0,'0','')
    )
    $properties=@(
        (New-NumericProperty '' 'Enabled' 0),
        (New-NumericProperty '' 'ListenOnAllIPs' 1),
        (New-NumericProperty '' 'KeepAlive' 30000),
        (New-StringProperty 'IPAll' 'TcpDynamicPorts' ''),
        (New-StringProperty 'IPAll' 'TcpPort' '1433')
    )
    foreach($definition in $definitions){
        $name=[string]$definition[0]
        $properties+=@(
            (New-NumericProperty $name 'Active' ([uint32]$definition[2])),
            (New-NumericProperty $name 'Enabled' ([uint32]$definition[3])),
            (New-StringProperty $name 'IpAddress' ([string]$definition[1])),
            (New-StringProperty $name 'TcpDynamicPorts' ([string]$definition[4])),
            (New-StringProperty $name 'TcpPort' ([string]$definition[5]))
        )
    }
    return [pscustomobject]@{
        protocols=@([pscustomobject]@{Kind='protocol';InstanceName='MSSQLSERVER';ProtocolName='Tcp';Enabled=$false})
        addresses=$addresses
        properties=$properties
        services=@([pscustomobject]@{Kind='service';Name='MSSQLSERVER';State='Running';StartMode='Auto';ProcessId=[uint32]4242})
        listeners=@()
    }
}

$script:wmiState=$null
$script:queryCalls=@()
$script:methodCalls=@()
$script:listenerCalls=@()
$script:methodReturnValue=[uint32]0
$script:omitReturnValue=$false
function New-FakeLowLevelApi {
    $script:wmiState=New-FakeState
    $script:queryCalls=@();$script:methodCalls=@();$script:listenerCalls=@()
    $script:methodReturnValue=[uint32]0;$script:omitReturnValue=$false
    return @{
        QueryInstances={param([string]$Namespace,[string]$ClassName,[string]$Filter)
            $script:queryCalls+=@([pscustomobject]@{namespace=$Namespace;className=$ClassName;filter=$Filter})
            switch($ClassName){
                'ServerNetworkProtocol'{return @($script:wmiState.protocols)}
                'ServerNetworkProtocolIPAddress'{return @($script:wmiState.addresses)}
                'ServerNetworkProtocolProperty'{return @($script:wmiState.properties)}
                'Win32_Service'{return @($script:wmiState.services)}
                default{throw "unexpected fake query class: $ClassName"}
            }
        }
        InvokeInstanceMethod={param([object]$InputObject,[string]$MethodName,[Collections.IDictionary]$Arguments)
            $copied=@{};foreach($key in @($Arguments.Keys)){$copied[[string]$key]=$Arguments[$key]}
            $ipName=$(if($null-ne$InputObject.PSObject.Properties['IPAddressName']){[string]$InputObject.IPAddressName}else{''});$propertyName=$(if($null-ne$InputObject.PSObject.Properties['PropertyName']){[string]$InputObject.PropertyName}else{''})
            $script:methodCalls+=@([pscustomobject]@{kind=[string]$InputObject.Kind;ipName=$ipName;propertyName=$propertyName;methodName=$MethodName;arguments=$copied})
            if($script:omitReturnValue){return [pscustomobject]@{}}
            if($script:methodReturnValue-ne0){return [pscustomobject]@{ReturnValue=$script:methodReturnValue}}
            switch([string]$InputObject.Kind){
                'protocol'{
                    if($MethodName-ceq'SetEnable'){$InputObject.Enabled=$true;(Get-FakeProperty '' 'Enabled').PropertyNumVal=[uint32]1}
                    elseif($MethodName-ceq'SetDisable'){$InputObject.Enabled=$false;(Get-FakeProperty '' 'Enabled').PropertyNumVal=[uint32]0}
                    else{throw "unexpected protocol method: $MethodName"}
                }
                'address'{
                    if($InputObject.IPAddressName-ceq'IPAll'){throw 'IPAll cannot receive address enablement methods'}
                    if($MethodName-ceq'SetEnable'){$InputObject.Enabled=$true;(Get-FakeProperty $InputObject.IPAddressName 'Enabled').PropertyNumVal=[uint32]1}
                    elseif($MethodName-ceq'SetDisable'){$InputObject.Enabled=$false;(Get-FakeProperty $InputObject.IPAddressName 'Enabled').PropertyNumVal=[uint32]0}
                    else{throw "unexpected address method: $MethodName"}
                }
                'property'{
                    if($MethodName-ceq'SetStringValue'){
                        Assert-Sequence @('StrValue') @($Arguments.Keys) 'SetStringValue exact argument';$InputObject.PropertyStrVal=[string]$Arguments.StrValue
                    }
                    elseif($MethodName-ceq'SetNumericalValue'){
                        Assert-Sequence @('NumValue') @($Arguments.Keys) 'SetNumericalValue exact argument';$InputObject.PropertyNumVal=[uint32]$Arguments.NumValue
                    }
                    else{throw "unexpected property method: $MethodName"}
                }
                default{throw "unexpected fake method target: $($InputObject.Kind)"}
            }
            return [pscustomobject]@{ReturnValue=[uint32]0}
        }
        ReadTcpListeners={param([uint16]$LocalPort,[int]$Limit)
            $script:listenerCalls+=@([pscustomobject]@{localPort=$LocalPort;limit=$Limit})
            return @($script:wmiState.listeners)
        }
    }
}

Add-Case 'construction-is-side-effect-free' {
    $low=New-FakeLowLevelApi;$api=New-LocalSqlLoopbackWmiProvider $low
    Assert-Equal 0 $script:queryCalls.Count 'constructor query count';Assert-Equal 0 $script:methodCalls.Count 'constructor mutation count';Assert-Equal 0 $script:listenerCalls.Count 'constructor listener count'
    Assert-Sequence @('ReadConfiguration','ReadObservation','SetIpAll','SetIpEntry','SetListenOnAllIPs','SetProtocolEnabled') @($api.Keys|Sort-Object) 'provider API'
}

Add-Case 'read-configuration-normalizes-exact-contract' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);$c=&$api.ReadConfiguration
    Assert-Members $c @('protocol','ipEntries') 'configuration members'
    Assert-Members $c.protocol @('instanceName','instanceId','protocolName','enabled','listenOnAllIPs','ipAllDynamicPorts','ipAllTcpPort') 'protocol members'
    Assert-Equal 'MSSQL16.MSSQLSERVER' $c.protocol.instanceId 'instance id';Assert-Equal 0 $c.protocol.enabled 'protocol enabled';Assert-Equal 1 $c.protocol.listenOnAllIPs 'listen all'
    Assert-Equal 5 @($c.ipEntries).Count 'entry count';Assert-Equal '127.0.0.1' @($c.ipEntries|Where-Object name -eq IP5)[0].address 'loopback address'
}

Add-Case 'read-observation-normalizes-service-and-listeners' {
    $low=New-FakeLowLevelApi;$script:wmiState.listeners=@([pscustomobject]@{LocalAddress='127.0.0.1';LocalPort=[uint16]1433;OwningProcess=[uint32]4242})
    $api=New-LocalSqlLoopbackWmiProvider $low;$o=&$api.ReadObservation
    Assert-Members $o @('sqlService','protocol','ipEntries','listeners') 'observation members';Assert-Equal 'Running' $o.sqlService.state 'service state';Assert-Equal 4242 $o.sqlService.processId 'service pid'
    Assert-Equal 1 @($o.listeners).Count 'listener count';Assert-Equal '127.0.0.1' $o.listeners[0].localAddress 'listener address';Assert-Equal 1433 $script:listenerCalls[0].localPort 'listener requested port';Assert-Equal 2 $script:listenerCalls[0].limit 'listener bound'
}

Add-Case 'query-contract-is-exact-and-bounded' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);$null=&$api.ReadObservation
    Assert-Sequence @('ServerNetworkProtocol','ServerNetworkProtocolIPAddress','ServerNetworkProtocolProperty','Win32_Service') @($script:queryCalls.className) 'query class sequence'
    foreach($call in @($script:queryCalls|Where-Object className -ne 'Win32_Service')){Assert-Equal 'root/Microsoft/SqlServer/ComputerManagement16' $call.namespace 'SQL WMI namespace';Assert-Equal "InstanceName='MSSQLSERVER' AND ProtocolName='Tcp'" $call.filter 'SQL WMI filter'}
    $serviceCall=@($script:queryCalls|Where-Object className -eq 'Win32_Service')[0];Assert-Equal 'root/cimv2' $serviceCall.namespace 'service namespace';Assert-Equal "Name='MSSQLSERVER'" $serviceCall.filter 'service filter'
}

Add-Case 'protocol-enable-uses-exact-method-and-no-arguments' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);&$api.SetProtocolEnabled 1
    Assert-Equal 1 $script:methodCalls.Count 'protocol method count';Assert-Equal 'protocol' $script:methodCalls[0].kind 'protocol target';Assert-Equal 'SetEnable' $script:methodCalls[0].methodName 'protocol method';Assert-Equal 0 $script:methodCalls[0].arguments.Count 'protocol argument count'
    Assert-Equal $true $script:wmiState.protocols[0].Enabled 'protocol fake state'
    &$api.SetProtocolEnabled 1;Assert-Equal 1 $script:methodCalls.Count 'protocol no-op method count'
}

Add-Case 'non-loopback-entry-disables-before-clearing-port' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);&$api.SetIpEntry 'IP1' 'fe80::1' 1 0 '' ''
    Assert-Sequence @('SetDisable','SetStringValue') @($script:methodCalls.methodName) 'non-loopback method sequence';Assert-Equal 'IP1' $script:methodCalls[0].ipName 'disable IP identity';Assert-Equal 'TcpPort' $script:methodCalls[1].propertyName 'clear static port property';Assert-Equal '' $script:methodCalls[1].arguments.StrValue 'clear port argument'
}

Add-Case 'loopback-entry-writes-ports-before-enable' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);&$api.SetIpEntry 'IP5' '127.0.0.1' 1 1 '' '1433'
    Assert-Sequence @('SetStringValue','SetStringValue','SetEnable') @($script:methodCalls.methodName) 'loopback method sequence';Assert-Sequence @('TcpDynamicPorts','TcpPort','') @($script:methodCalls.propertyName) 'loopback target sequence';Assert-Equal '1433' $script:methodCalls[1].arguments.StrValue 'loopback static port'
}

Add-Case 'listen-on-all-ips-uses-numerical-value-contract' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);&$api.SetListenOnAllIPs 0
    Assert-Equal 1 $script:methodCalls.Count 'listen method count';Assert-Equal 'SetNumericalValue' $script:methodCalls[0].methodName 'listen method';Assert-Equal 'ListenOnAllIPs' $script:methodCalls[0].propertyName 'listen property';Assert-Equal 0 $script:methodCalls[0].arguments.NumValue 'listen argument'
}

Add-Case 'ipall-uses-string-value-contract' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);&$api.SetIpAll '7' ''
    Assert-Sequence @('SetStringValue','SetStringValue') @($script:methodCalls.methodName) 'IPAll methods';Assert-Sequence @('TcpDynamicPorts','TcpPort') @($script:methodCalls.propertyName) 'IPAll properties';Assert-Equal '7' $script:methodCalls[0].arguments.StrValue 'IPAll dynamic argument';Assert-Equal '' $script:methodCalls[1].arguments.StrValue 'IPAll port argument'
}

Add-Case 'apply-executor-is-provider-compatible' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);$o=&$api.ReadObservation
    $plan=Resolve-LocalSqlLoopbackConfigurationPlan -PolicySha256 $script:LocalSqlLoopbackPolicySha256 -SqlService $o.sqlService -Protocol $o.protocol -IpEntries $o.ipEntries -Listeners $o.listeners
    Assert-Equal 'change-plan-ready' $plan.state 'provider ready plan'
    $digest=Get-LocalSqlLoopbackSnapshotDigest $plan.preChangeSnapshot
    $r=Invoke-LocalSqlLoopbackConfigurationApply -Plan $plan -ExpectedSnapshotSha256 $digest -PolicySha256 $script:LocalSqlLoopbackPolicySha256 -Api $api
    Assert-Equal 'apply-complete-stopped-before-restart' $r.status 'provider apply status';Assert-Equal 8 $r.mutationsCompleted 'provider high-level apply steps';Assert-Equal $true $r.restartRequired 'provider apply restart relevance';Assert-Equal 14 $script:methodCalls.Count 'provider low-level WMI method count'
    $c=&$api.ReadConfiguration;Assert-Equal 1 $c.protocol.enabled 'applied protocol';Assert-Equal 0 $c.protocol.listenOnAllIPs 'applied listen all';Assert-Equal '' $c.protocol.ipAllTcpPort 'applied IPAll port'
    foreach($entry in $c.ipEntries){if($entry.address-ceq'127.0.0.1'){Assert-Equal 1 $entry.enabled 'loopback enabled';Assert-Equal '1433' $entry.tcpPort 'loopback port'}else{Assert-Equal 0 $entry.enabled 'non-loopback disabled';Assert-Equal '' $entry.tcpPort 'non-loopback port cleared'}}
}

Add-Case 'rollback-executor-is-provider-compatible' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);$o=&$api.ReadObservation
    $plan=Resolve-LocalSqlLoopbackConfigurationPlan -PolicySha256 $script:LocalSqlLoopbackPolicySha256 -SqlService $o.sqlService -Protocol $o.protocol -IpEntries $o.ipEntries -Listeners $o.listeners
    $digest=Get-LocalSqlLoopbackSnapshotDigest $plan.preChangeSnapshot
    $apply=Invoke-LocalSqlLoopbackConfigurationApply $plan $digest $script:LocalSqlLoopbackPolicySha256 $api
    Assert-Equal 'apply-complete-stopped-before-restart' $apply.status 'rollback fixture apply'
    $rollback=Invoke-LocalSqlLoopbackSnapshotRollback -Snapshot $plan.preChangeSnapshot -ExpectedSnapshotSha256 $digest -PolicySha256 $script:LocalSqlLoopbackPolicySha256 -Api $api
    Assert-Equal 'rollback-complete-stopped-before-restart' $rollback.status 'provider rollback status';Assert-Equal $true $rollback.restartRequired 'provider rollback restart relevance'
    $c=&$api.ReadConfiguration;Assert-Equal 0 $c.protocol.enabled 'rolled back protocol';Assert-Equal 1 $c.protocol.listenOnAllIPs 'rolled back listen all';Assert-Equal '1433' $c.protocol.ipAllTcpPort 'rolled back IPAll port';Assert-Equal (Get-LocalSqlLoopbackRollbackSnapshotDigest $plan.preChangeSnapshot) (Get-LocalSqlLoopbackRollbackSnapshotDigest ([ordered]@{schema='coding-agent-local-sql-loopback-snapshot/v1';instanceName=$c.protocol.instanceName;instanceId=$c.protocol.instanceId;protocolName=$c.protocol.protocolName;enabled=$c.protocol.enabled;listenOnAllIPs=$c.protocol.listenOnAllIPs;ipAll=[ordered]@{tcpDynamicPorts=$c.protocol.ipAllDynamicPorts;tcpPort=$c.protocol.ipAllTcpPort};entries=$c.ipEntries})) 'rollback digest'
}

Add-Case 'missing-low-level-method-fails-before-query' {
    $low=New-FakeLowLevelApi;$low.Remove('InvokeInstanceMethod');Assert-Throws {New-LocalSqlLoopbackWmiProvider $low} 'missing.*InvokeInstanceMethod' 'missing low-level API';Assert-Equal 0 $script:queryCalls.Count 'missing API query count'
}
Add-Case 'missing-protocol-fails-closed' {$low=New-FakeLowLevelApi;$script:wmiState.protocols=@();$api=New-LocalSqlLoopbackWmiProvider $low;Assert-Throws {&$api.ReadConfiguration} 'not resolved uniquely' 'missing protocol';Assert-Equal 0 $script:methodCalls.Count 'missing protocol mutations'}
Add-Case 'duplicate-protocol-fails-closed' {$low=New-FakeLowLevelApi;$script:wmiState.protocols+=Copy-Value $script:wmiState.protocols[0];$api=New-LocalSqlLoopbackWmiProvider $low;Assert-Throws {&$api.ReadConfiguration} 'not resolved uniquely' 'duplicate protocol'}
Add-Case 'duplicate-ip-address-fails-closed' {$low=New-FakeLowLevelApi;$script:wmiState.addresses+=Copy-Value $script:wmiState.addresses[0];$api=New-LocalSqlLoopbackWmiProvider $low;Assert-Throws {&$api.ReadConfiguration} 'Duplicate SQL WMI IP-address' 'duplicate address'}
Add-Case 'missing-ipall-fails-closed' {$low=New-FakeLowLevelApi;$script:wmiState.addresses=@($script:wmiState.addresses|Where-Object IPAddressName -ne IPAll);$api=New-LocalSqlLoopbackWmiProvider $low;Assert-Throws {&$api.ReadConfiguration} 'does not contain IPAll' 'missing IPAll'}
Add-Case 'oversized-address-inventory-fails-closed' {$low=New-FakeLowLevelApi;while($script:wmiState.addresses.Count-lt34){$script:wmiState.addresses+=Copy-Value $script:wmiState.addresses[0]};$api=New-LocalSqlLoopbackWmiProvider $low;Assert-Throws {&$api.ReadConfiguration} 'exceeded the bounded result count' 'oversized address inventory'}
Add-Case 'duplicate-property-fails-closed' {$low=New-FakeLowLevelApi;$script:wmiState.properties+=Copy-Value (Get-FakeProperty 'IP1' 'TcpPort');$api=New-LocalSqlLoopbackWmiProvider $low;Assert-Throws {&$api.ReadConfiguration} 'Duplicate SQL WMI property' 'duplicate property'}
Add-Case 'missing-property-fails-closed' {$low=New-FakeLowLevelApi;$script:wmiState.properties=@($script:wmiState.properties|Where-Object{-not($_.IPAddressName-ceq'IP5'-and$_.PropertyName-ceq'IpAddress')});$api=New-LocalSqlLoopbackWmiProvider $low;Assert-Throws {&$api.ReadConfiguration} 'missing IP5/IpAddress' 'missing property'}
Add-Case 'representation-mismatch-fails-closed' {$low=New-FakeLowLevelApi;(Get-FakeProperty 'IP1' 'Enabled').PropertyNumVal=[uint32]0;$api=New-LocalSqlLoopbackWmiProvider $low;Assert-Throws {&$api.ReadConfiguration} 'inconsistent or non-Boolean' 'enabled representation mismatch'}
Add-Case 'property-type-mismatch-fails-closed' {$low=New-FakeLowLevelApi;(Get-FakeProperty 'IP1' 'TcpPort').PropertyValType=4;$api=New-LocalSqlLoopbackWmiProvider $low;Assert-Throws {&$api.ReadConfiguration} 'not a string' 'property type mismatch'}
Add-Case 'service-identity-must-be-unique' {$low=New-FakeLowLevelApi;$script:wmiState.services+=Copy-Value $script:wmiState.services[0];$api=New-LocalSqlLoopbackWmiProvider $low;Assert-Throws {&$api.ReadObservation} 'service instance was not resolved uniquely' 'duplicate service'}
Add-Case 'listener-read-bound-is-enforced' {$low=New-FakeLowLevelApi;$script:wmiState.listeners=@(1..3|ForEach-Object{[pscustomobject]@{LocalAddress='0.0.0.0';LocalPort=[uint16]1433;OwningProcess=[uint32]4242}});$api=New-LocalSqlLoopbackWmiProvider $low;Assert-Throws {&$api.ReadObservation} 'more than two rows' 'listener over-return'}

Add-Case 'entry-identity-drift-stops-before-method' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);Assert-Throws {&$api.SetIpEntry 'IP5' '127.0.0.2' 1 1 '' '1433'} 'refused identity drift' 'entry address drift';Assert-Equal 0 $script:methodCalls.Count 'identity drift method count'
}
Add-Case 'nonzero-wmi-return-stops-without-fallback' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);$script:methodReturnValue=[uint32]5;Assert-Throws {&$api.SetProtocolEnabled 1} 'ReturnValue 5' 'nonzero WMI result';Assert-Equal 1 $script:methodCalls.Count 'nonzero WMI single attempt';Assert-Equal $false $script:wmiState.protocols[0].Enabled 'nonzero WMI no fake mutation'
}
Add-Case 'missing-wmi-return-stops-without-fallback' {
    $api=New-LocalSqlLoopbackWmiProvider (New-FakeLowLevelApi);$script:omitReturnValue=$true;Assert-Throws {&$api.SetProtocolEnabled 1} 'did not return a WMI ReturnValue' 'missing WMI result';Assert-Equal 1 $script:methodCalls.Count 'missing WMI single attempt';Assert-Equal $false $script:wmiState.protocols[0].Enabled 'missing WMI no fake mutation'
}

Add-Case 'source-has-no-forbidden-fallback-or-restart' {
    $source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\New-LocalSqlLoopbackWmiProvider.ps1'))
    foreach($forbidden in @('Set-CimInstance','Get-ItemProperty','Set-ItemProperty','New-ItemProperty','Remove-ItemProperty','Restart-Service','Start-Service','Stop-Service','Invoke-Sqlcmd','sqlcmd.exe','sc.exe','net.exe','X509Store','X509Certificate','\.pfx')){Assert-True ($source-cnotmatch$forbidden) "forbidden provider fallback or side effect: $forbidden"}
    foreach($required in @('ServerNetworkProtocol','ServerNetworkProtocolIPAddress','ServerNetworkProtocolProperty','SetEnable','SetDisable','SetNumericalValue','SetStringValue','ReturnValue')){Assert-True ($source-cmatch[regex]::Escape($required)) "required provider binding missing: $required"}
}

$failed=@($results|Where-Object{-not$_.passed})
[pscustomobject]@{mode='offline-injected-low-level-cim-sql-wmi-provider-only';tests=$results.Count;failed=$failed.Count;results=$results;liveQueries=0;realWmiMutations=0;serviceRestarts=0;registryWrites=0;sqlQueries=0;certificateAccesses=0;outputDirectoriesCreated=0}|ConvertTo-Json -Depth 8 -Compress
if($failed.Count){exit 1}