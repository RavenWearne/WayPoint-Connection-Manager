# Delivery status

## Current source

WayPoint 0.2.1 is the current source version. It makes imported SQL connections visible immediately by restoring the full tree view, expanding imported folder paths, selecting the first new connection, and reporting import/duplicate counts. It preserves 0.2.0's use of the workspace's already-authenticated connection-list key without forcing key rotation. A public mRemoteNG default key remains publicly known; key rotation stays available as an optional security hardening step. Azure, hosted CI, and Windows endpoint/display checks remain owner-side validation items.

## Implemented

- WPF application with hierarchical local and SQL connection trees, search, favorites, recents, templates, themes, backup/recovery, and protocol sessions.
- RDP, SSH, VNC, Telnet, and web connection workflows.
- Targeted SQL create, edit, move, delete, archive, and restore operations with transactions, application locks, rowversion conflict detection, affected-row validation, audit, and rollback checks.
- SQL folder and connection moves refresh reliably; natural alphanumeric sorting persists through guarded SQL transactions, and tree drag auto-scroll follows the pointer at list edges.
- SQL schema readiness checks and a versioned WayPoint SQL options payload for complete RDP profiles, SSH options, and folder defaults.
- SQL tree polling every 10 seconds with reload on rowversion/count changes, preserving selection, expansion, and search.
- Portable packaging with an allowlist and SHA-256 checksum.

## Remaining validation

- Current-source workspace smoke coverage passes for VNC allocation/input bounds, fractional SQL ports, cross-auth credential policy, async search and backup-journal collision/recovery.
- Build and run the GUID-scoped SQL CI harness on the hosted Windows runner, including computed-column rejection, trigger readiness/repair and the 50,000/50,001-row boundary.
- The SQL integration suite passed against its hardcoded approved LocalDB target after fixture-safety changes; trigger/root-marker probes either remained read-only or rolled back.
- The 0.1.34 self-contained ZIP used a seven-file allowlist and exact SNI license; archive membership, docs, executable version and SHA-256 were checked directly. Version 0.1.35 package validation is recorded in `COMPLETION_CHECKLIST.md`.
- Review Microsoft SNI distributor/end-user terms and indemnification, and confirm the applicable distributed RemoteViewing WPF binary license before external sharing. Retained owner ZIPs are historical snapshots.
- Validate arrow-only ComboBox input, dialog close results, search responsiveness, and rounded light/dark rendering on Windows; static source checks do not establish these interactions.

- Validate live SQL refresh, concurrent writers, least privilege, audit attribution, and network interruption recovery on an isolated Azure copy.
- Validate RDP multi-monitor, gateway, credential reuse, and rapid reconnect on the user's Windows setup.
- Production migration and writes remain excluded. A trusted RDP signing certificate and installer-signing certificate are separate operational requirements. The current installer has not yet been installation/uninstallation validated.
- Interactive keyboard/accessibility and per-monitor DPI validation remains for the user's supported Windows displays; static source review is complete and the user confirms light/dark themes.
- Run the hosted Windows SQL CI workflow on the current revision and configure release branch protection to require build, workspace smoke, portable package and SQL CI checks.

## External validation required

No live multi-user, Azure, production, or remote RDP/SSH endpoint testing was part of this status update. Still required before broader deployment are two-user SQL validation, least-privilege and audit checks, interrupted transaction recovery, and current-build native endpoint checks.

Production database preparation and concurrent writes by mRemoteNG remain excluded. Windows resource-sharing prompts require a trusted RDP publisher certificate to suppress while retaining redirection. A signed installer requires a trusted code-signing certificate; the distributed installer is unsigned.
