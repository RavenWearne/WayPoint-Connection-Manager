# WayPoint Connection Manager 0.1.45

## What's new

- **Compact ribbon:** File, View, Tools and Help now sit behind an accent-colored hamburger menu that expands inline. Quick Connect and the primary actions share a reduced-height command ribbon. Ribbon icons, labels and window controls use centered geometry, and the connection tree has one control that switches between Expand and Collapse.
- **Hosted import access:** Import connections is available from the navigation menu and from a folder's right-click menu in a writable SQL workspace. New folders created from a folder context menu are nested under that folder. A read-only or unprepared SQL workspace explains why import is unavailable.
- **SQL import fix:** Fixed the SQL duplicate scan that could fail with a `SequentialAccess` column-order exception. Added an isolated integration regression for a successful import followed by a duplicate skip.
- **Template-aware imports retained:** Hosted JSON imports continue to resolve saved templates, apply supplied name, hostname, username, port and password values, create or reuse folder paths, and count matching connections that are skipped. Folder creation and connection inserts remain in one SQL transaction; failed batches roll back as a unit.

Import files can contain passwords in plain text. Keep them in a protected location, do not commit them, and remove them after import. Imported SQL passwords are encrypted before storage.

## Distribution

Windows x64 installer and portable ZIP include the .NET runtime. The installer is unsigned, so Windows may display an unknown-publisher warning. SHA-256 sidecars are provided. The installer update feed and full Velopack package are attached for in-app updates.

WayPoint 0.1.39 and earlier do not contain the updater and need to install 0.1.40 or later manually once. Portable copies check GitHub and open the release page; extract the new portable ZIP over the existing app files.

## SQL migration

Back up the database and validate migration on a restored copy. After preparing an mRemoteNG database for WayPoint, stop using it with mRemoteNG. Restoring the pre-migration backup is required to return to mRemoteNG.
