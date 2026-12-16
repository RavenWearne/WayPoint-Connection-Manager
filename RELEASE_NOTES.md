# WayPoint Connection Manager 0.1.44

## What's new

- **Hosted connection import:** Import flat JSON connection lists into a prepared SQL workspace. WayPoint resolves optional saved templates, applies supplied name, hostname, username, port and password values, and creates or reuses the requested folder path. Missing folder paths go to the workspace root or the folder selected with **Import connections here**.
- **Duplicate protection:** Existing and repeated imports are compared by connection name, protocol, host, port and username (plus domain for RDP). Matching records are left untouched and the completion message reports how many connections were skipped because they already exist. Folder creation and connection inserts run in one SQL transaction; a failed batch rolls back as a unit.
- **Updated templating:** Creating a connection from a template now includes an optional password field. Local passwords go to Windows Credential Manager; SQL passwords are encrypted for the mRemoteNG connection-list key before they are written. SQL template-created connections use the same guarded SQL writer as other connection changes.

Import files can contain passwords in plain text. Keep them in a protected location, do not commit them, and remove them after import. Imported SQL passwords are encrypted before storage.

## Distribution

Windows x64 installer and portable ZIP include the .NET runtime. The installer is unsigned, so Windows may display an unknown-publisher warning. SHA-256 sidecars are provided. The installer update feed and full Velopack package are attached for in-app updates.

WayPoint 0.1.39 and earlier do not contain the updater and need to install 0.1.40 or later manually once. Portable copies check GitHub and open the release page; extract the new portable ZIP over the existing app files.

## SQL migration

Back up the database and validate migration on a restored copy. After preparing an mRemoteNG database for WayPoint, stop using it with mRemoteNG. Restoring the pre-migration backup is required to return to mRemoteNG.
