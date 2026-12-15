# WayPoint SQL multi-user pilot

Use this only with a separate Azure database copy. WayPoint must be the only application accessing it after WayPoint saves a new-format credential: mRemoteNG cannot decrypt WayPoint's authenticated credential envelope, and its saver can overwrite WayPoint changes.

Schema version 5 stores non-secret SSH and RDP options in `dbo.tblCons.WayPointOptions`, with the same column in the recovery archive. It installs database-owned procedures for create, update, move, batch subtree delete, restore, and summary-only archive listing, then provisions the `WayPoint_Operators` role with the required table-valued types. Operators cannot select archived connection payloads, which also contain encrypted credential copies. Subtree deletion validates the exact IDs and rowversions, then archives, deletes and audits the subtree set-wise in one transaction. A singleton revision table and `tblCons` trigger advance the shared change token transactionally for every insert, update or delete, so clients poll one row and detect changes made by other SQL writers. Existing prepared test databases need **Prepare DB for WayPoint migration** again to install these additions. All testers should use the same current WayPoint version.

## Prepare the copy

1. Create and verify a restorable copy of the Azure mRemoteNG database. Keep the live database unchanged and do not point WayPoint at it.
2. Use one designated database administrator to connect WayPoint to the copy and approve **Prepare DB for WayPoint migration** once. That account needs schema-change privileges for the additive rowversion, archive, audit, version, revision table and trigger objects. Confirm the existing connection count and hierarchy after preparation. Connected WayPoint clients poll the revision row every 10 seconds.
3. Add each test database user to the role created by schema preparation. Do not create separate table grants for the role:

```sql
ALTER ROLE [WayPoint_Operators] ADD MEMBER [replace_with_test_database_user];
```

Run this only on the **test copy**. Do not add operators to `db_owner`, `db_datawriter`, or another role that grants broad database mutation rights. Schema preparation grants the operator role the required reads and stored-procedure/type permissions, and denies direct table DML. Each operator should use a distinct SQL login if audit records need to distinguish people: the mutation procedures record the SQL-authenticated `ORIGINAL_LOGIN()` in audit and archive entries. The administrative account that prepared the schema should not be used for routine testing.

## Suggested user checks

- Have each user connect, verify the same tree loads, and confirm each user's authentication and permissions.
- Create a uniquely named folder and connection, then edit and move them. Confirm other connected users see the changes within the automatic 10-second refresh window without restarting.
- Open the same connection in two WayPoint instances. Save an edit in the first, then try saving the stale edit in the second. The second write should report a conflict and preserve the first change.
- Try simultaneous creates in the same folder, then test delete, recycle-bin restore and repeat-restore rejection.
- Confirm the audit actor identifies the SQL login used by each test user.
- Test automatic startup reconnect, SQL-auth password prompting or the opt-in Windows Credential Manager password flow on each Windows profile.
- If the connection list uses a private mRemoteNG password, each Windows user must enter it once. They may opt to remember it in their own Windows Credential Manager; that entry is local to that Windows account and SQL workspace and is not shared with other users. SQL settings can forget the saved key.

## Privileged connection-list key rotation

Database Settings includes **Rotate SQL connection-list key…** for a coordinated maintenance window. It requires the current connection-list key and an account with permission to read and update the live connection rows, encrypted archive payloads, root marker and audit table. Routine `WayPoint_Operators` accounts intentionally do not have those archive permissions. Use a database administrator or a separately approved maintenance principal only on a disposable test copy until a successful commit has been validated there.

Before rotating, take and verify a restorable database backup, stop all WayPoint and mRemoteNG writers, and coordinate the new key with every WayPoint user. Rotation re-encrypts live and archived credential fields and updates the root marker in one serializable transaction; an error rolls the entire operation back. The new key must be at least 32 characters. Deliver it to each user through an approved secret-sharing channel. If a user chooses **Remember in Windows Credential Manager**, it is saved only for that Windows account and SQL workspace. Losing the key can make the connection-list credentials unrecoverable.

After WayPoint writes authenticated credential envelopes, mRemoteNG cannot read or preserve those credentials. Keep mRemoteNG out of the database after migration/rotation. WayPoint verifies the supplied key against the current root marker inside the locked SQL transaction before it writes a new or changed credential; users holding a stale pre-rotation key receive an error and no credential ciphertext is committed. They must reconnect with the current key before changing saved passwords. Do not attempt a production rotation until successful commit, multi-user key distribution, recovery and restore have all been exercised on a separate disposable database copy.

## Per-user key setup and recovery

Provision the current connection-list key separately for every Windows user who needs to read SQL-stored credentials:

1. The database administrator creates or rotates to a high-entropy key of at least 32 characters. Keep it in the organization's approved secret manager and deliver it to each named user through an approved secret-sharing channel. Never put it in SQL, a WayPoint connection note, an export, email, or a shared plaintext file.
2. Each user signs in to WayPoint from their own Windows account with their own SQL login, connects to the workspace, and enters the connection-list key when prompted. Confirm that stored credentials unlock before choosing **Remember in Windows Credential Manager**. Remembering is optional and stores the key only in that Windows account's vault, scoped to the SQL workspace.
3. After a rotation, every user must verify access with the new key. If a remembered old key is rejected, use SQL Settings to forget the saved key, reconnect, enter the new key, and optionally save it again. Do not send or copy another user's Windows vault entry.

If one user loses access but the administrator still has the current key, re-share that same current key through the approved channel; the user can forget their stale local entry and enter it again. If nobody has the current key, there is no WayPoint or SQL administrator bypass that can decrypt the authenticated credential envelopes. Do not reset or delete the root marker. Recovery then requires restoring a verified pre-rotation backup together with its matching prior key, which also reverts database changes made after that backup, or accepting that encrypted connection credentials are unrecoverable. Keep an authorized backup and key custodian before every rotation.

WayPoint polls for tree changes every 10 seconds. This guide still requires a two-user test to confirm the behavior in the isolated Azure copy. Do not connect mRemoteNG as a writer to this test database while testing WayPoint writes.
