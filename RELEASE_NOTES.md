# WayPoint Connection Manager 0.1.34

Windows connection management with local and shared SQL workspaces.

- Embedded RDP, SSH, VNC and Telnet sessions, plus browser-based web connections.
- Hierarchical connection folders, drag and drop, search, favorites, recents and templates.
- SQL Server workspaces with migration from supported mRemoteNG databases.
- Targeted SQL create, edit, move, archive, delete and restore, with transactions, audit and conflict detection.
- Automatic database tree refresh every 10 seconds across connected WayPoint clients.
- RDP gateway options, global clipboard redirection and an action to open across all monitors.
- Light, dark and system themes, encrypted local workspace storage, Windows Credential Manager integration and backup/recovery.
- SQL readiness, recovery, protocol cleanup, search and dialog improvements.

**Migration:** back up your database before upgrading. Once prepared for WayPoint, the database must no longer be used with mRemoteNG. Returning requires restoring the pre-migration backup.

Download the Windows x64 installer, portable application or source archive from GitHub Releases. Windows packages include the .NET runtime. The installer is unsigned.

Build, smoke and isolated SQL integration checks passed. Azure multi-user, fresh-schema/private-key hosted checks, live Windows endpoint/display and install/uninstall validation remain outstanding.
