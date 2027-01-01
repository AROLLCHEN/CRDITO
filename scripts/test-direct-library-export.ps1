param(
    [ValidatePattern('^[Cc][0-9]+$')]
    [string]$LcscId = "C9652",
    [string]$OutputDirectory = ""
)

$ErrorActionPreference = "Stop"
$workspace = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $workspace "artifacts\direct-library-validation\$LcscId"
}
$resolvedOutput = [IO.Path]::GetFullPath($OutputDirectory)
$resolvedWorkspace = [IO.Path]::GetFullPath($workspace).TrimEnd('\') + '\'
if (-not $resolvedOutput.StartsWith($resolvedWorkspace, [StringComparison]::OrdinalIgnoreCase)) {
    throw "The test output directory must stay inside the workspace: $resolvedOutput"
}
if ((Test-Path -LiteralPath $resolvedOutput -PathType Container) -and
    (Get-ChildItem -LiteralPath $resolvedOutput -Force | Select-Object -First 1)) {
    $resolvedOutput = Join-Path $resolvedOutput ("run-" + [Guid]::NewGuid().ToString("N"))
}

$export = Join-Path $workspace "tools\Lcsc2Ad.DirectExport\Lcsc2Ad.DirectExport.csproj"
dotnet run --project $export -c Release -- $LcscId $resolvedOutput
if ($LASTEXITCODE -ne 0) { throw "Direct export failed with exit code $LASTEXITCODE" }

$schLib = @(Get-ChildItem -LiteralPath $resolvedOutput -Filter *.SchLib -File)
$pcbLib = @(Get-ChildItem -LiteralPath $resolvedOutput -Filter *.PcbLib -File)
if ($schLib.Count -ne 1 -or $pcbLib.Count -ne 1) {
    throw "Unexpected library count: SchLib=$($schLib.Count), PcbLib=$($pcbLib.Count)"
}

$inspector = Join-Path $workspace "tools\Lcsc2Ad.CfbInspector\Lcsc2Ad.CfbInspector.csproj"
dotnet run --project $inspector -c Release -- --read $schLib[0].FullName
if ($LASTEXITCODE -ne 0) { throw "SchLib validation failed." }
dotnet run --project $inspector -c Release --no-build -- --read $pcbLib[0].FullName
if ($LASTEXITCODE -ne 0) { throw "PcbLib validation failed." }

Write-Host "SchLib=$($schLib[0].FullName)"
Write-Host "PcbLib=$($pcbLib[0].FullName)"
