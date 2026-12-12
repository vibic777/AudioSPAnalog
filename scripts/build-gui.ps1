$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$gui = Join-Path $root 'gui\AudioSPAnalog.Gui.csproj'
$publish = Join-Path $root 'publish-gui'
$nugetConfig = Join-Path $root 'NuGet.Config'
Push-Location $root
try {
    dotnet restore $gui --configfile $nugetConfig
    if ($LASTEXITCODE -ne 0) { throw 'GUI dependency restore failed.' }
    dotnet publish $gui -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishDir="$publish\" --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'GUI publish failed.' }
} finally { Pop-Location }
