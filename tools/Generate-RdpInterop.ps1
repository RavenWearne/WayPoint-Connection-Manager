param(
    [Parameter(Mandatory = $true)]
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'

if (-not [Environment]::Is64BitOperatingSystem) {
    throw 'WayPoint requires the 64-bit Windows Remote Desktop ActiveX control.'
}

$windowsDirectory = $env:WINDIR
$controlPath = Join-Path $windowsDirectory 'System32\mstscax.dll'
if (-not [Environment]::Is64BitProcess) {
    $controlPath = Join-Path $windowsDirectory 'Sysnative\mstscax.dll'
}
if (-not (Test-Path -LiteralPath $controlPath -PathType Leaf)) {
    throw "Windows Remote Desktop type library not found at '$controlPath'."
}

$sdkRoots = @(
    (Join-Path ${env:ProgramFiles(x86)} 'Microsoft SDKs\Windows'),
    (Join-Path $env:ProgramFiles 'Microsoft SDKs\Windows')
) | Where-Object { $_ -and (Test-Path -LiteralPath $_) }
$axImp = $null
foreach ($sdkRoot in $sdkRoots) {
    $candidate = Get-ChildItem -LiteralPath $sdkRoot -Filter AxImp.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\AxImp\.exe$' } |
        Sort-Object FullName -Descending |
        Select-Object -First 1
    if ($candidate) {
        $axImp = $candidate.FullName
        break
    }
}
if (-not $axImp) {
    throw 'AxImp.exe for .NET Framework 4.8 was not found. Install the Windows SDK .NET Framework 4.8 tools workload.'
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$axWrapperPath = Join-Path $OutputDirectory 'AxMSTSCLib.dll'
& $axImp $controlPath "/out:$axWrapperPath"
if ($LASTEXITCODE -ne 0) {
    throw "AxImp.exe failed with exit code $LASTEXITCODE."
}

$interopPath = Join-Path $OutputDirectory 'MSTSCLib.dll'
if (-not (Test-Path -LiteralPath $interopPath -PathType Leaf)) {
    throw 'AxImp.exe completed without producing MSTSCLib.dll.'
}

Write-Host "Generated COM interface metadata from $controlPath with $axImp."
Get-FileHash -LiteralPath $interopPath -Algorithm SHA256 | Format-List
