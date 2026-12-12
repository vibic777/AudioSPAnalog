param([Parameter(Mandatory=$true)][string]$Path)
$ErrorActionPreference='Stop'
$destination=Join-Path (Split-Path -Parent $PSScriptRoot) 'publish\ffmpeg.exe'
if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "File not found: $Path" }
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
Copy-Item -LiteralPath $Path -Destination $destination -Force
Write-Host "Copied FFmpeg to $destination"
Write-Host 'Verify that your FFmpeg build includes libmp3lame and retain its license/notices.'
