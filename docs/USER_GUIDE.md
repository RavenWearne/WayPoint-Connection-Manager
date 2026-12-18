# WayPoint Connection Manager User Guide

WayPoint organizes remote connections in a local workspace or a shared SQL Server workspace. Connections can be grouped in folders, searched, favorited, and opened in session tabs.

## First launch

New local workspaces start empty. Use **New Connection** or **New Folder** to add your own items. Existing workspaces with the unchanged built-in demo tree are cleaned up during upgrade; WayPoint preserves any local tree that has been edited.

To add a saved connection, choose **New Connection**, select its protocol, enter a display name and host, and fill in the protocol options you need. Quick Connect starts a session without adding it to the saved tree. Use the tree context menu to edit, duplicate, favorite, move, or delete an item.

## Organizing connections

- Use folders to group connections by environment, team, or customer.
- Search filters the visible connection tree as you type.
- The tree menu can sort connections alphanumerically. Drag items between folders; the list scrolls when you drag near its top or bottom edge.
- Favorites and Recent provide shortcuts to commonly used items.
- Folder defaults can provide inherited usernames, ports, and protocol settings for child connections.
- Templates can store reusable, non-secret connection settings.

Choose **Tools > Check for duplicate connections** to scan the full tree by hostname. WayPoint groups hostnames without regard to case or surrounding spaces, regardless of protocol, username, or folder. Review the results before deleting: the first connection listed for each hostname is kept, and the others are moved to the local Recycle Bin or SQL archive. Restore removed records from **View > Recycle bin**.

## Connecting to SQL Server

Open **Settings > Database** and enter the server, database, and authentication details. Select **Test Connection**, then **Connect to DB**. You can choose to reconnect to that workspace on the next launch. For SQL authentication, enable secure password storage if you want WayPoint to reconnect without asking for the SQL password.

WayPoint supports a shared database workspace. Prepared clients check for connection-tree changes periodically and refresh without restarting. Each user still needs the SQL permissions required for the actions they perform.

### Import hosted connections

In a writable SQL workspace, open the hamburger navigation menu and choose **File > Import connections**. Import is available when the connected database is prepared for WayPoint writes. If the database is read-only or unprepared, the File menu explains what needs to be done first. Select a flat JSON array whose records can include these fields:

```json
[
  {
    "Connection Name": "Application Server",
    "Hostname": "app.example.internal",
    "Hosting Admin User": "admin",
    "Hosting Admin Password": "<password>",
    "WayPoint Connection Template": "Production RDP",
    "WayPoint Tree Directory": "Customers/Contoso/Production"
  }
]
```

Field names are case-insensitive; spaces and punctuation do not affect field matching. A template name is looked up in the current Windows user's saved templates. Values supplied in the file for connection name, hostname, username and port override corresponding template values; the template supplies the protocol and remaining settings. Without a template, a record needs a hostname and uses its optional `Protocol` value or the protocol selected in **Settings > Connection Defaults**.

Before writing, WayPoint opens a preview with searchable and filterable rows. It marks records as ready, already in SQL, repeated within the file, or needing attention. Large imports use a virtualized grid, so WayPoint only draws the visible rows. Password values are never shown. Only ready rows are sent to SQL; concurrent changes are checked again by the transaction writer. Invalid rows are reported in the completion summary and can be corrected in the JSON and imported again.

Tree directories are relative, accept `/` or `\\`, and create any missing folders. WayPoint reuses one unambiguous same-name folder under the same parent. A blank directory places the connection at the SQL tree root. A connection is considered already present when name, protocol, host, port and username match; RDP domain is included, and SSH usernames retain case sensitivity. Names, protocol, host and RDP usernames are compared without regard to case. Matches already in SQL and repeated within the file are skipped. Passwords are not part of the duplicate comparison, and skipped rows are never changed. WayPoint reports the skipped connection count. New folders and connections are inserted in one transaction; any failed insert rolls the complete batch back.

The JSON file can contain plain-text passwords. Keep it protected and out of source control, then remove it after import. WayPoint encrypts imported SQL passwords with the database's currently authenticated connection-list key and does not rotate that key. A database using mRemoteNG's publicly known default key keeps that key's existing security limitation; key rotation is optional in **Settings > Database**. The import summary and diagnostics do not include password values.

### Migrating an mRemoteNG database

Back up the database and validate the upgrade on an isolated restored copy first. Stop all mRemoteNG clients before choosing **Prepare DB for WayPoint**. After preparation, use the database with WayPoint only; it cannot be used with mRemoteNG. To return to mRemoteNG, restore the backup made before preparation.

## Remote sessions

### Remote Desktop (RDP)

Set the computer name or IP address, username, domain, and optional RD Gateway in the connection properties. Global clipboard redirection is in **Settings > Connection Defaults** and applies to current and new RDP connections after reconnecting the session. Automatic resizing can also be changed there.

Choose **Connect across all monitors** from an RDP connection or session tab to use the native multi-monitor desktop. The minimize button on the RDP connection bar minimizes the WayPoint window. Restoring or maximizing the window returns the current session to all monitors. **Ctrl+Alt+Break** switches to windowed mode; maximizing returns to multi-monitor fullscreen.

Use **Export RDP and Login Details...** in an RDP connection's context menu to create a ZIP with an `.rdp` profile and login details. The text file contains the password in plain text. Store the ZIP securely and delete it when it is no longer needed. WayPoint warns before exporting; the `.rdp` profile itself contains no password.

### SSH, VNC, Telnet, and web

On first SSH connection, WayPoint displays the server's SHA-256 fingerprint and asks whether to trust it. Choose **Yes** to save the key for this Windows user in `%USERPROFILE%\\.ssh\\known_hosts`, in OpenSSH format. You do not need to copy or enter the fingerprint; comparing it with a trusted source is an optional extra security check. Later connections check the saved key automatically. A changed or revoked key is blocked; verify a legitimate key change before updating the known_hosts entry. An optional explicit fingerprint pin remains available in connection properties.

SSH opens in an interactive VT terminal with scrollback, ANSI colors, screen clearing, full-screen terminal programs, and terminal-size updates when the WayPoint session is resized. Use **Ctrl+Shift+C** to copy a selection and **Ctrl+Shift+V** to paste. SSH host-key verification and credentials continue to use WayPoint's existing SSH.NET connection. Telnet retains its line-oriented input field. VNC and Telnet do not encrypt their traffic; use them only on trusted networks or through a secure tunnel. Web connections open in your browser.

## Credentials and backups

Credentials are stored separately from connection notes. When you choose to save a supported credential, WayPoint uses Windows Credential Manager. Local workspace data is protected for the current Windows user. SQL database backups are managed with SQL Server tools; local workspace backups are available in **Settings > Backup and Recovery**.

Never put passwords, tokens, or connection strings in notes, issue reports, screenshots, or unprotected files. The RDP login-details ZIP is an explicit exception and contains a plain-text password.

## Updates and help

Installed copies can check for updates from **Help > Check for updates** or automatically at startup. Choose **Update now** to apply and restart, or **Update later** to apply on the next launch. Portable copies open the release page; download and extract the new portable ZIP over the existing files.

For a problem report, open a GitHub issue and include the WayPoint version, Windows version, affected feature, and steps to reproduce. Remove passwords, tokens, server names, IP addresses, database names, usernames, and local file paths from anything you share.
