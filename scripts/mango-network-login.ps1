#Requires -Version 5.1
[CmdletBinding(DefaultParameterSetName = 'Login')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Save')]
    [switch] $Save,
    [Parameter(ParameterSetName = 'Login')]
    [string] $Target
)

$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'Mango network login requires Windows DPAPI.' }

# The PowerShell launcher can inherit the module path of a different PowerShell edition.
Import-Module (Join-Path $PSHOME 'Modules/Microsoft.PowerShell.Security/Microsoft.PowerShell.Security.psd1')

$secretDirectory = Join-Path (Split-Path -Parent $PSScriptRoot) 'secrets'
$secretPath = Join-Path $secretDirectory 'mango-network-password.dpapi'
if ($Save) {
    [IO.Directory]::CreateDirectory($secretDirectory) | Out-Null
    $password = Read-Host 'Mango network master password' -AsSecureString
    try {
        if ($password.Length -eq 0) { throw 'Enter the Mango network master password.' }
        $protectedPassword = ConvertFrom-SecureString -SecureString $password
        $pending = Join-Path $secretDirectory ("mango-network-password-$([guid]::NewGuid()).dpapi")
        try {
            [IO.File]::WriteAllText($pending, $protectedPassword)
            if ([IO.File]::Exists($secretPath)) {
                [IO.File]::Replace($pending, $secretPath, [NullString]::Value)
            } else {
                [IO.File]::Move($pending, $secretPath)
            }
        } finally {
            [IO.File]::Delete($pending)
        }
    } finally {
        $password.Dispose()
    }
    Write-Output 'Saved the Mango network password for this Windows account.'
    return
}

$cli = Join-Path $env:LOCALAPPDATA 'Programs/Mango/Mango.Cli.exe'
if (-not [IO.File]::Exists($cli)) { throw "Mango CLI was not found at $cli." }
if (-not [IO.File]::Exists($secretPath)) { throw 'Run mango-network-login.ps1 -Save in an interactive PowerShell session first.' }

$adminArgs = @('admin')
if ($Target) { $adminArgs += @('--target', $Target) }
$password = ConvertTo-SecureString -String ([IO.File]::ReadAllText($secretPath))
$previousInputEncoding = [Console]::InputEncoding
try {
    $OutputEncoding = [Text.UTF8Encoding]::new($false)
    [Console]::InputEncoding = $OutputEncoding
    # Capture the CLI output so PowerShell waits for the Windows executable to finish.
    [Net.NetworkCredential]::new('', $password).Password | & $cli @adminArgs login | Write-Output
    if ($LASTEXITCODE -ne 0) { throw "Mango admin login failed with exit code $LASTEXITCODE." }
} finally {
    [Console]::InputEncoding = $previousInputEncoding
    $password.Dispose()
}
