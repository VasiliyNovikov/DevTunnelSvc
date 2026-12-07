# DevTunnelSvc

> [!IMPORTANT]
> This repository is **100% vibe-coded**.

DevTunnelSvc forwards TCP traffic through private Microsoft Dev Tunnels on Windows and Linux. A per-user service keeps tunnels running after you close the CLI.

## Install

On both machines, run the installer as your normal user (**no sudo or elevation**). It verifies the latest stable release's size and SHA-256 digest, registers and starts the service, and prompts for GitHub sign-in in a browser if needed.

**Linux** ([inspect script](install.sh)): glibc 2.28+ (not musl/Alpine), ICU, OpenSSL, `sh`, `curl`, `jq`, GNU coreutils, `loginctl`, and a running systemd user manager.

```sh
curl -fsS https://raw.githubusercontent.com/VasiliyNovikov/DevTunnelSvc/main/install.sh | sh
```

Add `~/.local/bin` to `PATH` if needed. The installer enables lingering so **all your systemd user services** can run at boot and after logout. If policy blocks this, have an administrator run the printed command, then rerun the installer as yourself.

**Windows** ([inspect script](install.ps1)): PowerShell 7 recommended; Windows PowerShell 5.1 also supported.

```powershell
irm https://raw.githubusercontent.com/VasiliyNovikov/DevTunnelSvc/main/install.ps1 | iex
```

The installer adds `%LOCALAPPDATA%\Programs\DevTunnelSvc` to the current and per-user `PATH`. Use the printed executable path in terminals that still have the old `PATH`.

The default Windows install starts at sign-in and needs no administrator. For tunnels that start **at boot and survive sign-out**, use [Windows Service mode](#optional-windows-service).

Rerunning the installer reuses a matching binary without interrupting mappings. For a newer version, use the [updater](#updates). Other install options: [coding agent](#install-with-a-coding-agent) or [manual download](#manual-download).

### Windows PowerShell tab completion

On Windows, `devtunnelsvc install` and every applied update install the `DevTunnelSvc.Completion` module for both **Windows PowerShell 5.1** and **PowerShell 7**. To enable it in the current shell, run:

```powershell
Import-Module DevTunnelSvc.Completion
```

Add that line to the edition's `$PROFILE` to enable it in future sessions. Try `devtunnelsvc auto-update en<Tab>`. Completion works with `devtunnelsvc` or `devtunnelsvc.exe` on `PATH` and doesn't need a running service. `devtunnelsvc completion powershell` (alias `pwsh`) prints the registration script. The installer does not change profiles or execution policy; policies that require signing also require an approved signature for the generated module.

### Linux tab completion

`devtunnelsvc install` and every applied update install or replace three completion files for the current user. No shell profiles are edited. With the default XDG data and config directories, the files are:

- **Bash:** `~/.local/share/bash-completion/completions/devtunnelsvc.bash`, loaded on demand when `bash-completion` is enabled. Without it, use `source <(devtunnelsvc completion bash)` in `~/.bashrc`.
- **Zsh:** `~/.local/share/zsh/site-functions/_devtunnelsvc`. If the directory is not already on `fpath`, put `fpath=("${XDG_DATA_HOME:-$HOME/.local/share}/zsh/site-functions" $fpath)` in `~/.zshrc` **before** `compinit`.
- **Fish:** `~/.config/fish/completions/devtunnelsvc.fish`, loaded on demand.

Open a new shell and try `devtunnelsvc auto-update en<Tab>`. Suggestions come from the installed CLI; they don't need a running service or sign-in. `devtunnelsvc completion bash|zsh|fish` still prints the script for manual setup.

## Forward an application

**Host:** Start your application on `127.0.0.1:8080`. Create a tunnel, then replace `TUNNEL` with the full `id.cluster` it prints:

```shell
devtunnelsvc create
devtunnelsvc host TUNNEL:8080
```

**Client:** Using the same GitHub account and tunnel ID, run:

```shell
devtunnelsvc connect TUNNEL:8080
```

Connect to `localhost:8080` on the client to reach the host app. Both commands use the tunnel port locally by default. Append `:LOCAL_PORT` to `TUNNEL:PORT` only if the host target or client listener needs a different port. The client listens only on loopback and maps each tunnel port once; an occupied listen port is an error.

`devtunnelsvc list` shows cloud tunnels, connection counts, UTC expiration and registered ports (`-` means unreported). `devtunnelsvc status` shows local mappings, including those still restoring.

<details>
<summary>Choosing a region, setting a protocol, or hosting multiple ports</summary>

- **ID and region:** `create` generates an ID in the recommended region by default. `devtunnelsvc create build-vm --region euw` requests `build-vm.euw` and fails if taken. Give `create` the bare ID; use `id.cluster` with `host`, `connect`, and `delete`. Regions are fixed. `devtunnelsvc regions` ranks them by HTTPS round-trip time from this machine (`-` means unreachable); availability, load and reason cover only regions assessed for your account.
- **Protocol:** `host` accepts `--protocol auto|http|https`. Use `auto` for raw TCP (including SSH). Omitting the flag keeps an existing port's protocol or uses `auto` for a new port. For example, `devtunnelsvc host TUNNEL:443 --protocol https` sets and saves HTTPS; `unhost` before changing an active mapping.
- **Multiple ports:** Run `host` once per tunnel port, each with its own target. Ports share a host connection; removing one leaves the others up. If that connection drops, the service restores the routes together without displacing another reported active host.

</details>

## Saved sign-in

`devtunnelsvc login` prints GitHub's one-time code, copies only that code if a clipboard is available, and opens the approval page. Use `--no-clipboard`, `--no-browser`, or both. On Linux, copying uses `wl-copy` (Wayland) or `xclip`/`xsel` (X11); the browser uses `xdg-open` or the executable in `BROWSER`. You can enter the code on another device.

The service refreshes its own credential, separate from the official `devtunnel` CLI, and keeps it across reboots and updates:

- **Windows:** `%LOCALAPPDATA%\DevTunnelSvc\auth\github.dpapi`, encrypted for the signed-in user with DPAPI.
- **Linux:** `$XDG_DATA_HOME/DevTunnelSvc/auth/github.json` (normally `~/.local/share/DevTunnelSvc/auth/github.json`), **unencrypted** with file mode `0600` and directory mode `0700`. Protect disks and backups.

`devtunnelsvc logout` stops and forgets **all mappings** and deletes the local credential, not cloud tunnels or the GitHub App authorization. Revoke authorization in GitHub settings. If authorization is revoked or the refresh token expires, run `logout` then `login`.

## Stop, update, and remove

Successful mappings are saved separately from credentials in the per-user `DevTunnelSvc` state directory (`mappings.json`). Startup tries each mapping immediately. If an established relay disconnects and the SDK cannot recover it, the service retries after 30 seconds, using fresh endpoint information and the original ports. Failed attempts also wait 30 seconds before retrying; an offline peer doesn't block other tunnels. Applications must reopen TCP connections interrupted by the loss.

| `devtunnelsvc` command | Effect |
| --- | --- |
| `stop` / `start` | Stop or start the service without forgetting mappings or sign-in. |
| `run` | Run in the foreground for diagnostics. |
| `unhost TUNNEL:PORT` | Close connections and forget only the host mapping. |
| `disconnect TUNNEL:PORT` | Close connections and forget only the client mapping. |
| `delete TUNNEL` | Delete the cloud tunnel. |

For `unhost` and `disconnect`, omit the local port. The `host:` or `connect:` prefix from `status` is optional.

<img src="DevTunnelSvc/Windows/Assets/devtunnelsvc.png" width="32" height="32" alt="Teal tunnel and outbound arrow"> On Windows, right-click the tray icon and choose **Manage**. Select a tunnel. The port picker skips ports already mapped by this client and selects the port automatically if only one remains. Keep or change the **Local listen port** and click **Connect**. To close and forget a client mapping, select it under **Local hosts and connections** and click **Disconnect**. This works even if the cloud list is unavailable. **About** shows the version. **Exit** stops the default sign-in service; in [Windows Service mode](#optional-windows-service), it closes only the tray.

**Try the Windows UI without a service.** From a checkout with the .NET 11 SDK, run `dotnet eng\demo.cs`. It opens the real WinUI Manage window and adds a separate **DevTunnelSvc Demo** notification-area icon (look in the overflow if hidden). Connect and disconnect the sample clients, try an occupied listener to see an error, and use the icon for About, auto-update consent, or a simulated update. **Exit** removes only the demo icon. All data is in memory; no sign-in, actual tunnels, downloads, settings changes, or service restarts occur.

Use `--scenario signed-out`, `offline`, `current`, or `update-error` to explore those states. `dotnet eng\demo.cs --capture manage.png` saves the sample window and its real tray menu (`manage.tray.png`) without capturing the desktop. The standalone demo is written separately under `artifacts\winui-demo\<rid>\standalone`.

### Updates

Updates install only newer stable releases and verify the download's SHA-256 digest. If already current, no mode stops, starts, or reinstalls anything.

After replacing the executable, the updater runs `devtunnelsvc install --refresh` **from the new installation**. This refreshes the arguments in an existing Windows sign-in entry or systemd `ExecStart` for that executable, without enabling startup, creating a missing entry, or taking over another installation. It also installs the [Windows PowerShell module](#windows-powershell-tab-completion) or [Linux completion files](#linux-tab-completion), even without a startup registration. You can run it manually after upgrading with an older updater.

| `devtunnelsvc` command | Behavior |
| --- | --- |
| `update --check` | Report availability only. |
| `update` | Never stops a running service. For manual downtime: `stop`, `update`, then `start`. |
| `update --force` | Without prompting, stop the service if running, install, then start and check readiness even if it was stopped beforehand or the install failed. |

The Windows tray's **Check for updates** shows a notification if you're already up to date and asks before installing a newer release. **Update to vX.Y.Z** means a newer release was found. If an update reports **Installed** but didn't restart the service, run `devtunnelsvc start` and check the [application log](#application-log).

**Auto-update is off by default.** Select **Auto-update** in the tray or run `devtunnelsvc auto-update enable` and confirm. The service checks immediately, then every five minutes while running, and installs newer releases without asking again. **Updates interrupt active connections**; mappings return after restart, but applications may need to reconnect. The per-user setting persists. Use `devtunnelsvc auto-update status` or `devtunnelsvc auto-update disable` while the service is running; disabling doesn't stop tunnels.

### Uninstall

Run `devtunnelsvc logout`, then `devtunnelsvc stop`. Remove the startup registration below, then delete the executable.

- **Windows:** Remove the `DevTunnelSvc` value from `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. Under your Documents folder, remove `DevTunnelSvc.Completion` from both `WindowsPowerShell\Modules` and `PowerShell\Modules`, and remove its `Import-Module` line if you added it to `$PROFILE`.
- **Linux:** Run `systemctl --user disable devtunnelsvc.service`, delete the unit from your systemd user configuration directory, then run `systemctl --user daemon-reload`. Remove the three [completion files](#linux-tab-completion). If no other user services need lingering, run `loginctl disable-linger "$(id -u)"`.

## Application log

The service, tray and updater share `app.log`. It survives restarts and updates, rotating to `app.log.1` at 256 KiB. Entries record UTC time, PID, source, operations, states and error codes, not credentials, tunnel IDs, ports, routes, exception text or raw output.

- **Windows:** `Get-Content "$env:LOCALAPPDATA\DevTunnelSvc\app.log" -Tail 50`
- **Linux:** `tail -n 50 "${XDG_DATA_HOME:-$HOME/.local/share}/DevTunnelSvc/app.log"`

## Other install options

### Install with a coding agent

```text
Install DevTunnelSvc for my current user. Follow the Linux or Windows command at
https://github.com/VasiliyNovikov/DevTunnelSvc#install without sudo or elevation.
Let me approve GitHub login in the browser; never ask for passwords or tokens.
Stop on errors rather than bypassing verification or replacing an existing version.
Report the version and sign-in state from devtunnelsvc --version and devtunnelsvc status.
```

### Manual download

Choose a [release asset](https://github.com/VasiliyNovikov/DevTunnelSvc/releases). These self-contained, single-file ReadyToRun binaries include .NET. Windows also bundles WinUI and extracts the full runtime to a per-user cache on first launch; a separate Windows App Runtime installation is not needed. Linux does not include WinUI.

| OS | x64 | Arm64 |
| --- | --- | --- |
| Windows | `devtunnelsvc-win-x64.zip` | `devtunnelsvc-win-arm64.zip` |
| Linux | `devtunnelsvc-linux-x64` | `devtunnelsvc-linux-arm64` |

Use a stable, user-writable directory on `PATH`. On Windows, extract `devtunnelsvc.exe`; on Linux, for example, run `install -Dm755 devtunnelsvc-linux-x64 ~/.local/bin/devtunnelsvc`. Then register the Windows tray at sign-in or enable the Linux systemd user unit, start it, and sign in:

```shell
devtunnelsvc install
devtunnelsvc start
devtunnelsvc login
```

For manual Linux installs, run `loginctl enable-linger "$(id -u)"` to keep the service running after logout.

### Optional Windows Service

Windows can run your tunnels **before sign-in**, including when your Windows account uses only Windows Hello. The Service Control Manager (SCM) starts a separate virtual account, `NT SERVICE\DevTunnelSvc-<your SID>`. No personal Windows password, PIN, scheduled task, or interactive desktop is needed at boot. Your normal CLI and tray are clients; closing them or signing out does **not** stop tunnels.

1. As the intended user, install the per-user executable normally. Note its full path with `(Get-Command devtunnelsvc.exe).Source`, and run `devtunnelsvc stop` before switching modes. **Do not log out of DevTunnelSvc** to migrate.
2. From an elevated **64-bit PowerShell**, run the reviewed [service installer](install-windows-service.ps1) from the matching release source. Supply the intended account and its **per-user** executable, not the elevating administrator's profile. The installer downloads and verifies the stable release itself; it never runs the per-user executable elevated. For an offline install, also supply `-PackagePath` and the independently trusted release ZIP `-Sha256`.

   ```powershell
   .\install-windows-service.ps1 -Account 'CONTOSO\alex' -UserExecutable 'C:\Users\alex\AppData\Local\Programs\DevTunnelSvc\devtunnelsvc.exe'
   ```

3. Back in the user's **normal, non-elevated** terminal, run:

   ```powershell
   devtunnelsvc install  # Register the desktop client at sign-in
   devtunnelsvc start    # Start via the Service Control Manager and wait for the control pipe
   devtunnelsvc login    # Authorize GitHub for the new service identity, not Windows
   devtunnelsvc tray     # Open the desktop client now
   devtunnelsvc status
   ```

**State and access:** Services shows `DevTunnelSvc (CONTOSO\alex)`. The CLI verifies the service's Windows identity before sending any request, including the GitHub grant. Only the configured owner and service identity are granted local control. The first GitHub login imports the owner's saved mappings once and stores a **new**, service-account DPAPI grant. The old per-user grant is neither copied nor deleted. Service credentials, mappings, settings and `app.log` are private to the instance's `data` directory; the service cannot update the user's client or profile.

**Updates:** `update --check`, `update --force`, tray confirmation and opt-in `auto-update enable` require no elevation. A private helper running as the service identity independently verifies the selected GitHub release, updates only its own `app` directory, and starts the installed service again even after an install failure. This works when nobody is signed in. A stopped service can activate a maintenance-only helper without opening tunnels. The user's CLI/tray independently verifies and installs its own copy: an open tray refreshes automatically, or the client catches up to the installed stable service version on next use. There is no shared executable to replace by hand. Active connections briefly drop; saved mappings reconnect. `devtunnelsvc run` refuses to start a competing foreground service.

**Return to sign-in startup:** to remove the service grant and its mappings, run `devtunnelsvc logout` first. Exit the tray, finish any update and run `devtunnelsvc stop`. As administrator run `.\install-windows-service.ps1 -Account 'CONTOSO\alex' -Remove`. Removal leaves the private instance directory in place and prints its path. Run `devtunnelsvc install` and `devtunnelsvc start` as the user to return to the original per-user state.

For build, test and release instructions, see [AGENTS.md](AGENTS.md).
