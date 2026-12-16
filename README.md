# WayPoint Connection Manager

Manage remote connections in one Windows desktop application. Organize servers in folders, open sessions in tabs, and work locally or through a shared SQL Server database. Migrate an existing mRemoteNG database to WayPoint when you are ready to switch.

## Download

Get [WayPoint Connection Manager 0.1.41](https://github.com/RavenWearne/WayPoint-Connection-Manager/releases/tag/v0.1.41).

| Package | Getting started |
| --- | --- |
| Windows x64 installer | Install for your Windows account and launch from the Start menu. |
| Windows x64 portable ZIP | Extract and run WayPoint.ConnectionManager.exe. |
| Source ZIP | Build or inspect the application, tests and build tools. |

Windows packages include the .NET runtime. SHA-256 sidecars accompany the downloads. The installer is unsigned; Windows may show an unknown-publisher warning.

## Features

- Embedded RDP, SSH, VNC and Telnet sessions; web connections open in your browser.
- Nested folders, natural alphanumeric sorting, drag and drop with edge auto-scroll, search, favorites, recents and notes.
- Shared SQL connections with create, edit, move, archive, delete and restore.
- Fixed the SQL move refresh error affecting folder and connection moves.
- Automatic tree updates every 10 seconds, preserving search, selection and expanded folders.
- RDP gateway, redirection, clipboard, resizing and an option to open across all monitors.
- Export an RDP profile and login details together in a ZIP from an RDP connection's context menu.
- Templates, inherited folder defaults, light/dark/system themes, encrypted local storage and backup/recovery.
- GitHub update checks for installed and portable builds; installed builds stage updates and restart when requested.
- Optional saved credentials through Windows Credential Manager.

## SQL workspace

Share a connection tree through SQL Server. WayPoint can initialize an empty database or upgrade a supported existing mRemoteNG database.

1. Back up the database and validate the upgrade on a restored copy first.
2. Stop all mRemoteNG clients using the database.
3. Open **Settings > Database**, enter the server, database and authentication details, and select **Test Connection**.
4. Select **Connect to DB**. Confirm initialization for an empty database, or **Prepare DB for WayPoint** for a supported mRemoteNG database.
5. After preparation, users with the required SQL permissions can create, edit, move, delete, archive and restore connections.

**This is a one-way migration. Once upgraded, the database must no longer be used with mRemoteNG.** WayPoint adds its own schema, write procedures, change tracking and credential format. To return to mRemoteNG, restore the database backup from before migration.

Multiple WayPoint users can share the upgraded database. Clients check for changes every 10 seconds. Transactions, scoped changes and row version checks protect writes; conflicting edits require a refresh rather than silently replacing another user's work. Database preparation requires schema permissions. Ordinary users can use the prepared **WayPoint_Operators** role.

## Local workspace

Organize local connections without a SQL database. Import WayPoint JSON or readable mRemoteNG XML; XML import transfers supported hierarchy and settings, excluding passwords. Local workspace files use Windows DPAPI, and optional saved credentials use Windows Credential Manager. Encrypted local backups require the same Windows account and computer to restore.

## Documentation

- [Installation and setup](INSTALLATION.md): downloads, SQL migration, credentials, RDP and building from source.
- [Release notes](RELEASE_NOTES.md): version changes.
- [Third-party notices](THIRD_PARTY_NOTICES.md): dependency attribution.
- [Engineering records](docs/internal/): architecture, audits and validation records.

## Compatibility

RDP uses the Windows Remote Desktop control. Opening across all monitors runs natively inside WayPoint and reuses the current session credentials directly. SSH requires a verified server fingerprint. Classic VNC and Telnet traffic is unencrypted; use trusted networks or secure tunnels.

For 0.1.39, the Release solution builds with zero warnings and errors, locked dependency restore passes, and the workspace smoke suite passes (one symlink check skipped because Windows denied symlink creation). Native monitor-window geometry and Windows control configuration checks passed; the owner confirmed live RDP across the displays. SQL integration tests were not rerun for this UI/protocol update. Azure multi-user, hosted SQL and installer install/uninstall verification remain outstanding. See the engineering validation records for details.
