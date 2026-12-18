# Installation and setup

## Install or run

Download version 0.2.4 from [GitHub Releases](https://github.com/RavenWearne/WayPoint-Connection-Manager/releases/tag/v0.2.4).

For feature walkthroughs, see the [WayPoint User Guide](docs/USER_GUIDE.md) or open **Help > Documentation** in the application.

Run the Windows x64 installer for a per-user installation with a Start menu shortcut. For portable use, extract the ZIP and run **WayPoint.ConnectionManager.exe**. Both packages include the .NET runtime. Verify the download against its SHA-256 sidecar. The installer is unsigned, so Windows may show an unknown-publisher warning.

Installed copies check for updates at startup by default; change this in **Settings > Updates**, or check manually from **Help > Check for updates**. Choose whether to download an available update. After downloading, choose **Update now** to close WayPoint safely, apply and restart, or **Update later** to apply the staged update the next time WayPoint starts. Portable copies open the GitHub release page; download and extract the new ZIP over the existing application files.

WayPoint 0.1.40 and later can update from **Help > Check for updates**. WayPoint 0.1.39 and earlier do not include the updater and must install 0.1.40 or later once from GitHub Releases.

Uninstall through **Windows Settings > Apps > Installed apps**. Local workspace data is stored separately; back it up before removing it.

New local workspaces start empty. This version removes the untouched built-in demo tree from existing local workspaces. If any connection or folder in that tree was edited, WayPoint preserves the entire workspace.

## SQL workspace

Open **Settings > Database**. Enter the SQL Server instance, database and authentication details, then select **Test Connection** and **Connect to DB**. SQL connections use encryption and certificate validation; configure a trusted server certificate.

WayPoint can initialize an empty database or upgrade a supported mRemoteNG database after confirmation. Back up the database, validate a restored copy, and stop every mRemoteNG client before choosing **Prepare DB for WayPoint**. Preparation requires permission to create the required schema objects.

**After upgrading, the database must be used by WayPoint only. It cannot be used with mRemoteNG.** Preparation adds WayPoint write procedures, change tracking, archive/audit support and credential formats. To return to mRemoteNG, restore the backup taken before migration.

After preparation, a database administrator can grant ordinary users membership in **WayPoint_Operators**:

```sql
ALTER ROLE [WayPoint_Operators] ADD MEMBER [replace_with_database_user];
```

Multiple WayPoint users can share the database. Tree changes are checked every 10 seconds. Writes use transactions and row version checks; refresh after a conflict before retrying.

### Importing hosted connections

From a writable SQL workspace, use **File > Import connections**. Choose the flat WayPoint JSON import format; it can reference templates saved by the current Windows user, override template name/host/username/port values, and provide relative folder paths. Matching name, protocol, host, port and username records are skipped and counted. Connection and missing-folder inserts are transactional. A JSON import containing passwords is a credential-bearing file: protect it and remove it after import. WayPoint encrypts passwords for SQL before storage.

WayPoint remembers the connected database for its next launch. Windows authentication uses your Windows account. With SQL authentication, enable **Remember SQL password securely in Windows Credential Manager** to reconnect without re-entering the password.

## Credentials and backups

Local workspace metadata uses current-user Windows DPAPI encryption. Saved RDP, SSH, VNC and SQL credentials are optional and use Windows Credential Manager. Manage them in **Settings > Credentials**. On first SSH use, WayPoint displays the server key fingerprint and asks whether to trust it. Accepting saves the key in `%USERPROFILE%\\.ssh\\known_hosts`; no fingerprint entry is required. You can compare the displayed fingerprint through a trusted channel as an extra security check.

Use **Settings > Backup and Recovery** for encrypted local workspace backups. Restoring requires the same Windows account and computer. Back up SQL databases separately with SQL Server tooling. Never put passwords in notes or exported files.

Use **File > Switch workspace** for local workspace selection. WAYPOINT_HOME can override the workspace location.

## RDP

Configure hostname/IP, username, domain and optional RD Gateway in connection properties. Global clipboard redirection is in **Settings > Connection Defaults**; reconnect active sessions after changing it.

Right-click an RDP connection or tab and choose **Connect across all monitors**. WayPoint uses the existing embedded RDP session and credentials across your displays. The session's minimize control minimizes the WayPoint window; restoring or maximizing it returns the session to native multi-monitor fullscreen. Ctrl+Alt+Break returns to windowed mode; maximizing the window re-enters multi-monitor fullscreen.

Right-click an RDP connection and choose **Export RDP and Login Details...** to save a ZIP containing an `.rdp` profile and `Login Details.txt`. The text file contains the RDP password in plain text (and a separate gateway password when configured). WayPoint warns before saving; store the ZIP in a trusted location and delete it when no longer needed. If WayPoint has no saved or active-session password, it asks for one for this export only and does not remember it. The `.rdp` profile itself contains no password.

## Build from source

Use Windows x64, the .NET 10 SDK pinned in global.json, Windows Remote Desktop ActiveX, and Windows SDK .NET Framework 4.8 tools providing x64 AxImp.exe. The build generates and embeds interop metadata from the installed Windows control.

```powershell
dotnet restore WayPoint.slnx --locked-mode
dotnet build WayPoint.slnx -c Release
& .\src\WayPoint.App\bin\Release\net10.0-windows\WayPoint.ConnectionManager.exe
```

Close running instances before rebuilding. Follow your organization's PowerShell policy for build and packaging scripts.

## Verification

Release build, workspace smoke and isolated SQL integration checks passed. Azure multi-user, fresh-schema/private-key hosted checks, live Windows endpoint/display and installation/uninstallation verification remain open. Engineering records are under docs/internal. Dependency attribution is in THIRD_PARTY_NOTICES.md.
