# WayPoint completion goal

## Goal

WayPoint 0.2.5 source, portable and installer packages are published. This release fixes an RDP startup crash by deferring SSH-only terminal construction until an SSH session exists and hardens fatal UI-error handling. The user verified RDP connection startup on the candidate. Remaining validation gates require the owner's Azure, live SSH, Windows display and installer environments; no production service or live remote endpoint was used for this release.

## 1. Establish one accurate project status

- Reconcile `COMPLETION_CHECKLIST.md`, `PROJECT_AUDIT.md`, `README.md`, `INSTALLATION.md`, `RELEASE_NOTES.md`, and `ROADMAP.md` with the current source version and latest portable artifact.
- Remove or mark superseded historical checklist items so completed work and remaining work are clear.
- Document the RDP behavior accurately. All-monitor mode uses Windows Remote Desktop, can use credentials already saved by WayPoint, and may show Windows resource-sharing approval because no trusted RDP publisher certificate is configured.
- Correct SQL password language to reflect optional Windows Credential Manager storage.
- Keep this goal and remaining external validation gates explicit in the completion checklist.

## 2. Close source-level SQL gaps

- Complete the schema readiness validator for every required base, archive, audit, and version column, including SQL type, size, nullability, indexes, key constraints, and the permissions required by each supported operation.
- Persist every SQL-mode connection option WayPoint exposes. Complete RDP profile and folder default persistence is implemented and covered by isolated create/reload and archive/restore assertions. In particular, verify the SQL option payload and recovery archive preserve SSH host-key pins, SSH transport settings, RDP settings, and folder defaults across reload and restore.
- Handle uncertain commit outcomes distinctly from confirmed rollback. A connection loss during commit must direct the user to refresh and inspect the affected record before retrying.
- Review refresh and conflict paths so failed background refresh keeps the last good tree, retains in-memory session credentials when the associated connection inputs remain unchanged, discards them when those inputs or decrypted database credentials change, and keeps the last good tree while suspending writes after a background read failure. Offline regression coverage compares endpoint, protocol, effective credentials, and effective RDP gateway settings.
- Review CRUD and archive/restore paths against the project SQL safety rules. Keep ID-scoped parameterized statements, transaction rollback, row-count checks, concurrency tokens, single-record deletion safeguards, and same-transaction archive/audit behavior.
- Verify the 10-second SQL live refresh against changes represented by rowversion and record count. Confirm initial revision setup, errors, reconnect, manual refresh, and selection/tree-state preservation. Live user or production testing is outside this goal.

## 3. Close local automated coverage

- Run and fix the isolated SQL integration suite against only its designated local test database. Cover CRUD, folder edits/defaults, inheritance, option persistence, archive/restore, stale conflicts, rollbacks, schema readiness, and create behavior with no donor row.
- Offline coverage verifies SQL revision-token comparison. Offline smoke coverage verifies revision-token comparison and preserves search, selected item, and expanded folders during SQL tree replacement.
- Run the smoke suite and Release solution build, then record actual results. Do not state that external SQL users, production compatibility, or remote endpoint behavior passed without corresponding evidence.
- Run the dependency vulnerability check; include third-party package notices; and establish the provenance/license of the RDP interop assembly.

## 4. Publish reproducible release assets

- [x] Build the self-contained Windows x64 application and per-user installer for 0.1.45 from the release source.
- [x] Build the portable ZIP and run the package verifier. It checked six package entries, the locked SNI license, published-file hashes, checksum, documentation and executable version 0.1.45.0.
- [x] Record the matching source, installer, portable ZIP, Velopack update package/feed and SHA-256 sidecars in the public 0.1.45 GitHub release.
- [ ] Installer remains unsigned; interactive install/uninstall, hosted Windows SQL CI, Azure multi-user behavior and live endpoint/display behavior require separate owner-side validation.
- [ ] Resolve and document the external distribution terms for Microsoft.Data.SqlClient.SNI.runtime and the distributed RemoteViewing.WPF binary before treating the packages as cleared for broad redistribution.

## Explicit external gates after this goal

These require the user's authorized environment or additional operational decisions and are not part of the offline completion goal:

- Test automatic SQL tree updates between two independent WayPoint users on an isolated Azure database copy.
- Validate least-privilege permissions, audit identity, conflicting operations, concurrent creates, and recovery from network interruption on that copy.
- Validate RDP multi-monitor layout, gateway behavior, saved-password behavior, and reconnect on the user's Windows setup.
- Verify runtime keyboard/accessibility behavior and per-monitor scaling on the supported Windows displays; light and dark appearance is user-confirmed.
- Production migration, production schema preparation, and concurrent mRemoteNG use remain excluded.
- A trusted RDP signing certificate is needed to suppress Windows' local-resource approval prompt while retaining clipboard/printer redirection. A trusted installer-signing certificate is needed for a signed installer.
- Review and satisfy the Microsoft.Data.SqlClient.SNI.runtime distribution terms, including required protective distributor/end-user terms and indemnification, before distributing a portable package externally. Confirm the applicable license for the distributed RemoteViewing.WPF binary where NuGet metadata and upstream notices differ.
