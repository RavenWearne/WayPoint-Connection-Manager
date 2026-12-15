# Permanent project instructions

- Target Windows, .NET 10 LTS, C#, WPF and MVVM. Keep presentation, domain, storage and protocol concerns separate; the hierarchical connection tree is central.
- Continue autonomously through all deliverables in COMPLETION_CHECKLIST.md; phase boundaries are planning milestones, not stop conditions. Report genuine external blockers while continuing independent work.
- Build a polished Windows 11-inspired product with restrained glass, Mica and Acrylic, deep charcoal surfaces, dark/light/system themes, accessible contrast, keyboard access and scalable layouts.
- Never connect to production services or modify files outside this workspace without explicit approval. Never hardcode, commit, log or store passwords in plaintext. Use secure credential storage, encrypted SQL connections and validated certificates. Redact diagnostics.
- Never truncate or repopulate the mRemoteNG connections table, issue unrestricted UPDATE/DELETE, or replace the collection for one edit. Parameterize SQL and target validated unique IDs with scoped WHERE clauses. Use transactions and affected-row validation; rollback unexpected counts. Protect optimistic concurrency and preserve unrelated records.
- Archive deletions in the same transaction, support restore and audit. Single deletion targets exactly one verified record. Folder deletion validates the child set and confirms. Prevent mass deletion.
- Never modify production schema or connect to production without explicit approval. Schema changes require documented approval. Compatibility and concurrent mRemoteNG behavior must be proven on isolated test databases. If safe shared writes cannot be proven, keep integration read-only.
- Favor maintained free dependencies with commercial-compatible licenses. Keep docs and checklist current; compile and test meaningful behavior regularly. Document unresolved errors and external verification gaps.
