# WayPoint Windows validation guide

Use this guide with the current owner-validation package. These steps are external validation still to be performed; they do not record successful results. Record only pass/fail/not available, WayPoint version, package checksum, Windows version, display scale, and a redacted diagnostic reference. Do not include passwords, connection strings, customer hostnames, or other secrets in notes.

Use the package filename and SHA-256 sidecar from the artifact directory to identify the build under test.

## Preflight: authorization and target verification

Complete this checklist before connecting WayPoint or any test client to a database or endpoint:

1. Confirm the test owner explicitly authorized the named nonproduction SQL database, RDP host/gateway, VNC endpoint, SSH host, and any failover operation being tested. If a target or operation is not authorized, mark its tests **not available**.
2. Verify the SQL profile's server/instance and database against the approved isolated test-copy record. Confirm the database is not production and contains only approved synthetic or sanitized test data. Do not rely on a saved profile name alone; inspect the actual target fields before connecting.
3. For Azure tests, verify the server name resolves to the approved isolated Azure SQL copy and the profile uses the intended listener endpoint. Confirm the test owner has a recovery plan and a current restorable backup/snapshot before any failover or schema initialization test.
4. Verify each protocol endpoint and gateway against the approved test inventory. Use test credentials and test accounts with the least privilege needed for the case. Do not use production credentials or customer endpoints.
5. Capture the package checksum, app version, OS version, display scale and the approved test case ID. Keep diagnostic output redacted.

Stop before connecting if any target differs from the approved nonproduction inventory, authorization is unclear, or the recovery plan is unavailable. Do not perform production migration, production schema preparation, or simultaneous mRemoteNG writes.

## Startup and SQL workspace

1. Launch the package and confirm the title and taskbar entry say **WayPoint Connection Manager**.
2. After preflight, connect to the verified isolated SQL copy. Confirm the connection tree loads and the lower status shows **SQL DB Connected**.
3. Close and relaunch once. Confirm saved SQL connection settings reconnect without asking for the SQL password when Windows Credential Manager remembers it. If SQL startup reconnect is disabled, confirm the app stays local.
4. Use a separate, owner-authorized empty isolated SQL database to verify initialization. Confirm an existing unsupported schema is rejected without partial schema changes. Keep this separate from the populated test copy.

## Azure listener, read-after-write and failover

Perform these checks only on the approved isolated Azure copy and listener. Coordinate failover timing with its owner.

1. Connect two independent WayPoint clients using separate authorized principals through the configured Azure listener. Confirm both profiles resolve to the intended isolated database.
2. From client A, create a synthetic connection and wait for the normal revision poll. Confirm client B sees it without restarting. Then edit it in A and verify B reads the committed values. Repeat with move, archive/delete and restore, checking the resulting stored state after each committed operation.
3. For read-after-write, immediately refresh from the other client after each successful mutation and confirm it returns the committed value/state. Include one direct read through the approved database inspection method if authorized; do not modify tables directly for this check.
4. Coordinate a planned failover with the database owner. Observe a read/revision poll during failover, then confirm WayPoint retains the last good tree and recovers reads through the listener after service returns. Record interruption duration and any redacted diagnostic reference.
5. If a mutation's commit result is uncertain during failover, do not retry immediately. Reconnect/refresh and inspect whether the synthetic record or mutation already exists before deciding on cleanup. Record the observed outcome.

## Least privilege, audit and concurrent operations

1. Use the approved operator principal and confirm normal create, edit, move, archive/delete and restore operations succeed through WayPoint. Confirm audit entries identify the expected SQL principal for each operation.
2. Use an approved restricted principal to verify readiness rejects missing required procedure/table-type permissions and WayPoint does not enable writes. Where the isolated fixture explicitly grants the test, verify direct DML against protected connection/archive/audit tables is denied. Do not change production grants or schemas.
3. Have two independent clients make overlapping changes to the same synthetic record. Confirm the stale edit is rejected, the newer committed values remain, and audit attribution matches the acting principals.
4. Exercise independent creates and moves from both clients, then refresh both trees and compare with the isolated database's approved read-only view. Confirm unrelated records remain unchanged.
5. Temporarily interrupt the test network during a read and during a mutation. Confirm WayPoint keeps the last known tree, reports an unknown commit result when applicable, and permits writes again only after a successful refresh/reconnect. Inspect state before retrying any uncertain mutation.

## RDP, gateway, certificates and displays

1. With an authorized test host, verify server-certificate behavior separately from publisher/resource-sharing prompts:
   - Connect with a host certificate trusted by the test Windows account and record whether the server identity warning is absent or correctly reflects the configured policy.
   - Connect to a test host with an untrusted or mismatched certificate and confirm the certificate warning identifies the host trust issue. Do not accept it as trusted for ongoing use unless the test owner has verified the certificate through an approved channel.
   - Separately open the authorized RDP connection with a known signed publisher and with an unsigned/untrusted publisher, if available. Record the publisher warning and resource-sharing options independently of the server-certificate result. Do not enable resource redirection or suppress a publisher warning unless the test owner has verified the publisher and explicitly authorized those resources.
   - Do not treat a trusted server certificate as proof that the RDP publisher is trusted, or a publisher signature as proof that the server certificate is trusted. Record each prompt independently.
2. Connect through an authorized RD Gateway using separate gateway credentials. Confirm the remote host credentials and gateway credentials are applied to their respective prompts and reconnect uses remembered credentials only when configured.
3. Test one monitor, then choose **Open across all monitors** on a two-monitor desktop. Confirm the remote desktop spans both monitors, has no scrollbars, leaves the local taskbar visible and fills both display areas without gaps.
4. Disconnect and reconnect the same session immediately three times. Confirm the tab closes promptly, the app remains responsive and no duplicate remote desktop window appears.
5. Toggle global clipboard redirection off and on. Confirm it applies to existing and newly created RDP connections. When enabled, verify clipboard transfer; when disabled, verify it is blocked.
6. Resize an embedded RDP session and verify the automatic resize option updates the remote resolution to fit the available viewport.

## Stuck ActiveX recovery

Use only an authorized test RDP host and a controlled interruption agreed with its owner. Do not induce this condition on production or terminate unrelated remote desktop processes.

1. If available, reproduce a delayed/nonresponsive ActiveX disconnect using the approved test procedure (for example, the test host owner simulates a controlled network interruption while a session is closing).
2. Confirm a reconnect to that same connection waits for retirement and times out without creating an overlapping ActiveX control/window.
3. Confirm WayPoint presents the safe, user-confirmed application-exit path if the control does not retire, and that the user can choose whether to close the app. Record the prompt and outcome. If the condition cannot be reproduced safely, mark this case **not available** and retain it as an external validation gap.

## VNC and SSH

1. On an authorized local/test VNC endpoint, repeat at least 20 short connect/close cycles, alternating between closing the WayPoint tab first and having the test peer close first. Confirm each cycle reaches a single disconnected state, WayPoint remains running, and no stale session/tab is left behind. Also cancel one connection during handshake using the approved test endpoint.
2. Connect to an authorized SQL-backed SSH host whose fingerprint has not yet been trusted. Verify the presented fingerprint through a trusted channel before accepting it. Confirm the session connects, then disconnect and reconnect. Confirm a failed or canceled connection attempt releases its transport.
3. Sustain normal terminal output and keyboard input for several minutes. Confirm the UI remains responsive, output stays bounded, and closing the tab stops updates.

## Keyboard, accessibility and scaling

1. In both light and dark themes, navigate the tree, toolbar, menus, settings and connection dialogs with the keyboard. Confirm visible focus and that Enter, Escape and documented shortcuts perform the expected action.
2. Inspect the connection tree, SQL status, dialogs, terminal output/input and tab-close controls with Windows Narrator or another screen reader. Confirm controls expose meaningful names, labels identify their inputs, and SQL readiness is understandable without color alone.
3. Repeat at 100%, 150% and 200% display scale. On mixed-scale monitors, move the app between displays and confirm text remains readable, dialogs fit, and toolbar, tree and status controls do not clip.

## Report results

For each item, record `pass`, `fail` or `not available`, plus a short description and any redacted diagnostic reference. Note the package checksum above so results can be tied to this build. If a test fails, stop repeating it after capturing the first failure and report its exact action sequence; do not include credentials or unredacted server names.
