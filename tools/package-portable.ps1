param(
    [string]$Label = ''
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PortableDocumentationSafety.ps1')
Assert-WayPointDocumentationSafetyFixtures
if ($Label -and $Label -notmatch '^[a-z0-9][a-z0-9-]{0,31}$') { throw 'Label must be 1-32 lowercase letters, numbers, or hyphens.' }
$projectRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $projectRoot 'src\WayPoint.App\WayPoint.App.csproj'
[xml]$projectMetadata = Get-Content -LiteralPath $projectPath -Raw
$version = [string]$projectMetadata.Project.PropertyGroup.Version
$labelSuffix = if ($Label) { "-$Label" } else { '' }
$outputDirectory = Join-Path $projectRoot "artifacts\portable-waypoint-$version$labelSuffix-win-x64"
$zipPath = Join-Path $projectRoot "artifacts\WayPoint-$version$labelSuffix-win-x64-portable.zip"
if ((Test-Path -LiteralPath $outputDirectory) -or (Test-Path -LiteralPath $zipPath)) { throw 'This version is already packaged. Choose a new version rather than overwrite a distributed release.' }
dotnet publish $projectPath -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o $outputDirectory
if ($LASTEXITCODE -ne 0) { throw 'Portable publish failed.' }
Copy-Item -LiteralPath (Join-Path $projectRoot 'THIRD_PARTY_NOTICES.md') -Destination $outputDirectory
$guideDirectory = Join-Path $outputDirectory 'docs'
New-Item -ItemType Directory -Path $guideDirectory -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $projectRoot 'docs\USER_GUIDE.md') -Destination $guideDirectory
$appAssetsPath = Join-Path $projectRoot 'src\WayPoint.App\obj\project.assets.json'
$appLockPath = Join-Path $projectRoot 'src\WayPoint.App\packages.lock.json'
if (-not (Test-Path -LiteralPath $appAssetsPath) -or -not (Test-Path -LiteralPath $appLockPath)) { throw 'NuGet restore metadata is missing; restore the locked app project before packaging.' }
$appAssets = Get-Content -LiteralPath $appAssetsPath -Raw | ConvertFrom-Json
$appLock = Get-Content -LiteralPath $appLockPath -Raw | ConvertFrom-Json
$sniPackageVersion = [string]$appLock.dependencies.'net10.0-windows7.0'.'Microsoft.Data.SqlClient.SNI.runtime'.resolved
if (-not $sniPackageVersion) { throw 'The locked Microsoft.Data.SqlClient.SNI.runtime package version was not found.' }
$packageFolders = @($appAssets.packageFolders.PSObject.Properties | ForEach-Object { $_.Name })
$sniLicenseSource = $packageFolders | ForEach-Object { Join-Path $_ "microsoft.data.sqlclient.sni.runtime\$sniPackageVersion\LICENSE.txt" } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $sniLicenseSource) { throw "The license file for Microsoft.Data.SqlClient.SNI.runtime $sniPackageVersion was not found in the restored NuGet package cache." }
Copy-Item -LiteralPath $sniLicenseSource -Destination (Join-Path $outputDirectory 'Microsoft.Data.SqlClient.SNI.LICENSE.txt')
$terminalPackageVersion = [string]$appLock.dependencies.'net10.0-windows7.0'.VirtualTerminal.resolved
if (-not $terminalPackageVersion) { throw 'The locked VirtualTerminal package version was not found.' }
$terminalLicenseSource = $packageFolders | ForEach-Object { Join-Path $_ "virtualterminal\$terminalPackageVersion\LICENSE.txt" } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $terminalLicenseSource) { throw "The license file for VirtualTerminal $terminalPackageVersion was not found in the restored NuGet package cache." }
$terminalLicenseDirectory = Join-Path $outputDirectory 'licenses'
New-Item -ItemType Directory -Path $terminalLicenseDirectory -Force | Out-Null
$terminalLicenseDestination = Join-Path $terminalLicenseDirectory 'VirtualTerminal-Apache-2.0.txt'
Copy-Item -LiteralPath $terminalLicenseSource -Destination $terminalLicenseDestination
$allowed = @('WayPoint.ConnectionManager.exe', 'README.md', 'INSTALLATION.md', 'THIRD_PARTY_NOTICES.md', 'Microsoft.Data.SqlClient.SNI.LICENSE.txt', 'licenses/VirtualTerminal-Apache-2.0.txt', 'docs/USER_GUIDE.md')
$unexpected = @(Get-ChildItem -LiteralPath $outputDirectory -Force -Recurse | Where-Object {
    $relativePath = $_.FullName.Substring($outputDirectory.Length + 1).Replace('\', '/')
    if ($_.PSIsContainer) { $relativePath -notin @('docs', 'licenses') } else { $relativePath -notin $allowed }
})
if ($unexpected.Count -gt 0) { throw 'Unexpected publish files; package was not created.' }
foreach ($document in Get-ChildItem -LiteralPath $outputDirectory -Filter '*.md' -File -Recurse) {
    $findings = @(Get-WayPointDocumentationSafetyFindings -Content (Get-Content -LiteralPath $document.FullName -Raw))
    if ($findings.Count -gt 0) { throw "Unsafe content in packaged documentation '$($document.Name)': $($findings -join '; ')." }
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($entryName in $allowed) {
        $sourcePath = Join-Path $outputDirectory $entryName.Replace('/', '\')
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $sourcePath, $entryName, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally { $archive.Dispose() }
$digest = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash
Set-Content -LiteralPath "$zipPath.sha256" -Value "$digest  $([IO.Path]::GetFileName($zipPath))" -Encoding ascii
& (Join-Path $PSScriptRoot 'verify-portable.ps1') -ZipPath $zipPath -PublishDirectory $outputDirectory -ExpectedVersion ([version]$version)
Write-Output $zipPath
