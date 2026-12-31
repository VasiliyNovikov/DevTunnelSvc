# Publishing and self-update

## Release order

Land the release commit on `main` through the [agent branch workflow](../AGENTS.md#parallel-agent-workflow) without tags. Wait for **CI on main** to succeed on the exact release SHA. Only then create an annotated tag at that SHA, for example `git tag -a -m "Release v1.2.3" v1.2.3 <verified-sha>`, and push only that tag with `git push origin v1.2.3`. Never push the branch and release tag together.

CI stamps the version without `v`. Only a tag push can create a GitHub Release, after all Windows/Linux x64 and Arm64 packages, tests and quality gates pass. CI uploads the already smoke-tested assets without rebuilding and generates release notes. `v1.2.3-rc.1` creates a prerelease, not the latest stable release. Relay deployment is a separate, manual [operator workflow](../README.md#deploy-to-azure-with-github-actions).

**Publish the stable CLI before deploying dashboard commands that need it.** For the `SERVER/NAME` change, wait until the installers deliver a client that accepts `azure/web`. Clients through v0.1.46 reject that spelling. Keep the explicit server in dashboard commands: a bare `web` could point to a different default relay.

**Deploy the relay and its UI assets before publishing the Windows client with service-authorized viewers.** Run **Deploy relay** on green `main` before tagging the client. Native Manage requires the authenticated `/api/v1/viewer` WebSocket and a matching service. It never falls back to a second dashboard sign-in. Update the relay and client together: earlier Windows viewers rely on the retired WebView2 setup bridge. Users can use the browser dashboard during rollout.

### Announce a breaking change

In the release commit, prepend a bullet to the list in [breaking-changes.txt](breaking-changes.txt) for each incompatibility. Name the **first stable release** that breaks the old behavior, what stops working, and what users should do instead. For example:

```text
- v1.2.3: The old flag is no longer accepted. Replace --old with --new in scripts.
```

Keep the exact heading and `- vMAJOR.MINOR.PATCH: ` prefix. Use one line of plain printable ASCII (up to 512 characters of explanation) per change. Keep earlier entries for users who skip versions. No edit is needed for a compatible release. CI prepends this list to GitHub's generated notes. The updater reads just this section from the selected release, not arbitrary Markdown or a version-number heuristic.

Notices are informational, not a migration or a consent gate. Ship the notice-aware updater before relying on warnings: older installed updaters ignore the release body.

## Packages

Build on the target architecture. V1 publishes one untrimmed, self-contained **ReadyToRun single-file** executable per OS and architecture, including native runtime libraries. No separate runtime is required. JIT is intentional: hosted terminals still use reflection for SSH activation. Do not suppress dependency warnings or re-enable Native AOT without validating the complete data path.

On Windows with the .NET 11 SDK:

```shell
dotnet eng/release.cs 1.2.3
```

Distributable Linux packages require the same glibc 2.28 build and smoke-test environment as CI:

```shell
docker buildx build -f eng/linux-release.Dockerfile --build-arg VERSION=1.2.3 --output type=local,dest=artifacts/packages .
```

On Windows use `wslc build` with `--output type=tar,dest=artifacts/linux-release.tar` instead of the directory exporter. The Dockerfile builds on UBI 8, runs the binary offline in a clean UBI 8 image without .NET, and exports only the verified package. Direct builds on newer distributions can raise the glibc requirement; don't promote them. Pass a private NuGet configuration as a BuildKit secret (`--secret id=nuget-config,src=PATH`), not a copied file.

Omit the version for a `0.0.0-dev` package. The script runs `--version` and `--help` on the actual deliverable (after extraction on Windows). Keep [asset names](../README.md#manual-download) stable for installers and self-update. Windows ZIPs contain only `devtunnelsvc.exe`; Linux ships `devtunnelsvc` under a RID-suffixed asset name. Both go to `artifacts/packages/<rid>/`.

The Windows console executable bundles Avalonia with full-content extraction. Retain extraction for late assembly loads during replacement; exercise `eng/test-update.cs` after packaging changes. The Win32 tray and WebView2 adapter must stay Windows-only. Load icons at display size from `ApplicationIcon`, not loose images. Use theme resources and retain system colors in high contrast.

Windows can clean unused files from the .NET extraction directory under `%TEMP%` while the tray is running. `TrayApplication` holds read handles on the extracted managed and native binaries for the dispatcher lifetime, including libraries first used during an update or SSH session. Never pin the replaceable executable. The published update fixture simulates cleanup and uses a separate extraction directory for the controlling CLI so a fresh apphost cannot repair the service's cache and hide a failure.

## Update lifetime

Distribute binaries through GitHub Releases. Both platforms must support CLI self-update and select the asset for the installed OS and architecture. Never reinstall the current version. Neither `--check` nor an up-to-date result should start or stop a service. Each [private worker](decisions/0001-private-update-worker.md) holds the per-user update lock from its release check through restart. If unavailable, fail before contacting GitHub or the service.

Tray and `update --force` check for a newer stable release first. Stop only the identified instance, wait for its lease, use the same verified installer as plain `update` and start from the installed path even after install failure. The tray asks before stopping. `--force` never prompts and also starts a stopped service. Keep each Windows identity's verification and installation [independent](../ARCHITECTURE.md#identity-and-lifetime).

Older workers call `install --refresh` on the installed executable before restart. Keep this contract stable. Generate the same current startup command as install. Refresh only an existing registration for that executable, preserve enablement and don't assume any earlier arguments.

Install and refresh install completions even without a startup registration. Use Linux XDG directories for Bash, Zsh and Fish, or the Windows Documents folder for the Windows PowerShell 5.1 and PowerShell 7 module. Don't change shell profiles or execution policies.

Automatic updates are opt-in per user. The Windows tray and `auto-update enable` share the interruption warning and require explicit consent; disabling never prompts. The service persists the setting and checks immediately and every five minutes while enabled. The detached updater must verify the same instance is still opted in before stopping it and survive shutdown (a separate systemd user unit on Linux). Retry a failed install no earlier than the next poll; never enter a restart loop.

Keep diagnostics bounded and free of credentials and mapping data. Exercise [update and installer fixtures](testing.md#installers-ui-and-updates) before shipping.

## Upgrade migrations

The **newly installed image** runs the scripts in `DevTunnelSvc/Core/Updates/Migrations/` in `UpdateMigrations` registration order. The per-user updater enters through `install --refresh`; the managed Windows updater invokes its own installed service image under its own identity. A manual replacement or an older SCM worker may skip that step, so startup runs the same scripts under the service lease before opening any mappings.

Put each migration in a separate C# file compiled into the verified bundle, not an external script loaded from user state. Register its entry point once. Check the input schema, skip absent or already migrated data, and validate the full result before committing it atomically. The stored schema version is the checkpoint: interruption must leave either the original data or a complete, retryable upgrade. Use [released-format fixtures](testing.md#compatibility-fixtures) for success, failure and reruns. Retire a script by removing its registration, file and specific fixtures when its input version is no longer an upgrade source.

The retired Windows viewer profile belongs to the interactive user, not the SCM worker. Per-user refresh and startup retire its `viewer\EBWebView` data. A managed desktop retries that cleanup under the user's migration lock, without migrating personal mappings. A locked old profile is reported and retried; new viewers never open it.
