# DevTunnelSvc

> [!IMPORTANT]
> This repository is **100% vibe-coded**.

DevTunnelSvc forwards private TCP traffic on Windows and Linux through the [DevTunnelSvc WebSocket relay](#use-a-websocket-relay). Use a trusted deployment or [deploy one to Azure](#deploy-to-azure-with-github-actions). A per-user service keeps tunnels running after you close the CLI.

## Install

On both machines, run the installer as your normal user (**no sudo or elevation**). It verifies the latest stable release's size and SHA-256 digest, then registers and starts the service. [Register a relay](#forward-an-application) to sign in.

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

The default Windows install starts at sign-in and needs no administrator. To start tunnels **at boot and keep them running after sign-out**, run `devtunnelsvc service enable` from the same terminal. See [Windows Service mode](#optional-windows-service).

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

**Both machines:** replace the example URL with the HTTPS origin of a relay you trust. `server add` starts GitHub sign-in. Approve the relay OAuth App with the same account on both machines.

```shell
devtunnelsvc server add https://relay.example.net
```

**Host:** start your application on `127.0.0.1:3000`. Publish it as tunnel `web`, port `8080`:

```shell
devtunnelsvc host web:8080:3000
```

**Client:** listen on `localhost:5000` and connect to the application there:

```shell
devtunnelsvc list
devtunnelsvc connect web:8080:5000
```

Both commands default the local port to the tunnel port: `host web:8080` and `connect web:8080` use port `8080` everywhere. The client listens only on loopback and maps each tunnel port once; an occupied listen port is an error. Run `host` once per tunnel port to share one host connection. Removing one port leaves the others up.

`host` connects to `127.0.0.1` by default. Use `--target-ip` to select a different destination for each tunnel port. For example, to reach port `80` on two router interfaces from the same host:

```shell
devtunnelsvc host router:8081:80 --target-ip 192.168.10.1
devtunnelsvc host router:8082:80 --target-ip 192.168.20.1
```

Use an IPv4 or IPv6 address without brackets, a port or an interface name. The host saves the destination with the mapping. This can expose a service on another machine reachable from the host. It does not bind a source NIC or change the client's listener. To test actual ingress through each interface, run the host outside the router with a route to each network.

`host` allocates the name automatically. You can also reserve a name with `devtunnelsvc create web` or let `devtunnelsvc create` generate one. Choose 1–32 lowercase letters, digits or hyphens, starting with a letter or digit. `list` shows available tunnels, connection counts, UTC expiration and registered ports. `status` shows local mappings across **all** relays, including those still restoring.

### Multiple relays

The first registration is the default. If you omit its local name, it is called `default`. Give additional relays a name. `server list` marks the default and shows each sign-in state. `server default` prints the current name; pass a name to switch.

```shell
devtunnelsvc server add azure https://another.example.net
devtunnelsvc server list
devtunnelsvc list --server azure
devtunnelsvc host azure/web:8080:3000
devtunnelsvc server default azure
devtunnelsvc unhost web:8080
```

Use `--server NAME` with `login`, `create` and `list`. With `host`, `host-app`, `host-ssh`, `connect`, `unhost`, `disconnect` and `delete`, use `SERVER/NAME` to select a relay explicitly, for example `devtunnelsvc connect azure/web:8080:5000`.

**Upgrading:** saved mappings are renamed automatically without changing the relay or ports. In your own commands and scripts, replace `relay/azure/web` with `azure/web`. The CLI no longer accepts the `relay/` prefix.

Server names are local to each machine. Switching defaults never moves a saved mapping or sign-in. `server remove [NAME]` forgets the selected registration and credential after you remove its mappings. Removing the default promotes the next registration.

### Forward an interactive CLI app over SSH

`host-app` publishes a **fixed program** instead of a TCP application. Each SSH connection gets a new process and a new terminal (Linux PTY or Windows ConPTY). The host needs no system SSH server, port 22, or terminal window. Use the per-user service, not Windows Service mode: the virtual account never runs a program supplied by the desktop user.

On the host, put the clients' **public** keys in the service user's `~/.ssh/authorized_keys` (`%USERPROFILE%\.ssh\authorized_keys` on Windows). Plain Ed25519, RSA and ECDSA keys are supported. Entries with options are ignored, not stripped of their restrictions. On Linux, remove group and other write access to `.ssh` and `authorized_keys`. For ordinary apps, every plain key in this file can use every app you publish; changes take effect on the next login.

```shell
# Host: publish htop on tunnel port 8022, with a private SSH listener on 127.0.0.1:10022
devtunnelsvc host-app terminal:8022:10022 -- htop

# Client: make the tunnel available on 127.0.0.1:2222
devtunnelsvc connect terminal:8022:2222
ssh -p 2222 app@127.0.0.1
```

Each local port defaults to the tunnel port. Verify the SSH host key fingerprint against the host's `host-app` output or `devtunnelsvc status`. Other SSH clients can use the same address, port and username `app` with their usual private key. Request an interactive terminal (`ssh -t`); remote commands, non-terminal sessions, SFTP and additional SSH forwards are not supported.

SSH carries the terminal type and size, resize requests, keystrokes, combined terminal output and exit status on the same connection. An `INT` request sends Ctrl+C to the terminal. `TERM`, `HUP` and `KILL` ask the terminal provider to stop the session's process group or Windows job; `KILL` skips the grace period. Linux reports the actual exit signal when available.

For ordinary apps the service saves the resolved executable, arguments after `--`, and current working directory with the mapping. Don't put secrets in arguments. The app runs with **the host user's permissions**, not in a sandbox. Only authorize trusted users: some programs can run commands or access files. `unhost TUNNEL:8022` removes the listener and ends its app sessions. A service restart restores the mapping, not running processes.

`independent` is the only mode and the default. To share a Linux terminal instead, let `tmux` own a named session: `devtunnelsvc host-app TUNNEL:8022:10022 -- tmux new-session -A -s work`. Each login starts a separate tmux client attached to `work`. Both can type, and the session can outlive an SSH disconnect. **This grants shell access** as the host user.

### Host an SSH server for remote commands

Use `host-ssh` instead of `host-app` for tools that run remote commands without a terminal. **Every accepted key grants full shell and file access as the service user.** Check the [authorized keys](#forward-an-interactive-cli-app-over-ssh) first. DevTunnelSvc handles public-key login itself; no system `sshd`, OS password or separate `app` account is needed. Use the per-user service, not Windows Service mode.

```shell
# Host: TUNNEL:TUNNEL_PORT[:HOST_SSH_PORT]
devtunnelsvc host-ssh work:8022:10022

# Client: TUNNEL:TUNNEL_PORT[:CLIENT_LISTEN_PORT]
devtunnelsvc connect work:8022:2222
ssh -p 2222 app@127.0.0.1
ssh -p 2222 app@127.0.0.1 echo ready
```

Verify the host fingerprint against the host's `host-ssh` output or `devtunnelsvc status`. Each connection supports one session; use separate connections rather than SSH multiplexing. Sessions start in the user's home directory. Without a PTY, stdin, stdout and stderr are separate binary streams. SSH forwarding is not supported.

By default, Windows starts PowerShell 7 (or Windows PowerShell if 7 isn't installed) without profiles for shell logins and `cmd.exe /d /s /c` for commands. Linux uses `/bin/bash` without profile or `.bashrc` files for both. To change startup for one mapping, use either or both options when publishing it:

```shell
devtunnelsvc host-ssh work:8022:10022 --load-profile --env EDITOR=vim --env "PROJECT=work tree"
```

- `--load-profile` loads profiles for **both shells and remote commands**. Windows commands now use PowerShell syntax instead of `cmd.exe`. Linux starts login Bash, which reads `/etc/profile` and the first readable `~/.bash_profile`, `~/.bash_login` or `~/.profile`. Profile output can interfere with tools that parse command output. SFTP never runs a shell profile.
- Repeat `--env NAME=VALUE` to set variables for each shell, command and SFTP process, not for the service. Use distinct names with ASCII letters, digits and underscores, not starting with a digit. Values can be empty or contain `=`. Profiles can change them; a PTY uses the client's `TERM`. **Don't pass secrets**: values can appear in shell history and are saved in plain text with ordinary mappings.

`unhost` and publish again to change these settings.

The SSH library supports server-initiated key rotation. Clients that initiate an earlier rekey can disconnect with `Key exchange not started`.

Modern `scp` and `sftp` use the system's `sftp-server` program, not the system SSH service. On Windows this is `System32\OpenSSH\sftp-server.exe` from the OpenSSH Server feature; on Debian/Ubuntu install `openssh-sftp-server`. Without the helper, shell and command sessions still work. After installing it, unhost and publish again.

`devtunnelsvc unhost work:8022` closes the listener and its SSH sessions and forgets the mapping. Services that explicitly detach from a command can keep running; stop them separately.

On Linux, `setsid` leaves the command's process group but not the systemd unit. Stopping or restarting the DevTunnelSvc user service (including during an update) can still terminate those processes. Start a long-lived service in its own user unit, for example `systemd-run --user --collect -- /path/to/program`, if it must survive a DevTunnelSvc restart.

**Example: Herdr.** With the remote core already installed, run `hc machine add app@127.0.0.1:2222 --name work`. For `hc machine add --install`, use an SSH config alias with `HostName 127.0.0.1`, `Port 2222` and `User app` so both `ssh` and `scp` use the same destination.

#### Windows: approve an elevated app for this sign-in

From a **non-elevated** terminal in your signed-in administrator account, run:

```powershell
devtunnelsvc host-app TUNNEL:8022:10022 --elevated -- "C:\Program Files\Example\Diagnostics.exe"
```

For an SSH server instead, run `devtunnelsvc host-ssh TUNNEL:8022:10022 --elevated`. This requires a separate approval for **unrestricted administrator commands, shells and file access**. Review the selected shell, command interpreter and optional SFTP helper. A fixed-app approval cannot authorize a server.

You can also specify `--load-profile` and `--env` with `--elevated`. Review the exact overrides before approving. They apply on top of the helper's isolated child environment; `USERPROFILE` and `NoDefaultCurrentDirectoryInExePath` are reserved. **Profile scripts, including later edits, run as administrator**, and environment variables can trigger additional code. These settings stay with the approval in memory, not in the saved mapping.

The first request starts one administrator helper for this Windows sign-in. UAC prompts for Windows PowerShell, which obtains a verified stable DevTunnelSvc release from GitHub in a protected directory under Program Files. It does not elevate the per-user installation or register anything to run at boot. Every app requires a separate local review of the executable, arguments, working directory, file hash and SSH key fingerprints. Only approve trusted keys and programs: **an elevated shell gives remote administrator access**. The client still connects as `app`. Verify the elevated helper's separate SSH host fingerprint.

Choose a protected `.exe` under System32 or Program Files, not a link or a user-writable installation. The helper uses the executable's directory as the working directory and holds the executable open until revocation. Apps receive standard Windows profile paths, the machine `PATH` and a separate temporary directory, not the helper's environment or your shell's custom variables.

Review includes all plain keys in `authorized_keys` (1–12). The approved list is fixed: **editing that file does not add or remove access to an elevated app or SSH server**. Use `unhost` to revoke the approval before changing its keys or replacing its programs, then approve it again.

`stop` closes the listeners and running sessions but keeps approvals in memory. `start` or a worker restart reconnects without another prompt. On update the helper independently verifies the replacement, which checks each approved executable before taking over via an administrator-only pipe. No elevated command or key list is stored with the mapping. `unhost` revokes one approval; `logout` ends the helper and revokes all. If the helper exits, you sign out of Windows or you reboot, `status` shows `Awaiting elevation`. Rerun the original `--elevated` command with the same ports to approve again. Startup and incoming SSH connections never prompt for elevation.

### Use a WebSocket relay

Only GitHub accounts allowed by the operator can use the relay. Each account has its own private tunnels, so two allowed accounts can independently host `web`. You can also reserve names through the dashboard at the relay origin.

Both sides open outbound secure WebSockets. The relay forwards private TCP, not public web URLs. TLS protects each hop, **not the payload from the relay operator**. The selected origin receives the relay app's GitHub access token during exchange, never a GitHub refresh token. Use only deployments you trust. Use application-layer encryption if the traffic must stay confidential from the relay.

Tunnels expire after **14 days offline**, starting at creation for a name that hasn't been hosted. `delete` removes the name and its history immediately. The dashboard shows the last published ports while offline, but only live ports accept connections. The service automatically reclaims hosted names and restores listeners from local mappings after a restart. Applications must reopen interrupted TCP connections.

Traffic counts payload bytes sent and received. The total includes withdrawn ports. Publishing a port again resumes its counter until the tunnel is deleted or expires. The [Azure deployment](#deploy-to-azure-with-github-actions) saves this history across restarts and deployments. It batches port changes once a second and checkpoints traffic every minute and on clean shutdown. A crash can lose the most recent batch and roughly a minute of traffic. Operators can collect [aggregate metrics](#relay-metrics) across all tunnels.

The dashboard stays signed in for seven days from sign-in, including across browser and relay restarts. Sign out on shared devices. The relay checks the current GitHub allowlist on each authenticated dashboard request. ASP.NET Core stores the cookie protection keys automatically on Azure App Service. If you host elsewhere, keep the [Data Protection key ring](https://learn.microsoft.com/aspnet/core/security/data-protection/configuration/default-settings) private and persistent across restarts.

#### Connect from the dashboard

The dashboard and Windows **Manage** share an Avalonia tunnel list with traffic beside each port, a tunnel total and the current client count. Last-known ports stay visible while offline but cannot be opened. On the web only, expand **Set up a machine** to copy the relay registration command. Expand **CLI commands** under a tunnel for a host example and a connect command per live port. Both use the local server name `azure`. The dashboard requires WebAssembly; the CLI does not.

Creating and deleting tunnels, refreshing the list and managing SSH keys update the open dashboard without reloading it. Your GitHub username and **Sign out** are also available on the connection and SSH key screens. Signing out here ends this browser session, not the service's saved sign-ins.

Use **Ctrl+V** or **Command+V** to paste into a dashboard field. If you choose **Paste** from the right-click menu instead, the dashboard asks before reading plain text from your clipboard.

If the operator [enables browser access](#enable-browser-access), click a published port to open the connection form in a new tab. **Open with** suggests SSH for ports ending in `22` (like `2222`), HTTPS for ports ending in `443` (like `8443`), and HTTP for all others, including `80` and `8080`. You can change the protocol before connecting. These are **tunnel ports**, not necessarily the application's local ports. Only the host needs DevTunnelSvc installed.

In either viewer, use **-** and **+** to zoom out or in. Click the percentage to reset to 100% without reconnecting. **Full screen** is next to **+**. Click it again or press **Esc** to return.

**Web preview:** enter the hostname expected by your application (default `localhost`). For HTTPS, use a hostname covered by its trusted certificate. You can enter up to 253 characters, including internationalized names. The relay checks the ASCII (Punycode) form: at most 63 bytes per label and 253 bytes in total, including any trailing dot. If conversion loses characters, enter the application's exact Punycode hostname instead.

The virtual browser runs [Gecko WASM](https://github.com/HeyPuter/firefox-wasm) locally in the isolated viewer. It loads on demand, uses a temporary profile and can reach only the selected hostname and port through the tunnel. External assets, third-party login redirects, other ports and untrusted certificates won't work. Use a current desktop browser with WebAssembly threads and JSPI. For unsupported applications use `devtunnelsvc connect` and a native browser.

**SSH terminal:** open **SSH keys**, give the key a name and generate an RSA-3072 key or link an operator-provisioned key. Add the displayed public key to the target user's `authorized_keys`. **My tunnels** or the browser's Back button returns to the dashboard without reloading the app. Select the SSH port, username and key. On first connection verify the server's SHA-256 fingerprint with the administrator. For `host-app` or `host-ssh`, use the SSH username `app` and verify the fingerprint shown by `devtunnelsvc status`. Changed host keys are rejected; after independent verification you can forget a pin under **SSH keys**. The [Ghostty](https://github.com/coder/ghostty-web) terminal and [C# WebAssembly SSH client](DevTunnelSvc/BrowserSsh) run in the browser. Your login key uses RSA SHA-2, not SHA-1.

**Trust:** GitHub is the only dashboard sign-in. There is no vault password or extra login prompt. A signed-in browser or an authenticated relay client can manage and use that account's keys. Key Vault generates and signs without returning a private key, but the relay's managed identity can request signatures. Trust the operator and anyone who can deploy to the app. Use dedicated keys and a restricted GitHub allowlist. Revoking a key closes its terminals and unlinks it; it doesn't delete the vault object or remove the public key on SSH servers. Sign out on shared devices.

Dashboard sign-out, session expiry, service restart and port withdrawal close browser connections. **Reconnect** requests a fresh connection. The CLI bearer and API remain separate from the dashboard login.

#### Run or deploy the WebSocket relay

The [ASP.NET Core 11 app](DevTunnelSvc/Relay) serves the dashboard, REST API and WebSockets on one origin. It needs **one running instance**: independent machines cannot be routed to the same in-memory registry by browser session affinity. Scale up, not out.

For persistence, set `Tunnels__DataDirectory` to a private, writable, persistent absolute directory outside the web root. The Azure template sets `/home/data/devtunnelsvc-tunnels`. Without this setting the catalog is memory-only. Each JSON file contains the numeric GitHub account ID, tunnel name, expiry, last known tunnel ports and cumulative byte counts by port. It contains no credentials, local target addresses or traffic contents.

Use storage that enforces byte-range locks across workers on Linux or exclusive file opens on Windows. During an overlapping restart the incoming process answers `/healthz` for warmup but returns HTTP 503 for other requests until the outgoing process finishes its checkpoint and releases `catalog.lock`. If the directory is still busy after two minutes, check for another running instance. Do not delete the lock file.

If storage becomes unavailable, creating or deleting a tunnel fails. Existing tunnels can still change ports and reconnect. The relay logs failed writes and retries at the next checkpoint; unsaved changes can be lost if it restarts first. A malformed file prevents startup; restore it from backup or remove it to discard that tunnel's history.

Set `RELAY_ALLOWED_GITHUB_USER_IDS` to one positive numeric GitHub account ID or a comma-separated list, such as `123456,789012`. Find your ID with `gh api user --jq .id` or another account's with `gh api users/USERNAME --jq .id`. A standalone `*` allows all authenticated accounts. **Missing, blank or malformed values deny everyone**, including lists with empty entries, usernames or a mix of `*` and IDs. The relay reads this setting at startup and checks dashboard login, token exchange and renewal, API calls and WebSocket handshakes.

1. In [GitHub OAuth Apps](https://github.com/settings/developers), enable Device Flow and expiring access tokens. Register `https://localhost:7243/auth/github/callback` for development and the exact HTTPS callback for production. Keep wildcard matching off. The public client ID in [RelayApi.cs](DevTunnelSvc/RelayProtocol/RelayApi.cs) is compiled into both sides. An independent operator needs their own OAuth App and must build both sides with its client ID.
2. Generate a client secret **only for the server**. Set `GitHub:ClientSecret` through .NET User Secrets for development or `GitHub__ClientSecret` in App Service. Never put it in source, the CLI, a URL or a workflow file. Without this setting the server refuses to start. Offline tests use a substitute GitHub endpoint and a temporary HTTPS certificate.
3. For local development, trust the ASP.NET Core development certificate and run the server. For example, in PowerShell 7 from the repository root:

   ```powershell
   dotnet dev-certs https --trust
   @{ 'GitHub:ClientSecret' = Read-Host 'OAuth client secret' -MaskInput } | ConvertTo-Json | dotnet user-secrets set --project DevTunnelSvc\Relay
   $env:RELAY_ALLOWED_GITHUB_USER_IDS = gh api user --jq .id
   dotnet run --project DevTunnelSvc\Relay
   ```

   Open `https://localhost:7243`. To connect the CLI locally, register that origin instead of the example above.

#### Deploy to Azure with GitHub Actions

Check the [client release order](docs/releases.md#release-order) before deploying new dashboard commands. Users need the current CLI on both machines to copy the `azure/web` examples.

The manual [Deploy relay](.github/workflows/relay.yml) workflow tests and publishes the relay, applies [eng/relay.bicep](eng/relay.bicep) in an **existing resource group**, then deploys the code. It stops if the group is missing or inaccessible. It provisions a **billable** single-instance B2 Linux App Service with HTTPS, Always On and `/healthz`, plus Application Insights. Azure creates a dedicated [managed Log Analytics workspace](https://learn.microsoft.com/azure/azure-monitor/app/managed-workspaces) in its own managed resource group. Telemetry ingestion and retention can incur charges. Use a dedicated app: each run reapplies its settings and interrupts active streams.

1. In GitHub **Settings > Environments > relay**, limit deployments to the trusted `main` branch. Add `RELAY_GITHUB_CLIENT_SECRET` as an **environment secret**. The workflow passes it to Bicep's secure parameter, which sets `GitHub__ClientSecret` on the app. Rotate it by updating the environment secret and rerunning the workflow.
2. In Azure **Microsoft Entra ID > App registrations > New registration**, create a single-tenant deployment identity, e.g. `DevTunnelSvc-deploy`. Leave the redirect URI blank. This is separate from the GitHub OAuth App. You do not need an Azure client secret.
3. Under **Certificates & secrets > Federated credentials > Add credential**, choose **Other issuer**, name it `github-relay`, and use issuer `https://token.actions.githubusercontent.com` and audience `api://AzureADTokenExchange`. For this repository the exact subject is `repo:VasiliyNovikov@4021496/DevTunnelSvc@1470263760:environment:relay`. For a fork, use [its own GitHub OIDC subject](https://docs.github.com/en/actions/reference/security/oidc#immutable-subject-claims).
4. Choose an existing resource group or create a dedicated one yourself in the desired region. Have a subscription administrator ensure `Microsoft.Web`, `Microsoft.Insights` and `Microsoft.OperationalInsights` are registered. Open **Resource groups > your group > Access control (IAM)** and assign the deployment identity **Website Contributor** and **Web Plan Contributor**. No subscription-wide role is needed.
5. In the GitHub `relay` environment add these **variables**:

| Variable | Value |
|---|---|
| `AZURE_CLIENT_ID` | Entra application (client) ID, not the GitHub OAuth client ID |
| `AZURE_TENANT_ID` | Entra directory (tenant) ID |
| `AZURE_SUBSCRIPTION_ID` | Azure subscription ID |
| `AZURE_RESOURCE_GROUP` | Name of the existing resource group, e.g. `rg-devtunnelsvc` |
| `RELAY_APP_NAME` | Globally unique App Service name, e.g. `devtunnelsvc-relay-abc123` |
| `RELAY_LOCATION` | Optional Azure region for both the app and its plan, e.g. `northeurope`. Defaults to the resource group's region. Choose before first deployment; changing this does not move an existing app. |
| `RELAY_ALLOWED_GITHUB_USER_IDS` | GitHub user IDs separated by commas, or `*` for all authenticated accounts. Rerun the workflow after changing it. |

Once the workflow is on the default branch, choose **Actions > Deploy relay > Run workflow** on `main`. Copy the exact **GitHub OAuth redirect URI** from the run summary into your GitHub OAuth App's **Redirect URIs**. Open the **Relay URL** to sign in, and use that URL with `devtunnelsvc server add`. Pushes alone do not deploy.

For a manual deployment into an existing group, run `az deployment group create --resource-group GROUP --template-file eng/relay.bicep --parameters appName=APP allowedGitHubUserIds='123456,789012'` with your own IDs and enter the secure parameter at the prompt. Install `dotnet workload install wasm-tools` once, then build the UI **before** publishing:

```shell
dotnet eng/relay-assets.cs
dotnet publish DevTunnelSvc/Relay -c Release -o artifacts/relay
```

Add `--preview` and/or `--terminal` to the asset command for [enabled viewers](#enable-browser-access). Deploy a ZIP of the **contents** of `artifacts/relay`. Include the UI bundle even if neither viewer is enabled.

#### Relay metrics

Bicep connects the relay to `<appName>-insights` through `APPLICATIONINSIGHTS_CONNECTION_STRING`. Leave this unset to run without Azure telemetry. The relay exports metrics only, not logs, request traces, URLs, credentials, tunnel names, ports, account IDs or payloads. Select **Wait up to five minutes** in **Deploy relay** to check for fresh process and tunnel metrics without opening a tunnel.

In Application Insights **Metrics**, select the **azure.applicationinsights** namespace. Use **Sum** for `dotnet.process.cpu.time` (CPU seconds) and `relay.traffic.bytes` (payload bytes forwarded in both directions, excluding framing and control messages). Use **Average** for `dotnet.process.memory.working_set` (bytes), `relay.tunnels.allocated`, `relay.tunnels.hosted`, `relay.ports.published`, `relay.streams.pending` and `relay.streams.active`. The relay also reports GC, thread pool and HTTP request metrics.

To split CLI, web preview and SSH traffic by direction across all tunnels, run this in Application Insights **Logs**:

```kusto
customMetrics
| where name == "relay.traffic.bytes"
| summarize bytes = sum(valueSum) by bin(timestamp, 5m), direction = tostring(customDimensions.direction)
| render timechart
```

`to_host` flows toward the published application; `to_client` flows back to the caller.

#### Enable browser access

Both viewers are **off by default**. [Update the relay and UI assets before rolling out native Windows viewers](docs/releases.md#release-order). To enable them without custom DNS or certificates, set both viewer hosts to the existing relay hostname, e.g. `devtunnelsvc-relay.azurewebsites.net`. Keep the OAuth callback unchanged. The viewer accepts only its one-use grant, the associated login and the selected tunnel port. Gecko uses a temporary browser profile. The viewer page restricts network requests to its assets and its own WebSocket, but shares the dashboard's origin. For an additional browser security boundary, bind a different HTTPS hostname for each viewer to **the same single-instance Web App**.

For SSH, [the template](eng/relay.bicep) enables the Web App's system-assigned managed identity. The optional [vault deployment](eng/relay-vault.bicep) creates a dedicated **billable** Standard vault with purge protection and grants the app only key creation, public-key reads and signing on that vault.

1. Register `Microsoft.KeyVault` on the subscription. Set the GitHub `relay` environment variables below, using a globally unique new vault name in `RELAY_VAULT_URI`.
2. For one run only, grant the **deployment identity** `Key Vault Contributor` and `User Access Administrator` on the dedicated relay resource group. The latter can grant access broadly in that group; restrict the `relay` environment to trusted `main` deployments.
3. Run **Deploy relay** on `main` with **One-time setup** checked. After it verifies the signing assignment, remove both temporary roles. Leave the checkbox off for normal deployments. They reuse `RELAY_VAULT_URI` without changing vault permissions.

Alternatively, an administrator can deploy the vault separately after the first relay deployment, then use the returned URI and leave the setup checkbox off:

```sh
az deployment group create --resource-group GROUP --template-file eng/relay-vault.bicep \
  --parameters appName=APP vaultName=NEW-VAULT --query properties.outputs.vaultUri.value -o tsv
```

Set these optional GitHub `relay` environment variables, then run **Deploy relay** again:

| Variable | Value |
|---|---|
| `RELAY_PREVIEW_HOST` | Relay hostname or dedicated web preview hostname, without scheme, path or port. |
| `RELAY_TERMINAL_HOST` | Relay hostname or dedicated SSH viewer hostname. Requires the vault URI. |
| `RELAY_VAULT_URI` | `https://NEW-VAULT.vault.azure.net/` for initial setup or the URI of an existing dedicated vault. |
| `RELAY_SSH_IMPORTS` | Optional JSON assigning operator-imported RSA signing keys, e.g. `{"build-key":{"owner":123456,"version":"0123456789abcdef0123456789abcdef"}}`. Use the numeric GitHub ID and exact Key Vault version. Never supply private keys. |

With browser access enabled, protected profiles under `/home/data/devtunnelsvc-browser` store revocable login IDs, public keys, pinned vault references and trusted host fingerprints, not private keys or terminal traffic. Existing dashboard users sign in once when first enabling this feature. Keep this directory and the Data Protection key ring private and persistent. Removing a key assignment or changing its owner/version takes effect on redeploy. Use a new version to reassign a revoked key.

For a non-workflow build install the .NET 11 `wasm-tools` workload, then run `dotnet eng/relay-assets.cs --preview --terminal` **before publishing**, omitting disabled viewers. With no flags the driver builds only the dashboard assets. All assets are served locally; no runtime CDN is used. Set `Browser__DashboardHost`, `Browser__PreviewHost` and/or `Browser__TerminalHost`, `Browser__DataDirectory` (absolute, outside `wwwroot`) and, for SSH, `Browser__VaultUri`. Use the same HTTPS port for all origins. The browser builds and license/source links are listed in [notices](DevTunnelSvc/Relay/wwwroot/viewer/notices.txt). Review upstream Gecko updates before replacing the pinned experimental build.

**SSH compatibility:** the browser client uses Microsoft Dev Tunnels SSH and Bouncy Castle. The server must support P-256 ECDH, AES-256-CTR and an Ed25519, RSA SHA-2 or ECDSA P-256 host key. For login the client prefers `rsa-sha2-512` and uses `rsa-sha2-256` when the server advertises only that RSA SHA-2 option. The terminal draws JetBrains Mono NL and loads Noto Sans CJK and Noto Emoji from the relay on the first missing character. Characters outside those fonts can appear as boxes.

The deployment workflow tests enabled viewers in Chromium with temporary keys, loopback applications, a test-only signing service and a disposable SSH daemon. To reproduce in a disposable Linux environment, build the assets, then run `dotnet build DevTunnelSvc.slnx -c Release -p:RelayBrowserTests=true`, `pwsh DevTunnelSvc.Tests/bin/Linux/Release/net11.0/playwright.ps1 install --with-deps chromium --only-shell` and `DEVTUNNELSVC_TEST_SSHD=1 dotnet test DevTunnelSvc.slnx -c Release -p:RelayBrowserTests=true --no-build --filter 'FullyQualifiedName~GhosttyConnects|FullyQualifiedName~GeckoLoadsApplication'` with `openssh-server` and `/run/sshd` available.

#### Relay protocol v1

See `/openapi/v1.json` on the relay for the REST contract. `POST /api/v1/auth/exchange` validates the GitHub bearer against the configured OAuth App and returns a 15-minute opaque relay bearer and the verified GitHub `login` for display. The service renews it before expiry, passing `previousToken` in the JSON body. This rotates the bearer without disconnecting active sockets. If authorization lapses, the relay closes them. All other API requests and WebSocket handshakes require the relay bearer in the `Authorization` header.

Under `/api/v1`, `PUT /tunnels/{name}` ensures the allocation exists. A WebSocket at `/tunnels/{name}/host` claims the single host lease. Its first JSON notice is `{ "id": "<lease-guid>", "port": 0 }`. The same authenticated session publishes or withdraws ports with `PUT` or `DELETE` on `/hosts/{id}/ports/{port}`. The host's target IP and port never go to the relay.

Clients subscribe at `/tunnels/{name}/ports/{port}/listen` and open a separate `/connect` WebSocket under the same port for each TCP connection. The host receives a notice with the port and a single-use stream ID and opens `/streams/{id}` within 15 seconds.

For native viewers the service sends one [desktop request](DevTunnelSvc/RelayProtocol/DesktopViewer.cs) per authenticated WebSocket at `/api/v1/viewer`. Setup and SSH key operations return form data. **Connect** returns a one-use ticket for the desktop's `/view-socket/{id}` connection. The service keeps the authorization socket open for that tab and renews its relay session. Each account can have up to 64 setup and authorization sockets combined, including up to 16 viewer grants. Neither the GitHub grant nor the relay bearer is passed to the viewer.

Each binary WebSocket message can carry up to 16 KiB in total, even when split across frames. An empty message signals a TCP half-close; an empty final fragment after data does not. Limits per account are 64 names, 32 sessions, 64 listener subscriptions and 64 concurrent TCP streams, with up to 32 published ports per tunnel.

## Saved sign-in

`server add` and `login` print GitHub's one-time code, copy only that code if a clipboard is available, and open the approval page. Use `--no-clipboard`, `--no-browser`, or both. On Linux, copying uses `wl-copy` (Wayland) or `xclip`/`xsel` (X11); the browser uses `xdg-open` or the executable in `BROWSER`. You can enter the code on another device. If sign-in fails or you cancel it, the relay stays registered. Retry with `devtunnelsvc login` or `devtunnelsvc login --server NAME`.

The service refreshes a separate credential per relay and keeps it across reboots and updates. `status` reports signed in if any registration has a usable grant; use `server list` for details.

- **Windows:** `%LOCALAPPDATA%\DevTunnelSvc\auth\relay-<id>-github.dpapi`, encrypted for the signed-in user with DPAPI.
- **Linux:** `$XDG_DATA_HOME/DevTunnelSvc/auth/relay-<id>-github.json` (normally under `~/.local/share/DevTunnelSvc/auth/`), **unencrypted** with file mode `0600` and directory mode `0700`. Protect disks and backups.

`devtunnelsvc logout` stops and forgets **all mappings on all relays** and deletes the saved grants, not registrations, relay allocations or the GitHub App authorization. Revoke authorization in GitHub settings. Before changing accounts on one relay, remove its mappings with `unhost` and `disconnect`, then run `login --server NAME`.

## Stop, update, and remove

Successful mappings are saved separately from credentials in the per-user `DevTunnelSvc` state directory (`mappings.json`). Startup tries each mapping immediately. If an established relay disconnects, the service retries after 30 seconds with the original ports. Failed attempts also wait 30 seconds before retrying; an offline peer doesn't block other tunnels. Applications must reopen TCP connections interrupted by the loss.

| `devtunnelsvc` command | Effect |
| --- | --- |
| `stop` / `start` | Stop or start the service without forgetting mappings or sign-in. |
| `run` | Run in the foreground for diagnostics. |
| `unhost TUNNEL:PORT` | Close connections and forget only the host mapping. |
| `disconnect TUNNEL:PORT` | Close connections and forget only the client mapping. |
| `delete TUNNEL` | Delete a relay allocation. Remove active mappings first. |

For `unhost` and `disconnect`, omit the local port. The `host:` or `connect:` prefix from `status` is optional.

<img src="DevTunnelSvc/Windows/Assets/devtunnelsvc.png" width="32" height="32" alt="Teal tunnel and outbound arrow"> On Windows, double-click the tray icon or right-click and choose **Manage**. **Tunnels** and **Servers** are permanent tabs. In **Tunnels**, drag the divider between the two panels, or focus it and use the up and down arrows. The window remembers its size, position and panel split across restarts and updates.

- **Servers** lists each registered relay and its GitHub account. Add a trusted HTTPS address and sign in with GitHub. The first server name is optional. Choose **Sign in** to retry a cancelled sign-in. Disconnect the server's local mappings before removing it. Removal forgets the registration and sign-in on this PC, not the tunnels on the relay.
- **Sign out** in **Tunnels** or **Servers** asks for confirmation before running the same operation as `devtunnelsvc logout`. It stops and forgets mappings, saved grants and elevated approvals for **all relays**. Registrations and remote tunnel names remain.
- **Create tunnel** reserves a name on a signed-in server. Leave the name blank to generate one.
- Use **+** beside the published ports to host a **Port**, a fixed **App** or an **SSH** server. The local port defaults to the tunnel port. For an app, enter a full executable path or a name on `PATH`. Its working folder defaults to the executable's folder. [App](#forward-an-interactive-cli-app-over-ssh) and [SSH](#host-an-ssh-server-for-remote-commands) require the per-user service. Check `authorized_keys` first: SSH grants full shell and file access. Verify the fingerprint with `devtunnelsvc status`.
- **Tunnels** shows who is hosting each tunnel: **This PC**, **Remote** or **Offline**. Click the port number, keep or change the **Local listen port** and choose **Connect**. Already mapped ports are disabled.
- Choose the **open viewer icon** beside a live port for an SSH terminal or web preview, even if a listener already exists. Each click opens the selected relay's [connection form](#connect-from-the-dashboard) in a new tab, not a new local mapping. The operator must enable the viewer.
- Setup, **Manage SSH keys** and **Reconnect** use the selected server's existing sign-in. There is no second GitHub login. **Tunnels** selects the native tab without closing the form. **Open connection** returns to the selected port after setting up an SSH key. If the server or account changes, refresh the list and open a new tab. Signing out disconnects desktop viewers, not the separate browser dashboard.
- **Web preview** renders the application directly in a private WebView2 session, not in Gecko. Only the selected hostname and port are available through the tunnel. WebView2 checks HTTPS certificates. If your WebView2 configuration prevents the isolated route, the preview stops rather than opening a local site.
- **SSH terminal** uses native [libghostty-vt](https://github.com/ghostty-org/ghostty) and Avalonia. It shares the account's Key Vault keys and trusted host fingerprints with the dashboard, not your Windows SSH files. The browser uses Ghostty WASM with the same C# SSH client, terminal renderer and toolbar.
- The setup row disappears when a session starts. **Full screen** on the viewer toolbar hides the tabs. Press **Esc** or use the same button to restore them. Outside full screen, **Esc** still goes to the terminal or web app.
- The **×** on a local row disconnects and forgets just that mapping, even if the relay list is unavailable. The **×** on a viewer tab ends only that session. With viewer tabs open, closing **Manage** hides it to the tray without disconnecting them. Double-click the tray icon to return. **Exit** closes all viewer tabs.

**About** shows the version. **Exit** stops the default sign-in service; in [Windows Service mode](#optional-windows-service), it closes only the tray.

**Try Windows without a service.** From a checkout with the .NET 11 SDK, run `dotnet eng\demo.cs`. It opens the native Avalonia Manage window and adds a separate **DevTunnelSvc Demo** notification-area icon (look in the overflow if hidden). Try `8080` on `demo/atlas-web` with local port `5000`, disconnect either row, or host another port with **+**. You can also add a sample server such as `https://relay.example.net` and create a tunnel. **Exit** removes only the demo icon. All server and tunnel data stays in memory; only window layout is saved in `demo-layout` beside the standalone demo. No real sign-in, shell, tunnel or service restart occurs. Only the simulated web preview opens a private loopback proxy.

Use `--scenario signed-out`, `offline`, `current`, or `update-error` to explore those states. `dotnet eng\demo.cs --capture manage.png` saves the sample window and tray menu (`manage.tray.png`) without capturing the desktop. The standalone demo is written under `artifacts\avalonia-demo\<rid>\standalone`.

**Try both UIs and viewers.** With the .NET 11 `wasm-tools` workload and a current WebView2 runtime:

```powershell
dotnet eng\relay-assets.cs --terminal --preview
dotnet eng\demo-browser.cs --windows
```

Open the printed loopback URL. Choose a port (the adjacent viewer icon on Windows), review **Open with**, then choose **Connect**. Try `22` or `2222` with username `demo` for the simulated shell (`help`, `size`, `status`, `clear`), or `8080` for an interactive page rendered by WebView2 on Windows and Gecko in the browser.

Under **SSH keys**, try generating or linking a sample key, copying its public text, revoking access and forgetting a trusted host. The Windows demo uses its own clipboard. The sample keys cannot authenticate, and changes last only until the demo exits. The setup command uses a fictional relay. No GitHub login, real keys, shell or tunnel is used. Exit the demo tray to stop both. Omit `--windows` to run the browser demo alone, or add `--capture artifacts\showcase` to save screenshots and exit.

### Updates

On upgrade, the first registered WebSocket relay becomes the default. Existing relay sign-ins and mappings keep their original aliases. Windows removes the obsolete embedded viewer profile without clearing your service sign-ins or your regular browser's cookies. If an older client still has it open, close that client and run `devtunnelsvc install --refresh`. The service silently removes saved Microsoft Dev Tunnels and OpenSSH relay mappings at startup. SSH applications and browser terminals still work through the WebSocket relay.

Updates install only newer stable releases and verify the download's SHA-256 digest. If already current, no mode stops, starts, or reinstalls anything.

**Breaking changes** are listed by version with instructions for adapting. `update --check` shows what would change, including skipped releases. Manual CLI updates print the warning before installation, and the Windows tray includes it in the install confirmation. Automatic updates still install without prompting. After an unattended upgrade, notices stay pending until you dismiss them in the tray or see them in an interactive CLI command such as `status`. You can reread them in the [release notes](https://github.com/VasiliyNovikov/DevTunnelSvc/releases).

After replacing the executable, the updater runs `devtunnelsvc install --refresh` **from the new installation**. This migrates saved state and refreshes the arguments in an existing Windows sign-in entry or systemd `ExecStart` for that executable, without enabling startup, creating a missing entry, or taking over another installation. It also installs the [Windows PowerShell module](#windows-powershell-tab-completion) or [Linux completion files](#linux-tab-completion), even without a startup registration. You can run it manually after upgrading with an older updater.

| `devtunnelsvc` command | Behavior |
| --- | --- |
| `update --check` | Report availability only. |
| `update` | Never stops a running service. For manual downtime: `stop`, `update`, then `start`. |
| `update --force` | Without prompting, stop the service if running, install, then start and check readiness even if it was stopped beforehand or the install failed. |

The Windows tray's **Check for updates** shows a notification if you're already up to date and asks before installing a newer release. **Update to vX.Y.Z** means a newer release was found. If an update reports **Installed** but didn't restart the service, run `devtunnelsvc start` and check the [application log](#application-log).

If an older Windows tray reports a missing `System.IO.MemoryMappedFiles` assembly after temporary files were cleaned up, run `devtunnelsvc update --force` in a new terminal. If already up to date, restart the per-user service with `devtunnelsvc stop` followed by `devtunnelsvc start`. A fresh process is needed because .NET can remember a failed load even after the file is restored. Restarting interrupts active connections but keeps saved mappings and sign-ins. In Windows Service mode, exit the separate tray and reopen it with `devtunnelsvc tray`.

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
Use my trusted HTTPS relay URL with devtunnelsvc server add. Let me approve GitHub login
in the browser; never ask for passwords or tokens.
Stop on errors rather than bypassing verification or replacing an existing version.
Report the version and sign-in state from devtunnelsvc --version and devtunnelsvc status.
```

### Manual download

Choose a [release asset](https://github.com/VasiliyNovikov/DevTunnelSvc/releases). These self-contained, single-file ReadyToRun binaries include .NET. Windows bundles Avalonia and extracts the full runtime to a per-user cache on first launch. Only the Windows **Web preview** component requires the Microsoft Edge WebView2 runtime. Linux does not include the UI.

| OS | x64 | Arm64 |
| --- | --- | --- |
| Windows | `devtunnelsvc-win-x64.zip` | `devtunnelsvc-win-arm64.zip` |
| Linux | `devtunnelsvc-linux-x64` | `devtunnelsvc-linux-arm64` |

Use a stable, user-writable directory on `PATH`. On Windows, extract `devtunnelsvc.exe`; on Linux, for example, run `install -Dm755 devtunnelsvc-linux-x64 ~/.local/bin/devtunnelsvc`. Then register the Windows tray at sign-in or enable the Linux systemd user unit, start it, and sign in:

```shell
devtunnelsvc install
devtunnelsvc start
devtunnelsvc server add https://relay.example.net
```

For manual Linux installs, run `loginctl enable-linger "$(id -u)"` to keep the service running after logout.

### Optional Windows Service

Windows can run your tunnels **before sign-in**, including when your Windows account uses only Windows Hello. The Service Control Manager (SCM) starts a separate virtual account, `NT SERVICE\DevTunnelSvc-<your SID>`. No personal Windows password, PIN, scheduled task, or interactive desktop is needed at boot. Your normal CLI and tray are clients; closing them or signing out does **not** stop tunnels.

After the [normal Windows installation](#install), use the installed `devtunnelsvc.exe` in your **non-elevated** terminal. No separate installer, account name, or executable path is needed.

```powershell
devtunnelsvc service enable    # Switch to boot-time startup
devtunnelsvc server add https://relay.example.net  # Register the trusted relay for this service
devtunnelsvc service status    # Show the selected mode and worker state, even when stopped
devtunnelsvc service disable   # Switch back to the original per-user worker and tray
```

Changing modes interrupts active connections. Windows prompts for administrator approval only when registration must change. Your account remains the owner even if another administrator approves. Cancelling the prompt leaves the current worker running. The embedded registration helper downloads and verifies its own stable release from GitHub; it never runs the per-user executable elevated.

The CLI switches automatically, updates startup, starts the selected worker and opens the matching tray. `devtunnelsvc start`, `stop` and `status` still control or inspect that worker. Closing the independent tray doesn't stop the Windows Service; reopen it with `devtunnelsvc tray`.

**State and access:** Services shows `DevTunnelSvc (CONTOSO\alex)`. The CLI verifies the service's Windows identity before sending any request, including the GitHub grant. Only the configured owner and service identity are granted local control. Register relays and create mappings separately for this account. The service never imports your personal registrations, grants or mappings. Service credentials, mappings, settings and `app.log` are private to the instance's `data` directory; the service cannot update the user's client or profile.

**Updates:** `update --check`, `update --force`, tray confirmation and opt-in `auto-update enable` require no elevation. A private helper running as the service identity independently verifies the selected GitHub release, updates only its own `app` directory, and starts the installed service again even after an install failure. This works when nobody is signed in. A stopped service can activate a maintenance-only helper without opening tunnels. The user's CLI/tray independently verifies and installs its own copy: an open tray refreshes automatically, or the client catches up to the installed stable service version on next use. There is no shared executable to replace by hand. Active connections briefly drop; saved mappings reconnect. `devtunnelsvc run` refuses to start a competing foreground service.

**Return to sign-in startup:** `devtunnelsvc service disable` stops and unregisters the service and resumes your original per-user state. It doesn't copy back credentials or mappings. The private instance directory remains in place; to clear the service's grants and mappings, run `devtunnelsvc logout` **before** disabling. This also revokes elevated app approvals for your current Windows sign-in. Those personal mappings will show `Awaiting elevation` when you switch back. Enabling again creates a new private instance.

For contributors: [working rules](AGENTS.md), [architecture](ARCHITECTURE.md), [build and test](docs/testing.md), [quality checks](docs/quality.md) and [releases](docs/releases.md).
