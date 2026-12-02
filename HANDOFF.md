# v0.1.4 release handoff

Snapshot: 2026-12-02, America/Los_Angeles, at release source preparation.
Source: the reviewed release changes on `main`, based on
`1a0197cee5fb263c1803f5fb683985f6fbdad1be` (v0.1.3).
The user authorized commit, push and stable v0.1.4 publication. This file records
pre-publication evidence; the resulting commit, remote tag, uploaded digests and
public latest endpoint are recorded afterward under
`work/checks/release-v0.1.4-20261202/`. No CI workflow is tracked in this snapshot.

## Delivered behavior

- Blank lines between stat-description language blocks are accepted without
  changing source spans, encoding or replacement boundaries. Structural errors
  remain rejected and identify the resource, line and bounded escaped source.
  Both ordinary parsing and signed-value language lookup use this behavior.
- If an import fails while the same cached catalog remains loaded, the UI shows
  the failure, original import time and retry instruction. Cancellation and
  replacement of that catalog do not falsely report that the old catalog remains.
- Table accessibility names use the row index and localized sort state instead
  of WinForms' repeated visible-row lookup. Native values, roles, navigation,
  selection and link actions remain inherited. Double-buffered painting reduces
  progressive redraw during top-level tab changes.
- The self-contained Windows x64 bundle includes .NET 8.0.34. It does not rely
  on a machine-installed Desktop Runtime. The project remains on .NET 8 with
  the existing LibBundledGGPK3 2.7.5 dependency.
- After the window opens, the application checks the fixed public GitHub
  repository in the background. A status-strip control supports manual checks,
  plain-text release notes, download progress and a separate restart confirmation.
  English and Traditional Chinese are supported. Background failures do not
  overwrite archive-operation status.

## Update and installation contract

Only GitHub's latest stable release is considered. The exact expected asset is
`PoE-Modifier-Colorizer-X.Y.Z-win-x64-update.zip` with a GitHub SHA-256 digest.
ZIP structure, paths, sizes, per-file hashes and all declared runtime/native
assets are validated. Downloads trust the fixed repository over HTTPS, rather
than an independent publisher signature.

The staged helper waits for the exact parent process and application mutex,
then copies the latest installation data and swaps directories. Existing `data`,
codec and other user files are retained. It never kills the app or writes GGPK.
Ordinary second-rename failures restore the old installation. If interruption
leaves the installation missing, the retained recovery command can restore it;
it refuses to overwrite an existing installation. Old jobs and backups remain
for manual cleanup after all update/recovery processes have exited.

The complete manual-install ZIP includes runtime, existing codec, matching
committed source and notices. The update ZIP excludes codec and personal data.
Users on 0.1.3 or earlier need one manual upgrade to 0.1.4, preserving their whole
`data` directory. Their old releases have no application updater. No persistence
schema changed and no migration is required.

## Observed verification

- Project-local .NET SDK 8.0.428 built the baseline and final implementation
  with zero warnings and zero errors. Locked win-x64 restore and self-contained
  publish with `RuntimeFrameworkVersion=8.0.34` succeeded. A prior restore saw
  NU1900 while retrieving vulnerability metadata; the later locked restore
  completed without warnings. This is not a separate security audit.
- The old parser reproduced the language-block failure at lines 328870-328871
  in the shared description resource. The fixed parser read the shared, map
  and altar extracts. A read-only live `CatalogReader.Read` read seven resources
  and produced 4,663 entries: 2,347 English and 2,316 Traditional Chinese.
  That diagnostic did not save settings, a catalog, a journal or game resources.
- Two prior AppHangB1 incidents and stack samples implicated the WinForms cell
  accessibility Name path. The app-level workaround bypasses that lookup.
  Runtime comparison alone did not establish the cause. Upstream references:
  [issue 15171](https://github.com/dotnet/winforms/issues/15171) and
  [PR 15187](https://github.com/dotnet/winforms/pull/15187).
- The user authorized an isolated updater/failure/recovery exercise using
  synthetic data and a nonexistent game path. Production validation accepted
  the generated package and rejected modified payload content, ZIP traversal
  and a protected data entry. Packaging an incomplete runtime was rejected.
- A scratch 0.1.4 updated to test-only 0.1.5 through the production updater and
  restarted. No replacement happened while the harness parent remained alive.
  Five sentinel files, including nested data, codec and an unknown user file,
  stayed byte-identical; the previous installation was retained.
- A simulated missing-installation interruption was recovered through the
  production recovery command. Scratch 0.1.4 restarted with all five sentinels
  intact. Test-only 0.1.5 was never publicly released or installed at the normal
  application path.
- The normal installation closed gracefully for replacement. Latest checks
  matched all 468 published files and preserved all five data files plus codec.
  The retained data included 29 rules, 102 history records, no prepared/unknown
  records and the latest catalog. Users may change data after this snapshot.
- The original EXE reopened as 0.1.4. The user confirmed update checks and normal
  operation, then separately reported top-level tab flicker. After enabling
  double buffering, the user explicitly confirmed that tab switching is smooth.
  Installed DLL SHA-256:
  `105DF3999D6FE17D67F571A0366717D3888EF43831606FB14FCCB4B250E9EB78`.
- Independent static reviews covered parser boundaries, cache notices,
  accessibility cloning, updater/runtime completeness and the repaint change.

Evidence directories under `work/checks/`: `update-parser-20261202/`,
`startup-hang-20261202/`, `github-updater-20261202/`, `tab-switch-20261202/`,
and `release-v0.1.4-20261202/`. The accepted application publish is
`work/tab-switch-release-20261202/`; final release packaging uses the matching
published files and exact committed source.

## Verification and release limits

No unrelated automated tests, browser automation, UI Automation stress scan,
performance benchmark or screen-reader acceptance session was run. The user
confirmation establishes the requested manual interaction. No GGPK apply,
clear, undo or in-game rendering check was part of these fixes or publication.
The historical Vulnerability clear/readback record
`920557ec024b44f29df3ab8d138540ea` does not establish the current game hash.

Before publication, v0.1.2 and v0.1.3 were prereleases and the public latest stable
endpoint returned 404. The release workflow must publish v0.1.4 as stable and
verify latest metadata and asset hashes. Actual download, installation and
restart from a future release newer than 0.1.4 remains a separate end-to-end
acceptance boundary. No new fake version is to be published for that purpose.

Clear/restore ownership, conflict, readback and recovery rules remain unchanged.
The journal is not a full GGPK backup. Existing Oodle redistribution permission
and AGPL compatibility remain unconfirmed; see `licenses/Oodle-NOTICE.txt`.
This release retains the existing complete-package codec and its notice; the
update asset excludes it. Publication does not clean any backup or staging data.
