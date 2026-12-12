# DevTunnelSvc

> [!IMPORTANT]
> This repository is **100% vibe-coded**.

DevTunnelSvc forwards TCP traffic through private Microsoft Dev Tunnels or your own OpenSSH relay on Windows and Linux. A per-user service keeps tunnels running after you close the CLI.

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

`devtunnelsvc list` shows available tunnels, connection counts, UTC expiration and registered ports (`-` means unreported). `devtunnelsvc status` shows local mappings, including those still restoring.

<details>
<summary>Choosing a region, setting a protocol, or hosting multiple ports</summary>

- **ID and region:** `create` generates an ID in the recommended region by default. `devtunnelsvc create build-vm --region euw` requests `build-vm.euw` and fails if taken. Give `create` the bare ID; use `id.cluster` with `host`, `connect`, and `delete`. Regions are fixed. `devtunnelsvc regions` ranks them by HTTPS round-trip time from this machine (`-` means unreachable); availability, load and reason cover only regions assessed for your account.
- **Protocol:** `host` accepts `--protocol auto|http|https`. Use `auto` for raw TCP (including SSH). Omitting the flag keeps an existing port's protocol or uses `auto` for a new port. For example, `devtunnelsvc host TUNNEL:443 --protocol https` sets and saves HTTPS; `unhost` before changing an active mapping.
- **Multiple ports:** Run `host` once per tunnel port, each with its own target. Ports share a host connection; removing one leaves the others up. If that connection drops, the service restores the routes together without displacing another reported active host.

</details>

### Use your own SSH relay

Use a Linux OpenSSH server with SFTP and Unix-socket forwarding. No DevTunnelSvc installation or GitHub login is needed on the relay. Register the **same SSH account** on the host and client; use the same local server name (`lab` below) to see identical tunnel IDs. Each machine can use its own key; only its **public** key goes on the server. First verify the server's host-key fingerprint with its administrator and add the verified key to the user's `~/.ssh/known_hosts` on **each** machine. Unknown or changed host keys are rejected, including during automatic recovery.

For SSH-only use on the host and client, [download the binary](#manual-download), then run `devtunnelsvc install` and `devtunnelsvc start`. Unlike the bootstrap scripts, these commands don't start a GitHub sign-in.

```shell
# On each machine; defaults to SSH port 22 and ~/.ssh/id_rsa
devtunnelsvc server add lab tunnel@relay.example.net
# Alternatively, register with an explicit identity and SSH port:
# devtunnelsvc server add lab tunnel@relay.example.net --key ~/.ssh/lab_ed25519 --port 2222

# Host: create a named tunnel in the shared catalog, then publish the application on port 3000
devtunnelsvc create web --server lab
devtunnelsvc host ssh/lab/web:8080:3000

# Client: discover the published port and forward local port 5000 to it
devtunnelsvc list
devtunnelsvc connect ssh/lab/web:8080:5000
```

`list` and the Windows **Manage** dialog show the same shared names and ports even when signed out of GitHub. `list --server lab` queries just that relay. `status`, `unhost`, `disconnect`, and `delete` use the same commands as Microsoft tunnels. SSH forwards raw TCP only: HTTP and HTTPS applications work, but there is no public web-forwarding URL or `--protocol http|https` setting. SSH does not report cloud connection counts or expiration. `server list` shows local registrations; `server remove lab` forgets only the local registration after its mappings are removed. `logout` forgets mappings, not registered servers or SSH key files.

Use a private key readable by the service user without a passphrase prompt: an OpenSSH-format key (`BEGIN OPENSSH PRIVATE KEY`) or an RSA PEM key (PKCS#1 `BEGIN RSA PRIVATE KEY` or PKCS#8 `BEGIN PRIVATE KEY`). If your usual key requires a prompt, use a dedicated relay key rather than removing its protection. No password, agent fallback, or key copying is used. DevTunnelSvc saves the registration and key **path**, not the key material.

**v0.1.39 troubleshooting:** That release reads only OpenSSH-format private keys and can report `publickey` as *skipped* for a valid RSA PEM file. The name `id_rsa` does not identify its format. This is a client-side file-format issue: the same key pair has the same authorized public key regardless of how its private key is encoded.

**What is on the relay?** The administrator sets up stock `sshd`, a dedicated non-sudo Unix account, its `authorized_keys`, and the account-specific SFTP and socket-forwarding settings below. Only the machines' **public** keys go there; their private keys stay on the host and client. There is no DevTunnelSvc daemon, database, or GitHub credential on the relay.

At runtime, `create web --server lab` creates a `web` directory in that account's private `~/.devtunnelsvc` catalog. `host` asks `sshd` to listen on a private Unix socket and publishes `web/8080` as a symlink to it. `connect` listens on the **client's** loopback port `5000`; traffic crosses SSH to the relay socket and then the host's SSH connection to its application on `3000`. Port `8080` is a catalog name, not a TCP listener on the relay. Only the SSH port needs to be reachable. Every key authorized as that Unix account shares the catalog; use separate accounts for separate trust groups.

#### Set up the relay with a coding agent

Give this prompt to an agent with administrative access to the **relay**, substituting your account and public keys:

```text
Configure this Linux OpenSSH server as a DevTunnelSvc relay. Use a dedicated, non-sudo Unix account
with a short home path. Ask me for the host and client PUBLIC keys only; never request private keys,
passwords, or tokens. Install those public keys in its authorized_keys with appropriate ownership
and permissions; the account needs a writable home and a private ~/.devtunnelsvc directory (0700).

Keep my current admin session open. Back up the configuration and preserve all other users' policies.
Ensure the global sftp subsystem is available (don't add a duplicate). Under Match User for the
relay account, require AuthenticationMethods publickey and PubkeyAuthentication yes, disable password
and keyboard-interactive authentication, and use ForceCommand internal-sftp. Allow at least one
session for SFTP. Set AllowStreamLocalForwarding yes, StreamLocalBindUnlink yes and StreamLocalBindMask
0177. Keep GatewayPorts no. Stock OpenSSH also gates socket forwarding on AllowTcpForwarding yes;
scope this to the dedicated account, never the whole server. Its key holders must be trusted to
forward to services reachable by that account. If that is not acceptable, use an isolated relay.
Disable agent and X11 forwarding, tunnels, user RC files and PTYs. Do not use DisableForwarding yes,
MaxSessions 0, or an authorized_keys option that disables forwarding: these also block socket
forwarding or SFTP. Expose only the existing SSH port; do not open application ports in the firewall.

Validate with sshd -t and sshd -T -C for BOTH the relay and admin accounts before reloading sshd.
Show me the relay host public key and its SHA256 fingerprint so I can verify it out of band and enroll
it in known_hosts on each machine (use [hostname]:port for a non-default SSH port). Don't ask clients
to disable host-key checking. Verify SFTP and the documented host/list/connect example before closing
the admin session. If any step would change admin access, stop instead of applying it.
```

An unclean disconnect can leave a published port reserved for its original registration. Restarting that host reclaims its socket. If the host is permanently lost, verify it is stopped before an administrator removes that port's symlink from the remote tunnel directory. `delete` never recursively removes another machine's published ports.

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
| `delete TUNNEL` | Delete the tunnel from its provider. Unhost all published ports before deleting an SSH tunnel. |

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

**State and access:** Services shows `DevTunnelSvc (CONTOSO\alex)`. The CLI verifies the service's Windows identity before sending any request, including the GitHub grant. Only the configured owner and service identity are granted local control. The first GitHub login imports the owner's Microsoft tunnel mappings once and stores a **new**, service-account DPAPI grant. The old per-user grant is neither copied nor deleted. Service credentials, mappings, settings and `app.log` are private to the instance's `data` directory; the service cannot update the user's client or profile.

For SSH relays in this mode, an administrator provisions `known_hosts` and dedicated private keys under `data\.ssh` in the protected service instance. Register the server again with `server add`: omit `--key` for `id_rsa`, or pass a quoted `--key '~/.ssh/KEY_NAME'` for another provisioned file. The virtual account does not use or import the desktop user's keys, registrations, or SSH mappings.

**Updates:** `update --check`, `update --force`, tray confirmation and opt-in `auto-update enable` require no elevation. A private helper running as the service identity independently verifies the selected GitHub release, updates only its own `app` directory, and starts the installed service again even after an install failure. This works when nobody is signed in. A stopped service can activate a maintenance-only helper without opening tunnels. The user's CLI/tray independently verifies and installs its own copy: an open tray refreshes automatically, or the client catches up to the installed stable service version on next use. There is no shared executable to replace by hand. Active connections briefly drop; saved mappings reconnect. `devtunnelsvc run` refuses to start a competing foreground service.

**Return to sign-in startup:** to remove the service grant and its mappings, run `devtunnelsvc logout` first. Exit the tray, finish any update and run `devtunnelsvc stop`. As administrator run `.\install-windows-service.ps1 -Account 'CONTOSO\alex' -Remove`. Removal leaves the private instance directory in place and prints its path. Run `devtunnelsvc install` and `devtunnelsvc start` as the user to return to the original per-user state.

For build, test and release instructions, see [AGENTS.md](AGENTS.md).
