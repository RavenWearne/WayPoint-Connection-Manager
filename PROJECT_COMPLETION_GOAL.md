# WayPoint completion goal

## Goal

Finish the current application source and package as a reviewable pilot release, without connecting to production, running live user sessions, or testing against live remote endpoints. Close the source, local test, documentation, and packaging gaps below. Keep the installer paused until the user asks for it.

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

## 4. Make the pilot package reproducible

- [x] Historical verification: a 0.1.34 owner-validation ZIP was checked against its then-current source for the allowlist, sanitized documentation, executable version and checksum. This artifact predates the current uncommitted remediation and is not evidence for a final package.
- [ ] Re-run the portable package and verifier against the current source after source fixes are complete; confirm the allowlist, sanitized documentation, third-party license files, executable version, ZIP version and checksum.
- [ ] Create and verify the current reviewable pilot ZIP, and record its checksum and release notes. Do not substitute a retained owner-validation ZIP or historical release artifact.
- [ ] Capture the tested source and current package verification record in a clean local release commit after the applicable offline gates are closed. The current remediation tree is uncommitted.
- Keep installer generation paused. Do not claim install/uninstall or signed-installer readiness.

## Explicit external gates after this goal

These require the user's authorized environment or additional operational decisions and are not part of the offline completion goal:

- Test automatic SQL tree updates between two independent WayPoint users on an isolated Azure database copy.
- Validate least-privilege permissions, audit identity, conflicting operations, concurrent creates, and recovery from network interruption on that copy.
- Validate RDP multi-monitor layout, gateway behavior, saved-password behavior, and reconnect on the user's Windows setup.
- Verify runtime keyboard/accessibility behavior and per-monitor scaling on the supported Windows displays; light and dark appearance is user-confirmed.
- Production migration, production schema preparation, and concurrent mRemoteNG use remain excluded.
- A trusted RDP signing certificate is needed to suppress Windows' local-resource approval prompt while retaining clipboard/printer redirection. A trusted installer-signing certificate is needed for a signed installer.
- Review and satisfy the Microsoft.Data.SqlClient.SNI.runtime distribution terms, including required protective distributor/end-user terms and indemnification, before distributing a portable package externally. Confirm the applicable license for the distributed RemoteViewing.WPF binary where NuGet metadata and upstream notices differ.
