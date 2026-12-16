# WayPoint Connection Manager 0.1.40

## What's new

- **Check for updates:** Help > Check for updates checks the public GitHub release. Installed copies can download the checksum-verified Velopack package, then choose **Update now** or **Update later**. Update later applies the staged package on the next launch. WayPoint saves settings and closes active sessions safely before restarting.
- **Startup update checks:** A setting controls whether WayPoint checks GitHub at startup. It is enabled by default. Portable copies can check for releases and open the GitHub download page; replacing a portable copy remains a manual ZIP update.
- **Update cleanup:** After an update restarts WayPoint, it clears the downloaded package and partial files from the app's updater cache. Velopack also removes obsolete files during startup.
- **Responsive command ribbon:** Ribbon controls wrap onto additional rows in narrow windows instead of showing a horizontal scrollbar, then return to one row as the window widens.
- **Tree context menu:** RDP connections now include **Open across all monitors** on right-click.
- **RDP resize default:** Automatically resize RDP sessions to fit their window is on by default for new installations and settings files. A saved preference is retained.

## Distribution

Windows x64 installer and portable ZIP include the .NET runtime. The installer is unsigned, so Windows may display an unknown-publisher warning. SHA-256 sidecars are provided. The installer update feed and full Velopack package are attached for in-app updates.

Existing WayPoint 0.1.39 installations need to install 0.1.40 once from GitHub Releases. In-app updates are available for subsequent releases.

## SQL migration

Back up the database and validate migration on a restored copy. After preparing an mRemoteNG database for WayPoint, stop using it with mRemoteNG. Restoring the pre-migration backup is required to return to mRemoteNG.
