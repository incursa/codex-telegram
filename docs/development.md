---
title: "Development"
---

# Development

This guide is for contributors who want to build, test, package, or change the source code. If you only want to install and use the bot, start with [README.md](../README.md).

## Prerequisites

1. .NET 10 SDK matching [global.json](../global.json).
2. A local `codex` executable if you want end-to-end manual testing.
3. A Telegram bot token and numeric Telegram user ID for live manual checks.
4. `OPENAI_API_KEY` and `ffmpeg` only if you are testing voice transcription. `OpenAI:RequestTimeoutSeconds` controls the bounded wait for the transcription API (900 seconds by default).

The app does not own Codex authentication. Development tests should use a disposable or explicitly selected Codex account/context; do not add Codex auth files to the repository or test artifacts. When testing two bot instances, isolate their settings/state roots and, if needed, their Codex auth contexts.

## Restore, Build, And Test

The default build and release workflow use the published SDK package. For local development against the adjacent `codex-dotnet` checkout, add `-p:UseLocalCodexProject=true` consistently to restore, build and test. Run a normal restore again before validating the package dependency.

```powershell
dotnet restore CodexTelegram.slnx
dotnet build CodexTelegram.slnx
dotnet test CodexTelegram.slnx
```

Run the app from source:

```powershell
dotnet run --project src\Incursa.Codex.Telegram
dotnet run --project src\Incursa.Codex.Telegram -- --run
```

When running from source, `appsettings.Local.json` resolves beside the built executable under `bin` by default. If that file is missing and the launch directory has `appsettings.Local.json`, the app uses the launch-directory file.

## Publish Locally

```powershell
.\scripts\Publish.ps1 -Runtime win-x64
```

The output is written under:

```text
artifacts\publish\win-x64
```

The publish script writes:

1. The self-contained binary.
2. A `.sha256` checksum file.
3. `LICENSE.txt`.
4. The published `wwwroot` directory used by a local run.
5. `appsettings.Local.json` when one already exists in the publish output, or when an ignored repository-root local settings file exists.

Other runtime identifiers can be passed with `-Runtime`, for example `linux-x64` or `osx-arm64`, when the .NET SDK has the required runtime packs.

Build the Debian package on Linux after the normal restore/build checks:

```powershell
./scripts/Build-DebianPackage.ps1 -Configuration Release -Architecture amd64
```

The package installs the bot under `/usr/lib/codex-telegram`, operator settings under `/etc/codex-telegram`, durable state under `/var/lib/codex-telegram`, and the last-known-good rollback package under `/var/cache/codex-telegram/rollback`. It includes the separate `codex-telegram-updater` executable and systemd path/service units. The package build does not publish to an APT repository; repository signing and publication remain release-infrastructure responsibilities.

Validate the Linux release-style package, including the matching webroot archive, clean installation, static HTTP serving, and the intended non-root `ProtectSystem=strict` service boundary:

```powershell
.\scripts\Test-LinuxReleasePackaging.ps1
```

On Windows this uses the configured WSL distribution; on Linux it requires `systemd-run`, `curl`, `tar`, and permission to start a transient service. The check is intentionally separate from the local `Publish.ps1` output because the fleet installer receives the binary and webroot archive as separate release assets.

If the published executable is already running from the output directory, Windows will lock the existing binary and `dotnet publish` cannot replace it. Stop that process first, or opt in to the script-managed stop:

```powershell
.\scripts\Publish.ps1 -Runtime win-x64 -StopRunningProcess
```

`-StopRunningProcess` only targets a process whose executable path exactly matches the publish output binary.

The Mini App is a static frontend under `src/Incursa.Codex.Telegram/wwwroot`. Its bootstrap is session-first: it projects the conversation's selected session, observed active-turn status, Codex-backed goal state, owning-worker model/thinking catalog, account quota windows/history, and global instruction application state. Authenticated writes are limited to renaming the current session, goal lifecycle, next-turn model/thinking settings, selecting a secondary session, and saving the shared global instruction profile; prompts and approvals remain in Telegram. Global instruction and quota history files live in the operator-owned data root. When changing its layout or Telegram WebApp integration, validate the actual served page at compact, full-height, and fullscreen viewport sizes. Check horizontal overflow, dynamic safe-area padding, the viewport badge, the fullscreen control, activation/reopen refresh behavior, the current-session and no-session states, status labels, settings acceptance text, global-instruction safe-boundary messaging, quota sparklines, and keyboard access with a real browser harness when available; a successful .NET publish does not establish frontend behavior. The staged product contract is in [mini-app-roadmap.md](mini-app-roadmap.md).

## Release-Readiness Gate

Run this before release validation, release tags, and pushes that affect runtime behavior:

```powershell
.\scripts\Test-ReleaseReadiness.ps1 -Runtime win-x64
```

That gate includes:

1. Release build.
2. Unit tests.
3. Telegram fuzz corpus.
4. Format verification for this repository's source and tests.
5. Package vulnerability reporting.
6. Tracked-file secret scan.
7. Publish verification unless `-SkipPublish` is used.

This is repository evidence, not live integration evidence. It does not validate a real Telegram token, BotFather profile/privacy settings, group delivery, or Codex account authentication. Add the result of [manual-test-plan.md](manual-test-plan.md) separately when making those claims.

Run the tracked-file secret scan directly when needed:

```powershell
.\scripts\Test-TrackedSecretScan.ps1
```

## Fuzz And Mutation Checks

Run the deterministic Telegram fuzz corpus when changing command parsing, message chunking, attachment mapping, or emoji/Unicode handling:

```powershell
.\scripts\Test-TelegramFuzzCorpus.ps1 -Configuration Release
```

Run scoped mutation testing when changing Telegram routing, parser, chunker, attachment, queueing, sender, or live-output behavior:

```powershell
.\scripts\Test-TelegramMutation.ps1 -Profile core
.\scripts\Test-TelegramMutation.ps1 -Profile handler
.\scripts\Test-TelegramMutation.ps1 -Profile queue
```

Mutation testing is advisory and slower than the normal gate. Use the profile that matches the changed surface.

## GitHub Actions

Pull requests and pushes to `main` run build, format, vulnerability-report, unit-test, and fuzz-corpus validation on Windows, Linux, and macOS.

Only first-attempt pushes to protected `main` in the original public repository can request signing and publication. The workflow checks the repository and owner IDs, public visibility, fork status, workflow path and source commit. A pull request, tag, manual run or rerun cannot request a release. Run `./scripts/Test-ReleaseSource.ps1` to check these restrictions locally.

Eligible pushes build one release candidate for Windows x64, Linux x64 and macOS arm64. `scripts/Get-ReleaseVersion.ps1` selects the highest reachable stable `vMAJOR.MINOR.PATCH` tag and increments its patch by the number of first-parent commits since that tag. A new project version sets the floor for the first commit after the previous tag. All jobs use the selected version, including assembly and file metadata and the Debian package. Run `./scripts/Test-ReleaseVersion.ps1` to check version selection.

The workflow retains artifacts for 14 days. The `codex-telegram-release-candidate` artifact includes `release-candidate.json` with the source repository, commit, ref, run, attempt, version and SHA-256 digests for all 11 files. The binaries, Linux webroot, Debian package and inventory have build provenance attestations. The candidate job checks the exact asset list and recomputes each binary checksum.

## Release verification

1. Confirm that the first `Publish` run succeeded for the reviewed commit on protected `main`. Compare `release-candidate.json` with the run ID, attempt, commit, ref and selected version. The inventory describes the unsigned inputs.
2. Check `construct-telegram`. It verifies the Windows executable against the inventory and attests `candidate-telegram-<run-id>-1.zip`. The archive contains only `codex-telegram-win-x64.exe` and `release-manifest.json`. The manifest identifies the version, source commit and unsigned executable digest.
3. Check `request-ci-signing`. This job requests approval for Windows signing and GitHub publication. It has no repository permissions. A separate release service verifies the protected source and attestations, checks the required approvals and handles signing, tag creation and publication. Record the [live Telegram checks](manual-test-plan.md) against that release. APT repository publication is a separate operation.
4. After publication, verify the version tag resolves to the reviewed commit. Download the assets for that tag into an empty directory. Compare signed binaries with the final release checksums, since signing changes the bytes. On Linux, set `RELEASE_KEYRING` to the absolute path of an independently verified release keyring, then run the following checks.

```sh
gpgv --keyring "$RELEASE_KEYRING" SHA256SUMS.asc SHA256SUMS
sha256sum --check SHA256SUMS
```

Use the matching Linux binary and webroot from that tag. For Windows, also check the Authenticode signature and publisher with `Get-AuthenticodeSignature ./codex-telegram-win-x64.exe`.

## Documentation Expectations

Update docs when a change affects:

1. Setup or configuration.
2. Bot commands or day-to-day workflow.
3. Security posture.
4. Release packaging.
5. Manual Telegram validation.
6. Public support boundaries.

Keep the README user-facing. Put source, test, and contribution workflow details here or in [CONTRIBUTING.md](../CONTRIBUTING.md).

Ownership boundaries matter when changing docs:

1. The app owns command parsing, callback behavior, and `/help`.
2. Keep Telegram setup explicit. The wizard can apply menu, profile and private group defaults. Private operator chat can refresh only the shared menu. Preserve Mini App buttons, check existing settings, and document fallbacks in [BotFather setup](botfather.md).
3. `CodexTelegram:Mode` owns workspace scope (`GeneralPurpose` or `Repository`), while `TelegramOutput:PresentationMode` owns Telegram output presentation.
4. Use slash-command fallbacks in examples when a button or command picker may be unavailable.
