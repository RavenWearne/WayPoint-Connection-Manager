# WayPoint Connection Manager 0.1.39

## Changes

- **Native RDP across all monitors:** Open across all monitors now runs inside WayPoint using its embedded Remote Desktop control. Sessions are no longer passed to Windows Remote Desktop (mstsc.exe).
- **Reuse existing credentials:** Popping out a session uses its current username, password and gateway credentials directly, without asking you to enter them again. This action creates no RDP files or Windows TERMSRV credential entries.
- **Correct multi-monitor display:** The fullscreen host covers all local displays, including monitors positioned left of or above the primary display. Window auto-resize cannot shrink the session to one monitor. Leaving fullscreen restores the normal window size and border.
- **Dropdowns:** Clicking the selected value or anywhere in the field opens the dropdown.
- **SQL settings:** The masked SQL password remains in the field after testing or a failed connection. Securely remembered passwords load from Windows Credential Manager when Settings opens. Database fields have corrected left padding.
- **Installer:** Added Velopack lifecycle handling so installation hooks exit promptly instead of starting the full application and reporting partial success.

The SQL move fix, natural alphanumeric sorting and drag edge scrolling from 0.1.35 remain included. No additional SQL schema migration is required for this update.

## Validation

The owner confirmed native multi-monitor RDP now works across the local displays. Local Windows control and window geometry checks passed. Further validation results are recorded in the engineering checklist.

## Packages

Windows x64 installer and portable ZIP include the .NET runtime. The installer is unsigned, so Windows may display an unknown-publisher warning. SHA-256 sidecars are provided for downloads.

## SQL migration

Back up the database and validate migration on a restored copy. After preparing an mRemoteNG database for WayPoint, stop using it with mRemoteNG. Restoring the pre-migration backup is required to return to mRemoteNG.
