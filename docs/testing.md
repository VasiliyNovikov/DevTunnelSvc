# Building and testing

Run from the repository root with the .NET 11 SDK. The solution selects the native platform; build and run Windows code on Windows and Linux code on Linux. See the [architecture map](../ARCHITECTURE.md) for relevant tests and [quality gates](quality.md) for the pre-push checks.

```shell
dotnet build DevTunnelSvc.slnx
dotnet test DevTunnelSvc.slnx --configuration Release
dotnet test DevTunnelSvc.slnx --filter "FullyQualifiedName=DevTunnelSvc.Tests.CliTests.UnknownArgumentFails"
```

## Time and concurrency

Use `TimeProvider` for time-based decisions and their delays. Use `FakeTimeProvider` in tests. Wait until the timer is armed before advancing the clock; a completed operation doesn't guarantee its next timer exists. Check the boundary just before and at expiry, not a broad range of acceptable wall times. See `AutoUpdateTests.OptInSurvivesRestartButAnAttemptedInstallDoesNotCauseARestartLoop`.

Register the signal before triggering the operation. Use `TaskCompletionSource` with asynchronous continuations, an existing completion task or a cancellation registration. For lifecycle changes cover relevant success, failure/rollback, cancellation and disposal during recovery, including what happens to unrelated mappings. Hold cleanup at a controllable point, assert the owner has not returned early, release in `finally` and await shutdown. See `ServiceTests.ClosingALostMappingCancelsAndAwaitsTheActiveReconnect`.

Never sleep and assume readiness. A real deadline should only bound a hung test. When an external process or SDK exposes no signal, poll an observable condition with a cancellation deadline; the condition, not a delay or retry count, establishes success.

## Compatibility fixtures

When changing a wire or storage contract, keep a synthetic payload in the shape emitted by a released version, independent of current serializers. Check the observable effect on today's reader and read critical fields from today's output independently. Permit compatible additions; do not assert property ordering or regenerate old inputs from today's records. Add a versioned fixture for intentional breaks and test rejection before side effects.

`ServiceTests` covers v0.1.6 ephemeral hosts, v0.1.16 `stop`, v0.1.22 listen-port `disconnect`, the [v1 to v2 mapping upgrade](releases.md#upgrade-migrations), relay registration order and a v3 shutdown exchange. `LifetimeTests` exercises startup after a skipped update callback. `AutoUpdateTests` covers the v0.1.44 consent and retry timestamp layout. Use synthetic examples only, never captured traffic, keys or real state.

## Isolation

Keep the default suite independent of live tunnels, fixed ports, GitHub credentials and the desktop. Use `LoopbackRelay` for HTTPS and WebSocket forwarding, with a temporary certificate and substitute GitHub responses. Use a substitute clipboard, temporary credential directories and synthetic tokens.

Wire real per-user resources (control pipe, state directory and local CLI actions) only in `Main` and public production overloads. Internals used by tests must take them as required arguments: Stryker can remove the left operand of `testValue ?? realDefault`, driving the developer's running service or overwriting their saved sign-in.

Tests and engineering drivers must support simultaneous runs under the same user. Use worktree-local outputs or unique temporary directories, unique pipes and isolated state. Bind loopback listeners to port `0` when possible. Use `TestPorts.Reserve()` for ports handed to another listener or reused after restart. Coordinate only inherently shared resources such as Windows foreground focus, not whole suites. Clean up only resources your run owns. Run affected tests concurrently in two worktrees when changing test infrastructure.

## Disposable Linux

On Windows, use `wslc run --rm` with `mcr.microsoft.com/dotnet/sdk:11.0`. Mount the checkout read-only and build a clean copy of the intended commit inside the container; never share Windows `bin` or `obj`. A linked worktree's `.git` file is not the Git object database. Mount the main checkout read-only, clone it with `--no-hardlinks` inside the container and check out the proposed SHA explicitly. Verify `git rev-parse HEAD` and an empty `git status --porcelain` before testing.

In the disposable environment provide `ssh`, `ssh-keygen` and `tmux` for hosted terminal tests, plus `openssh-server` and `/run/sshd` for the browser terminal. Set `DEVTUNNELSVC_TEST_SSHD=1` as CI does. The terminal fixtures use temporary keys and loopback only. Never use developer keys or a live server.

## Browser viewers

Normal solution tests omit `RelayBrowserTests.cs`. Follow the [CI policy job](../.github/workflows/ci.yml) for the actual filters and [viewer prerequisites](../README.md#enable-browser-access). Use disposable Linux with the SSH fixture, PowerShell and Python 3 (`python-is-python3` on Ubuntu). Emscripten needs Python to link Skia and HarfBuzz. Build matching assets before the tests and set `-p:RelayBrowserTests=true` on both build and test:

```bash
(
set -e
export DEVTUNNELSVC_TEST_SSHD=1
dotnet workload install wasm-tools
dotnet eng/relay-assets.cs --terminal --preview
dotnet build DevTunnelSvc.slnx -c Release -p:RelayBrowserTests=true
pwsh DevTunnelSvc.Tests/bin/Linux/Release/net11.0/playwright.ps1 install --with-deps chromium --only-shell
for test in DashboardChoosesTrafficUnitsPerTunnel GeckoLoadsApplication GhosttyConnects; do
  dotnet test DevTunnelSvc.slnx -c Release -p:RelayBrowserTests=true --no-build --filter "FullyQualifiedName~$test" -- RunConfiguration.TreatNoTestsAsError=true
done
)
```

The CI viewer job never deploys.

## Installers, UI and updates

- Test the shipped, SDK-independent bootstrap scripts with `dotnet eng/test-install.cs`, not a C# reimplementation. It runs Windows PowerShell 5.1 (`powershell.exe`, not `pwsh`) or POSIX `sh` with isolated homes and offline substitutes for downloads, registry writes, hardware queries and service commands. Load test cmdlets into the PowerShell session running the installer; parent mocks cannot intercept child commands.
- On Windows, `dotnet eng\demo.cs` exercises the interactive tray using a fake service. `dotnet eng\demo.cs --test` also checks the connection form, key manager, SSH, reconnect and licenses without creating a sign-in browser. Keep both the fake service and the demo entry point out of shipped builds.
- After building both viewer assets, `dotnet eng\demo-browser.cs --windows --capture artifacts\showcase` exercises the XAML catalog and both viewers in Edge and in the Windows demo. Compare `browser.png`, `browser-dark.png` and `browser-compact.png` for light, dark and narrow 3x rendering. `browser-commands.png` shows the web-only CLI helpers. Compare `keys.png` and `windows.terminal.keys.png` for the shared key manager, including the key source, wrapped public text and per-port fingerprints. `windows.webview2.png` must show the interactive site directly, without Gecko's canvas. Both `*.fullscreen.png` captures should have the shared toolbar and no tabs. The driver exercises Escape in the terminal and the focused WebView2 child. Omit `--windows` on Linux, with Playwright Chromium installed. See the [interactive demo](../README.md#connect-from-the-dashboard).
- To exercise WebView2 process loss, set `DEVTUNNELSVC_TEST_BROWSER_EXIT` to `preview` for the Windows capture above. When prompted, verify the printed browser PID still belongs to the printed demo process and its isolated profile, then run `Stop-Process -Id <browser-pid>` from a second terminal within 45 seconds. Never target a process by name. The failed tab must show an error and close cleanly while Manage and the other viewer remain usable. Unset the variable after the exercise.
- Run `dotnet eng\test-update.cs` on Windows for offline forced, automatic and tray updates across two published bundle layouts, including failed installs and restarts. Exercise real SCM lifecycle and cross-identity updates **only** on a disposable hosted Windows runner.
