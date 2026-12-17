# WayPoint Connection Manager 0.2.2

## What's new

- **OpenSSH-style first-use SSH trust:** WayPoint now shows the server's SHA-256 key fingerprint on first connection and offers to save the accepted public key in the current Windows user's `.ssh/known_hosts` file. Later connections verify it automatically; changed and revoked keys are blocked. No fingerprint needs to be pasted into connection properties.

## Included from 0.2.1

- **Visible SQL imports:** After a successful import, WayPoint clears the search, returns to the full connection tree, expands imported folder paths and selects the first imported connection. The completion message reports how many connections were imported and how many already existed and were skipped.

## Included from 0.2.0

- **Import SQL passwords without key changes:** Passwords included in SQL imports are encrypted using the workspace's currently authenticated connection-list key. Import does not rotate the key, change the root marker, or ask users to enter a new key.
- **Read imported credentials with the existing key:** WayPoint now recognizes its authenticated credential envelopes when the current key is mRemoteNG's public default, while keeping the current database key unchanged. Legacy-only refreshes do not derive an unnecessary WayPoint encryption key.
- **Optional key rotation remains available:** Settings can still rotate live and archived credentials to a private key when the organization chooses to do so. Rotation now also handles WayPoint envelopes written while the default key was active.
- **Clear default-key notice:** When an import includes passwords and the SQL workspace still uses mRemoteNG's publicly known default key, the confirmation explains that those stored passwords remain decryptable by anyone who knows that key. The import itself proceeds without changing it.

## Included from 0.1.45

- **Compact ribbon:** File, View, Tools and Help sit behind an accent-colored hamburger menu that expands inline. Quick Connect and the primary actions share a reduced-height command ribbon. Ribbon icons, labels and window controls use centered geometry, and the connection tree has one control that switches between Expand and Collapse.
- **Hosted import access:** Import connections is available from the File menu in a writable SQL workspace. New folders created from a folder context menu are nested under that folder. A read-only or unprepared SQL workspace explains why import is unavailable.
- **SQL import fix:** Fixed the SQL duplicate scan that could fail with a `SequentialAccess` column-order exception. Added an isolated integration regression for a successful import followed by a duplicate skip.
- **Template-aware imports:** Hosted JSON imports resolve saved templates, apply supplied name, hostname, username, port and password values, create or reuse requested folder paths, and count connections skipped as duplicates. Folder creation and connection inserts run in one SQL transaction; failed batches roll back as a unit.

Import files can contain passwords in plain text. Keep them protected and out of source control, and remove them after import. Imported SQL passwords are encrypted before storage. A database that retains mRemoteNG's public default key retains that key's existing security limitations; key rotation is optional and does not happen during import.

## Distribution

Windows x64 installer and portable ZIP include the .NET runtime. The installer is unsigned, so Windows may display an unknown-publisher warning. SHA-256 sidecars are provided. The installer update feed and full Velopack package are attached for in-app updates.

WayPoint 0.1.39 and earlier do not contain the updater and need to install 0.1.40 or later manually once. Portable copies check GitHub and open the release page; extract the new portable ZIP over the existing app files.

## SQL migration

Back up the database and validate migration on a restored copy. After preparing an mRemoteNG database for WayPoint, stop using it with mRemoteNG. Restoring the pre-migration backup is required to return to mRemoteNG.
