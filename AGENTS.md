# DevTunnelSvc

Build DevTunnelSvc on the Microsoft Dev Tunnels C# SDK. The following requirements describe the intended service.

## Parallel agent workflow

Everyone pushes directly to `main`. Do not create topic branches or pull requests.

1. **Use a separate detached worktree for every agent.** Fetch with `git fetch --no-write-fetch-head origin main`, then `git worktree add --detach <unique-sibling-path> origin/main`. Give a reviewer its own worktree at the proposed commit instead. Work, build, test, and commit only in your worktree. Never switch, stash, clean, or reset someone else's checkout.
2. After [independent review](#mandatory-agent-review) and [quality gates](#quality-gates), fetch again before pushing. If `origin/main` advanced, run `git rebase origin/main` in your detached worktree to replay only your unpublished commits. Preserve concurrent changes and stop for guidance if a conflict is ambiguous. Repeat review and checks on the new SHA, including clean Linux x64 coverage.
3. Push with `git push --no-follow-tags origin HEAD:refs/heads/main`. If another push wins the race, repeat step 2 and retry. Never force-push, even with a lease. Fetch and verify `git merge-base --is-ancestor HEAD origin/main` before removing your worktree. Remove only worktrees you created; keep unpushed work.

## Service lifetime and CLI control

The long-running service owns the SDK connections and port forwards. The CLI controls the service; exiting a CLI command must not tear down the tunnels it started.

On Windows, run the background process as the signed-in user and show a tray icon in that user's session. On Linux, run the process as a systemd service. Keep tunnel management shared across platforms, with the tray and service lifecycle handled by platform-specific code. Both platforms must expose hosting, connecting, and port forwarding through the CLI.

Keep Windows Service mode opt-in. SCM runs the tunnel worker under a per-owner Windows virtual account without a personal password or scheduled task. Authenticate the service SID before sending data over its owner-restricted pipes. Keep its DPAPI grant, state and updatable image separate from the personal client. Service and client verify their own updates and never execute images supplied by the other identity. `start` and `stop` target SCM; the independent desktop never owns tunnels. Exercise real service lifecycle and cross-identity updates only on a disposable hosted Windows runner.

## Port mapping

Keep the client's local listen port, the tunnel port, and the host's local target port independently configurable. For example, a client listening on `localhost:5000` can forward through tunnel port `8080` to a host application listening on `localhost:3000`. Preserve those distinctions in CLI arguments and in the service's forwarding logic.

Save successful host and client mappings in the service's per-user state directory, separately from credentials. Restore them independently on startup so an offline peer does not block the control pipe or another mapping. After a terminal relay disconnect, retry with fresh tunnel details and the saved ports; cancel and await recovery when the mapping is removed or the service stops. `install`, `start`, `run`, and `stop` are root commands; there is no `service` prefix. `stop` shuts down the service without forgetting mappings or credentials. `unhost` forgets only a host mapping, `disconnect` only a client mapping, and `logout` forgets all mappings and the saved grant.

## Publishing and self-update

V1 publishes one untrimmed, self-contained **ReadyToRun single-file** executable per supported OS and architecture, including native runtime libraries. JIT is intentional: the official Dev Tunnels SDK uses reflection in JSON handling and SSH activation. Do not fork the SDK, suppress dependency warnings, or re-enable Native AOT without validating the complete data path. No separate .NET runtime installation is required.

Distribute the binaries through GitHub Releases. Self-update must be available through the CLI on both platforms and select the release asset for the installed OS and architecture.

Build on the target architecture. On Windows use the .NET 11 SDK:

```shell
dotnet eng/release.cs 1.2.3
```

For distributable Linux packages, use the same glibc 2.28 build and smoke-test environment as CI:

```shell
docker buildx build -f eng/linux-release.Dockerfile --build-arg VERSION=1.2.3 --output type=local,dest=artifacts/packages .
```

The Dockerfile builds on UBI 8, runs the exact binary offline in a clean UBI 8 image without .NET, and exports only the verified package. Building directly with `dotnet eng/release.cs` on a newer Linux distro can raise the glibc requirement; don't promote those local builds. For a private restore source, pass a user NuGet configuration as a BuildKit secret (`--secret id=nuget-config,src=PATH`) rather than copying it into the image.

Omit the version for a `0.0.0-dev` package. The release script runs `--version` and `--help` on the actual deliverable (after extraction on Windows). Keep the [asset names](README.md#manual-download) stable for the installers and CLI self-update. The executable is lowercase: Windows ZIPs contain only `devtunnelsvc.exe`; Linux ships the standalone `devtunnelsvc` binary under a RID-suffixed asset name. Both are written to `artifacts/packages/<rid>/`.

Keep the WinUI 3 tray UI and dialogs in the Windows build only. The Windows console executable bundles the Windows App SDK component and uses full-content extraction; Linux must not depend on it. Load tray and dialog icons at display size from the executable's `ApplicationIcon` resource, not a loose image. Use theme resources and retain system colors in high contrast. Exercise the interactive notification area with `dotnet eng\demo.cs`; keep the fake service and demo entry point out of shipped builds.

Tray updates run in a separate process. Both the tray and `update --force` must check for a newer stable release first, stop only the service instance they identified, wait for its lease, use the same verified installer as plain `update`, and start the service from the installed path even after an install failure. The tray asks before stopping its service. `update --force` never prompts, so it can run unattended, and it also starts a service that was stopped. Never reinstall the same version, and never stop or start a service for `--check` or when already up to date. Run one update per user at a time: each update worker holds the update lock from its release check through restart, and a worker that cannot take it fails before contacting GitHub or the service.

Keep `install --refresh` compatible across releases: older update workers call it on the newly installed executable before any restart. Install and refresh must generate the same current startup command. Refresh only an existing registration for that executable, preserve enablement, and never depend on knowing a previous version's arguments.

Install and refresh also install per-user completions even without a startup registration: Bash, Zsh, and Fish in the Linux XDG directories, or the Windows PowerShell 5.1 and PowerShell 7 module under the user's Windows Documents folder. Do not edit shell profiles or execution policies.

Automatic updates are opt-in per user. The Windows tray checkbox and `auto-update enable` share the warning about interrupted connections and require explicit consent; disabling never requires confirmation. The service owns persistence and checks for newer stable releases immediately and then every five minutes while enabled. A detached updater must verify the same service instance is still opted in before stopping it, and must survive its shutdown (a separate systemd user unit on Linux). Retry a failed install no sooner than the next poll; never enter a restart loop.

Run installation and restart from a private copy of the current single-file executable. The .NET bundle loader can reopen its original path to load framework assemblies lazily; replacing that file under a running updater can break even a process-exit callback. Show the tray's install confirmation and final result in the private copy, not from the replaced launcher. The calling CLI waits synchronously for its worker. Keep update diagnostics bounded and free of credentials and mapping data. Run `dotnet eng\test-update.cs` on Windows to exercise forced, automatic, and tray updates offline across two published bundle layouts, including failed installs and restarts.

The service, tray, and updater share the per-user `app.log`. Append across starts and updates, serialize rotation across processes, and log only known operations, states, and error codes; never log raw requests, replies, or exception messages.

**Push `main` first, without a release tag.** Wait for `CI` on `main` to succeed on the exact commit SHA being released. Only then create an annotated tag at that SHA (for example `git tag -a -m "Release v1.2.3" v1.2.3 <verified-sha>`) and push only that tag (`git push origin v1.2.3`). Never push `main` and a release tag together.

CI stamps the version without `v` into each executable. Only a tag push can create a GitHub Release, and only after the Windows/Linux x64 and Arm64 packages, tests, and quality gates pass. CI uploads the already smoke-tested assets without rebuilding and generates release notes. A tag such as `v1.2.3-rc.1` creates a prerelease, not the latest stable release.

## Build and test

Use the .NET 11 SDK from the repository root. Shared build settings belong in `Directory.Build.props`; the recommended analyzer rules follow the target framework, not the newest SDK on the machine. Pin NuGet versions in `Directory.Packages.props` and leave `PackageReference` entries in individual projects versionless.

Tests and `eng/` drivers must support simultaneous runs from different worktrees under the same user on one machine. Keep outputs in the worktree or unique temporary directories, use unique pipe names and isolated state, and clean up only resources the run owns. Bind loopback listeners to port `0` when possible; use `TestPorts.Reserve()` for ports handed to another listener or reused after a restart. Coordinate only inherently shared resources such as Windows foreground focus, not entire suites. Verify test infrastructure changes by running the affected tests concurrently in two worktrees.

`DevTunnelSvc/Core` is the platform-neutral library for the CLI, service, tunnel SDK, update flow, and UI-independent tray commands. `DevTunnelSvc/Linux` and `DevTunnelSvc/Windows` are separate executable projects. Each entry point supplies its `IHostPlatform` to `CliApplication`; only Windows registers the tray and its private updater command. Keep systemd code in the Linux host and WinUI and DPAPI dependencies in the Windows host. The solution requires the native configuration and selects it by default; both hosts publish as `devtunnelsvc`.

Write engineering tools and test drivers as .NET 11 C# file-based apps in `eng/` rather than adding a project or a PowerShell/sh driver. Keep the public bootstrap installers SDK-independent. Test the shipped scripts, not a C# reimplementation: `dotnet eng/test-install.cs` uses the minimum supported Windows PowerShell 5.1 (`powershell.exe`, not `pwsh`) on Windows or POSIX `sh` on Linux, with isolated homes and offline substitutes for downloads, registry writes, hardware queries, and service commands. Load C# test cmdlets into the PowerShell session that actually runs the installer; mocks in the parent process cannot intercept child commands.

The CLI sends bounded, versioned messages to a same-user named pipe. `TunnelService` serializes changes to active mappings; `TunnelBackend` owns the management client, and `RelayConnections` opens the relay sessions. The relay accepts one host connection per tunnel, so a tunnel's host mappings are routes on one shared `MappedHost`; adding or removing a route must not interrupt the others. Serialize route changes with the SDK's session configuration, which reruns on every reconnect. A route added after that connection ended reconnects every route. Dispose the ended host first: every host in the process registers the same relay endpoint, and disposing one deletes it. `MappedHost` never uses the SDK's default same-port mapping. The relay chooses the host protocol and gates v2 (microsoft/dev-tunnels#656), so support both rather than forcing one: with v2, register an explicit SDK SSH forward per route (SSH forwards to each local port once per session, so a tunnel's routes need distinct targets); with v1, the default, list only the routed tunnel ports, disable the SDK's local forwarding, and connect each client channel to its route's target. `MappedClient` filters remote ports and supplies an exact loopback listener. Do not re-enable automatic port selection. Tests use actual SDK SSH peers on loopback; GitHub and tunnel management HTTP responses are supplied offline.

The invoking CLI, not the service, owns the browser and clipboard interaction. Only GitHub's `user_code` may be copied, never the `device_code` or access token. Login tests use a substitute clipboard, not the developer's desktop.

Keep custom `ssh/SERVER/NAME` tunnels behind the same provider, mapping-session and catalog interfaces as Microsoft tunnels. Register only the SSH key path locally. Verify `known_hosts`; publish named ports through SFTP and private OpenSSH stream-local forwards, not server shell commands or public TCP listeners. In a disposable Linux environment with `openssh-server`, `ssh-keygen`, and `/run/sshd` available, set `DEVTUNNELSVC_TEST_SSHD=1` to exercise real forwarding and recovery with temporary keys, separate client homes, and a loopback-only daemon. CI enables this fixture; never use the developer's keys or live server in tests.

The service owns the saved GitHub grant. Serialize refresh, replacement, and logout: GitHub invalidates the previous grant on rotation. Persist the new pair atomically before giving its token to the SDK. Shutdown disposes mappings but must not delete the grant; logout must. Use temporary credential directories and synthetic tokens in tests, never a developer's real store. Wire real per-user resources (the control pipe, state directory, and local CLI actions) only in `Main` and the public production overloads; internals that tests call take them as required arguments. Stryker removes the left operand of `testValue ?? realDefault`, so such a fallback lets a local mutation run drive the developer's running service and overwrite their saved sign-in.

```shell
dotnet build DevTunnelSvc.slnx
dotnet test DevTunnelSvc.slnx --configuration Release
dotnet test DevTunnelSvc.slnx --filter "FullyQualifiedName=DevTunnelSvc.Tests.CliTests.UnknownArgumentFails"
```

For local Linux testing on Windows, use a disposable WSLC container (`wslc run --rm`) with `mcr.microsoft.com/dotnet/sdk:11.0`. Mount the checkout read-only and build in a clean copy inside the container so the Windows and Linux builds do not share `bin` or `obj`. For the release Dockerfile use `wslc build` with a tar output (`--output type=tar,dest=artifacts/linux-release.tar`) instead of Docker's directory exporter.

## Coding conventions

- **Define the change first.** Identify the observable behavior to change, what must stay true, the existing owner and how to demonstrate both outcomes. Keep the implementation, tests and necessary documentation together. Separate unrelated renaming, formatting and refactoring.
- **Give each decision one owner.** The CLI translates arguments, the service owns connections and Windows/Linux adapters own process lifetime. Pass dependencies at these boundaries. Reuse existing policy instead of reconstructing it in callers. Introduce an interface for a real second implementation or test seam, not for a hypothetical extension.
- **Make calls readable without the declaration.** Name boolean literals and arguments whose order could silently change behavior. Distinguish `clientListenPort`, `tunnelPort` and `hostTargetPort`. When combinations are invalid, validate at the boundary and prefer a constrained type, enum or factory over additional flags. Keep wire and persistence contracts stable.
- **Extract decisions, not fragments.** Keep the main path and its failure and cancellation behavior easy to follow. Name helpers for the operation or question they own. Do not add forwarding layers, compress statements, move complexity around or weaken assertions to pass a gate.
- **Make lifetime explicit.** Identify who owns each resource, observes faults and releases subscriptions. The service cancels and awaits forwarding tasks on shutdown or reconnect. Transfer ownership deliberately; undo partial acquisition on failure. Report readiness only after SDK confirmation and failures through the CLI exit code and stderr.
- **Test behavior, not implementation.** For a bug fix, first reproduce the failure with a focused test and confirm it passes with the fix. If reproduction is unsafe or impractical, explain why and give the closest safe evidence. Assert observable effects and what must not change, not the sequence of private calls. A pure refactoring should normally leave these tests untouched.
- **Write for someone without the chat.** Put non-obvious constraints next to the decision they explain and preserve them in a test when possible. Record durable cross-component decisions in the repository. A fresh reader should be able to find where the next change belongs and what would catch a mistake.
- Prefer the BCL and the official Dev Tunnels SDK over new runtime dependencies. Use `System.CommandLine` for subcommands; keep forwarding and service logic out of command handlers.
- Keep protocol and settings types compatible with Native AOT. Use a source-generated `System.Text.Json` context for wire types and version incompatible changes so that an older CLI cannot misinterpret a service response.
- Prefer a few focused MSTest cases at the behavior boundary: CLI output and exit status, port mappings, and connection lifetime. Extend existing test classes when the behavior belongs there. Keep the default suite independent of live tunnels, GitHub credentials, and fixed local ports.
- Use LF for text files. Split methods by responsibility rather than removing whitespace or comments to pass a gate.

## Mandatory agent review

After implementing any change, including documentation or configuration, the root agent must automatically start an independent review. Do not wait for a user request.

1. Select the most capable available model from a different vendor than the root agent's (for example, Anthropic for an OpenAI root agent or vice versa). Choose reasoning effort and context length based on the complexity of the changes, favoring higher effort and longer context.
2. Launch a fresh, read-only review subagent with a clean context. Give it the task requirements and the full current change set, including new files, without passing along the implementation conversation or previous reviews.
3. Evaluate every finding, fix all actionable issues, and validate the fixes. If anything changes, repeat from step 1 for the entire updated change set, not just the fixes.

There is no round limit. Only push or report completion when a review of the final changes leaves no actionable findings. If genuinely blocked, including when no eligible cross-vendor reviewer is available, stop and report the blocker and any unresolved findings rather than bypassing review.

## Quality gates

**Before pushing, run `dotnet eng/quality.cs coverage` on the commit being pushed in a clean Linux x64 checkout.** Do not push unless it passes, even for Windows-only changes. On Windows, use `wslc run --rm` to run the check in the [disposable .NET 11 SDK container](#build-and-test). The CRAP gate scores WinUI methods against Linux coverage; passing Windows tests or Roslyn metrics is not a substitute.

Edit [code-metrics-baseline.props](code-metrics-baseline.props) to change a numeric quality threshold. MSBuild and the engineering scripts read the same literal integers; CI never rewrites them. The production build generates the Roslyn analyzers' `CodeMetricsConfig.txt` under `obj/`. Review baseline changes explicitly.

Run `dotnet eng/guard.cs origin/main` before pushing and after every rebase. CI flags common suppressions, ignored tests, measurement exclusions and gate relaxations in each commit. Tags recheck all commits since the guard's introduction, including those in a failed release. Document each intentional exception in the introducing commit's trailer `Quality-Exception: <key> <reason>` using its file:line or baseline key. In a corrective commit use `Quality-Exception: <sha>:<key> <reason>`; refresh these full SHA keys if the referenced commits were rebased. The line-based checks supplement review and do not waive the actual gates. Keep all production projects in the solution and `Repository.Components` except the standalone BrowserSsh project. For viewer changes, CI builds both clients and runs the browser fixtures without deploying.

Run the same checks as CI from the repository root. No global .NET tools are required. Run formatting after a build or restore.

```shell
dotnet eng/quality.cs coverage
dotnet eng/metrics.cs
dotnet eng/duplication.cs
dotnet eng/test-duplication.cs
dotnet eng/test-architecture.cs
dotnet eng/test-arguments.cs
dotnet eng/test-guard.cs
dotnet eng/quality.cs mutation
dotnet format whitespace DevTunnelSvc.slnx --no-restore --verify-no-changes
```

| Gate | Passing condition |
| --- | --- |
| Coverage | Line and branch coverage must each meet their configured minimum across the core and native host combined. Both assemblies must be measured. Exclude only the framework generators' JSON serializers and native interop stubs, not the handwritten service or platform code. |
| CRAP (complexity vs. coverage) | No method scores above `crapMethodThreshold`: total CRAP load is zero. Coverage must match production methods. |
| Mutation | The detected/valid score must meet `detectedMutants / validMutants`, without rounding. Each file with valid mutants needs a kill; an empty run fails. `mutationReportHigh` only colors the report. |
| Duplication | No repeated non-overlapping sequence of `minCloneTokens` or more identical C# tokens, within or across files. The check includes production, Windows code, tests, and `eng/` tools. |
| Maintainability | Production builds enforce the Roslyn complexity, inheritance, coupling, and maintainability limits. `eng/metrics.cs` also caps source and executable lines per declared method. |
| Argument names | `eng/metrics.cs` checks handwritten production calls to repository APIs on both native hosts and in BrowserSsh. Name literal `bool` and `bool?` flags (`Forward(host: true)`). For multiple `int` port parameters, name the argument unless its identifier or member already matches the parameter (`LocalPort: clientListenPort`). |

The [AuthBridge duplication rule](https://github.com/VasiliyNovikov/AuthBridge/blob/e06413cd564f62da46bf656a0365dd679fac2763/duplication.cs) uses Roslyn with `WINDOWS` defined. Select platform-specific test files in the test project rather than hiding whole files behind `#if !WINDOWS`. Using directives, comments, and whitespace do not count; identifiers and literals must match exactly. Hidden directories and build/test outputs are skipped. Extract shared behavior rather than adding exclusions or raising the threshold.

CI measures these gates on Ubuntu x64. Inspect `artifacts/coverage/` for Cobertura XML and CRAP JSON, `artifacts/metrics/report.json` for per-symbol measurements, `artifacts/duplication/report.json` for the file and line range of every copy, and `artifacts/mutation/<component>/reports/` for Stryker HTML and JSON. GitHub Actions uploads these as `code-quality` and `mutation`.

The coding conventions and gates adapt [AuthBridge's contributor guidelines](https://github.com/VasiliyNovikov/AuthBridge/blob/f2b94d2a5aec4db6fd622a4b134941e40273b319/AGENTS.md) to DevTunnelSvc.
