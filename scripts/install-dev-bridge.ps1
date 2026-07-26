param(
    [string]$Configuration = 'Release',
    [switch]$OpenScriptProject
)

$ErrorActionPreference = 'Stop'
$workspaceRoot = Split-Path -Parent $PSScriptRoot
$bridgeTarget = Join-Path $env:LOCALAPPDATA 'LCSC2AD\bridge'
$systemBridgeTarget = Join-Path $env:ProgramData 'LCSC2AD\bridge'

dotnet publish (Join-Path $workspaceRoot 'src\Lcsc2Ad.BridgeHost\Lcsc2Ad.BridgeHost.csproj') `
    --configuration $Configuration `
    --runtime win-x64 `
    --self-contained true `
    --output $bridgeTarget `
    -p:PublishReadyToRun=true
Copy-Item -LiteralPath (Join-Path $workspaceRoot 'external\npnp\target\release\npnp.exe') `
    -Destination (Join-Path $bridgeTarget 'npnp.exe') -Force

Copy-Item -LiteralPath (Join-Path $workspaceRoot 'altium\LCSC2ADBridge\LCSC2ADBridge.PrjScr') -Destination $bridgeTarget -Force
Copy-Item -LiteralPath (Join-Path $workspaceRoot 'altium\LCSC2ADBridge\LCSC2ADBridge.pas') -Destination $bridgeTarget -Force

Write-Output "LCSC2AD bridge installed to $bridgeTarget"

# The resident AD extension treats the installed ProgramData bridge as the
# repair source and copies it over a different per-user host before placement.
# Keep an existing installed bridge in step with the development deployment so
# that mechanism cannot silently restore an older Pascal script.
if (Test-Path -LiteralPath $systemBridgeTarget -PathType Container) {
    try {
        Get-ChildItem -LiteralPath $bridgeTarget -File | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination $systemBridgeTarget -Force -ErrorAction Stop
        }
        Write-Output "LCSC2AD installed bridge synchronized to $systemBridgeTarget"
    }
    catch {
        # A non-elevated developer shell normally cannot write ProgramData.
        # Current extensions prefer a newer per-user bridge, so keep the whole
        # freshly published runtime intact instead of mixing a system apphost
        # with development DLLs.
        Write-Warning "Cannot update $systemBridgeTarget without elevation; kept the complete development bridge in $bridgeTarget."
    }
}

if ($OpenScriptProject) {
    $project = Join-Path $bridgeTarget 'LCSC2ADBridge.PrjScr'
    Start-Process -FilePath $project
    Write-Output 'The Altium script project was opened. Run AutoGenerateLibraries to process all pending jobs.'
}
