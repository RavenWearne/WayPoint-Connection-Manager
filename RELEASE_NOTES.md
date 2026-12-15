# WayPoint Connection Manager 0.1.34

SQL readiness now verifies the canonical mRemoteNG base table column types, byte sizes, nullability and identity metadata before enabling writes. The rowversion contract also checks its eight-byte size. Offline acceptance coverage rejects missing or altered base/support columns and missing required archive/version keys.

SQL create operations now supply documented mRemoteNG defaults for legacy fields WayPoint does not expose, so a new compatible database can create records without an existing protocol-matched donor row. A regression test verifies this path against the isolated restore.

Manual SQL refresh now reloads the active tree directly. After a transient background read error, polling retries the full reload even if the revision token did not change; the last good tree remains visible and SQL writes stay suspended until refresh succeeds.

Historical snapshot verification: Release build, workspace smoke suite, isolated SQL integration suite, dependency vulnerability scan and portable package checks passed for source revision `0a98dc21b768e64f49322301d112e6d5bf53c71a` and package `artifacts/WayPoint-0.1.34-win-x64-portable.zip` (SHA-256 `71D7BE3894080F00F27F43A01DE105810E36B473B4B051E852EADDF70712B870`). The current working tree contains later uncommitted remediation; this historical package and its verification do not represent or release the current tree. A new package must be built and verified after the remaining review gates pass.

Current working-tree follow-up: VNC persistent-Zlib/framebuffer/rectangle bounds; SQL archive and computed-column schema checks; GUID-scoped LocalDB CI and row-capacity boundary; strict SQL port/table validation; cross-auth credential preservation; Quick Connect dependency validation; RDP gateway input/cancellation handling; immutable tree-search snapshots; backup recovery-path protection; dialog/ComboBox hit-target fixes; and third-party notices in the installer payload. The current Release build, workspace smoke suite, and approved isolated SQL integration suite pass. A current-source self-contained win-x64 portable ZIP and unsigned per-user installer are published in the private GitHub v0.1.34 pilot release. Hosted disposable SQL CI, Azure two-user tests, Windows UI/endpoint and install/uninstall checks remain. Distributor/end-user terms still need review before external distribution.

# WayPoint Connection Manager 0.1.33

Current portable pilot build.

- Generate Remote Desktop COM metadata from the installed Windows type library at build time and embed it in WayPoint; the undocumented interop DLL is no longer checked in or packaged.
- Report the embedded COM metadata accurately in the local Remote Desktop environment check.
- Record the user's confirmation that light and dark themes look good; the native UI automation pipe remains unavailable for independent runtime review.
- Correct Unicode punctuation in dynamic menu labels, connection descriptions, and session status text.
- Clarify saved-credential handoff and Windows publisher/resource-sharing prompts for all-monitor RDP sessions.
- Correct settings navigation and current writable SQL behavior across the README, installation guide and architecture notes.

- SQL-backed connection refresh preserves the last successful tree and suspends writes if a background read fails.
- Cached SQL RDP session credentials survive unrelated tree refreshes. Changes to the protocol, endpoint, effective credentials, or effective RDP settings invalidate the cache.
- New default workspace and saved credential identifiers use the WayPoint name. Existing local workspace data and saved credentials remain available through compatibility lookup and migration.
- Smoke coverage exercises credential-cache retention and invalidation policy, SQL tree refresh state, selection, search, and folder expansion.
- Offline SQL readiness checks cover supported metadata and structural rejection paths for empty, incomplete, incompatible, and unindexed schemas.
- SQL integration coverage passes against the isolated LocalDB database for CRUD, move, optimistic conflicts, transactional rollback, archive, restore, and mass-delete guard behavior.
- SQL readiness permission checks now test every required operation against an impersonated restricted database principal; a missing grant blocks readiness before support-table reads.
- This installer is unsigned and has not been installation/uninstallation tested. Azure multi-user, production, and live remote endpoint behavior have not been validated.
