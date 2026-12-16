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

## Connecting to SQL Server

Open **Settings > Database** and enter the server, database, and authentication details. Select **Test Connection**, then **Connect to DB**. You can choose to reconnect to that workspace on the next launch. For SQL authentication, enable secure password storage if you want WayPoint to reconnect without asking for the SQL password.

WayPoint supports a shared database workspace. Prepared clients check for connection-tree changes periodically and refresh without restarting. Each user still needs the SQL permissions required for the actions they perform.

### Migrating an mRemoteNG database

Back up the database and validate the upgrade on an isolated restored copy first. Stop all mRemoteNG clients before choosing **Prepare DB for WayPoint**. After preparation, use the database with WayPoint only; it cannot be used with mRemoteNG. To return to mRemoteNG, restore the backup made before preparation.

## Remote sessions

### Remote Desktop (RDP)

Set the computer name or IP address, username, domain, and optional RD Gateway in the connection properties. Global clipboard redirection is in **Settings > Connection Defaults** and applies to current and new RDP connections after reconnecting the session. Automatic resizing can also be changed there.

Choose **Connect across all monitors** from an RDP connection or session tab to use the native multi-monitor desktop. The minimize button on the RDP connection bar minimizes the WayPoint window. Restoring or maximizing the window returns the current session to all monitors. **Ctrl+Alt+Break** switches to windowed mode; maximizing returns to multi-monitor fullscreen.

Use **Export RDP and Login Details...** in an RDP connection's context menu to create a ZIP with an `.rdp` profile and login details. The text file contains the password in plain text. Store the ZIP securely and delete it when it is no longer needed. WayPoint warns before exporting; the `.rdp` profile itself contains no password.

### SSH, VNC, Telnet, and web

SSH asks you to verify the server fingerprint the first time. Compare it with a trusted value before accepting. VNC and Telnet do not encrypt their traffic; use them only on trusted networks or through a secure tunnel. Web connections open in your browser.

## Credentials and backups

Credentials are stored separately from connection notes. When you choose to save a supported credential, WayPoint uses Windows Credential Manager. Local workspace data is protected for the current Windows user. SQL database backups are managed with SQL Server tools; local workspace backups are available in **Settings > Backup and Recovery**.

Never put passwords, tokens, or connection strings in notes, issue reports, screenshots, or unprotected files. The RDP login-details ZIP is an explicit exception and contains a plain-text password.

## Updates and help

Installed copies can check for updates from **Help > Check for updates** or automatically at startup. Choose **Update now** to apply and restart, or **Update later** to apply on the next launch. Portable copies open the release page; download and extract the new portable ZIP over the existing files.

For a problem report, open a GitHub issue and include the WayPoint version, Windows version, affected feature, and steps to reproduce. Remove passwords, tokens, server names, IP addresses, database names, usernames, and local file paths from anything you share.
