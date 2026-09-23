$ErrorActionPreference = 'Stop'
$script:queryCalls = 0
. (Join-Path (Split-Path -Path $PSScriptRoot -Parent) 'Get-LocalSqlHostRelayReconciliation.ps1')
if ($script:queryCalls -ne 0) { throw 'Loading the reconciler performed a query' }

function Assert-Equal($Expected,$Actual,[string]$Reason) { if ($Expected -cne $Actual) { throw "$Reason expected=[$Expected] actual=[$Actual]" } }
function Assert-Contains([string]$Expected,$Actual,[string]$Reason) { if ($Expected -cnotin @($Actual)) { throw "$Reason missing=[$Expected]" } }

function New-Firewall([string]$HostAddress='172.19.208.1',[string]$GuestAddress='172.19.211.17') {
    [pscustomobject]@{name='CodingAgent.LocalSqlRelay.DefaultSwitch.1433';displayName='Coding Agent local SQL relay (Default Switch TCP 1433)';group='Coding Agent Local Runtime';enabled='True';direction='Inbound';action='Allow';profile='Any';interfaceAlias='vEthernet (Default Switch)';protocol='TCP';localAddress=$HostAddress;remoteAddress=$GuestAddress;localPort='1433';remotePort='Any';program='Any';service='Any'}
}
function New-Proxy([string]$Connect='127.0.0.1') { [pscustomobject]@{type='v4tov4';listenAddress='172.19.208.1';listenPort=1433;connectAddress=$Connect;connectPort=1433;protocol='tcp'} }
function New-Fixture {
    [ordered]@{
        ExpectedHostAddress='172.19.208.1';ExpectedGuestAddress='172.19.211.17'
        SwitchAddress=[pscustomobject]@{interfaceAlias='vEthernet (Default Switch)';address='172.19.208.1';prefixLength=20;addressState='Preferred'}
        SqlService=[pscustomobject]@{name='MSSQLSERVER';state='Running';startMode='Auto';processId=[uint32]5948}
        IpHelperService=[pscustomobject]@{name='iphlpsvc';state='Running';startMode='Auto';processId=[uint32]4488}
        Listeners=@([pscustomobject]@{localAddress='127.0.0.1';localPort=1433;owningProcess=[uint32]5948})
        PortProxyRules=@();FirewallRules=@()
    }
}

$cases=@('absent-ready','exact','sql-missing','sql-owner','wildcard','unreviewed-listener','iphelper-stopped','host-drift','guest-outside','guest-host','proxy-drift','firewall-drift','partial-proxy','partial-firewall','relay-without-proxy','exact-proxy-listener-missing','listener-bound','public-input')
$results=@()
foreach($name in $cases) {
    try {
        $f=New-Fixture
        switch($name) {
            'exact' {$f.PortProxyRules=@(New-Proxy);$f.FirewallRules=@(New-Firewall);$f.Listeners+=@([pscustomobject]@{localAddress='172.19.208.1';localPort=1433;owningProcess=[uint32]4})}
            'sql-missing' {$f.Listeners=@()}
            'sql-owner' {$f.Listeners[0].owningProcess=[uint32]99}
            'wildcard' {$f.Listeners+=@([pscustomobject]@{localAddress='0.0.0.0';localPort=1433;owningProcess=[uint32]5948})}
            'unreviewed-listener' {$f.Listeners+=@([pscustomobject]@{localAddress='192.168.0.21';localPort=1433;owningProcess=[uint32]5948})}
            'iphelper-stopped' {$f.IpHelperService.state='Stopped'}
            'host-drift' {$f.SwitchAddress.address='172.19.208.2'}
            'guest-outside' {$f.ExpectedGuestAddress='192.168.0.10'}
            'guest-host' {$f.ExpectedGuestAddress='172.19.208.1'}
            'proxy-drift' {$f.PortProxyRules=@(New-Proxy '192.168.0.21')}
            'firewall-drift' {$f.FirewallRules=@(New-Firewall);$f.FirewallRules[0].remoteAddress='172.19.208.0/20'}
            'partial-proxy' {$f.PortProxyRules=@(New-Proxy)}
            'partial-firewall' {$f.FirewallRules=@(New-Firewall)}
            'relay-without-proxy' {$f.Listeners+=@([pscustomobject]@{localAddress='172.19.208.1';localPort=1433;owningProcess=[uint32]4})}
            'exact-proxy-listener-missing' {$f.PortProxyRules=@(New-Proxy);$f.FirewallRules=@(New-Firewall)}
            'listener-bound' {for($i=0;$i-lt8;$i++){$f.Listeners+=@([pscustomobject]@{localAddress="192.168.0.$i";localPort=1433;owningProcess=[uint32]5948})}}
            'public-input' {$f.ExpectedHostAddress='203.0.113.1'}
        }
        $r=Resolve-LocalSqlHostRelayObservation @f
        Assert-Equal 'none' $r.mutation 'must stay read-only'
        Assert-Equal 'none' $r.sqlQuery 'must not query SQL'
        Assert-Equal 'none' $r.certificateOrStoreAccess 'must not access certificate state'
        Assert-Equal $false $r.fallbackAttempted 'must not fall back'
        switch($name) {
            'absent-ready' {Assert-Equal 'absent' $r.state 'absent state';Assert-Equal $true $r.readyForSeparatelyApprovedApply 'ready plan';Assert-Contains 'create-exact-firewall-rule' $r.applySteps 'firewall first'}
            'exact' {Assert-Equal 'exact' $r.state 'exact state';Assert-Equal $true $r.alreadyConverged 'converged'}
            'sql-missing' {Assert-Contains 'sql-loopback-listener-missing-or-ambiguous' $r.blockers 'SQL loopback required'}
            'sql-owner' {Assert-Contains 'sql-loopback-listener-owner-mismatch' $r.blockers 'SQL owner required'}
            'wildcard' {Assert-Contains 'wildcard-sql-port-listener-present' $r.blockers 'wildcard rejected'}
            'unreviewed-listener' {Assert-Contains 'unreviewed-sql-port-listener-present' $r.blockers 'other listener rejected'}
            'iphelper-stopped' {Assert-Contains 'ip-helper-service-not-running-auto' $r.blockers 'IP Helper required'}
            'host-drift' {Assert-Equal 'read-only-reconciliation-failed-stopped-no-fallback' $r.status 'host drift stops'}
            'guest-outside' {Assert-Equal 'read-only-reconciliation-failed-stopped-no-fallback' $r.status 'guest prefix stops'}
            'guest-host' {Assert-Equal 'read-only-reconciliation-failed-stopped-no-fallback' $r.status 'host collision stops'}
            'proxy-drift' {Assert-Equal 'drifted' $r.state 'proxy drift';Assert-Contains 'portproxy-rule-drift' $r.blockers 'proxy drift blocker'}
            'firewall-drift' {Assert-Equal 'drifted' $r.state 'firewall drift';Assert-Contains 'firewall-rule-drift' $r.blockers 'firewall drift blocker'}
            'partial-proxy' {Assert-Equal 'partial' $r.state 'partial proxy';Assert-Contains 'partial-host-relay-state' $r.blockers 'partial stops'}
            'partial-firewall' {Assert-Equal 'partial' $r.state 'partial firewall'}
            'relay-without-proxy' {Assert-Contains 'relay-listener-without-exact-portproxy' $r.blockers 'unowned relay listener'}
            'exact-proxy-listener-missing' {Assert-Contains 'exact-portproxy-listener-missing' $r.blockers 'missing listener'}
            'listener-bound' {Assert-Equal 'read-only-reconciliation-failed-stopped-no-fallback' $r.status 'listener bound'}
            'public-input' {Assert-Equal 'read-only-reconciliation-failed-stopped-no-fallback' $r.status 'public input rejected'}
        }
        $results+=@{name=$name;passed=$true}
    } catch {$results+=@{name=$name;passed=$false;error=$_.Exception.Message}}
}

try {
    $sample="Listen on ipv4:             Connect to ipv4:`n`nAddress         Port        Address         Port`n--------------- ----------  --------------- ----------`n172.19.208.1   1433        127.0.0.1       1433`n"
    $parsed=@(ConvertFrom-LocalSqlPortProxyShow $sample)
    Assert-Equal 1 $parsed.Count 'portproxy parser count';Assert-Equal '127.0.0.1' $parsed[0].connectAddress 'portproxy backend'
    $results+=@{name='portproxy-parser';passed=$true}
} catch {$results+=@{name='portproxy-parser';passed=$false;error=$_.Exception.Message}}

$script:wrapperCase='';$script:apiCreated=0;$script:apiCalls=[ordered]@{policy=0;switch=0;service=0;listeners=0;proxy=0;firewall=0}
function New-LocalSqlHostRelayObservationApi {
    $script:apiCreated++
    return @{
        ReadPolicy={param([string]$Path);$script:apiCalls.policy++;[pscustomobject]@{path=$Path;sha256=$(if($script:wrapperCase-eq'policy-hash'){'0'*64}else{$script:LocalSqlHostRelayPolicySha256})}}
        GetSwitchAddresses={$script:apiCalls.switch++;@([pscustomobject]@{interfaceAlias='vEthernet (Default Switch)';address='172.19.208.1';prefixLength=20;addressState='Preferred'})}
        GetService={param([string]$Name);$script:apiCalls.service++;if($Name-eq'MSSQLSERVER'){@([pscustomobject]@{name='MSSQLSERVER';state='Running';startMode='Auto';processId=[uint32]5948})}else{@([pscustomobject]@{name='iphlpsvc';state='Running';startMode='Auto';processId=[uint32]4488})}}
        GetListeners={$script:apiCalls.listeners++;@([pscustomobject]@{localAddress='127.0.0.1';localPort=1433;owningProcess=[uint32]5948})}
        GetPortProxyRules={$script:apiCalls.proxy++;@()}
        GetFirewallRules={$script:apiCalls.firewall++;@()}
    }
}
foreach($name in @('wrapper-absent','wrapper-policy-hash','wrapper-public-input')) {
    try {
        $script:wrapperCase=$(if($name-eq'wrapper-policy-hash'){'policy-hash'}else{'normal'})
        $script:apiCreated=0;foreach($key in @($script:apiCalls.Keys)){$script:apiCalls[$key]=0}
        $hostAddress=$(if($name-eq'wrapper-public-input'){'203.0.113.1'}else{'172.19.208.1'})
        $r=Invoke-LocalSqlHostRelayReconciliation -ExpectedHostAddress $hostAddress -ExpectedGuestAddress '172.19.211.17' -PolicyPath 'mock-policy.json'
        Assert-Equal 'none' $r.mutation 'wrapper remains read-only';Assert-Equal $false $r.fallbackAttempted 'wrapper no fallback'
        if($name-eq'wrapper-absent'){
            Assert-Equal 'read-only-reconciliation-complete' $r.status 'wrapper complete';Assert-Equal 'absent' $r.state 'wrapper absent';Assert-Equal $true $r.readyForSeparatelyApprovedApply 'wrapper ready'
            Assert-Equal 1 $script:apiCalls.policy 'one policy read';Assert-Equal 2 $script:apiCalls.service 'two exact service reads';Assert-Equal 1 $script:apiCalls.firewall 'one firewall observation'
        }elseif($name-eq'wrapper-policy-hash'){
            Assert-Equal 'read-only-reconciliation-failed-stopped-no-fallback' $r.status 'policy hash stops';Assert-Equal 'policy-hash-mismatch' $r.error 'policy hash reason'
            Assert-Equal 1 $script:apiCalls.policy 'one policy read';Assert-Equal 0 $script:apiCalls.switch 'no network query after policy mismatch';Assert-Equal 0 $script:apiCalls.service 'no service query after policy mismatch'
        }else{
            Assert-Equal 'read-only-reconciliation-failed-stopped-no-fallback' $r.status 'public input stops';Assert-Equal 0 $script:apiCreated 'invalid input rejected before API creation'
        }
        $results+=@{name=$name;passed=$true}
    }catch{$results+=@{name=$name;passed=$false;error=$_.Exception.Message}}
}

$failed=@($results|Where-Object{-not $_.passed}).Count
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
[Console]::WriteLine(([ordered]@{mode='offline-observation-core-only';tests=$results.Count;failed=$failed;results=$results;liveQueries=0;mutations=0;outputDirectoriesCreated=0}|ConvertTo-Json -Depth 6 -Compress))
if($failed-ne0){exit 1};exit 0
