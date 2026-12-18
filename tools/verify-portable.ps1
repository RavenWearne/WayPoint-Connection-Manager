param(
    [Parameter(Mandatory = $true)][string]$ZipPath,
    [Parameter(Mandatory = $true)][string]$PublishDirectory,
    [Parameter(Mandatory = $true)][version]$ExpectedVersion
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PortableDocumentationSafety.ps1')
Assert-WayPointDocumentationSafetyFixtures
Add-Type -AssemblyName System.IO.Compression.FileSystem
$allowed = @('WayPoint.ConnectionManager.exe', 'README.md', 'INSTALLATION.md', 'THIRD_PARTY_NOTICES.md', 'Microsoft.Data.SqlClient.SNI.LICENSE.txt', 'licenses/VirtualTerminal-Apache-2.0.txt', 'docs/USER_GUIDE.md')
$projectRoot = Split-Path -Parent $PSScriptRoot
$appAssetsPath = Join-Path $projectRoot 'src\WayPoint.App\obj\project.assets.json'
$appLockPath = Join-Path $projectRoot 'src\WayPoint.App\packages.lock.json'
if (-not (Test-Path -LiteralPath $appAssetsPath) -or -not (Test-Path -LiteralPath $appLockPath)) { throw 'NuGet restore metadata is missing; cannot verify the SNI package license.' }
$appAssets = Get-Content -LiteralPath $appAssetsPath -Raw | ConvertFrom-Json
$appLock = Get-Content -LiteralPath $appLockPath -Raw | ConvertFrom-Json
$sniPackageVersion = [string]$appLock.dependencies.'net10.0-windows7.0'.'Microsoft.Data.SqlClient.SNI.runtime'.resolved
if (-not $sniPackageVersion) { throw 'The locked Microsoft.Data.SqlClient.SNI.runtime package version was not found.' }
$packageFolders = @($appAssets.packageFolders.PSObject.Properties | ForEach-Object { $_.Name })
$sniLicenseSource = $packageFolders | ForEach-Object { Join-Path $_ "microsoft.data.sqlclient.sni.runtime\$sniPackageVersion\LICENSE.txt" } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $sniLicenseSource) { throw "The license file for Microsoft.Data.SqlClient.SNI.runtime $sniPackageVersion was not found in the restored NuGet package cache." }
$publishedSniLicense = Join-Path $PublishDirectory 'Microsoft.Data.SqlClient.SNI.LICENSE.txt'
if (-not (Test-Path -LiteralPath $publishedSniLicense -PathType Leaf)) { throw 'The published package is missing Microsoft.Data.SqlClient.SNI.LICENSE.txt.' }
$expectedSniLicenseHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $sniLicenseSource).Hash
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $publishedSniLicense).Hash -ne $expectedSniLicenseHash) { throw 'The published SNI license differs from the locked NuGet package license.' }
$terminalPackageVersion = [string]$appLock.dependencies.'net10.0-windows7.0'.VirtualTerminal.resolved
if (-not $terminalPackageVersion) { throw 'The locked VirtualTerminal package version was not found.' }
$terminalLicenseSource = $packageFolders | ForEach-Object { Join-Path $_ "virtualterminal\$terminalPackageVersion\LICENSE.txt" } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $terminalLicenseSource) { throw "The license file for VirtualTerminal $terminalPackageVersion was not found in the restored NuGet package cache." }
$publishedTerminalLicense = Join-Path $PublishDirectory 'licenses\VirtualTerminal-Apache-2.0.txt'
if (-not (Test-Path -LiteralPath $publishedTerminalLicense -PathType Leaf)) { throw 'The published package is missing the VirtualTerminal Apache license.' }
$expectedTerminalLicenseHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $terminalLicenseSource).Hash
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $publishedTerminalLicense).Hash -ne $expectedTerminalLicenseHash) { throw 'The published VirtualTerminal license differs from the locked NuGet package license.' }
$zip = Get-Item -LiteralPath $ZipPath
$sidecar = (Get-Content -LiteralPath "$($zip.FullName).sha256" -Raw).Trim()
$digest = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip.FullName).Hash
if ($sidecar -cne "$digest  $($zip.Name)") { throw 'Package checksum sidecar does not match the archive.' }
$archive = [IO.Compression.ZipFile]::OpenRead($zip.FullName)
try {
    $names = @($archive.Entries | ForEach-Object { $_.FullName })
    if ($names.Count -ne $allowed.Count -or @($names | Sort-Object -Unique).Count -ne $allowed.Count) { throw 'Package contains missing or duplicate entries.' }
    foreach ($entry in $archive.Entries) {
        if ($entry.FullName -cnotin $allowed) { throw 'Package contains an unexpected entry.' }
        $stream = $entry.Open()
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $entryHash = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
        finally { $sha.Dispose(); $stream.Dispose() }
        $published = Join-Path $PublishDirectory $entry.FullName.Replace('/', [IO.Path]::DirectorySeparatorChar)
        if ($entryHash -ne (Get-FileHash -Algorithm SHA256 -LiteralPath $published).Hash) { throw 'Archive content differs from the published file.' }
        if ($entry.FullName.EndsWith('.md')) {
            $reader = [IO.StreamReader]::new($entry.Open())
            try { $content = $reader.ReadToEnd() } finally { $reader.Dispose() }
            $findings = @(Get-WayPointDocumentationSafetyFindings -Content $content)
            if ($findings.Count -gt 0) { throw "Package documentation '$($entry.FullName)' contains unsafe content: $($findings -join '; ')." }
        }
    }
}
finally { $archive.Dispose() }
$metadata = (Get-Item -LiteralPath (Join-Path $PublishDirectory 'WayPoint.ConnectionManager.exe')).VersionInfo
if ($metadata.ProductName -ne 'WayPoint Connection Manager') { throw 'Unexpected executable product identity.' }
$fileVersion = [version]($metadata.FileVersion -replace '\+.*$', '')
$expectedFileVersion = [version]::new($ExpectedVersion.Major, $ExpectedVersion.Minor, [Math]::Max(0, $ExpectedVersion.Build), [Math]::Max(0, $ExpectedVersion.Revision))
if ($fileVersion -ne $expectedFileVersion) { throw "Executable file version $fileVersion does not match expected version $expectedFileVersion." }
Write-Output "Verified $($allowed.Count) package entries, including the locked SNI and VirtualTerminal licenses, published-file hashes, checksum, documentation and executable version $fileVersion`: $($zip.Name)"
