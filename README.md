# DevTunnelSvc

> [!IMPORTANT]
> This repository is **100% vibe-coded**.

DevTunnelSvc hosts and connects to private Microsoft Dev Tunnels on Windows and Linux. A per-user background service owns the SDK connections, so closing the CLI does not stop your forwards.

## Install

Run the matching command as the user who will use the tunnels, **without sudo or an elevated PowerShell**. The installer downloads the latest stable GitHub Release for your architecture, checks its size and SHA-256 digest, registers and starts the per-user service, and immediately runs GitHub device login if you're signed out. Approve the sign-in yourself in a browser. You can inspect the [Linux script](install.sh) or [Windows script](install.ps1) before running it.

**Linux** (glibc 2.28+, `sh`, `curl`, `jq`, GNU coreutils, `loginctl`, and a running systemd user manager):

```sh
curl -fsS https://raw.githubusercontent.com/VasiliyNovikov/DevTunnelSvc/main/install.sh | sh
```

The Linux installer enables **systemd lingering** for your account so the service can start at boot and keep tunnels running after your last logout. This setting applies to all your systemd user services. If local policy denies the change, the installer stops and prints the command an administrator can run. Then rerun the installer as yourself.

**Windows** (PowerShell 7 recommended, Windows PowerShell 5.1 also supported):

```powershell
irm https://raw.githubusercontent.com/VasiliyNovikov/DevTunnelSvc/main/install.ps1 | iex
```

Linux installs to `~/.local/bin/devtunnelsvc`; add `~/.local/bin` to your shell's `PATH` if needed. Windows installs to `%LOCALAPPDATA%\Programs\DevTunnelSvc\devtunnelsvc.exe` and adds that directory to the current PowerShell session and per-user `PATH`. If another terminal still has the old `PATH`, use the printed install path until the next sign-in. Re-running an installer reuses a matching binary and does not sign you out or stop active mappings. For a different existing version, use the [CLI updater](#stop-update-and-remove) instead.

### Install with a coding agent

Use the copy button on this block and paste the prompt into your agent:

```text
Install DevTunnelSvc for my current user on this machine. Detect the OS and run only its official installer, without sudo or elevation:
Linux (sh): curl -fsS https://raw.githubusercontent.com/VasiliyNovikov/DevTunnelSvc/main/install.sh | sh
Windows (PowerShell): irm https://raw.githubusercontent.com/VasiliyNovikov/DevTunnelSvc/main/install.ps1 | iex
The installer registers and starts my per-user service and begins GitHub device login if needed. Let me complete authorization in the browser; do not request my password or access/refresh tokens. If setup fails, show the error rather than bypassing verification or replacing an existing installation. After I finish signing in, run devtunnelsvc --version and devtunnelsvc status (use the printed install path if necessary) and tell me the version and sign-in state.
```

### Manual download

Choose an asset from [GitHub Releases](https://github.com/VasiliyNovikov/DevTunnelSvc/releases). V1 uses **self-contained, single-file ReadyToRun** with the official C# SDK. It includes the .NET runtime and can JIT code; no separate .NET installation is needed. The bundle extracts native runtime libraries to a per-user cache on first launch.

| OS | x64 | Arm64 |
| --- | --- | --- |
| Windows | `devtunnelsvc-win-x64.zip` | `devtunnelsvc-win-arm64.zip` |
| Linux | `devtunnelsvc-linux-x64` | `devtunnelsvc-linux-arm64` |

Keep the executable in a stable, user-writable location on `PATH`. On Windows, extract `devtunnelsvc.exe`. On Linux, install the downloaded binary as `devtunnelsvc` with execute permission (for example, `install -Dm755 devtunnelsvc-linux-x64 ~/.local/bin/devtunnelsvc`). Linux releases target **glibc 2.28 or newer**, not musl/Alpine, and use the distribution's normal .NET system dependencies including ICU and OpenSSL.

## Forward an application

Install on **both machines** and use the same GitHub account for this example. If you downloaded the binary manually, run the following setup commands; the one-line installers already run them. `install` registers the Windows tray process at sign-in or installs and enables the Linux systemd **user** unit.

```shell
devtunnelsvc install
devtunnelsvc start
devtunnelsvc login
```

`devtunnelsvc login` prints the one-time GitHub code, copies only that code to your clipboard if available, and opens GitHub in your default browser. Paste or type the code there and approve the request. Use `devtunnelsvc login --no-clipboard` to leave your clipboard unchanged, or `--no-browser` to open the printed URL yourself. The flags can be combined.

On Linux, clipboard copying uses `wl-copy` on Wayland or `xclip`/`xsel` on X11. The browser uses `xdg-open` or an executable named by `BROWSER` (including a browser-forwarding helper). Neither a clipboard nor a local browser is required: you can enter the printed code on another device.

On the **host**, start your application on `127.0.0.1:3000`. Create a private tunnel, then use the `id.cluster` printed by `create` in place of `TUNNEL`:

```shell
devtunnelsvc create
devtunnelsvc host TUNNEL:8080:3000
```

To choose the ID instead of generating one, use `devtunnelsvc create build-vm`. You can combine it with a region: `devtunnelsvc create build-vm --region euw` prints `build-vm.euw` on success. Pass only the ID (without `.euw`) to `create`, then use the full `id.cluster` with `host`, `connect`, and `delete`. If the ID is already taken in that region, creation fails rather than overwriting the existing tunnel.

The `cluster` part of the ID is the tunnel's region. `create` uses the region Dev Tunnels recommends for your network, which isn't always the nearest one. `devtunnelsvc regions` compares every region, fastest first. `LATENCY` is one HTTPS round trip from this machine over an already open connection, and `-` means the region couldn't be reached. `AVAILABILITY`, `LOAD`, and `REASON` come from the service and only cover the regions it considered for your account. To choose a region, pass its `REGION` value, for example `devtunnelsvc create --region euw`. A tunnel can't change regions, so pick one close to both machines.

On the **client**, use the same tunnel ID. Because both machines use the same account, `devtunnelsvc list` shows it as well, along with each tunnel's current host and client connection counts, expiration time (UTC), and registered tunnel ports. A `-` marks a value the Dev Tunnels service didn't report.

```shell
devtunnelsvc list
devtunnelsvc connect TUNNEL:8080:5000
devtunnelsvc status
```

Connect your TCP client to `localhost:5000`. Traffic travels through tunnel port `8080` to the host's port `3000`. The client binds loopback only; an occupied listen port is an error. Both commands take `TUNNEL:PORT[:LOCAL_PORT]`: `PORT` is the tunnel port that both machines share, and `LOCAL_PORT` is the port on this machine, the host's target or the client's listener. It defaults to `PORT`, so `devtunnelsvc host TUNNEL:22` hosts local SSH on tunnel port 22. A client maps each tunnel port once.

`host` accepts `--protocol auto|http|https`. Omit it to use `auto` for a new tunnel port or keep an existing port's protocol. For SSH and other raw TCP traffic, use `auto`; the port numbers do not change. For an HTTPS application, for example, use `devtunnelsvc host TUNNEL:443:8443 --protocol https`. An explicit protocol updates a differently configured port and is saved with the host mapping for restarts. To change an active mapping, `unhost` it before hosting again. Clients do not need a protocol option.

A tunnel can host several ports. Run `host` once per tunnel port, for example `host TUNNEL:8422:22` and then `host TUNNEL:8480:80`; each needs its own target port. The host mappings share the tunnel's one host connection, so adding or removing a port doesn't interrupt the others. If that connection has ended, for example because another host took over the tunnel, the tunnel's next `host` command reconnects all of its ports.

## Saved sign-in

Sign in once per machine. `devtunnelsvc` keeps its own GitHub credential across service stops, reboots, and CLI updates; it does not read or change the official `devtunnel` CLI's login. When the service next needs an expiring access token, it uses GitHub's device-flow refresh token and saves the rotated pair. If GitHub revokes the authorization or the refresh token itself expires, run `devtunnelsvc logout` and `devtunnelsvc login` again.

If upgrading from a memory-only build, stop the old service before replacing the executable. Start the new service and run `devtunnelsvc login` once to save the sign-in.

- **Windows:** `%LOCALAPPDATA%\DevTunnelSvc\auth\github.dpapi`, encrypted with Windows Data Protection (DPAPI) for the signed-in user.
- **Linux:** `$XDG_DATA_HOME/DevTunnelSvc/auth/github.json` (normally `~/.local/share/DevTunnelSvc/auth/github.json`). The file is **not encrypted**: it is readable and writable only by its owner (`0600`) inside a private directory (`0700`). This works without a desktop keyring. Protect backups and disk access accordingly.

`devtunnelsvc logout` stops and forgets this account's mappings and deletes the local saved credential; it does not revoke the GitHub App authorization or delete cloud tunnels. To revoke the authorization itself, use your GitHub account settings.

## Stop, update, and remove

Successful `host` and `connect` commands save their tunnel ID and exact ports in the per-user `DevTunnelSvc` state directory (`mappings.json`, separate from sign-in). The service re-hosts and reconnects these mappings on startup, including after an update. An offline peer doesn't block startup or other mappings: `devtunnelsvc status` shows which mappings are restoring or retrying. Failed restores retry every 30 seconds; `list` queries your cloud tunnels instead.

To close **and forget** one mapping, pass its `TUNNEL:PORT` without the local port: `devtunnelsvc unhost blue-tunnel.use2:8080` or `devtunnelsvc disconnect blue-tunnel.use2:8080`. The `host:` or `connect:` prefix that `status` shows is optional. Removing a port also closes its open connections. Neither command deletes the cloud tunnel; only `delete TUNNEL` does that. `devtunnelsvc stop` takes no mapping name: like tray **Exit**, it stops the service and preserves mappings for the next start. When upgrading from v0.1.6 or earlier, reissue `host` and `connect` once: those versions never saved their mappings.

<img src="DevTunnelSvc/Assets/devtunnelsvc.png" width="32" height="32" alt="Teal tunnel and outbound arrow"> On Windows, right-click the notification-area icon for **Status**, **Check for updates**, **Auto-update**, **About**, or **Exit**. **Status** opens or refreshes two lists: the signed-in account's available tunnels and registered ports, and this service's local hosts and client connections. Local rows show the tunnel port, host target or client listener, and connection state even if the cloud list is unavailable. The menu stays available while Status is open. **About** shows the running version. The Windows Forms menu and dialogs follow the Windows 11 app theme; high contrast and older Windows versions use system colors. **Exit** stops the service and its mappings without signing you out or removing its startup registration.

```shell
devtunnelsvc update --check
devtunnelsvc update --force
```

On both platforms, `update --check` only reports availability. `update --force` checks for a newer stable release first. Without asking, it stops a running service, verifies the release asset's SHA-256 digest, installs it, and starts the service, even if the service was stopped beforehand or the install failed. It checks that the installed CLI can reach the service after the starter exits. The Windows tray's **Check for updates** action asks before installing. Once a tray check or the service's automatic check finds a newer release, the item reads **Update to vX.Y.Z**. Opening the menu itself does not check GitHub. Saved sign-in and mappings are preserved. If you're already up to date, nothing is stopped, reinstalled, or started.

**Automatic updates are off by default.** Select **Auto-update** in the Windows tray, or run `devtunnelsvc auto-update enable` on either platform. Both explain the interruption and ask for confirmation. Once enabled, the running service checks immediately and then every five minutes. It installs newer stable releases without asking again. **Active connections are interrupted** while the service restarts; saved hosts and forwards are restored, but applications may need to reconnect.

The setting is per user and survives service restarts and updates. While the service is running, use `devtunnelsvc auto-update status` to see it or `devtunnelsvc auto-update disable` to turn it off. Unchecking the tray item does the same. Disabling does not stop any tunnels, and a stopped service does not check for releases.

Plain `update` never stops a running service. To control downtime yourself, run `devtunnelsvc stop`, `devtunnelsvc update`, then `devtunnelsvc start`. `devtunnelsvc run` runs in the foreground for diagnostics. Linux requires a running systemd user manager for `install` and `start`. If you installed the binary manually rather than using `install.sh`, run `loginctl enable-linger "$(id -u)"` to keep the service running after logout.

**Upgrading from v0.1.16 or earlier:** stop the old service with `devtunnelsvc service stop` before running `devtunnelsvc update`. Once the new binary is installed, run `devtunnelsvc install` once to rewrite the Windows sign-in entry or Linux systemd unit, then `devtunnelsvc start`. The new CLI does not accept the `service` prefix. If the old automatic or forced updater already installed the new binary but reported a restart failure, run those same two commands; your saved mappings and sign-in are preserved.

For a later update that reports **Installed** but did not restart the service, run `devtunnelsvc start`. See the [application log](#application-log) for the install, restart, and readiness results.

To uninstall, run `devtunnelsvc logout` to remove the credential, then stop the service. On Windows remove the `DevTunnelSvc` value from `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. On Linux run `systemctl --user disable devtunnelsvc.service`, remove `devtunnelsvc.service` from your systemd user configuration directory, and run `systemctl --user daemon-reload`. Then remove the downloaded executable.

Removing the Linux unit leaves lingering enabled. If no other user services need it, you can turn it off with `loginctl disable-linger "$(id -u)"`.

## Application log

The service and updater append to the same per-user `app.log`. It records service starts and stops, tray selections, command outcomes, relay state changes, mapping restore attempts, and update stages and exit codes. Each entry has a UTC timestamp, process ID, and source. Successful `status` and service PID probes are omitted. Credentials, tunnel identifiers, ports, routes, exception messages and raw command output are not recorded.

On Windows, read recent events with `Get-Content "$env:LOCALAPPDATA\DevTunnelSvc\app.log" -Tail 50` in PowerShell. On Linux, use `tail -n 50 "${XDG_DATA_HOME:-$HOME/.local/share}/DevTunnelSvc/app.log"`. The newest entries stay in `app.log`; `app.log.1` holds the previous 256 KiB generation. A restart or update does not clear the log.

Existing `update.log` files are left untouched. An upgrade **from v0.1.8** still writes its updater events there because the outgoing executable performs the update. Earlier versions had no update log.

For design requirements, coding guidelines, build commands, and release publishing, see [AGENTS.md](AGENTS.md).
