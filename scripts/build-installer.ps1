param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$StageOnly
)

$ErrorActionPreference = 'Stop'
$workspaceRoot = Split-Path -Parent $PSScriptRoot
$publishRoot = Join-Path $workspaceRoot 'artifacts\publish'
$appOutput = Join-Path $publishRoot 'app'
$bridgeOutput = Join-Path $publishRoot 'bridge'
$adExtensionOutput = Join-Path $publishRoot 'ad-extension'
$prerequisiteRoot = Join-Path $workspaceRoot 'artifacts\prerequisites'
$vcRedistPath = Join-Path $prerequisiteRoot 'vc_redist.x64.exe'
$installerOutput = Join-Path $workspaceRoot 'artifacts\installer'

function Reset-PublishDirectory {
    param([Parameter(Mandatory)][string]$Path)

    $publishFullPath = [IO.Path]::GetFullPath($publishRoot).TrimEnd('\') + '\'
    $targetFullPath = [IO.Path]::GetFullPath($Path)
    if (-not $targetFullPath.StartsWith($publishFullPath, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a path outside the publish directory: $targetFullPath"
    }

    if (Test-Path -LiteralPath $targetFullPath) {
        Remove-Item -LiteralPath $targetFullPath -Recurse -Force
    }

    New-Item -ItemType Directory -Path $targetFullPath -Force | Out-Null
}

function Assert-FileExists {
    param([Parameter(Mandatory)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Required package file is missing: $Path"
    }
}

function Test-MicrosoftSignature {
    param([Parameter(Mandatory)][string]$Path)

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return $false
    }

    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    return $signature.Status -eq [Management.Automation.SignatureStatus]::Valid -and
        $null -ne $signature.SignerCertificate -and
        $signature.SignerCertificate.Subject -match '(^|,\s*)CN=Microsoft Corporation(,|$)'
}

Reset-PublishDirectory -Path $appOutput
Reset-PublishDirectory -Path $bridgeOutput
Reset-PublishDirectory -Path $adExtensionOutput
New-Item -ItemType Directory -Path $prerequisiteRoot, $installerOutput -Force | Out-Null

dotnet publish (Join-Path $workspaceRoot 'src\Lcsc2Ad.App\Lcsc2Ad.App.csproj') `
    --configuration $Configuration `
    --runtime win-x64 `
    --self-contained true `
    --output $appOutput `
    -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'Application publish failed.' }
Assert-FileExists -Path (Join-Path $appOutput 'Lcsc2Ad.App.exe')
Assert-FileExists -Path (Join-Path $appOutput 'crdito-pcb.exe')
Assert-FileExists -Path (Join-Path $appOutput 'licenses\npnp310.txt')
Assert-FileExists -Path (Join-Path $appOutput 'hostfxr.dll')
Assert-FileExists -Path (Join-Path $appOutput 'coreclr.dll')

# The direct Altium library exporter is a native Rust helper.  Keep this copy
# explicit so a self-contained publish and the resulting installer always ship
# the exact backend selected by NpnpDirectLibraryExporter at runtime.
$npnpSource = Join-Path $workspaceRoot 'external\npnp\target\release\npnp.exe'
$npnpDestination = Join-Path $appOutput 'npnp.exe'
if (Test-Path -LiteralPath (Join-Path $workspaceRoot 'external\npnp\Cargo.toml')) {
    $cargo = Get-Command cargo -ErrorAction SilentlyContinue
    if (-not $cargo) {
        throw 'Rust cargo was not found and the npnp backend must be built.'
    }

    & $cargo.Source build `
        --release --locked --bin npnp `
        --manifest-path (Join-Path $workspaceRoot 'external\npnp\Cargo.toml')
    if ($LASTEXITCODE -ne 0) { throw 'npnp release build failed.' }
}
Assert-FileExists -Path $npnpSource
Copy-Item -LiteralPath $npnpSource -Destination $npnpDestination -Force
if (-not (Test-Path -LiteralPath $npnpDestination -PathType Leaf)) {
    throw 'npnp backend was not included in the application publish output.'
}

$native = Join-Path $appOutput 'runtimes\win-x64\native'
Assert-FileExists -Path (Join-Path $native 'OCCSTKXSBase.dll')
if (Test-Path -LiteralPath (Join-Path $appOutput 'OCCSTKXSBase.dll')) {
    throw 'Duplicate OCCT native payload in application root.'
}
dotnet publish (Join-Path $workspaceRoot 'src\Lcsc2Ad.BridgeHost\Lcsc2Ad.BridgeHost.csproj') `
    --configuration $Configuration `
    --runtime win-x64 `
    --self-contained true `
    --output $bridgeOutput `
    -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'BridgeHost publish failed.' }
Assert-FileExists -Path (Join-Path $bridgeOutput 'Lcsc2Ad.BridgeHost.exe')
Assert-FileExists -Path (Join-Path $bridgeOutput 'hostfxr.dll')
Assert-FileExists -Path (Join-Path $bridgeOutput 'coreclr.dll')
Copy-Item -LiteralPath $npnpSource -Destination (Join-Path $bridgeOutput 'npnp.exe') -Force
Assert-FileExists -Path (Join-Path $bridgeOutput 'npnp.exe')

dotnet build (Join-Path $workspaceRoot 'altium\LCSC2ADPlacementExtension\LCSC2ADPlacementExtension.csproj') `
    --configuration $Configuration
if ($LASTEXITCODE -ne 0) { throw 'Altium placement extension build failed.' }

$adExtensionBuildOutput = Join-Path $workspaceRoot "altium\LCSC2ADPlacementExtension\bin\$Configuration\net452"
$adExtensionFiles = @(
    'LCSC2ADPlacement.dll',
    'LCSC2ADPlacement.ins',
    'LCSC2ADPlacement.rcs',
    'SDK.ticket'
)
Copy-Item -LiteralPath (Join-Path $adExtensionBuildOutput 'LCSC2ADPlacement.dll') -Destination $adExtensionOutput -Force
foreach ($fileName in $adExtensionFiles[1..3]) {
    Copy-Item `
        -LiteralPath (Join-Path $workspaceRoot "altium\LCSC2ADPlacementExtension\$fileName") `
        -Destination $adExtensionOutput `
        -Force
}
foreach ($fileName in $adExtensionFiles) {
    Assert-FileExists -Path (Join-Path $adExtensionOutput $fileName)
}

if ($StageOnly) {
    foreach ($bridgeScript in @('LCSC2ADBridge.pas', 'LCSC2ADBridge.PrjScr')) {
        Copy-Item -LiteralPath (Join-Path $workspaceRoot "altium\LCSC2ADBridge\$bridgeScript") -Destination $bridgeOutput -Force
    }
    return
}
if (-not (Test-MicrosoftSignature -Path $vcRedistPath)) {
    if (Test-Path -LiteralPath $vcRedistPath) {
        Remove-Item -LiteralPath $vcRedistPath -Force
    }

    $previousSecurityProtocol = [Net.ServicePointManager]::SecurityProtocol
    try {
        [Net.ServicePointManager]::SecurityProtocol =
            $previousSecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest `
            -Uri 'https://aka.ms/vs/17/release/vc_redist.x64.exe' `
            -OutFile $vcRedistPath `
            -UseBasicParsing
    }
    finally {
        [Net.ServicePointManager]::SecurityProtocol = $previousSecurityProtocol
    }
}
if (-not (Test-MicrosoftSignature -Path $vcRedistPath)) {
    throw 'The downloaded VC++ x64 redistributable does not have a valid Microsoft signature.'
}

$isccCandidates = @(
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
)
$iscc = $isccCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $iscc) {
    throw 'Inno Setup 6 was not found. Install package JRSoftware.InnoSetup first.'
}

& $iscc "/DSourceRoot=$workspaceRoot" "/DOutputDir=$installerOutput" (Join-Path $workspaceRoot 'installer\LCSC2AD.iss')
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }

$versionProperties = [xml](Get-Content -LiteralPath (Join-Path $workspaceRoot 'Directory.Build.props'))
$version = [string]$versionProperties.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw 'Unable to determine the application version.'
}

$installerPath = Join-Path $installerOutput "CRDITO-Setup-$version-win-x64.exe"
Assert-FileExists -Path $installerPath
$installerHash = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
$installerHashPath = $installerPath + '.sha256'
Set-Content `
    -LiteralPath $installerHashPath `
    -Value "$installerHash  $(Split-Path -Leaf $installerPath)" `
    -Encoding Ascii

Get-Item -LiteralPath $installerPath, $installerHashPath |
    Select-Object FullName, Length, LastWriteTime
Write-Output "SHA256: $installerHash"
