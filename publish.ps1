# Builds a fast, standalone Release build of Earshot into .\publish\Earshot.exe
# (framework-dependent single file, ReadyToRun for quick startup; needs the .NET 8 Desktop Runtime).
param([string]$Out = "$PSScriptRoot\publish")
$ErrorActionPreference = 'Stop'
dotnet publish "$PSScriptRoot\src\Earshot.App\Earshot.App.csproj" -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:DebugType=none -o $Out
Write-Host "Earshot published to $Out\Earshot.exe"
