# Installation and operations

## Build prerequisites

Building from source requires 64-bit Windows, the .NET 10 SDK pinned in `global.json`, the Windows Remote Desktop ActiveX control (`%WINDIR%\System32\mstscax.dll`), and the Windows SDK **.NET Framework 4.8 tools** component that installs x64 `AxImp.exe`. The application project generates its ActiveX interop wrappers from the installed Windows control as part of the build. A .NET SDK-only environment is not sufficient.

## Current portable package

The x64 portable pilot package is built by `tools/package-portable.ps1`. See `COMPLETION_CHECKLIST.md` for the verified version, artifact path, SHA-256, and remaining validation gates. On a system where the organization's PowerShell policy permits the reviewed local script, run this from the project root:

```powershell
.\tools\package-portable.ps1 -Label owner-validation-20261215
```

This produces `artifacts/WayPoint-<version>-owner-validation-20261215-win-x64-portable.zip`. It is a validation build, not a final release package. The label must be unique for this version because the script refuses to overwrite an existing publish directory or ZIP. The script restricts labels, verifies its package allowlist, rejects database details in packaged documentation, and writes a SHA-256 sidecar.

The command does not change PowerShell's execution policy. On a machine with a `Restricted` policy, PowerShell will refuse to load the packaging script; do not add an execution-policy override. Use an organization-approved signing or script-authorization process, or obtain a package produced by the trusted CI/release process.

The portable package and the per-user x64 installer are pilot builds for controlled non-production testing. See the completion checklist for the verified artifacts and remaining SQL, Azure, Windows endpoint and licensing gates.

To remove a previously installed package, use **Settings → Apps → Installed apps** and uninstall WayPoint Connection Manager. Local workspace data is stored separately and remains after uninstall. Export connections and make a backup before removing the workspace folder. Velopack’s documented Windows installation and uninstall layout is described in its [Windows packaging guide](https://docs.velopack.io/packaging/operating-systems/windows) and [uninstall guide](https://docs.velopack.io/integrating/uninstalling).

The current per-user installer is generated with the pinned Velopack CLI for x64 Windows. It includes the .NET runtime and relies on the native RDP control supplied by Windows. It is unsigned and has not yet been installed/uninstalled in the Windows validation pass. Windows may display an unknown-publisher warning. Use only for an authorized pilot; do not treat it as a production release.

For version 0.1.34, the GitHub release assets are `WayPoint-0.1.34-win-x64-Setup.exe` (installer) and `WayPoint-0.1.34-github-pilot-win-x64-portable.zip` (portable app). Verify the published `.sha256` sidecars before sharing or installing.

## Release packaging status

The release script requires the explicit `-BuildInstaller` switch. The current pilot installer was produced with the same pinned Velopack CLI 1.2.161 and .NET SDK 10.0.405. This machine's PowerShell policy is `Restricted`, so the script was not executed and the policy was not bypassed; packaging used the reviewed CLI steps directly. Signing requires a trusted code-signing certificate.

The portable executable and installer are unsigned and have not been validated through install/uninstall testing.

## Local data and credentials

- Connections: `connections.json` in the established per-user workspace folder
- Recycle bin: `connections.json.recycle.json`
- Last valid connection-store backup: `connections.json.bak`
- Protected theme, window layout, and non-secret SQL profile fields: `settings.json` in the workspace folder
- Recent connections and activity history: protected companion files beside the connection store

Set the `WAYPOINT_HOME` environment variable to a full directory path to use a separate local profile, such as for isolated evaluation. Without it, WayPoint uses the established per-user workspace folder or the workspace selected from **File → Switch workspace**. An explicit environment variable takes precedence over the saved selection. DPAPI-protected local data is readable only by the same Windows user on the same machine. Credentials saved to Windows Credential Manager remain in that user's vault.

Connection, template, recycle-bin, recent, activity and settings metadata are encrypted at rest with current-user Windows DPAPI. Validated legacy JSON is migrated with an encrypted recovery copy. Explicit import/export files are portable JSON and contain no passwords. Keep workspace backups within access-controlled storage. RDP and SSH passwords can optionally be saved in the current Windows user's Credential Manager, scoped by connection ID, protocol, host and effective port. SQL passwords can optionally be stored in Windows Credential Manager for the current Windows user. The SSH SHA-256 server host-key fingerprint must be verified through a trusted channel before connecting.

If the connection file is invalid, WayPoint preserves an encrypted `.corrupt-*` copy and loads the last valid `.bak` when available. It will not overwrite a corrupt file that cannot be preserved. Review the startup recovery message and make an additional backup before editing recovered data.

## SQL and mRemoteNG compatibility

Settings > Database provides Test Connection and Connect to DB. Connecting loads the supported mRemoteNG hierarchy from dbo.tblCons. WayPoint prompts before initializing an empty database or adding its schema safeguards to an existing supported mRemoteNG database. Prepared SQL workspaces support targeted connection writes, archive and restore. Schema version 5 tracks `tblCons` changes in a transactionally updated revision row for low-cost live refresh. Use an isolated database copy for any multi-user trial; do not allow the mRemoteNG saver to write to the same database while WayPoint writes are enabled. The portable package contains only the application and documentation: it includes no database, BACPAC, server endpoint, saved connection profile, or credentials. For testing, use a separately provided, explicitly authorized isolated database copy. See [SQL_MULTI_USER_TEST_GUIDE.md](SQL_MULTI_USER_TEST_GUIDE.md) for the multi-user procedure.

## Protocol support and validation limits

Use **Settings > Backup and Recovery** to create an encrypted workspace backup or restore one. Restoring requires the same Windows user on the same PC, validates all files before applying them, keeps a rollback copy in the workspace directory, and restarts WayPoint.

- **RDP:** native Windows Remote Desktop ActiveX hosted in the session area; target endpoint lifecycle and Windows-version compatibility have not been verified.
- **SSH:** password authentication via SSH.NET with strict SHA-256 host-key pin validation; no authorized test endpoint has been used in this project session.
- **HTTP and HTTPS:** double-click opens the configured address in the system default browser after validating the protocol, hostname and port. Website credentials must be entered through the website; URL-embedded credentials are rejected.
- **VNC:** embedded WPF RFB 3.8 viewer supports Raw, Hextile, Copyrect and Zlib encodings. Clipboard sharing is disabled. Classic VNC authentication is limited to eight password characters, and the app warns that the current viewer does not encrypt RFB traffic. A local mock server verifies the handshake and clean disconnect; real servers and alternate authentication modes remain unverified.
- **Telnet:** embedded terminal supports basic option negotiation, terminal type/window-size responses, and line input. The app warns that Telnet traffic is unencrypted and does not save Telnet credentials. Loopback mock-server checks cover negotiation, input and output.

Run smoke checks with `dotnet run --project tests/WayPoint.SmokeTests/WayPoint.SmokeTests.csproj -c Release`. They exercise local store operations, import/export, inheritance, corrupt-store recovery, 5,000-node search/restart behavior, SSH fingerprint matching, loopback Telnet and VNC sessions, RDP teardown handoff, and SQL connection policy/schema classification. They do not replace RDP/SSH endpoint tests, VNC server interoperability, installation tests, DPI/accessibility review, or isolated SQL integration tests.
