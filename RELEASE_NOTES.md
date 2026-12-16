# WayPoint Connection Manager 0.1.41

## What's new

- **Export RDP and Login Details:** Right-click an RDP connection in the tree and save a ZIP containing an `.rdp` connection profile and `Login Details.txt`. The profile contains no password; the text file contains the RDP password in plain text and includes a separate RD Gateway password when required. WayPoint warns before saving. Missing passwords can be entered for this export and are not saved by WayPoint.
- **In-app update from 0.1.40:** Installed copies can check GitHub, download the release package, and choose Update now or Update later. Update now closes sessions safely, applies the package and reopens WayPoint. Update later applies it on the next launch.

## Distribution

Windows x64 installer and portable ZIP include the .NET runtime. The installer is unsigned, so Windows may display an unknown-publisher warning. SHA-256 sidecars are provided. The installer update feed and full Velopack package are attached for in-app updates.

WayPoint 0.1.39 and earlier do not contain the updater and need to install 0.1.40 or 0.1.41 manually once. Portable copies check GitHub and open the release page; the new portable ZIP must be extracted over the existing app files.

## SQL migration

Back up the database and validate migration on a restored copy. After preparing an mRemoteNG database for WayPoint, stop using it with mRemoteNG. Restoring the pre-migration backup is required to return to mRemoteNG.
