# WayPoint completion checklist

## Current source 0.2.5

- [x] Keep the SSH-specific WPF terminal control out of the shared session visual tree and instantiate it only when a non-null SSH terminal session exists. This avoids constructing an unrelated control during RDP tab startup, matching the observed WPF parse failure.
- [x] Make fatal dispatcher-error handling instance-bound and mark the exception handled before showing the native diagnostic dialog, preventing a secondary shutdown exception from masking the initial XAML failure.
- [x] Restore and build Release with zero warnings or errors; the full workspace smoke suite passed. Windows denied the dangling-symlink case, while its ordinary temp-sentinel check passed.
- [x] Build and verify the 0.2.5 portable ZIP against the exact allowlist, locked dependency licenses, bundled documentation, checksum and executable version 0.2.5.0.
- [x] Build the unsigned per-user installer and Velopack package/feed.
- [x] The user verified that an RDP connection opens successfully with the 0.2.5 candidate.
- [x] Create the 0.2.5 source archive and publish the stable GitHub release with source, portable, installer and updater assets. All 18 distributed files include SHA-256 checksums.
- [ ] The live RDP verification was user-side; Azure multi-user, Windows display edge cases, live SSH and installer install/uninstall validation remain owner-side checks.

## Historical source 0.2.4 features

- [x] Add a searchable, status-filterable, row-virtualized SQL import preview with ready, existing, duplicate-in-file and invalid states. Hide password values, import only ready rows, and recheck identity in the existing serializable SQL transaction.
- [x] Share duplicate-identity normalization between preview and writer; preserve SSH username case sensitivity and include RDP domain. Add smoke coverage for row-level parse errors, fixed-host templates, identity rules and final counts.
- [x] Replace SSH line entry/output with a VT terminal in embedded and detached sessions. Send terminal input and resize updates over WayPoint's existing verified SSH.NET ShellStream; retain the saved known_hosts trust path, scrollback, ANSI screen controls and Ctrl+Shift+C/V.
- [x] Preserve the new terminal dependency's Apache license in notices and the portable/installer packaging workflow.
- [x] Add Tools duplicate-hostname scan with progress, virtualized results, explicit keep/remove preview, local recycle-bin rollback, and SQL rowversion-scoped archival in one transaction.
- [x] Align all connection property text fields to the left and label the host field “Hostname”.
- [x] Add smoke coverage for case-insensitive hostname grouping, cross-protocol matches, keeping the first tree entry, local bulk recycle, restore, and the SQL mutation coordinator path.
- [x] Locked restore and Release win-x64 build passed with zero warnings or errors. The workspace smoke suite passed; its only skip was a dangling-symlink case unavailable under current Windows permissions.
- [ ] Manually verify the duplicate-check progress/results dialogs and property-field alignment in light and dark themes, then test recoverable SQL duplicate cleanup on an isolated prepared database.
- [ ] Manually verify interactive full-screen SSH programs, clipboard shortcuts and resize behavior against an owner-approved SSH test host. No live host was used during this implementation.

## Historical release 0.2.4

- [x] Consolidate the import preview, interactive SSH terminal, duplicate-hostname review and connection-properties alignment into the 0.2.4 release summary.
- [x] Update the application version, installation/download links and release documentation for 0.2.4.
- [x] Restore locked dependencies and build Release with zero warnings or errors.
- [x] Build and verify the 0.2.4 portable ZIP against the packaging script allowlist, locked dependency licenses, bundled documentation, checksum and executable version 0.2.4.0.
- [x] Build the unsigned per-user installer and Velopack full package/feed; generate SHA-256 sidecars for every distributed asset.
- [x] Create the 0.2.4 source archive and publish the stable GitHub release with source, portable, installer and updater assets. All 18 release assets have SHA-256 sidecars.
- [ ] Manually verify duplicate-check dialogs and property alignment in light and dark themes; test recoverable SQL duplicate cleanup on an isolated prepared database and SSH behavior against an approved test host. Azure multi-user, Windows display and installer install/uninstall checks remain owner-side validation.

## Historical source 0.2.3

- [x] Consolidate the compact hamburger ribbon, SQL/mRemoteNG workspace and import workflows, multi-user tree refresh, and SSH first-use trust into the 0.2.3 release summary.
- [x] Make SSH terminal output follow new lines, process ANSI clear-screen sequences, and support Ctrl+Shift+C copy / Ctrl+Shift+V paste in docked and detached sessions.
- [x] Publish stable source, portable, installer and updater assets with SHA-256 sidecars: https://github.com/RavenWearne/WayPoint-Connection-Manager/releases/tag/v0.2.3.
- [ ] Validate live SSH, Azure multi-user, Windows display and installer install/uninstall workflows.

## Historical source 0.2.2

- [x] Allow password-bearing SQL imports to keep the workspace's authenticated connection-list key, including mRemoteNG's public default; encrypt through WayPoint's authenticated row-bound envelope and leave the root marker unchanged.
- [x] Read WayPoint authenticated credential envelopes when the public default key is active, without deriving a credential key on legacy-only default-key refreshes.
- [x] Preserve optional key rotation for live and archived credentials, including envelopes created under the default key.
- [x] Explain in the import confirmation and user guide that the public default remains publicly known and is unchanged by import.
- [x] After SQL import, clear search/filter state, expand imported folder paths, select the first imported connection and report imported/duplicate counts. Add smoke coverage for visibility and the confirmation summary.
- [x] Implement OpenSSH known_hosts first-use trust: display the SHA-256 fingerprint, save accepted public host keys to the current user's `.ssh/known_hosts`, automatically verify later connections, and reject changed or revoked keys. Keep explicit per-connection pins optional.
- [x] Locked restore and Release solution build passed with zero warnings or errors. Workspace smoke tests cover OpenSSH plain/hashed known_hosts entries, nonstandard ports, accepted-key persistence, refused first-use trust, and changed/revoked key rejection. No SQL schema or integration changes were made.
- [x] Build and verify the 0.2.2 portable ZIP: six-entry allowlist, exact locked SNI license, published-file hashes, documentation and executable version 0.2.2.0. Generate the unsigned per-user installer, Velopack feed/package and SHA-256 sidecars.
- [x] Create the 0.2.2 source archive and publish the stable GitHub release with prior notes retained: https://github.com/RavenWearne/WayPoint-Connection-Manager/releases/tag/v0.2.2. All 18 release assets and SHA-256 sidecars were uploaded.
- [ ] Manually verify the first-use prompt, accepted key persistence and changed-key rejection against an owner-approved SSH endpoint. The file format was recognized by Windows OpenSSH `ssh-keygen`; Azure/multi-user and install/uninstall checks remain owner-side validation.

## Historical source 0.1.45

- [x] Add the compact hamburger navigation and reduced-height command ribbon, center ribbon labels and icons, and use one connection-tree expand/collapse control.
- [x] Keep connection import in the File menu only; explain when a read-only or unprepared SQL workspace cannot import.
- [x] Fix SQL import's out-of-order duplicate-scan reads by using buffered column access. The approved isolated SQL integration run verified insert, duplicate skip count, folder reuse, transaction rollback, and cleanup.
- [x] Update the smoke suite to use explicit fixtures for behaviors that formerly relied on demo data. Full smoke suite passed.
- [x] Restore locked dependencies and build the Release solution with zero warnings or errors. The workspace smoke suite and SQL integration suite passed; SQL checks were limited to the approved `WayPointMRemoteTestDb`.
- [ ] Manually inspect ribbon resize, menu animation, caption alignment, and light/dark behavior on Windows at narrow and wide window sizes.
- [ ] Continue the hosted SQL CI, Azure multi-user, live endpoint/display, code-signing, and installer install/uninstall validation gates.
- Distribution assets for the 0.1.45 GitHub release: `WayPoint-0.1.45-source.zip`, `WayPoint-0.1.45-win-x64-portable.zip`, `WayPoint-0.1.45-win-x64-Setup.exe`, `com.waypoint.connectionmanager-0.1.45-full.nupkg`, and Velopack metadata with SHA-256 sidecars. Installer remains unsigned; interactive installation/uninstallation is unverified.

## Historical source 0.1.35

- [x] Fix the SQL folder/connection move refresh error and preserve selection during WPF selection notifications.
- [x] Add natural alphanumeric sorting for local and SQL sibling groups, using the existing transactional SQL move procedure and rowversion checks.
- [x] Add timer-driven drag auto-scroll at the connection tree's top and bottom edges; update the drop preview as rows scroll.
- [x] Compile the full Release solution with zero warnings or errors. This release task did not run the test suites or connect to a database.
- [x] Build the 0.1.35 self-contained portable ZIP and unsigned per-user installer; verify the app version, portable allowlist, exact locked SNI license, checksum sidecars, and installer signature status. Installer install/uninstall remains untested.
- [x] Prepare the public 0.1.35 source archive from the tagged source commit and provide its checksum sidecar.
- [ ] Continue the Azure, hosted CI, live endpoint/display and installer install/uninstall validation gates.

## Historical source 0.1.34

### Code-review remediation and current verification

- [x] Re-run H15 VNC close/cancellation coverage and VNC framebuffer, rectangle and persistent-Zlib bounds on 0.1.34; the full smoke suite passed. Verify teardown on a real VNC endpoint during Windows endpoint testing.
- [x] Verify SQL archive identity/collation, computed-column schema checks, fractional/out-of-range port handling, cross-auth credential preservation and Quick Connect gateway dependency behavior in current smoke coverage. Computed-column rollback remains in hosted disposable SQL CI.
- [ ] Build and run the GUID-scoped SQL CI harness on its hosted Windows runner, including timeout cleanup and the 50,000/50,001-row boundary case.
- [x] Verify async search latest-wins/cancellation, snapshot isolation, selection/mode preservation and the 50,000-row diagnostic. A Windows dispatcher/UI responsiveness check is still required before claiming interactive responsiveness at that scale.
- [x] Verify backup recovery-path protection and journal recovery. Ordinary temp-sentinel and recovery regressions pass; Windows denied dangling-symlink creation, so that specific probe was skipped.
- [ ] Verify the shared ComboBox opens only from its arrow and the custom message-dialog × closes with the correct result on Windows.
- [ ] Review Microsoft SNI redistribution terms before sharing a package outside the authorized test environment. The packager copies and verifies the exact runtime license, but retained ZIPs predate that seven-entry allowlist and are not current packages.

- [x] Bind Windows Credential Manager RD Gateway passwords to the effective gateway/account identity; do not auto-migrate legacy gateway credentials without a verifiable identity.
- [x] Preserve SQL tree mode on same-workspace refresh and qualify live sessions by their originating workspace so duplicate record IDs cannot reconnect into a different server/database. Protocol connection dialogs capture their source identity, so startup SQL reconnect cannot attach a pending local connection under a same-ID SQL record or add it to the wrong workspace's recent list; SQL and local credential changes are skipped when the active workspace changed during a connect.
- [x] Persist local connection/recycle-bin profiles through an explicit allowlisted DTO; verify legacy JSON compatibility, nested settings round-trip, and exclusion of runtime credentials. Keep SQL-decrypted credentials in `SqlWorkspaceCredentialStore`, keyed by workspace identity and connection ID, out of SQL connection profile nodes; pass new SQL create credentials through a separate write-only input. Keep unremembered local gateway passwords in a workspace/connection-scoped transient cache, invalidated on target/workspace changes and deletion. Separate protocol tabs into `ConnectionSession`; keep password fields, transport controls, terminal buffers and tab state out of connection profiles. Extract SQL tree loading/root-key resolution, refresh/poll and create/edit/move/delete/restore coordination behind injectable UI-independent services; smoke-test remembered, rejected, default and prompted root-key paths plus refresh success and stale-workspace outcomes. SQL tree publication remains in the WPF view-model layer.
- [x] Prevent superseded startup/manual SQL connection attempts from publishing stale workspace state; choosing a local workspace, closing the app, or disabling SQL startup reconnect also cancels in-flight schema/tree reads. Closing now advances the workspace generation so late SQL mutation completions cannot start post-write tree reloads against a closed window. Cancellable latest-request and exclusive-operation gates abort superseded SQL schema/tree reads and revision polls; dialog closure also cancels connection-list key verification before a new SQL connection write. Delayed async-read smoke coverage verifies replacement, workspace invalidation and stale-completion isolation. A shared workspace-generation gate prevents delayed SQL mutation completions from starting a tree reload after a workspace switch, with smoke coverage for stale and current continuations. The SQL archive dialog now discards a stale initial list load and closes if its restore finishes after a workspace switch; a generation-guard smoke check covers the stale publication case. `SqlWorkspaceRefreshCoordinator` owns manual and timer refresh operation gates and stale-generation checks; `MainWindow` handles presentation and diagnostics through callbacks. The same-ID startup-reconnect/protocol-session case now preserves source identity; deeper WPF dialog/poll interleavings remain for owner validation.
- [x] Prevent stale SQL startup/manual-connect failures from overwriting a newer workspace status; bind create-time connection-list key verification to its captured profile, SQL password and workspace generation; reject stale property-dialog saves. Delayed end-to-end UI interleaving coverage remains open.
- [x] Publish the active SQL profile, SQL login password and connection-list key through an atomic immutable context store; use compare-and-swap for credential updates, and reject stale key verification or rotation across workspace switches. Smoke-test same-workspace rotation races, stale updates and clearing. End-to-end WPF dialog/poll interleavings remain open.
- [x] Bind every SQL-loaded row and archive batch to a normalized server/database identity and reject cross-workspace update, move, delete, create-parent and restore references before connecting; smoke-test same-ID/same-rowversion collisions and verify SQL-read identities. Delayed WPF load/write/poll publication tests remain open.
- [x] Verify SQL tree reader accepts exactly 50,000 records and 256 levels, and rejects the next row or tree level.
- [x] On the approved isolated SQL fixture, create/read a chain at depth 256, reject depth-257 create/move operations without mutation, and remove the fixtures.
- [x] On the approved isolated SQL fixture, inject a missing required unique index immediately before prepared-contract validation; verify rejection and transactional rollback restore the prior ready schema.
- [x] Pause isolated SQL loads after row materialization and verify concurrent create, edit and delete commits wait for the snapshot revision read and become visible on the next poll; reversed UI-refresh completion cases remain open.
- [x] Fault-inject a restore error followed by rollback failure; verify startup recovery uses the retained journal and backup to restore every prior workspace file byte-for-byte.
- [x] Make SQL-password remembering optional, remove the current profile's saved SQL password when disabled, and keep Test Connection from persisting an unvalidated target.
- [x] Route SQL discovery and reads to the writable primary to match writes.
- [x] Replace the full-table SQL revision poll with schema v5's singleton revision row and set-based `tblCons` trigger; verify direct SQL writer detection, permission checks, snapshot consistency and revision rollback on the approved isolated database.
- [x] Bound streamed SQL tree materialization by row count, per-field text size, and aggregate text memory; query lengths before copying through a cleared pooled buffer, and reject providers that cannot stream lengths safely. Verify with the actual SqlDataReader integration path and smoke cases for overflow and unsupported readers.
- [x] Coalesce SSH/Telnet output into a 64 Ki-character dispatcher pump with a 50 ms minimum update interval; smoke-test burst cadence and ensure closing drops queued drains, then detach output handlers when embedded tabs or detached terminal windows close. Live-endpoint responsiveness remains external validation.
- [x] Bound Telnet subnegotiation frames and deadlines, and avoid echoing repeated accepted or rejected option negotiations; verify with loopback frames.
- [x] Close the application after an unhandled UI dispatcher exception rather than continue with unknown state; fatal shutdown bypasses the normal keep-open prompts and has a bounded RDP teardown path; expose a redacted diagnostic correlation reference; dispose SSH transports and unbind partial protocol callbacks if session attachment fails; establish detached SSH/Telnet resource ownership before fallible WPF construction and attempt every cleanup action even if one fails; keep connected sessions usable when recent/activity metadata writes fail; catch unexpected SQL archive-list refresh errors at the dialog operation boundary; prevent SQL create and property dialogs from closing while a write is pending; show unexpected local RDP diagnostic failures as a recoverable redacted result. Smoke-test that the reference is present and secrets remain omitted, and fault-inject detached cleanup/disposal/reporting. Fatal shutdown policy is smoke-tested; real native RDP teardown and WPF save-failure interaction checks remain for Windows validation.
- [x] Transfer embedded ActiveX control ownership to its session before fallible setup; on failed multi-monitor session registration, stop the untracked MSTSC process with a bounded graceful/forceful cleanup and remove its temporary credential profile. Smoke-test process retirement and profile deletion; native ActiveX fault recovery remains a Windows endpoint check.
- [x] Inject a SQL tree-read failure after a committed create; verify the saved row survives, the next read resynchronizes it, and cleanup archives the unique live fixture row.
- [x] Add a safe user-confirmed application exit path if an RDP ActiveX control never retires; same-connection reconnect times out without creating an overlapping control. Real native-control fault and exit behavior still needs Windows verification.
- [x] Correct SQL inheritance submission shorthand, add credential/session/streaming regressions, and document Windows SDK RDP interop build prerequisites.
- [x] Map mRemoteNG server-authentication values through SQL, XML, templates, folder inheritance, embedded RDP and multi-monitor profiles; normalize legacy `NoAuth`/unknown values to required authentication.
- [x] Add privileged SQL connection-list key rotation for live and archived credentials, root marker update, scoped rowversion/archive-ID updates, and atomic audit; verify create/update credential writes authenticate the current root marker under the shared transaction lock, and reject stale keys. Isolated SQL probes verify conversion, rollback, cancellation, stale-key rejection, and fixture cleanup.
- [x] Add a GitHub-only disposable-database credential-rotation success case using synthetic legacy credentials in both live and archived rows; assert root-marker replacement, all six values decrypt under the new key, and rotation audit entries are written. The case compiles but awaits hosted execution.
- [x] Add a GitHub-only permission-denied key-rotation case on a disposable database; a no-login principal can update live rows but is denied archive updates, and the test asserts SQL error 229 plus rollback of the root marker, live/archive credentials, audit and revision. The case compiles but awaits hosted execution.
- [ ] Run both credential-rotation cases on the hosted disposable database, then test per-user key provisioning and recovery through the approved secure channel. The onboarding/recovery procedure is documented. Cancellation immediately before commit now rolls the complete operation back on the approved fixture. Do not commit a whole-fixture rotation on the populated approved test DB.
- [x] Add 5,000/50,000-row synthetic SQL read/map timing coverage and remove per-cell async null checks from bounded materialization; record read-only tree-load and scoped create/edit/move/archive-delete/restore timing baselines on the approved LocalDB fixture. Representative large SQL/network, concurrent mutation and UI responsiveness measurements remain open.
- [ ] Re-run Windows UI, real RDP/SSH endpoint and Azure listener checks; these changes have only been build/smoke/isolated-SQL verified.
- [ ] Verify trusted/untrusted RDP certificate prompts and separate RD Gateway credentials on authorized Windows endpoints.
- [x] Build the historical 0.1.34 self-contained win-x64 portable ZIP and per-user installer. Direct inspection verified its seven-file allowlist, exact locked SNI license, sidecar, entry hashes, executable version, and Velopack payload notices/license. The PowerShell verifier could not run under the effective Restricted policy. Installer is unsigned and install/uninstall was not tested.

### Completed in the source audit

- [x] Roll back detached-session tracking if WPF refuses to show a detached session window; make close/untrack idempotent. The presenter smoke check forces show failure and confirms window close, registry cleanup and preservation of the original exception.
- [x] Establish detached SSH/Telnet resource ownership before fallible WPF setup; on setup/show failure, detach handlers and dispose output pumps/transports through an idempotent cleanup sequence that continues after individual failures. Smoke checks inject resource-disposal and diagnostic-reporting failures and verify each later cleanup action runs exactly once. Actual endpoint behavior remains owner validation.
- [x] Extract detached-window membership and workspace-qualified lookup into `DetachedSessionWindowRegistry`, leaving WPF creation in `MainWindow`; preserve idempotent registration/unregistration on normal close and failed show. Smoke coverage checks workspace-qualified lookup, count updates, normal close, repeated untracking and injected show failure.
- [x] Extract SQL manual refresh and automatic revision polling, shared single-operation coordination, and stale workspace checks into `SqlWorkspaceRefreshCoordinator`; inject the revision reader and keep presentation callbacks in `MainWindow`. Smoke coverage checks manual success/recoverable errors, revision changes, unchanged-revision skipping, forced retry after a failed refresh, and stale manual/poll success/failure suppression.
- [x] Extract SQL create, edit, move, delete and restore orchestration into `SqlWorkspaceMutationCoordinator` with an immutable captured context, injectable writer and refresh callback; verify successful refresh, refresh failure after a committed write, writer failure without refresh, stale start rejection, and workspace switch during an in-flight write with fake-writer smoke checks. Release build and workspace smoke suite pass; WPF presentation fault injection remains a Windows validation item.
- [x] Reduce key-rotation verification round trips to one scoped query per affected live/archive row while checking every changed field and rejecting missing or ambiguous records; retain transaction rollback on any mismatch. Release build and the approved-fixture SQL integration suite pass after this change, including both rotation rollback probes; the live row count returned to baseline.

- [x] Connected SQL trees poll the shared revision every 10 seconds, refreshing only on change while preserving selection, expanded folders, and search. Schema v5's trigger tracks WayPoint and direct SQL changes. Refresh failures keep the last good tree and suspend further SQL writes until reconnect.
- [x] Serialize the complete RDP profile, folder defaults, and inheritance metadata in WayPoint SQL options while retaining compatibility with earlier option payloads.
- [x] Validate required archive, audit, version and revision columns, schema types and sizes, nullability, indexes, archive compatibility, revision trigger state, and operator permissions before enabling writes.
- [x] Move all SQL connection mutations behind prepared database procedures; provision `WayPoint_Operators` with procedure and table-valued type rights plus explicit direct-DML denials on connection, root, update, archive, audit, version and revision tables, and verify the restricted create call and permission boundary on the approved isolated database.
- [x] Deny operator SELECT on archived connection payloads (which duplicate encrypted credentials); expose restorable archive batch metadata through a summary-only procedure and verify permission/readiness behavior on the approved isolated database.
- [x] Batch subtree deletes through one stored procedure/TVP call that revalidates scoped IDs and rowversions, then archives, deletes and audits atomically; migrate the isolated schema to version 5.
- [x] Write new SQL credentials using purpose-bound AES-GCM envelopes with PBKDF2-SHA256 and continue reading legacy mRemoteNG credentials; reject modified envelopes.
- [x] Add opt-in Windows Credential Manager storage for a root-marker-verified connection-list key, scoped to the SQL workspace and current Windows account, with a forget action; never persist the public mRemoteNG default key.
- [x] Implement transactional migration/rotation for legacy live and archived credentials, including root-marker replacement and audit; verify every converted value and both injected failure and cancellation rollback on the approved fixture. New envelopes cannot be read by mRemoteNG.
- [x] Present uncertain SQL commit results as unknown and instruct users to refresh and inspect records before retrying.
- [x] Add integration assertions for full SQL RDP/folder settings round-trip and archive restoration, plus smoke checks for revision-token detection and refresh-state preservation.
- [x] Preserve cached SQL RDP session credentials across unrelated refreshes; invalidate them if the connection protocol, endpoint, effective credentials, or effective RDP gateway settings change.
- [x] Remove prior product branding from the application identity; new workspaces and Credential Manager entries use WayPoint identifiers while preserving access to existing local data and saved credentials.
- [x] Add offline SQL schema metadata readiness checks for an empty schema, unsupported mRemote structure, missing options/rowversion/index/archive support, and incompatible archive columns.
- [x] Validate canonical mRemoteNG base column types, sizes, nullability and identity metadata; reject missing or incompatible archive, audit, version and key metadata in smoke coverage.
- [x] Create SQL connections without cloning a donor row by supplying documented mRemoteNG defaults for legacy fields WayPoint does not expose.
- [x] Make manual SQL refresh reload the active tree; retry a failed background refresh even when the SQL revision token remains unchanged.
- [x] Test write-readiness rejection for each missing required SQL operation grant using a temporary restricted principal on the isolated LocalDB restore; verify cleanup.
- [x] Current-source Release solution build passed with zero warnings and errors; interop generation was skipped because PowerShell is Restricted and the generated wrappers are already present.
- [x] Current workspace smoke suite passed, including VNC hostile-packet cleanup, SQL schema/credential checks, backup recovery, latest-wins search, and 50,000-row synthetic diagnostics. The dangling-symlink case was skipped because Windows denied symlink creation.
- [x] Current dependency vulnerability scan reported no vulnerable packages in any solution project from the configured NuGet sources.
- [x] Add Windows CI to restore with NuGet security warnings as errors, report transitive package vulnerabilities, Release-build the solution and run workspace smoke checks. Current local build/smoke/scan passed; hosted-runner execution remains pending.
- [x] Gate Windows CI on the portable publish and package allowlist/documentation checks using a unique CI label; hosted workflow execution remains pending.
- [x] Add a dedicated CI-only LocalDB smoke project that creates and drops a random GUID-scoped instance and database, initializes an empty WayPoint schema, exercises readiness, CRUD, stale-rowversion rejection, move/archive/restore, independent concurrent writers and LocalDB restart persistence. It accepts no target overrides and cleans up only its generated resources; hosted execution remains pending. Do not run it against workstation SQL instances.
- [x] Current isolated SQL integration suite passed against the hardcoded approved LocalDB target: preparation rollback, permissions, stale-key rejection, snapshot/poll interleavings, concurrent writers, CRUD, archive/restore, mass-delete guard, and depth-256 boundaries. Credential-writing rotation and credential-archive restore probes were skipped because the fixture uses mRemoteNG's public default key; hosted disposable CI covers private-key cases.
- [x] Add a DPAPI-protected workspace restore journal, shared workspace locking for settings/templates/connection stores, and startup recovery; smoke-test byte-for-byte recovery at every replacement/deletion prefix.
- [x] Dependency vulnerability scan found no vulnerable packages from the configured NuGet sources.
- [x] Historical releases: build and verify versions 0.1.32 and 0.1.33 portable packages, checksums, executable versions, allowlists, and sanitized docs. Superseded by the current 0.1.34 package.
- [x] Correct mojibake in dynamic menu, connection description, and session status text discovered during source review.
- [x] Generate RDP COM metadata from the installed Windows type library at build time, embed required interfaces in WayPoint, and remove the undocumented checked-in interop binary.
- [x] Review PerMonitorV2 manifest, keyboard shortcuts, focus visuals, and automation names/labels in source; user confirms light and dark appearance.
- [x] Build and inspect the historical 0.1.34 self-contained win-x64 portable ZIP and per-user installer. The current release assets are listed below.

### Remaining work that can be done offline

- [x] Create an owner-validation portable package from the then-current source for Windows/Azure checks; its artifact is retained as an earlier snapshot after the stale-key credential-write fix.
- [x] Historical owner-validation snapshot with the VNC shutdown fix and Windows guide: `artifacts/WayPoint-0.1.34-owner-testguide-win-x64-portable.zip`, SHA-256 `CCDD81B21940C70AECFF4BE3B79791CF63225FDC9C7E1CEFCFD751650F245B3D`. Its then-current six-file allowlist was verified at creation. It predates the current verifier and is not a current or final package.
- [x] Document RDP interop generation provenance; embed COM metadata so the generated wrapper is not redistributed as a separate DLL. A clean-output Release build regenerated the wrapper successfully with the documented AxImp prerequisite; a separate clean-machine build remains unverified. Third-party notices are included in the portable build.
- [x] Capture the 0.1.35 release source as a clean, reproducible commit on the public repository's main branch.

### External validation gates

See [WINDOWS_VALIDATION_GUIDE.md](WINDOWS_VALIDATION_GUIDE.md) for the owner test steps and current package identity.

- [ ] Verify SQL live refresh with two independent WayPoint users on an isolated Azure database copy.
- [ ] Validate independent SQL principals, audit attribution, concurrent edits/moves/deletes/creates, stale conflicts, least privilege, and network interruption recovery on that copy.
- [ ] Validate empty-database initialization on an authorized isolated SQL Server.
- [ ] Verify RDP multi-monitor layout, gateway, credential reuse, and rapid reconnect on the user's Windows setup.
- [ ] Verify runtime keyboard/accessibility behavior and per-monitor scaling on the supported Windows displays; light and dark appearance is user-confirmed.
- [ ] Trusted RDP signing certificate required to suppress Windows' resource-sharing prompt while retaining redirection.
- [ ] Verify the hosted Windows SQL CI job on the current revision and require build, workspace smoke, package and SQL CI checks in release branch protection.

Production database migration, production schema preparation, and simultaneous mRemoteNG writes remain out of scope.
The current per-user installer is unsigned and still requires Windows installation/uninstallation validation. A trusted installer-signing certificate is required only for signed distribution.

See PROJECT_COMPLETION_GOAL.md for the complete scope, PROJECT_AUDIT.md for the deployment summary, and CODE_REVIEW.md for detailed findings and acceptance criteria.

Current portable package: `artifacts/WayPoint-0.1.35-win-x64-portable.zip`<br>
Checksum: `artifacts/WayPoint-0.1.35-win-x64-portable.zip.sha256`<br>

Current per-user installer: `artifacts/WayPoint-0.1.35-win-x64-Setup.exe`<br>
Checksum: `artifacts/WayPoint-0.1.35-win-x64-Setup.exe.sha256`<br>
Authenticode: unsigned; install/uninstall testing remains open.

Current source archive: `artifacts/WayPoint-0.1.35-source.zip`<br>
Checksum: `artifacts/WayPoint-0.1.35-source.zip.sha256`<br>

Newest retained owner-validation snapshot (historical, not a current package): `artifacts/WayPoint-0.1.34-owner-testguide2-win-x64-portable.zip`<br>
SHA-256: `BC4FC93BD16380252D6AC9C4A2C591348F8D02C738B94082EC6E7E65BCC6FBAA`<br>
Its sidecar matches, but it has six entries and lacks the SNI license. The earlier `owner-testguide` snapshot is older; neither verifies the 0.1.35 package.

Earlier owner-validation snapshot (contains stale-key fix, predates SQL mutation coordination): `artifacts/WayPoint-0.1.34-validation-20261215-stalekey-win-x64-portable.zip`<br>
SHA-256: `081FF897EFB94B3771FA3A86ECB9F58D678E890BDC90A70B68728ED8D77C2DEC`

Earlier owner-validation snapshot (predates stale-key credential-write fix): `artifacts/WayPoint-0.1.34-validation-20261215-win-x64-portable.zip`<br>
SHA-256: `C6C0419F11930213F287CA42D809B23E07FFE4BE584B57FCCCE78A0973310F9E`

Earlier validation snapshot (predates current source): `artifacts/WayPoint-0.1.34-validation-l02-win-x64-portable.zip`<br>
SHA-256: `AC66D290590886C26BA8B8FDBEE16CE22FA943299E963BDE50674E2B0233021B`

Earlier validation snapshot (also predates current source): `artifacts/WayPoint-0.1.34-validation-current-win-x64-portable.zip`<br>
SHA-256: `39EDC52CF67D3EED1C2F02C3DD771FEB65DDD33150161ED95C60E154728B349B`

## Release 0.1.39 — native multi-monitor RDP and UI fixes

- [x] Owner confirmed live native RDP rendering across local monitors. Current tab credentials are reused directly through the embedded ActiveX control. The action does not invoke mstsc.exe, create RDP profiles, or create TERMSRV credential entries.
- [x] Physical host bounds cover all local displays, including negative coordinates. Native fullscreen enter/leave events restore the normal host. Auto-resize cannot collapse the desktop to one monitor.
- [x] Dropdown field click targets, SQL masked password retention and field padding corrected. Velopack install lifecycle handling added.
- [x] Release checkout source/project content matches the owner-tested workspace after normalizing line endings; unrelated staged workspace contents are excluded.
- [x] Release solution builds with zero warnings/errors; locked restore passes. Full workspace smoke suite passes. One pre-existing symlink check was skipped because Windows denied creation. Actual Windows control and hidden HWND geometry probes passed during implementation.
- [ ] Fresh hosted SQL/multi-user and installer install/uninstall validation remain external checks; SQL integration was not rerun for this release.
- Distribution assets: WayPoint-0.1.39-source.zip, WayPoint-0.1.39-win-x64-portable.zip, WayPoint-0.1.39-win-x64-Setup.exe, each with a SHA-256 sidecar. Installer remains unsigned.

## Release 0.1.40 — updater, responsive ribbon and RDP actions

- [x] Help > Check for updates and a configurable startup check query the public GitHub stable release. Installed copies use the Velopack feed and checksum-verified full package; portable copies open the GitHub ZIP download page.
- [x] Installed users choose whether to download, then choose Update now or Update later. Update now goes through WayPoint's normal shutdown path before applying and restarting. Update later is applied by Velopack on the next launch.
- [x] After an update restart, WayPoint removes staged .nupkg and .partial files from its own updater cache. Existing settings, workspace and credential stores remain outside the app package.
- [x] The command ribbon wraps at narrow widths and returns to one row when space is available. Tree context menus expose Open across all monitors for RDP. RDP auto-resize and startup update checks default on for new settings.
- [x] Release solution builds with zero warnings/errors. The Velopack package feed and full .nupkg are generated and included with the release assets.
- [ ] End-to-end in-app update from 0.1.40 must be verified against a later release. Existing 0.1.39 clients do not contain update-check code and must install 0.1.40 once manually.
- [ ] Visual narrow-to-wide ribbon verification and installed/portable user checks remain external. SQL/Azure multi-user and fresh installer installation/uninstallation checks remain open.
- Distribution assets: WayPoint-0.1.40-source.zip, WayPoint-0.1.40-win-x64-portable.zip, WayPoint-0.1.40-win-x64-Setup.exe and Velopack update package/feed, with SHA-256 sidecars. Installer remains unsigned.

## Release 0.1.41 — RDP credential export

- [x] RDP connection tree context menus in SQL and local workspaces expose **Export RDP and Login Details...**.
- [x] Save dialog creates one ZIP with an `.rdp` profile and `Login Details.txt`; credentials are not written to loose files. The profile prompts for credentials and contains no password directives.
- [x] The app displays a plain-text credential warning before saving. Missing credentials can be supplied for this export only and are not persisted. Temporary archive files are deleted after normal completion or failure; diagnostic messages avoid including credential values.
- [x] Release solution builds with zero warnings/errors; installer, portable archive, source archive and Velopack update assets are packaged and SHA-256 checked against the published assets.
- [ ] Owner validation of the exported ZIP and RDP launch, and fresh Windows install/uninstall, remains external. Installer remains unsigned.
- Distribution assets: WayPoint-0.1.41-source.zip, WayPoint-0.1.41-win-x64-portable.zip, WayPoint-0.1.41-win-x64-Setup.exe and Velopack update package/feed, with SHA-256 sidecars.

## Release 0.1.42 — multi-monitor RDP window behavior

- [x] RDP tree and session context menus call the action **Connect across all monitors**.
- [x] Handle the RDP ActiveX container-minimize event by minimizing the detached WayPoint window. Restoring or maximizing re-enters native fullscreen on the current ActiveX session; the session is not disconnected or relaunched.
- [x] RDP ActiveX fullscreen property is reasserted when the user maximizes after returning to windowed mode. Event subscriptions are removed during control disposal.
- [x] Release solution builds with zero warnings/errors using the already-generated Windows RDP interop wrappers.
- [ ] Owner verification of minimize, taskbar restore, maximize, return-to-windowed and multi-monitor layout on a live RDP server remains external.
- Distribution assets: WayPoint-0.1.42-source.zip, WayPoint-0.1.42-win-x64-portable.zip, WayPoint-0.1.42-win-x64-Setup.exe and Velopack update package/feed, with SHA-256 sidecars. Installer remains unsigned.

## Release 0.1.43 — documentation, SQL startup and empty workspaces

- [x] Help > Documentation opens the GitHub user guide, with a bundled guide fallback. The user guide is published with the installer and portable app.
- [x] Startup covers the initial local tree with a SQL reconnect/loading overlay until the saved SQL workspace reconnects or falls back.
- [x] New local workspaces start empty. Existing workspaces lose the old demo tree only when every persisted profile field matches the untouched built-in sample; customized trees are preserved. Cleanup uses transactional local storage and reloads data if another WayPoint process changes the workspace.
- [x] Release solution builds with zero warnings/errors; the portable archive validates its documentation and SNI license, and installer/updater/source artifacts are packaged and checksummed.
- [ ] Owner confirmation of SQL reconnect presentation, new-install empty tree, and upgrade cleanup for the untouched demo remains external. Installer remains unsigned.
- Distribution assets: WayPoint-0.1.43-source.zip, WayPoint-0.1.43-win-x64-portable.zip, WayPoint-0.1.43-win-x64-Setup.exe, update package/feed and SHA-256 sidecars.

## Release 0.1.44 - SQL hosted connection import and template credentials

- [x] Added flat JSON import for prepared SQL workspaces with template resolution, manual value overrides, relative folder-path creation/reuse, and name/protocol/host/port/username duplicate detection (RDP domain also participates; SSH usernames remain case-sensitive).
- [x] Duplicate rows already in SQL or repeated in the import are skipped without edits and counted in the completion summary. New folders and connections use the guarded create procedure inside one serializable transaction; failed imports roll back as a unit.
- [x] SQL import and template creation use the SQL workspace mutation coordinator and refresh the tree after commit. Uncertain commit and post-commit refresh outcomes direct the user not to repeat the operation.
- [x] Template creation now accepts an optional password, stores local credentials in Windows Credential Manager, and sends SQL credentials through the mRemoteNG-compatible encrypted writer. Passwords remain excluded from templates, logs, and summaries.
- [x] Added JSON format, folder, duplicate, and credential guidance to the user guide; updated release and installation documentation.
- [x] Locked dependency restore and Release application build completed with zero warnings and errors. The Windows RDP interop wrappers were generated from the installed Windows control.
- [x] The initial .1.44 package lacked isolated batch-import evidence. The .1.45 approved LocalDB run now verifies a representative insert, repeated-name skip count, folder reuse, forced rollback, and import cleanup. This does not authorize production testing.
- Distribution assets: WayPoint-0.1.44-source.zip, WayPoint-0.1.44-win-x64-portable.zip, WayPoint-0.1.44-win-x64-Setup.exe, update package/feed and SHA-256 sidecars. Installer remains unsigned.
