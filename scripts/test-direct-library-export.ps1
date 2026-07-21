param(
    [string]$LcscId = "C9652",
    [string]$OutputDirectory = "",
    [string]$NpnpPath = ""
)

$ErrorActionPreference = "Stop"
$workspace = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $workspace "artifacts\direct-library-validation\$LcscId"
}
if ([string]::IsNullOrWhiteSpace($NpnpPath)) {
    $NpnpPath = Join-Path $workspace "external\npnp\target\release\npnp.exe"
}
if (-not (Test-Path -LiteralPath $NpnpPath -PathType Leaf)) {
    throw "npnp backend was not found: $NpnpPath"
}

$resolvedOutput = [IO.Path]::GetFullPath($OutputDirectory)
$resolvedWorkspace = [IO.Path]::GetFullPath($workspace)
if (-not $resolvedOutput.StartsWith($resolvedWorkspace, [StringComparison]::OrdinalIgnoreCase)) {
    throw "The test output directory must stay inside the workspace: $resolvedOutput"
}

New-Item -ItemType Directory -Path $resolvedOutput -Force | Out-Null
$inputPath = Join-Path $resolvedOutput "ids.txt"
[IO.File]::WriteAllText($inputPath, $LcscId + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))

& $NpnpPath batch --input $inputPath --output $resolvedOutput --full --force --continue-on-error --parallel 1
if ($LASTEXITCODE -ne 0) {
    throw "npnp export failed with exit code $LASTEXITCODE"
}

$schLib = @(Get-ChildItem -LiteralPath $resolvedOutput -Recurse -Filter *.SchLib -File)
$pcbLib = @(Get-ChildItem -LiteralPath $resolvedOutput -Recurse -Filter *.PcbLib -File)
if ($schLib.Count -ne 1 -or $pcbLib.Count -ne 1) {
    throw "Unexpected library count: SchLib=$($schLib.Count), PcbLib=$($pcbLib.Count)"
}

$inspector = Join-Path $workspace "tools\Lcsc2Ad.CfbInspector\Lcsc2Ad.CfbInspector.csproj"
dotnet run --project $inspector -c Release -- --read $schLib[0].FullName
if ($LASTEXITCODE -ne 0) { throw "SchLib validation failed." }
dotnet run --project $inspector -c Release -- --read $pcbLib[0].FullName
if ($LASTEXITCODE -ne 0) { throw "PcbLib validation failed." }

Write-Host "SchLib=$($schLib[0].FullName)"
Write-Host "PcbLib=$($pcbLib[0].FullName)"
