# WayPoint Connection Manager 0.1.43

## What's new

- **Online user guide:** Help > Documentation opens the user guide on GitHub, with a bundled copy available as a fallback.
- **SQL startup restore:** When reconnect-on-startup is enabled, WayPoint shows a SQL workspace loading screen until it connects, so the local tree is not displayed first.
- **Empty local workspaces:** New local workspaces no longer include demo connections. During upgrade, WayPoint removes the old demo tree only when the complete connection data exactly matches the untouched built-in sample; customized local workspaces are preserved.
- **Portable documentation:** The User Guide is included in the installer and portable package.

Previous features include native multi-monitor RDP sessions, minimize/restore behavior, RDP login export, and in-app updates. See the user guide for setup and usage details.

## Distribution

Windows x64 installer and portable ZIP include the .NET runtime. The installer is unsigned, so Windows may display an unknown-publisher warning. SHA-256 sidecars are provided. The installer update feed and full Velopack package are attached for in-app updates.

WayPoint 0.1.39 and earlier do not contain the updater and need to install 0.1.40 or later manually once. Portable copies check GitHub and open the release page; extract the new portable ZIP over the existing app files.

## SQL migration

Back up the database and validate migration on a restored copy. After preparing an mRemoteNG database for WayPoint, stop using it with mRemoteNG. Restoring the pre-migration backup is required to return to mRemoteNG.
