# WayPoint Connection Manager 0.2.3

## What's new

- **Compact command ribbon:** File, View, Tools and Help are grouped behind an accent-colored hamburger menu. Quick Connect and primary actions fit in a shorter ribbon, with centered labels and icons and one Expand/Collapse control for the connection tree.
- **Shared SQL and mRemoteNG migration:** Connect WayPoint to a SQL Server workspace, prepare a supported mRemoteNG database for WayPoint, and manage connections with transactional create, edit, move, archive, delete and restore operations. Connected users see database changes in the tree automatically.
- **Connection import:** Import JSON into a writable SQL workspace with saved templates, manual value overrides and nested folders. WayPoint skips existing connections, reports imported and duplicate counts, and reveals imported items in the tree.
- **SSH trust and terminal:** On first connection, WayPoint displays the SSH host-key fingerprint and can save the accepted key in the current Windows user's OpenSSH `known_hosts` file. Later connections verify it automatically and reject changed keys. The terminal follows new output, handles `clear`, and supports local clipboard shortcuts: Ctrl+Shift+C to copy selected text and Ctrl+Shift+V to paste into the command field.
- **Remote desktop workflows:** Connect across local monitors using the current WayPoint RDP session, configure automatic resizing and clipboard redirection, and export an RDP profile with login details in a single ZIP when needed.

## mRemoteNG database migration

Back up the database and validate preparation on a restored copy. Stop all mRemoteNG clients before selecting **Prepare DB for WayPoint**. Once prepared, the database must be used by WayPoint only; restore the pre-migration backup to return to mRemoteNG.

## Downloads

Windows x64 installer and portable ZIP include the .NET runtime. The installer is unsigned, so Windows may show an unknown-publisher warning. SHA-256 sidecars accompany the source, portable and installer downloads. The GitHub release also includes the Velopack package and feed used by installed builds to check for updates.
