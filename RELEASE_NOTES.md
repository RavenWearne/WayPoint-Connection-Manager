# WayPoint Connection Manager 0.1.42

## What's new

- **Connect across all monitors:** The command now uses matching wording in the connection tree and RDP session tab menus.
- **RDP multi-monitor window behavior:** The RDP connection bar's minimize action minimizes the WayPoint session window. Restoring or maximizing the window re-enters native multi-monitor fullscreen on the existing connected session.
- **Export RDP and Login Details:** Right-click an RDP connection in the tree and save a ZIP containing an `.rdp` connection profile and `Login Details.txt`. The profile contains no password; the text file contains the RDP password in plain text and includes a separate RD Gateway password when required. WayPoint warns before saving. Missing passwords can be entered for this export and are not saved by WayPoint.
- **In-app updates:** Installed copies check GitHub, download the release package, and offer Update now or Update later. Update now closes sessions safely, applies the package and reopens WayPoint.

## Distribution

Windows x64 installer and portable ZIP include the .NET runtime. The installer is unsigned, so Windows may display an unknown-publisher warning. SHA-256 sidecars are provided. The installer update feed and full Velopack package are attached for in-app updates.

WayPoint 0.1.39 and earlier do not contain the updater and need to install 0.1.40 or later manually once. Portable copies check GitHub and open the release page; extract the new portable ZIP over the existing app files.

## SQL migration

Back up the database and validate migration on a restored copy. After preparing an mRemoteNG database for WayPoint, stop using it with mRemoteNG. Restoring the pre-migration backup is required to return to mRemoteNG.
