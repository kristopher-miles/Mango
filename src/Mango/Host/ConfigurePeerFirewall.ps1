$ErrorActionPreference = 'Stop'
$scope = ConvertFrom-Json $env:MANGO_FIREWALL_SCOPE
$store = 'PersistentStore'
$phase = 20

try {
    $profiles = @(Get-NetConnectionProfile -InterfaceAlias $scope.tailnet -ErrorAction SilentlyContinue |
        ForEach-Object { ([string] $_.NetworkCategory).Replace('DomainAuthenticated', 'Domain') })
    if (Get-NetFirewallProfile -PolicyStore ActiveStore | Where-Object {
        $_.Name -in $profiles -and ($_.AllowLocalFirewallRules -eq 'False' -or $_.AllowInboundRules -eq 'False')
    }) { exit 3 }

    $applications = @(Get-NetFirewallApplicationFilter -PolicyStore $store | Where-Object {
        [Environment]::ExpandEnvironmentVariables($_.Program) -ieq $scope.executable
    })
    $current = @(foreach ($application in $applications) {
        $application | Get-NetFirewallRule | Where-Object Direction -eq Inbound
    })
    $previous = @($current | Where-Object Group -eq $scope.group)
    $listening = @()
    if ($previous.Count -gt 0) {
        $listening = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
            Where-Object LocalAddress -in $scope.local | ForEach-Object LocalPort)
    }
    $ports = @($scope.port)
    foreach ($permit in ($previous | Where-Object { $_.Enabled -eq 'True' -and $_.Action -eq 'Allow' })) {
        $priorPort = 0
        $priorPorts = ($permit | Get-NetFirewallPortFilter).LocalPort
        if ([int]::TryParse([string] $priorPorts, [ref] $priorPort) -and $priorPort -in $listening) {
            $ports += $priorPort
        }
    }
    $ports = @($ports | Sort-Object -Unique)

    $broad = @(foreach ($rule in ($current | Where-Object { $_.Enabled -eq 'True' -and $_.Action -eq 'Block' -and $_.Group -ne $scope.group })) {
        $portFilter = $rule | Get-NetFirewallPortFilter
        $addressFilter = $rule | Get-NetFirewallAddressFilter
        if ($portFilter.Protocol -eq 'TCP' -and [string] $portFilter.LocalPort -eq 'Any' -and [string] $portFilter.RemotePort -eq 'Any' -and
            [string] $addressFilter.LocalAddress -eq 'Any' -and [string] $addressFilter.RemoteAddress -eq 'Any' -and
            [string] ($rule | Get-NetFirewallInterfaceFilter).InterfaceAlias -eq 'Any' -and
            [string] ($rule | Get-NetFirewallInterfaceTypeFilter).InterfaceType -in @('Any', 'All') -and
            [string] ($rule | Get-NetFirewallServiceFilter).Service -eq 'Any') { $rule }
    })
    $guardProfiles = @(@($broad) + @($previous | Where-Object Action -eq Block) |
        ForEach-Object { ([string] $_.Profile) -split ',\s*' } | Sort-Object -Unique)
    if ('Any' -in $guardProfiles) { $guardProfiles = @('Any') }

    $guardPorts = @( $first = 1
        foreach ($port in ($ports + 65536)) {
            if ($first -lt $port) {
                $last = $port - 1
                if ($first -eq $last) { [string] $first } else { "$first-$last" }
            }
            $first = $port + 1
        }
    )
    $otherAdapters = @(Get-NetAdapter | Where-Object { $_.Status -eq 'Up' -and $_.Name -notin $scope.tailnet } |
        ForEach-Object Name)
}
catch { [Console]::Error.WriteLine($_.Exception.Message); exit $phase }

$generation = [guid]::NewGuid().ToString('N')
$created = [Collections.Generic.List[string]]::new()
$guards = [Collections.Generic.List[string]]::new()
$permits = [Collections.Generic.List[string]]::new()
$narrowed = [Collections.Generic.List[string]]::new()
$disabled = [Collections.Generic.List[string]]::new()

function Add-MangoRule($label, $action, $ruleProfiles, $local, $localPort, $interfaces) {
    $name = "Mango-$generation-$label"
    $parameters = @{
        Name = $name; DisplayName = "Mango Tailscale $label"; Group = $scope.group; PolicyStore = $store
        Program = $scope.executable; Profile = $ruleProfiles; Protocol = 'TCP'; Direction = 'Inbound'
        Action = $action; LocalAddress = $local; RemoteAddress = $scope.addresses; LocalPort = $localPort; Enabled = 'False'
    }
    if ($interfaces.Count -gt 0) { $parameters.InterfaceAlias = $interfaces }
    New-NetFirewallRule @parameters | Out-Null
    $created.Add($name)
    if ($action -eq 'Allow') { $permits.Add($name) } else { $guards.Add($name) }
    if ($interfaces.Count -gt 0) {
        $actual = @(Get-NetFirewallRule -Name $name -PolicyStore $store | Get-NetFirewallInterfaceFilter | ForEach-Object InterfaceAlias)
        if (Compare-Object ($interfaces | Sort-Object) ($actual | Sort-Object)) { throw "Windows changed the interface scope for $label." }
    }
}

try {
    $phase = 21
    if ($guardProfiles.Count -gt 0) {
        if ($otherAdapters.Count -gt 0) {
            Add-MangoRule 'other-adapters' 'Block' $guardProfiles @('Any') @('Any') $otherAdapters
        }
        Add-MangoRule 'other-addresses' 'Block' $guardProfiles $scope.outside @('Any') @()
        if ($guardPorts.Count -gt 0) {
            Add-MangoRule 'other-ports' 'Block' $guardProfiles $scope.addresses $guardPorts @()
        }
    }
    foreach ($peerPort in $ports) {
        Add-MangoRule "peer-$peerPort" 'Allow' @('Any') $scope.addresses @([string] $peerPort) $scope.tailnet
    }

    # Keep the original denies in force until every disabled replacement has passed validation.
    $phase = 22
    foreach ($name in $guards) { Enable-NetFirewallRule -Name $name -PolicyStore $store }
    foreach ($rule in $broad) {
        Set-NetFirewallRule -Name $rule.Name -PolicyStore $store -RemoteAddress $scope.outside
        $narrowed.Add($rule.Name)
    }
    foreach ($name in $permits) { Enable-NetFirewallRule -Name $name -PolicyStore $store }
    foreach ($rule in ($previous | Where-Object Enabled -eq 'True')) {
        Disable-NetFirewallRule -Name $rule.Name -PolicyStore $store
        $disabled.Add($rule.Name)
    }
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    $restored = $true
    foreach ($name in $narrowed) {
        try { Set-NetFirewallRule -Name $name -PolicyStore $store -RemoteAddress Any }
        catch { $restored = $false; [Console]::Error.WriteLine($_.Exception.Message) }
    }
    foreach ($name in $disabled) {
        try { Enable-NetFirewallRule -Name $name -PolicyStore $store }
        catch { $restored = $false; [Console]::Error.WriteLine($_.Exception.Message) }
    }
    $remove = if ($restored) { $created } else { $permits }
    foreach ($name in $remove) { Remove-NetFirewallRule -Name $name -PolicyStore $store -ErrorAction SilentlyContinue }
    exit $phase
}

foreach ($rule in $previous) { Remove-NetFirewallRule -Name $rule.Name -PolicyStore $store -ErrorAction SilentlyContinue }
exit 0
