# GitHub application update plan

2026-12-02. The user approved trying the GitHub Releases update workflow.

## Scope and assumptions

Keep the existing .NET 8 WinForms portable application and dependencies. Add
background update discovery and a user-initiated download/restart operation.
Implementation initially excluded commit, push and release publication. The user
then approved an isolated update/failure/recovery exercise, temporarily closing the
colorizer and reopening it afterward. Run only that bounded exercise with
synthetic data and an invalid game path; do not run unrelated tests.
The first updater-enabled build will be installed locally; older public builds
require one manual upgrade. Public updates are stable Windows x64 releases.

On 2026-12-02, after local update checks and tab-switch acceptance, the user
authorized committing and pushing these fixes and publishing stable v0.1.4.
Publication includes the complete manual-install package and the exact update
asset, followed by remote tag, asset digest and latest-release verification.
No game-resource write or backup cleanup is part of publication.

GitHub's release API provides the release version, asset URL, size and SHA-256
digest. Downloads are trusted through the fixed repository and HTTPS; this is
not independent publisher signing. A missing digest or incompatible package
stops installation. Release notes are displayed as text.

## Implementation sequence

1. Files: `Updates/UpdateModels.cs`, `Updates/GitHubUpdates.cs`,
   `Updates/UpdatePackage.cs`, `Updates/UpdatePaths.cs`.
   Query the fixed repository without credentials. Select an exact versioned
   update ZIP, bound its size, validate HTTPS redirects, verify its digest and
   every manifest-listed file. Reject unsafe paths, links, duplicates, unexpected
   entries and any attempt to ship `data` or the existing Oodle DLL. Retain the
   exact staged payload for the selected release; never substitute a newer one
   during application.
2. Files: `Updates/UpdateInstaller.cs`, `Program.cs`.
   Run the staged application in a dedicated updater mode outside the installed
   folder. Wait for the exact parent to exit normally and acquire the existing
   application mutex before copying anything. Copy the latest installation,
   including data and codec, into a sibling candidate and overlay verified
   application files. Rename the original to a retained backup, then rename the
   candidate into place. Restore the original if replacement fails. Never kill
   processes or overwrite active GGPK work. Retain a recovery command and log
   beside the backup for interruption between directory renames. Automatic
   rollback of arbitrary future application/data-schema failures is out of scope.
3. Files: `MainForm.cs`, `MainForm.Updates.cs`, `UiText.cs`.
   Check after the window opens without blocking the UI or showing an automatic
   modal dialog. Provide a manual check/update control with version and release
   notes. Reuse the busy/close guards, cancel network work on close, and prevent
   late checks from applying after the window or operation has changed. An update
   never interrupts archive writes. Support English and Traditional Chinese.
4. Files: `GgpkColorizer.csproj`, `scripts/Package-Update.ps1`, `README.md`,
   `HANDOFF.md`.
   Advance the local version to 0.1.4. Add a repeatable packaging command that
   produces a self-contained update ZIP and file manifest without user data or
   codec. Publish its exact versioned name on future GitHub Releases. Keep the
   existing complete-package/manual-install path distinct.
5. Files: scratch evidence under `work/checks/github-updater-20261202/`.
   Baseline compiler output is zero warnings/errors. Compare final compilation,
   publish and package integrity against this baseline; obtain independent static
   review. Install locally with a hash-verified backup of the latest user data.
   Ask the user to check the new UI. Report live discovery, package generation,
   actual version replacement and public release verification separately.

## Recovery and boundaries

Update work stays in a validated sibling directory on the same volume. Reject
reparse points and game installation directories. Preserve the whole `data`
folder and existing codec by copying them only after the application exits.
Keep each replaced installation for recovery. Staged jobs and backups are
retained rather than automatically deleted, including interrupted jobs. Cleanup
must wait until no updater/recovery process uses the job. No migration is needed.
Updating from a real newer GitHub release cannot be claimed until that release
and its updater asset are published and the replacement is observed.

## Research

- https://docs.github.com/en/rest/releases/releases
- https://docs.github.com/en/rest/releases/assets
- https://docs.velopack.io/integrating/update-sources
- https://docs.velopack.io/packaging/operating-systems/windows
- https://learn.microsoft.com/en-us/dotnet/api/system.io.directory.move

Velopack is a useful reference for separating downloaded code, running code and
persistent data. The approved implementation retains the existing portable
layout and introduces no production dependency.
