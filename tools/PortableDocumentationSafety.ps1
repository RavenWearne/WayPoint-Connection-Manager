function Test-WayPointDocumentationPlaceholder {
    param([Parameter(Mandatory = $true)][string] $Value)

    $normalized = $Value.Trim().Trim([char[]] @('"', "'"))
    return $normalized -match '^(?:<[^<>\r\n]+>|\[[^\[\]\r\n]+\]|\$\{[A-Za-z_][A-Za-z0-9_]*\}|\$[A-Z_][A-Z0-9_]*|\{[^{}\r\n]+\}|replace[_ -]?with[_ -]?\S+|your[_ -]?\S+|placeholder|redacted)$'
}

function Get-WayPointDocumentationSafetyFindings {
    param([Parameter(Mandatory = $true)][string] $Content)

    $findings = [System.Collections.Generic.List[string]]::new()
    $lines = $Content -split '\r?\n'
    $connectionKeyPattern = 'ConnectionString|Server|Data\s*Source|Address|Addr|Network\s*Address|Initial\s*Catalog|Database|Host|Port|User\s*ID|UID|User\s*Name|Username|Password|Pwd|Sql\s*Password|Sql\s*Pwd|Database\s*Password|Connection\s*Password|Access\s*Token|Integrated\s*Security|Trusted_Connection|Encrypt|TrustServerCertificate|Connect\s*Timeout|AttachDbFilename'
    $assignmentPattern = '(?i)(?<![\p{L}\p{N}_])(?<key>' + $connectionKeyPattern + ')\s*[:=]\s*(?<value>"[^"\r\n]*"|''[^''\r\n]*''|<[^>\r\n]*>|\[[^\]\r\n]*\]|\$\{[^}\r\n]*\}|\{[^}\r\n]*\}|[^;,\s]+)'
    $absolutePathPattern = '(?i)(?<![A-Za-z0-9])(?:[A-Z]:[\\/]|\\\\[^\\/\s]+\\[^\\/\s]+)'
    $absoluteUnixPathPattern = '(?i)(?<![A-Za-z0-9])/(?:Users|home|root|tmp|var/tmp|private/var/folders)/[^\s<>|]+'
    $ipv4Pattern = '(?<![0-9.])(?:(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])(?![0-9]|\.[0-9])'

    for ($index = 0; $index -lt $lines.Count; $index++) {
        $line = $lines[$index]
        $lineNumber = $index + 1

        if ($line -match '(?i)\bWayPointMRemoteTest(?:Db)?\b|\bLocalDB\b|\(localdb\)') {
            $findings.Add("line ${lineNumber}: internal test-database identifier")
        }

        foreach ($match in [regex]::Matches($line, $assignmentPattern)) {
            $key = [regex]::Replace($match.Groups['key'].Value, '\s+', '').ToLowerInvariant()
            $value = $match.Groups['value'].Value.Trim().Trim([char[]] @('"', "'")).TrimEnd([char[]] @('.', ','))
            $isDocumentationAddress = $value -match '^(?:192\.0\.2|198\.51\.100|203\.0\.113)\.(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])$'
            if ((Test-WayPointDocumentationPlaceholder -Value $value) -or $isDocumentationAddress) { continue }

            if ($key -in @('connectionstring', 'server', 'datasource', 'address', 'addr', 'networkaddress', 'initialcatalog', 'database', 'host', 'userid', 'uid', 'username', 'password', 'pwd', 'sqlpassword', 'sqlpwd', 'databasepassword', 'connectionpassword', 'accesstoken', 'attachdbfilename')) {
                $findings.Add("line ${lineNumber}: non-placeholder connection or credential setting")
                break
            }
        }

        if ($line -match $absolutePathPattern) {
            $findings.Add("line ${lineNumber}: absolute machine-local path")
        }
        if ($line -match $absoluteUnixPathPattern) {
            $findings.Add("line ${lineNumber}: absolute machine-local path")
        }

        foreach ($ipMatch in [regex]::Matches($line, $ipv4Pattern)) {
            $octets = @($ipMatch.Value.Split('.') | ForEach-Object { [int] $_ })
            $first = $octets[0]
            $second = $octets[1]
            $isPrivate = $first -eq 10 -or ($first -eq 172 -and $second -ge 16 -and $second -le 31) -or ($first -eq 192 -and $second -eq 168)
            $isLocal = $first -eq 127 -or ($first -eq 169 -and $second -eq 254) -or ($first -eq 0 -and $second -eq 0 -and $octets[2] -eq 0 -and $octets[3] -eq 0)
            $isDocumentationAddress = ($first -eq 192 -and $second -eq 0 -and $octets[2] -eq 2) -or ($first -eq 198 -and $second -eq 51 -and $octets[2] -eq 100) -or ($first -eq 203 -and $second -eq 0 -and $octets[2] -eq 113)
            if (($isPrivate -or $isLocal) -and -not $isDocumentationAddress) {
                $findings.Add("line ${lineNumber}: private or local IPv4 address")
                break
            }
        }
    }

    return ,$findings.ToArray()
}

function Assert-WayPointDocumentationSafetyFixtures {
    $unsafeFixtures = @(
        'Server=sql-test;Database=WayPointMRemoteTestDb;User ID=operator;Password=secret',
        'Pwd=secret-value',
        'Connect to 10.24.3.9',
        'C:\Users\Alice\AppData\Roaming\WayPoint\settings.json',
        '/home/alice/.config/waypoint/settings.json',
        '\\fileserver\profiles\connection.json'
    )
    foreach ($fixture in $unsafeFixtures) {
        if (@(Get-WayPointDocumentationSafetyFindings -Content $fixture).Count -eq 0) {
            throw 'Portable documentation safety scanner failed an unsafe-content fixture.'
        }
    }

    $safeFixtures = @(
        'This package includes no database endpoint, profile, or credentials.',
        'Server=<server>;Database=<database>;User ID=<username>;Password=<password>',
        'ALTER ROLE [WayPoint_Operators] ADD MEMBER [replace_with_test_database_user];',
        'Use 192.0.2.10 as a documentation-only example.',
        'Use Server=192.0.2.10;Database=<database> as a documentation-only sample.',
        'Save a file under <local workspace path>.'
    )
    foreach ($fixture in $safeFixtures) {
        if (@(Get-WayPointDocumentationSafetyFindings -Content $fixture).Count -gt 0) {
            throw 'Portable documentation safety scanner rejected an explicit placeholder or generic-content fixture.'
        }
    }
}
