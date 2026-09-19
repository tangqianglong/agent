# Defines the bounded, read-only probe; loading this file does not query services.
# Invoke only in an explicitly authorized child process. The caller owns the
# elevation check, 45-second process deadline and append-only evidence capture.
# No UAC, persistence, writes, installation or retry/fallback is performed here.
# Resolve only the conventional exact management alias. A renamed interface
# fails closed; do not enumerate other aliases or fall back to another provider.
# The alias alone is not identity: also require the observed Hyper-V MAC, a
# virtual adapter, a positive index, and a nonempty interface GUID.
function Resolve-LocalHyperVManagementAdapter {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][string]$SwitchName,
        [Parameter(Mandatory=$true)][string]$MacAddress,
        [Parameter(Mandatory=$true)][System.Collections.IDictionary]$Observation
    )
    if([string]::IsNullOrWhiteSpace($SwitchName) -or $SwitchName.Length -gt 256 -or $SwitchName -match '[\x00-\x1f\x7f]'){
        throw 'Exact switch name unavailable; no fallback'
    }
    if($MacAddress -notmatch '^[0-9a-fA-F]{12}$'){throw 'Exact management adapter identity unavailable'}
    $alias='vEthernet ('+$SwitchName+')'
    $query=[System.Management.Automation.WildcardPattern]::Escape($alias)
    $nics=@(Get-NetAdapter -Name $query -IncludeHidden -ErrorAction Stop | Select-Object -First 2 -Property Name,InterfaceIndex,MacAddress,InterfaceGuid,Virtual)
    $match=[ordered]@{
        switchName=$SwitchName
        queryInterfaceAlias=$alias
        queryMacAddress=($MacAddress -replace '(..)(?!$)','$1:').ToUpperInvariant()
        provider='Get-NetAdapter'
        matchesObserved=$nics.Count
        countKind=$(if($nics.Count -ge 2){'at-least'}else{'exact'})
        outcome=$(if($nics.Count -eq 0){'not-found'}elseif($nics.Count -eq 1){'unique'}else{'ambiguous'})
        identityValidated=$false
    }
    $Observation.managementAdapterMatches+=@($match)
    if($nics.Count -eq 0){throw 'Management adapter identity was not found; no fallback'}
    if($nics.Count -gt 1){throw 'Management adapter identity is ambiguous (at least two); no fallback'}
    $nic=$nics[0]
    if([string]$nic.Name -cne $alias){throw 'Management adapter alias mismatch; no fallback'}
    $hostMac=[string]$nic.MacAddress
    if($hostMac -notmatch '^[0-9a-fA-F]{2}(-[0-9a-fA-F]{2}){5}$' -or $hostMac.Replace('-','').ToUpperInvariant() -cne $MacAddress.ToUpperInvariant()){
        throw 'Management adapter MAC mismatch; no fallback'
    }
    $index=[uint32]0
    if(-not [uint32]::TryParse([string]$nic.InterfaceIndex,[ref]$index) -or $index -eq 0){throw 'Management adapter index invalid; no fallback'}
    if($nic.Virtual -isnot [bool] -or -not $nic.Virtual){throw 'Management adapter is not virtual; no fallback'}
    $guid=[guid]::Empty
    if(-not [guid]::TryParse([string]$nic.InterfaceGuid,[ref]$guid) -or $guid -eq [guid]::Empty){throw 'Management adapter GUID invalid; no fallback'}
    $match.identityValidated=$true
    [pscustomobject]@{Name=$alias;InterfaceIndex=$index;InterfaceGuid=$guid.ToString('D');MacAddress=$hostMac;Virtual=$true}
}

function Invoke-LocalHyperVNetworkMetadata {
    $ErrorActionPreference='Stop'
    $ProgressPreference='SilentlyContinue'
    $env:PSModulePath=Join-Path $PSHOME 'Modules'
    $r=[ordered]@{startedAt=[DateTimeOffset]::Now.ToString('o');stage='command-availability';status='started';switchQueryInvoked=$false;switchQueryCompleted=$false;switches=@();managementAdapterMatches=@();internalManagementAddresses=@();uacInvoked=$false;networkMutation=$false;vmQueryOrCreation=$false;sqlAccess=$false;fallbackAttempted=$false}
    try {
      $command=Get-Command -Name Get-VMSwitch -CommandType Cmdlet -ErrorAction Stop
      $r.stage='child-process-environment-check'
      $r.inheritedComputerNameMissing=[string]::IsNullOrWhiteSpace($env:COMPUTERNAME)
      $r.dotNetMachineName=[Environment]::MachineName
      if([string]::IsNullOrWhiteSpace($r.dotNetMachineName)){throw 'Local machine identity unavailable; no fallback'}
      $r.callerAdministrator=([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
      $r.commandMetadata=@{moduleName=$command.ModuleName;moduleVersion=$command.Module.Version.ToString();modulePath=$command.Module.Path}
      $env:COMPUTERNAME=$r.dotNetMachineName
      $r.childComputerName=$env:COMPUTERNAME
      $r.persistedEnvironmentChanged=$false
      $r.stage='virtual-switch-metadata'
      $r.switchQueryInvoked=$true
      $switches=@(Get-VMSwitch -ErrorAction Stop | Select-Object -First 9 -Property Name,SwitchType,Id)
      if($switches.Count -gt 8){throw 'Switch metadata exceeds 8; no broader read'}
      $r.switchQueryCompleted=$true
      $r.switches=@($switches | ForEach-Object {@{name=$_.Name;switchType=[string]$_.SwitchType}})
      foreach($sw in @($switches | Where-Object {[string]$_.SwitchType -eq 'Internal'})) {
        $r.stage='internal-switch-management-adapter'
        $adapters=@(Get-VMNetworkAdapter -ManagementOS -SwitchName $sw.Name -ErrorAction Stop | Select-Object -First 3)
        if($adapters.Count -eq 0){throw 'Internal switch has no management adapter; no fallback'}
        if($adapters.Count -gt 2){throw 'Management adapter count exceeds 2'}
        foreach($adapter in $adapters){
          $nic=Resolve-LocalHyperVManagementAdapter -SwitchName ([string]$sw.Name) -MacAddress ([string]$adapter.MacAddress) -Observation $r
          $r.stage='associated-management-addresses'
          $ips=@(Get-NetIPAddress -InterfaceIndex $nic.InterfaceIndex -ErrorAction Stop | Select-Object -First 9 -Property InterfaceIndex,InterfaceAlias,IPAddress,PrefixLength,AddressFamily)
          if($ips.Count -gt 8){throw 'Address count exceeds 8'}
          foreach($ip in $ips){
            if($ip.InterfaceIndex -ne $nic.InterfaceIndex -or [string]$ip.InterfaceAlias -cne $nic.Name){throw 'Address identity mismatch; no fallback'}
          }
          $r.internalManagementAddresses+=@{switchName=$sw.Name;interfaceIndex=$nic.InterfaceIndex;interfaceAlias=$nic.Name;interfaceGuid=$nic.InterfaceGuid;addresses=@($ips | ForEach-Object {@{address=$_.IPAddress;prefixLength=$_.PrefixLength;addressFamily=[string]$_.AddressFamily}})}
        }
      }
      $r.status='read-only-observation-complete'
      $r.stage='complete'
    } catch {
      $r.status='read-only-observation-failed-stopped-no-fallback'
      $r.errorType=$_.Exception.GetType().FullName
      $r.errorId=$_.FullyQualifiedErrorId
      $r.errorMessage=$_.Exception.Message
      $r.errorCategory=[string]$_.CategoryInfo.Category
      $r.exceptionHResult=$_.Exception.HResult
      $r.innerExceptions=@()
      $inner=$_.Exception.InnerException
      for($n=0;$null -ne $inner -and $n -lt 4;$n++){ $r.innerExceptions+=@{type=$inner.GetType().FullName;message=$inner.Message;hresult=$inner.HResult};$inner=$inner.InnerException }
    }
    $r.finishedAt=[DateTimeOffset]::Now.ToString('o')
    $json=$r | ConvertTo-Json -Depth 8 -Compress
    if([Text.Encoding]::UTF8.GetByteCount($json) -gt 32768){
      return [pscustomobject]@{status='output-bound-exceeded-no-fallback';stage='output-bound';switchQueryCompleted=$r.switchQueryCompleted}
    }
    return [pscustomobject]$r
}
