# WayPoint project audit

## Current status

Source version 0.2.0 is based on public 0.1.45. This update allows encrypted SQL credential imports to use the currently authenticated connection-list key without rotating it or requiring a new key entry. Passwords remain in authenticated WayPoint envelopes, and the reader handles those envelopes under the existing default key. That default is publicly known, so encrypted values are not confidential from someone who knows it; an optional private-key rotation remains available. Locked restore, Release build, full workspace smoke and the approved isolated SQL integration suite passed. A password-bearing import round-tripped under the approved test database's existing default key without rotation. Azure multi-user, hosted SQL CI, live endpoints, Windows UI/display and installer install/uninstall validation remain open. No production database was accessed.

The SQL tree polls the schema-v5 singleton revision every 10 seconds. A set-based `tblCons` trigger advances it in the same transaction as each insert, update or delete, including changes from another SQL client. WayPoint reloads only after a revision change and preserves search, selection, and expanded folders. A failed background refresh retains the last good tree and suspends writes. Cached RDP session credentials remain in memory across unrelated refreshes and are invalidated if protocol, endpoint, effective credentials, or effective RDP settings change. `SqlWorkspaceTreeLoader` now owns SQL tree reads and connection-list-key fallback resolution outside `MainWindow`; smoke checks cover remembered-key acceptance/rejection, confirmed default-key fallback, locked trees, and user-entered keys. Refresh updates compare-and-swap against the captured immutable workspace context so a stale read cannot replace a newer key snapshot.

The SQL writer uses targeted parameterized statements, transactions, app locks, rowversion checks, affected-row checks, same-transaction archives and audit records, and guarded restore. The schema readiness validator checks canonical mRemoteNG base columns and WayPoint support-table structures, column types/lengths/nullability/identity, indexes and keys, archive compatibility, schema version, and operator permissions. New connections no longer need a same-protocol donor record; documented mRemoteNG defaults are supplied for fields WayPoint does not expose. SQL option storage round-trips RDP profiles, SSH options, folder defaults, and inheritance. Manual refresh reloads the active tree; background refresh retries after errors while retaining the last good tree and suspending writes.

## Remaining offline work

The following offline evidence was collected for 0.1.34 and remains historical; external gates remain:

- **VNC, schema and SQL input:** current smoke cases pass for hostile framebuffer/rectangle/Zlib limits, SQL archive metadata, fractional ports and cross-auth credentials. Computed-column rollback is in hosted SQL CI, which remains pending.
- **SQL safety:** the approved isolated integration suite passes targeted CRUD, stale-key/create-update rejection, concurrency, archive/restore, refresh interleavings, and depth 256. Version 0.2.0 verifies a password-bearing import round-trip under the fixture's public default key; archive-credential restore still awaits a private-key or disposable SQL CI fixture.
- **Reader and search:** current smoke suite passes strict SQL port/table checks, immutable snapshot search and the 50,000-node diagnostic. A Windows dispatcher responsiveness check remains.
- **Local recovery and UI:** current smoke suite passes recovery-path guards and journal restore; the dangling-symlink subcase was skipped because Windows denied symlink creation. Message-dialog and ComboBox mouse/keyboard behavior still need manual Windows verification.
- **Distribution:** the packager copies the exact locked SNI runtime license and the verifier checks its hash. Microsoft's distributor/end-user terms and indemnification still require review; the RemoteViewing WPF MIT metadata versus upstream BSD-2-Clause/zlib provenance remains unresolved.
- **Release:** the 0.1.34 build, tests and self-contained portable ZIP were completed. Version 0.1.35 package identities and verification are recorded in `COMPLETION_CHECKLIST.md`.

Current test projects also lack automated UI coverage for actual multi-monitor placement, dialog interaction and drag/drop visuals. These user-visible Windows behaviors still require the owner's display validation.

The detached-window show-failure accounting gap found in `CODE_REVIEW.md` is fixed; `DetachedSessionWindowRegistry` owns window membership and workspace lookup, while `DetachedSessionWindowPresenter` rolls back failed show operations outside `MainWindow`. `DetachedSessionResourceCleanup` now attempts every SSH/Telnet handler, pump and transport cleanup action despite individual disposal/report failures, and both protocol paths guard setup before showing the window. Smoke checks verify duplicate-ID workspace isolation, count updates, normal `Closed` cleanup, idempotent untracking, injected show failure, and cleanup step continuation. The Release build and SQL refresh coordinator smoke cases pass. Live SSH/Telnet endpoint behavior and the interactive display remain owner-side Windows validation. Static keyboard/accessibility/DPI awareness review is complete; current-build interactive keyboard/accessibility and per-monitor DPI review remains an external display validation gate because the native UI automation pipe was unavailable. The user confirms the light and dark appearance is good.

The previously checked-in `MSTSCLib.dll` had no recorded source or license metadata. It has been removed. `tools/Generate-RdpInterop.ps1` now generates COM metadata from the installed Windows `mstscax.dll` type library with the Windows SDK .NET Framework 4.8 Aximp tool during build. Required interface definitions are embedded in WayPoint and the generated DLL is not redistributed separately; the Windows ActiveX control remains an operating-system dependency. Microsoft documents [generating the wrapper](https://learn.microsoft.com/en-us/dotnet/framework/tools/aximp-exe-windows-forms-activex-control-importer) and [embedding COM type information](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/how-to-add-references-to-type-libraries). Package notices state this build behavior.

## External gates excluded from this audit

- Two-user SQL live refresh, independent SQL principals, concurrency, permissions, audit attribution, and interrupted-network recovery on the isolated Azure copy.
- Execute the new successful and permission-denied credential-key rotation cases on hosted disposable SQL; verify per-user recovery/provisioning through the approved secure channel.
- Empty-database initialization on an authorized isolated SQL Server.
- Interactive RDP multi-monitor, gateway, saved-password, and reconnect validation on the user's workstation.
- Hosted Windows SQL CI on the current revision and repository branch protection requiring build, workspace smoke, package and SQL CI checks.
- Runtime keyboard/accessibility behavior and per-monitor DPI scaling on the supported Windows displays.
- Production schema preparation, migration, cutover, or concurrent mRemoteNG use.
- A trusted RDP publisher certificate is required to suppress Windows' resource-sharing prompt while retaining redirection. A signed installer requires a trusted code-signing certificate and installation/uninstallation verification.

## Historical verification evidence

The following results belong to earlier 0.1.34 snapshots. They are retained as evidence of those runs, not as verification of the current worktree.

- Latest Release solution build after SQL tree loading, refresh coordinator, and detached-window presenter changes: passed, zero warnings and errors.
- Workspace smoke suite 0.1.34: passed, including base/support metadata rejection variants, SQL tree root-key resolution, manual/background refresh success and error classification, unchanged-revision skipping, stale manual and poll success/failure suppression, detached-window workspace isolation/close cleanup, injected show failure and resource callback, SQL refresh state and credential cache invalidation policy, writer-failure handling, and post-commit refresh-failure reporting.
- SQL CI smoke project: source now creates a random GUID-scoped LocalDB instance and database, accepts no target overrides, and cleans up only those generated resources. It includes computed-column rejection, trigger readiness/repair, successful and denied credential rotation, and row-capacity boundaries. It has not been built or run on the hosted runner for the current source.
- `CODE_REVIEW.md` contains 32 findings with affected files, evidence, recommendations, acceptance criteria, severity totals, and updated local verification status.
- Isolated SQL integration suite 0.1.34: passed after credential-rotation query consolidation, including no-donor create, CRUD, stale conflict, atomic rollback, rotation failure/cancellation rollback, snapshot interleavings, two independent writers, move, archive/restore, and mass-delete guard. One preceding run exceeded a 10-second snapshot/create wait; the complete rerun passed. Final read-only catalog check confirmed 462 live rows and no remaining probe rows or temporary permission principals.
- SQL readiness permissions: passed for a temporary restricted principal across each required operation; the temporary user is removed and cleanup verified.
- Source UI text review found and corrected mojibake in dynamic menu labels, connection descriptions, and session status messages; a source scan confirms these bad sequences are gone. Static accessibility review confirms keyboard shortcuts, visible focus styling, control names/labels, and PerMonitorV2 manifest awareness; the user confirms light and dark appearance.
- Documentation review corrected obsolete Settings navigation and the old SQL read-only description. README, installation, architecture, roadmap and release notes now describe current SQL writes, sole-writer limits, refresh behavior and RDP approval prompts; the packaged README and installation guide were checked directly from the ZIP.
- NuGet vulnerability scan: no vulnerable packages reported from configured sources.
- Historical 0.1.34 portable package: `artifacts/WayPoint-0.1.34-github-pilot-win-x64-portable.zip`; SHA-256 `68ADFA58E9545BAD83C52B25199CCC96F37D62F4C61EFB0679BC3A2A5F37D771`.
- Historical 0.1.34 unsigned per-user installer: `artifacts/WayPoint-0.1.34-win-x64-Setup.exe`; SHA-256 `791C23B08D0C8C8D338F229CF5085B05E0DE3945B3E3211F076C9EA9B32B28EA`. Authenticode status is NotSigned. Neither setup installation nor uninstallation was manually validated.
- The 0.1.35 source commit and public release assets are recorded in `COMPLETION_CHECKLIST.md`; environment and license gates remain open.

Newest older owner-validation snapshot (historical): `artifacts/WayPoint-0.1.34-owner-testguide2-win-x64-portable.zip`; SHA-256 `BC4FC93BD16380252D6AC9C4A2C591348F8D02C738B94082EC6E7E65BCC6FBAA`. Its sidecar matches, but the ZIP has six entries and lacks the SNI license. Use the 0.1.35 release package instead.

These results do not establish production compatibility, multi-user Azure behavior, or live RDP endpoint behavior.
