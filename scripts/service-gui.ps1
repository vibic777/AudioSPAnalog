param(
    [ValidateSet('install','remove','start','stop')][string]$Action='install',
    [string]$Name='AudioSPAnalogGui',
    [string]$ConfigPath=''
)
$ErrorActionPreference='Stop'
$exe=Join-Path (Split-Path -Parent $PSScriptRoot) 'publish-gui\AudioSPAnalog.GUI.exe'
if ($Action -eq 'remove') { Stop-Service -Name $Name -ErrorAction SilentlyContinue; sc.exe delete $Name | Out-Null; return }
if ($Action -eq 'start') { Start-Service -Name $Name; return }
if ($Action -eq 'stop') { Stop-Service -Name $Name; return }
if (-not ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this script from an elevated PowerShell.' }
if (-not (Test-Path -LiteralPath $exe)) { throw "Publish the GUI first: $exe not found" }
if ([string]::IsNullOrWhiteSpace($ConfigPath)) { throw 'Pass -ConfigPath with the saved configuration file.' }
$ConfigPath=[System.IO.Path]::GetFullPath($ConfigPath)
if (-not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) { throw "Configuration file not found: $ConfigPath" }
$bin='"{0}" --service --config "{1}"' -f $exe,$ConfigPath
New-Service -Name $Name -BinaryPathName $bin -DisplayName 'AudioSP Audio Recorder' -StartupType Automatic | Out-Null
Write-Host "Service installed. Select its Log On account in services.msc, then run: .\service-gui.ps1 -Action start -Name $Name"
Write-Host 'Windows services run in a separate session; the GUI and tray icon are available only in normal interactive mode.'
