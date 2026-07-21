param(
    [string]$Configuration = 'Release',
    [switch]$OpenScriptProject
)

$ErrorActionPreference = 'Stop'
$workspaceRoot = Split-Path -Parent $PSScriptRoot
$bridgeTarget = Join-Path $env:LOCALAPPDATA 'LCSC2AD\bridge'

dotnet publish (Join-Path $workspaceRoot 'src\Lcsc2Ad.BridgeHost\Lcsc2Ad.BridgeHost.csproj') `
    --configuration $Configuration `
    --runtime win-x64 `
    --self-contained false `
    --output $bridgeTarget

Copy-Item -LiteralPath (Join-Path $workspaceRoot 'altium\LCSC2ADBridge\LCSC2ADBridge.PrjScr') -Destination $bridgeTarget -Force
Copy-Item -LiteralPath (Join-Path $workspaceRoot 'altium\LCSC2ADBridge\LCSC2ADBridge.pas') -Destination $bridgeTarget -Force

Write-Output "LCSC2AD bridge installed to $bridgeTarget"

if ($OpenScriptProject) {
    $project = Join-Path $bridgeTarget 'LCSC2ADBridge.PrjScr'
    Start-Process -FilePath $project
    Write-Output 'The Altium script project was opened. Run AutoGenerateLibraries to process all pending jobs.'
}
