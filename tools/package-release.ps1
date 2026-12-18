param([switch]$BuildInstaller)

$ErrorActionPreference = "Stop"
if (-not $BuildInstaller) {
    throw "Installer and portable package generation are paused until the application completion checklist is closed. Re-run with -BuildInstaller only after completion."
}
$root = Split-Path -Parent $PSScriptRoot
$projectFile = Join-Path $root "src\WayPoint.App\WayPoint.App.csproj"
[xml]$project = Get-Content -LiteralPath $projectFile -Raw
$version = [string]$project.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid application version in ${projectFile}: $version" }
$artifactRoot = [System.IO.Path]::GetFullPath((Join-Path $root "artifacts"))
$publishDir = Join-Path $artifactRoot "publish-waypoint-$version-win-x64"
$releaseDir = Join-Path $artifactRoot "release-waypoint-$version-win-x64"
$toolDir = Join-Path $artifactRoot "tools"
$vpk = Join-Path $toolDir "vpk.exe"

function Clear-ArtifactDirectory([string]$Path) {
    $fullPath = [System.IO.Path]::GetFullPath($Path)
    if (-not $fullPath.StartsWith($artifactRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clear a path outside the artifacts directory: $fullPath"
    }
    if (Test-Path -LiteralPath $fullPath) { Remove-Item -LiteralPath $fullPath -Recurse -Force }
}

New-Item -ItemType Directory -Path $artifactRoot -Force | Out-Null
New-Item -ItemType Directory -Path $toolDir -Force | Out-Null
if (-not (Test-Path -LiteralPath $vpk)) {
    dotnet tool install vpk --version 1.2.161 --tool-path $toolDir
    if ($LASTEXITCODE -ne 0) { throw "Could not install the pinned Velopack packager." }
}

Clear-ArtifactDirectory $publishDir
Clear-ArtifactDirectory $releaseDir
dotnet publish (Join-Path $root "src\WayPoint.App\WayPoint.App.csproj") -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:DebugSymbols=false -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "WayPoint publish failed." }
$publishedGuide = Join-Path $publishDir "docs\USER_GUIDE.md"
if (-not (Test-Path -LiteralPath $publishedGuide -PathType Leaf)) { throw "The published app is missing its bundled user guide: $publishedGuide" }

Copy-Item -LiteralPath @(
    (Join-Path $root "README.md"),
    (Join-Path $root "INSTALLATION.md"),
    (Join-Path $root "THIRD_PARTY_NOTICES.md")
) -Destination $publishDir

$appAssetsPath = Join-Path $root "src\WayPoint.App\obj\project.assets.json"
$appLockPath = Join-Path $root "src\WayPoint.App\packages.lock.json"
if (-not (Test-Path -LiteralPath $appAssetsPath) -or -not (Test-Path -LiteralPath $appLockPath)) { throw "NuGet restore metadata is missing; restore the locked app project before packaging." }
$appAssets = Get-Content -LiteralPath $appAssetsPath -Raw | ConvertFrom-Json
$appLock = Get-Content -LiteralPath $appLockPath -Raw | ConvertFrom-Json
$sniPackageVersion = [string]$appLock.dependencies.'net10.0-windows7.0'.'Microsoft.Data.SqlClient.SNI.runtime'.resolved
if (-not $sniPackageVersion) { throw "The locked Microsoft.Data.SqlClient.SNI.runtime package version was not found." }
$packageFolders = @($appAssets.packageFolders.PSObject.Properties | ForEach-Object { $_.Name })
$sniLicenseSource = $packageFolders | ForEach-Object { Join-Path $_ "microsoft.data.sqlclient.sni.runtime\$sniPackageVersion\LICENSE.txt" } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $sniLicenseSource) { throw "The license file for Microsoft.Data.SqlClient.SNI.runtime $sniPackageVersion was not found in the restored NuGet package cache." }
Copy-Item -LiteralPath $sniLicenseSource -Destination (Join-Path $publishDir "Microsoft.Data.SqlClient.SNI.LICENSE.txt")
$terminalPackageVersion = [string]$appLock.dependencies.'net10.0-windows7.0'.VirtualTerminal.resolved
if (-not $terminalPackageVersion) { throw "The locked VirtualTerminal package version was not found." }
$terminalLicenseSource = $packageFolders | ForEach-Object { Join-Path $_ "virtualterminal\$terminalPackageVersion\LICENSE.txt" } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $terminalLicenseSource) { throw "The license file for VirtualTerminal $terminalPackageVersion was not found in the restored NuGet package cache." }
$terminalLicenseDirectory = Join-Path $publishDir "licenses"
New-Item -ItemType Directory -Path $terminalLicenseDirectory -Force | Out-Null
Copy-Item -LiteralPath $terminalLicenseSource -Destination (Join-Path $terminalLicenseDirectory "VirtualTerminal-Apache-2.0.txt")

& $vpk pack --packId "com.waypoint.connectionmanager" --packVersion $version `
    --packDir $publishDir --mainExe "WayPoint.ConnectionManager.exe" --packAuthors "WayPoint" `
    --packTitle "WayPoint Connection Manager" --releaseNotes (Join-Path $root "RELEASE_NOTES.md") `
    --icon (Join-Path $root "assets\waypoint.ico") --outputDir $releaseDir `
    --runtime "win-x64" --shortcuts "StartMenuRoot" --instLocation "PerUser"
if ($LASTEXITCODE -ne 0) { throw "WayPoint installer packaging failed." }

$updateFeed = Join-Path $releaseDir "releases.win.json"
$updatePackages = @(Get-ChildItem -LiteralPath $releaseDir -Filter "com.waypoint.connectionmanager-*-full.nupkg" -File)
if (-not (Test-Path -LiteralPath $updateFeed -PathType Leaf) -or $updatePackages.Count -ne 1) {
    throw "Velopack did not generate the GitHub update feed and full package required by in-app updates."
}

Get-ChildItem -LiteralPath $releaseDir -File | Select-Object Name, Length
