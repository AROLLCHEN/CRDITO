param(
    [string]$Repository = 'AROLLCHEN/CRDITO-Releases',
    [string]$ReleaseNotes = ''
)

$ErrorActionPreference = 'Stop'
$workspaceRoot = Split-Path -Parent $PSScriptRoot
[xml]$versionProperties = Get-Content (Join-Path $workspaceRoot 'Directory.Build.props')
$version = [string]$versionProperties.Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw 'Unable to determine the application version.'
}

$tag = "v$version"
$installer = Join-Path $workspaceRoot "artifacts\installer\CRDITO-Setup-$version-win-x64.exe"
$checksum = "$installer.sha256"
foreach ($path in @($installer, $checksum)) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Required release asset is missing: $path"
    }
}

$visibility = gh repo view $Repository --json visibility --jq '.visibility'
if ($LASTEXITCODE -ne 0 -or $visibility -ne 'PUBLIC') {
    throw "The update repository must be public: $Repository"
}

$releaseEndpoint = "repos/$Repository/releases/tags/$tag"
$existingRelease = $null
try {
    $releaseJson = & gh api $releaseEndpoint 2>$null
    if ($LASTEXITCODE -eq 0) {
        $existingRelease = $releaseJson | ConvertFrom-Json
    }
}
catch {
    if ($LASTEXITCODE -ne 1) {
        throw
    }
}

if ($null -ne $existingRelease) {
    gh release upload $tag $installer $checksum --repo $Repository --clobber
    if ($LASTEXITCODE -ne 0) { throw 'Release asset upload failed.' }

    if (-not [string]::IsNullOrWhiteSpace($ReleaseNotes)) {
        gh api --method PATCH "repos/$Repository/releases/$($existingRelease.id)" -f body=$ReleaseNotes | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Release notes update failed.' }
    }
}
else {
    $arguments = @('release', 'create', $tag, $installer, $checksum, '--repo', $Repository, '--title', "CRDITO $version")
    if ([string]::IsNullOrWhiteSpace($ReleaseNotes)) {
        $arguments += '--generate-notes'
    }
    else {
        $arguments += @('--notes', $ReleaseNotes)
    }

    & gh @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Public release creation failed.' }
}

Write-Output "Published $tag to https://github.com/$Repository/releases/tag/$tag"
