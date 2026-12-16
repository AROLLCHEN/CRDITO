param(
    [string]$Configuration = 'Release',
    [string]$AltiumInstallPath = 'D:\Dev_Software\Altium\AD22'
)

$ErrorActionPreference = 'Stop'
$workspaceRoot = Split-Path -Parent $PSScriptRoot
$systemPath = Join-Path $AltiumInstallPath 'System'
if (-not (Test-Path -LiteralPath (Join-Path $systemPath 'Altium.SDK.dll'))) {
    throw "Altium System folder was not found: $systemPath"
}

# Older development builds were copied directly into AD's System directory.
# Their duplicate server registration takes precedence over the installed
# extension and points AD at the obsolete assembly name.  Preserve exact
# legacy files in a recoverable workspace backup before installing.
$legacySystemBackup = Join-Path $workspaceRoot 'artifacts\legacy-ad-system-extension-backup'
$legacySystemFiles = @(
    (Join-Path $systemPath 'LCSC2ADPlacement.ins'),
    (Join-Path $systemPath 'LCSC2AD.Placement.Extension.dll')
)
foreach ($legacySystemFile in $legacySystemFiles) {
    if (Test-Path -LiteralPath $legacySystemFile) {
        New-Item -ItemType Directory -Path $legacySystemBackup -Force | Out-Null
        Move-Item -LiteralPath $legacySystemFile -Destination $legacySystemBackup -Force
    }
}

$altiumDataRoot = Join-Path $env:ProgramData 'Altium'
$registry = Get-ChildItem -LiteralPath $altiumDataRoot -Recurse -Filter 'ExtensionsRegistry.xml' -File |
    Where-Object { $_.FullName -match '\\Extensions\\ExtensionsRegistry\.xml$' } |
    Select-Object -First 1
if ($null -eq $registry) {
    throw "Could not locate Altium ExtensionsRegistry.xml under $altiumDataRoot"
}

$extensionsRoot = Split-Path -Parent $registry.FullName
$buildPath = Join-Path $workspaceRoot 'artifacts\ad-placement-extension-install'
$legacyAssemblyPath = Join-Path $buildPath 'LCSC2AD.Placement.Extension.dll'
if (Test-Path -LiteralPath $legacyAssemblyPath) {
    Remove-Item -LiteralPath $legacyAssemblyPath -Force
}
$privateInterfacesPath = Join-Path $buildPath 'Altium.SDK.Interfaces.dll'
if (Test-Path -LiteralPath $privateInterfacesPath) {
    Remove-Item -LiteralPath $privateInterfacesPath -Force
}

dotnet build (Join-Path $workspaceRoot 'altium\LCSC2ADPlacementExtension\LCSC2ADPlacementExtension.csproj') `
    --configuration $Configuration --no-restore --output $buildPath
if ($LASTEXITCODE -ne 0) {
    throw "LCSC2AD placement extension build failed with exit code $LASTEXITCODE."
}

$builtAssemblyPath = Join-Path $buildPath 'LCSC2ADPlacement.dll'
if (-not (Test-Path -LiteralPath $builtAssemblyPath -PathType Leaf)) {
    throw "LCSC2AD placement extension assembly was not produced: $builtAssemblyPath"
}

# AD keeps a loaded extension DLL open for the lifetime of X2.exe. Deploy each
# build beside the active version and switch the registry path atomically so an
# update can be staged without forcing the user to discard unsaved documents.
$assemblyHash = (Get-FileHash -LiteralPath $builtAssemblyPath -Algorithm SHA256).Hash.Substring(0, 12).ToLowerInvariant()
$extensionName = "LCSC2ADPlacement-$assemblyHash"
$extensionPath = Join-Path $extensionsRoot $extensionName
New-Item -ItemType Directory -Path $extensionPath -Force | Out-Null
$deployedLegacyAssemblyPath = Join-Path $extensionPath 'LCSC2AD.Placement.Extension.dll'
if (Test-Path -LiteralPath $deployedLegacyAssemblyPath) {
    Remove-Item -LiteralPath $deployedLegacyAssemblyPath -Force
}
$deployedPrivateInterfacesPath = Join-Path $extensionPath 'Altium.SDK.Interfaces.dll'
if (Test-Path -LiteralPath $deployedPrivateInterfacesPath) {
    Remove-Item -LiteralPath $deployedPrivateInterfacesPath -Force
}
Get-ChildItem -LiteralPath $buildPath -Filter '*.dll' -File | ForEach-Object {
    $destination = Join-Path $extensionPath $_.Name
    if (Test-Path -LiteralPath $destination) {
        $sourceHash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        $destinationHash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
        if ($sourceHash -eq $destinationHash) {
            return
        }
    }

    Copy-Item -LiteralPath $_.FullName -Destination $destination -Force
}
Copy-Item -LiteralPath (Join-Path $workspaceRoot 'altium\LCSC2ADPlacementExtension\LCSC2ADPlacement.ins') -Destination $extensionPath -Force
Copy-Item -LiteralPath (Join-Path $workspaceRoot 'altium\LCSC2ADPlacementExtension\LCSC2ADPlacement.rcs') -Destination $extensionPath -Force
Copy-Item -LiteralPath (Join-Path $workspaceRoot 'altium\LCSC2ADPlacementExtension\SDK.ticket') -Destination $extensionPath -Force

[xml]$document = Get-Content -LiteralPath $registry.FullName -Raw
$existing = @($document.Extensions.Item | Where-Object { $_.Guid -eq 'A4D6B994-2CB7-4C93-9971-2C55B1A761A8' })
if ($existing.Count -eq 0) {
    $item = $document.CreateElement('Item')
    [void]$document.Extensions.AppendChild($item)
} else {
    $item = $existing[0]
}

$item.SetAttribute('HRID', 'LCSC2ADPlacement')
$item.SetAttribute('Guid', 'A4D6B994-2CB7-4C93-9971-2C55B1A761A8')
$values = [ordered]@{
    Path = $extensionPath
    Status = '0'
    VaultGuid = ''
    CreatedBy = 'LCSC2AD'
    CategoryGuid = '793A1F67-0B22-4E01-A5DE-3176A1E8C60D'
    CategoryName = ''
    ReadMe = ''
    Help = ''
    Requirements = ''
    Title = 'LCSC2AD placement bridge'
    ShortDescription = 'Places a validated LCSC2AD symbol into the active schematic.'
    LongDescription = 'Resident local bridge that creates validated libraries and begins native schematic placement.'
    SmallImage = ''
    LargeImage = ''
    Version = '1.0.13.0'
    VersionGuid = '387AFD73-E269-4549-A816-97B355A31864'
    ReleasedDate = [DateTime]::UtcNow.ToOADate().ToString([Globalization.CultureInfo]::InvariantCulture)
    ReleaseNotes = ''
    DateInstalled = [DateTime]::UtcNow.ToOADate().ToString([Globalization.CultureInfo]::InvariantCulture)
}
foreach ($pair in $values.GetEnumerator()) {
    $element = $item.SelectSingleNode($pair.Key)
    if ($null -eq $element) {
        $element = $document.CreateElement($pair.Key)
        [void]$item.AppendChild($element)
    }
    $element.InnerText = $pair.Value
}

$platformVersions = $item.SelectSingleNode('PlatformVersions')
if ($null -eq $platformVersions) {
    $platformVersions = $document.CreateElement('PlatformVersions')
    [void]$item.AppendChild($platformVersions)
}
$requiredBuildNumbers = [ordered]@{
    DXP = '1.0.16.17'
    EDP = '10.0.16.17'
    MaxDXP = '0.0.0.0'
    MaxEDP = '0.0.0.0'
}
foreach ($pair in $requiredBuildNumbers.GetEnumerator()) {
    $platform = $platformVersions.SelectSingleNode($pair.Key)
    if ($null -eq $platform) {
        $platform = $document.CreateElement($pair.Key)
        [void]$platformVersions.AppendChild($platform)
    }
    $platform.SetAttribute('BuildNumber', $pair.Value)
}

$settings = New-Object System.Xml.XmlWriterSettings
$settings.Encoding = New-Object System.Text.UTF8Encoding($false)
$settings.Indent = $true
$writer = [System.Xml.XmlWriter]::Create($registry.FullName, $settings)
try { $document.Save($writer) } finally { $writer.Dispose() }

& (Join-Path $PSScriptRoot 'install-dev-bridge.ps1') -Configuration $Configuration
Write-Output "LCSC2AD placement extension installed to $extensionPath"
Write-Output 'Restart Altium Designer once after saving open documents, then the extension will load automatically.'
