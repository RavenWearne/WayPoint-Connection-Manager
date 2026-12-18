# WayPoint Connection Manager 0.2.5

## What's new

- **RDP startup fix:** Opening an RDP session no longer constructs the SSH terminal view. The SSH control is created only for an SSH terminal session.
- **Safer crash handling:** The global UI exception handler shuts down through its owning application instance and marks dispatcher exceptions handled before showing the diagnostic dialog, avoiding a secondary error that hid the original failure.

## Previous release highlights

- **Connection import preview:** Review a searchable, virtualized list of ready, duplicate and invalid JSON rows before importing. Passwords stay hidden, existing connections are skipped, and imported items appear in the tree with a clear result count.
- **Interactive SSH terminal:** Run full-screen terminal applications with live input, terminal resizing and scrollback. Output follows new lines, `clear` works as expected, and Ctrl+Shift+C / Ctrl+Shift+V provide local copy and paste.
- **Duplicate hostname review:** Scan the connection tree with progress, inspect matches and choose which duplicates to remove. SQL removals use the recoverable archive.
- **Connection properties polish:** Property text fields now align consistently at the left, and the host field is labelled **Hostname**.

## mRemoteNG database migration

Back up the database and validate preparation on a restored copy. Stop all mRemoteNG clients before selecting **Prepare DB for WayPoint**. Once prepared, the database must be used by WayPoint only; restore the pre-migration backup to return to mRemoteNG.

## Downloads

The Windows x64 installer and portable ZIP include the .NET runtime. The installer is unsigned, so Windows may show an unknown-publisher warning. SHA-256 sidecars accompany the source, portable and installer downloads. The GitHub release also includes the Velopack package and feed used by installed builds to check for updates.
