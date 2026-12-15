# WayPoint SQL write safety

## Current implementation

WayPoint reads the supported mRemoteNG SQL layout over encrypted TLS with certificate validation. The Database settings flow offers a connection test, schema detection, and an explicit confirmation before preparing an empty database or adding WayPoint safeguards to an existing mRemoteNG database. Partial or unrelated databases are not initialized. Schema preparation is transactional. Production preparation remains prohibited without explicit approval and a backup/cutover plan.

On a prepared database, connection record mutations use parameterized, ID-scoped SQL with serializable transactions, a transaction-scoped `sp_getapplock`, rowversion checks, affected-row validation, audit records, and same-transaction delete archives. Restore checks identifier and hierarchy conflicts. The lock serializes WayPoint writers targeting the same database. Rowversion checks detect edits based on stale rows. Other WayPoint instances do not currently receive push notifications, so users may need to refresh and retry after a conflict.

## mRemoteNG compatibility boundary

The supplied mRemoteNG 1.76.20.24669 snapshot contains 457 `tblCons` records, 122 columns, no enforced key index, rowversion, foreign key or archive/audit table. The reviewed mRemoteNG saver clears and bulk-copies the connection collection and clears root/update tables without a transaction. It does not participate in WayPoint's application lock or rowversion protocol. Therefore, concurrent writes from mRemoteNG and WayPoint are not safe. WayPoint must be the sole writer while its SQL write mode is enabled.

The supplied BACPAC schema and the installed mRemoteNG serializer differ in column count and nullability. WayPoint must not guess values for unknown required fields. The existing migration preserves the target table's observed columns and archives its row shape; only supported fields are mapped by the application. New empty databases receive the WayPoint-supported connection fields plus root marker, archive, audit and schema-version tables. This is not a promise to reproduce every mRemoteNG column or feature.

## Multi-user validation still required

The isolated test coverage already exercises targeted CRUD, rollback injection, stale rowversion conflicts, deletion safeguards and restore. Before calling multi-user deployment ready, validate two independent WayPoint users/processes against an authorized isolated database, including:

1. Simultaneous creates in one folder, and concurrent edits/moves of the same and different rows.
2. A stale user's edit/delete after another user changes or deletes the row; confirm a clear conflict and no partial write.
3. Concurrent subtree delete/restore, duplicate restore attempts, and rollback after injected audit/archive failures.
4. Different Windows/SQL principals with least-privilege permissions; verify both can perform the intended operations and that unauthorized writes fail.
5. Confirm audit attribution distinguishes the test users. Audit and archive entries now use SQL Server's authenticated `ORIGINAL_LOGIN()` identity, with the client identity only as a fallback.
6. Refresh behavior after another user makes changes, including how the UI presents stale data and retry guidance.
7. Network interruption during commit and subsequent consistency/recovery checks.

The approved test database is currently an existing populated mRemoteNG restore. Empty-database initialization and the above independent-user scenarios still need isolated integration verification. No production rollout is implied by successful tests.
