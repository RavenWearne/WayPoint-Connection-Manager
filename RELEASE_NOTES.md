# WayPoint Connection Manager 0.1.35

## Changes

- Fixed the SQL move refresh error affecting folder and connection moves. The tree now refreshes after a successful move without losing its selection state.
- Added natural alphanumeric sorting for local and SQL connection trees. Numeric portions sort by value, so `Server 2` appears before `Server 10`.
- Added continuous tree auto-scroll when dragging near the top or bottom edge, with the insertion indicator following the list as it scrolls.
- SQL sorting uses the existing transactional, rowversion-checked move procedure; no additional database schema is required.

## Packages

Windows x64 installer and portable ZIP include the .NET runtime. The installer is unsigned, so Windows may display an unknown-publisher warning. SHA-256 sidecars are provided for downloads.

## SQL migration

Back up the database and validate migration on a restored copy. After preparing an mRemoteNG database for WayPoint, stop using it with mRemoteNG. Restoring the pre-migration backup is required to return to mRemoteNG.
