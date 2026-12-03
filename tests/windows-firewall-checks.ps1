$ErrorActionPreference='Stop'
$source=Get-Content -LiteralPath (Join-Path $PSScriptRoot '../src/Mango/Host/ConfigurePeerFirewall.ps1') -Raw
$prelude=@'
$m=@{Legacy=[pscustomobject]@{Name='Legacy';Group='';Enabled='True';Direction='Inbound';Action='Block';Profile='Private';InterfaceAlias='Any';RemoteAddress='Any'}}
function Get-NetConnectionProfile { param($InterfaceAlias,$ErrorAction) [pscustomobject]@{NetworkCategory='Private'} }
function Get-NetFirewallProfile { param($PolicyStore) [pscustomobject]@{Name='Private';AllowLocalFirewallRules='True';AllowInboundRules='True'} }
function Get-NetFirewallApplicationFilter { param($PolicyStore) [pscustomobject]@{Program='C:\Fixture\Mango.exe'}; [pscustomobject]@{Program='C:\Other\Mango.exe'} }
function Get-NetFirewallRule {
    param([Parameter(ValueFromPipeline)]$Application,$Name,$PolicyStore)
    process { if($Name){ $m[$Name] } else { if($Application.Program -ne 'C:\Fixture\Mango.exe'){ throw 'other app not filtered' }; $m['Legacy'] } }
}
function Get-NetFirewallPortFilter {
    param([Parameter(ValueFromPipeline)]$Rule)
    process { [pscustomobject]@{Protocol='TCP';LocalPort='Any';RemotePort='Any'} }
}
function Get-NetFirewallAddressFilter {
    param([Parameter(ValueFromPipeline)]$Rule)
    process { [pscustomobject]@{LocalAddress='Any';RemoteAddress=$Rule.RemoteAddress} }
}
function Get-NetFirewallInterfaceFilter {
    param([Parameter(ValueFromPipeline)]$Rule)
    process { [pscustomobject]@{InterfaceAlias=$Rule.InterfaceAlias} }
}
function Get-NetFirewallInterfaceTypeFilter {
    param([Parameter(ValueFromPipeline)]$Rule)
    process { [pscustomobject]@{InterfaceType='Any'} }
}
function Get-NetFirewallServiceFilter {
    param([Parameter(ValueFromPipeline)]$Rule)
    process { [pscustomobject]@{Service='Any'} }
}
function Get-NetAdapter { [pscustomobject]@{Name='Tailscale';Status='Up'}; [pscustomobject]@{Name='Ethernet';Status='Up'}; [pscustomobject]@{Name='Wi-Fi';Status='Disconnected'} }
function New-NetFirewallRule {
    param($Name,$DisplayName,$Group,$PolicyStore,$Program,$Profile,$Protocol,$Direction,$Action,$LocalAddress,$RemoteAddress,$LocalPort,$Enabled,$InterfaceAlias)
    if($Program -ne 'C:\Fixture\Mango.exe' -or $Enabled -ne 'False' -or $RemoteAddress.Count -ne 2) { throw 'invalid rule candidate' }
    if($Action -eq 'Allow' -and ($InterfaceAlias -ne 'Tailscale' -or $LocalPort -ne '53781')) { throw 'permit scope mismatch' }
    if($Name -like '*-other-ports' -and (Compare-Object $LocalPort @('1-53780','53782-65535'))) { throw 'guard port ranges mismatch' }
    $m[$Name]=[pscustomobject]@{Name=$Name;Enabled=$Enabled;Action=$Action;InterfaceAlias=$InterfaceAlias}
}
function Enable-NetFirewallRule {
    param($Name,$PolicyStore)
    if($m[$Name].Action -eq 'Allow') {
        if($m['Legacy'].RemoteAddress -eq 'Any'){ throw 'allow enabled before guard' }
        if($env:MANGO_FIXTURE_MODE -eq 'rollback'){ throw 'simulated enable failure' }
    }
    $m[$Name].Enabled='True'
}
function Set-NetFirewallRule {
    param($Name,$PolicyStore,$RemoteAddress)
    if($RemoteAddress -ne 'Any' -and @($m.Values | Where-Object {$_.Name -ne 'Legacy' -and $_.Action -eq 'Block' -and $_.Enabled -eq 'True'}).Count -ne 3) { throw 'legacy narrowed before all guards' }
    $m[$Name].RemoteAddress=$RemoteAddress
}
function Disable-NetFirewallRule { param($Name,$PolicyStore) $m[$Name].Enabled='False' }
function Remove-NetFirewallRule {
    param($Name,$PolicyStore,$ErrorAction)
    $m.Remove($Name)
    if($env:MANGO_FIXTURE_MODE -eq 'rollback' -and $m.Count -eq 1 -and $m['Legacy'].RemoteAddress -eq 'Any') {
        Write-Output 'Original scope restored and all candidates removed'
    }
}
'@
$env:MANGO_FIREWALL_SCOPE=@{
    executable='C:\Fixture\Mango.exe'; group='Mango fixture'; port=53781; tailnet=@('Tailscale'); local=@('100.64.10.20')
    addresses=@('100.64.0.0/10','fd7a:115c:a1e0::/48'); outside=@('0.0.0.0/2','::/1')
} | ConvertTo-Json -Compress
$mangoPowerShell=Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell/v1.0/powershell.exe'
$encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($prelude+[Environment]::NewLine+$source))
$env:MANGO_FIXTURE_MODE='success'
& $mangoPowerShell -NoProfile -NonInteractive -EncodedCommand $encoded
if($LASTEXITCODE -ne 0){ throw "Windows firewall success fixture failed ($LASTEXITCODE)." }
$env:MANGO_FIXTURE_MODE='rollback'
$rollback = & $mangoPowerShell -NoProfile -NonInteractive -EncodedCommand $encoded
if ($LASTEXITCODE -ne 22 -or 'Original scope restored and all candidates removed' -notin $rollback) {
    throw "Windows firewall rollback fixture failed ($LASTEXITCODE)."
}
'Windows PowerShell firewall transaction and rollback fixtures passed.'
