param([ValidateSet('install','remove')][string]$Action='install', [string]$Name='AudioSPAnalog')
$ErrorActionPreference='Stop'
if (-not ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this script from an elevated PowerShell.' }
$exe=Join-Path (Split-Path -Parent $PSScriptRoot) 'publish\AudioSPAnalog.exe'
if ($Action -eq 'install') {
  if (-not (Test-Path -LiteralPath $exe)) { throw "Publish the app first: $exe not found" }
  New-Service -Name $Name -BinaryPathName "`"$exe`"" -DisplayName 'AudioSPAnalog radio recorder' -StartupType Automatic | Out-Null
  Write-Host "Service installed. Configure its Log On account in services.msc, then start it. UI: http://127.0.0.1:8787"
} else {
  Stop-Service -Name $Name -ErrorAction SilentlyContinue
  sc.exe delete $Name | Out-Null
  Write-Host 'Service removed.'
}
