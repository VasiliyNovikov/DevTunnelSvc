# DevTunnelSvc

> [!IMPORTANT]
> This repository is **100% vibe-coded**.

DevTunnelSvc forwards TCP traffic through private Microsoft Dev Tunnels, the [DevTunnelSvc WebSocket relay](#use-a-websocket-relay), or your own [OpenSSH relay](#use-your-own-ssh-relay) on Windows and Linux. A per-user service keeps tunnels running after you close the CLI.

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

### Forward an interactive CLI app over SSH

`host-app` publishes a **fixed program** instead of a TCP application. Each SSH connection gets a new process and a new terminal (Linux PTY or Windows ConPTY). The host needs no system SSH server, port 22, or terminal window. Use the per-user service, not Windows Service mode: the virtual account never runs a program supplied by the desktop user.

On the host, put the clients' **public** keys in the service user's `~/.ssh/authorized_keys` (`%USERPROFILE%\.ssh\authorized_keys` on Windows). Plain Ed25519, RSA and ECDSA keys are supported. Entries with options are ignored, not stripped of their restrictions. On Linux, remove group and other write access to `.ssh` and `authorized_keys`. For ordinary apps, every plain key in this file can use every app you publish; changes take effect on the next login.

```shell
# Host: publish htop on tunnel port 8022, with a private SSH listener on 127.0.0.1:10022
devtunnelsvc host-app TUNNEL:8022:10022 -- htop

# Client: make the tunnel available on 127.0.0.1:2222
devtunnelsvc connect TUNNEL:8022:2222
ssh -p 2222 app@127.0.0.1
```

Use the full tunnel ID as for `host`. Each local port defaults to the tunnel port. Verify the SSH host key fingerprint against the host's `host-app` output or `devtunnelsvc status`. Other SSH clients can use the same address, port and username `app` with their usual private key. Request an interactive terminal (`ssh -t`); remote commands, non-terminal sessions, SFTP and additional SSH forwards are not supported.

SSH carries the terminal type and size, resize requests, keystrokes, combined terminal output and exit status on the same connection. An `INT` request sends Ctrl+C to the terminal. `TERM`, `HUP` and `KILL` ask the terminal provider to stop the session's process group or Windows job; `KILL` skips the grace period. Linux reports the actual exit signal when available.

For ordinary apps the service saves the resolved executable, arguments after `--`, and current working directory with the mapping. Don't put secrets in arguments. The app runs with **the host user's permissions**, not in a sandbox. Only authorize trusted users: some programs can run commands or access files. `unhost TUNNEL:8022` removes the listener and ends its app sessions. A service restart restores the mapping, not running processes.

`independent` is the only mode and the default. To share a Linux terminal instead, let `tmux` own a named session: `devtunnelsvc host-app TUNNEL:8022:10022 -- tmux new-session -A -s work`. Each login starts a separate tmux client attached to `work`. Both can type, and the session can outlive an SSH disconnect. **This grants shell access** as the host user.

#### Windows: approve an elevated app for this sign-in

From a **non-elevated** terminal in your signed-in administrator account, run:

```powershell
devtunnelsvc host-app TUNNEL:8022:10022 --elevated -- "C:\Program Files\Example\Diagnostics.exe"
```

The first request starts one administrator helper for this Windows sign-in. UAC prompts for Windows PowerShell, which obtains a verified stable DevTunnelSvc release from GitHub in a protected directory under Program Files. It does not elevate the per-user installation or register anything to run at boot. Every app requires a separate local review of the executable, arguments, working directory, file hash and SSH key fingerprints. Only approve trusted keys and programs: **an elevated shell gives remote administrator access**. The client still connects as `app`. Verify the elevated helper's separate SSH host fingerprint.

Choose a protected `.exe` under System32 or Program Files, not a link or a user-writable installation. The helper uses the executable's directory as the working directory and holds the executable open until revocation. Apps receive standard Windows profile paths, the machine `PATH` and a separate temporary directory, not the helper's environment or your shell's custom variables.

Review includes all plain keys in `authorized_keys` (1–12). The approved list is fixed: **editing that file does not add or remove access to an elevated app**. Use `unhost` to revoke the app before changing its keys or replacing its executable, then approve it again.

`stop` closes the listeners and running terminals but keeps approvals in memory. `start` or a worker restart reconnects without another prompt. On update the helper independently verifies the replacement, which checks each approved executable before taking over via an administrator-only pipe. No elevated command or key list is stored with the mapping. `unhost` revokes one approval; `logout` ends the helper and revokes all. If the helper exits, you sign out of Windows or you reboot, `status` shows `Awaiting elevation`. Rerun the original `host-app --elevated` command with the same ports to approve again. Startup and incoming SSH connections never prompt for elevation.

### Use a WebSocket relay

Both machines run DevTunnelSvc. Register a **trusted** HTTPS origin on each. `server add` starts GitHub sign-in automatically; approve the relay OAuth App with the same account on both machines. This sign-in is independent of Microsoft Dev Tunnels. For relay-only use, [download the binary](#manual-download) and run `devtunnelsvc install` and `devtunnelsvc start` without the default `login`.

```shell
# Both machines
devtunnelsvc server add azure https://relay.example.net

# Host: publish local port 3000 as tunnel port 8080
devtunnelsvc host relay/azure/web:8080:3000

# Client: listen on localhost:5000
devtunnelsvc list --server azure
devtunnelsvc connect relay/azure/web:8080:5000
```

With `server add`, use `--no-browser` to skip opening GitHub, `--no-clipboard` to leave the clipboard unchanged, or both. If sign-in fails or you cancel it, the relay stays registered. Retry with `devtunnelsvc login --server azure`.

`azure` is a local alias; `web` is a name within your account. Choose 1–32 lowercase letters, digits or hyphens, starting with a letter or digit. `host` allocates the name automatically. You can also reserve it with `devtunnelsvc create web --server azure` or through the dashboard at the relay origin. Only GitHub accounts allowed by the operator can use the relay. Each account still has its own private tunnels, so two allowed accounts can independently host `web`.

One host can publish multiple ports. `unhost`, `disconnect`, `delete`, `status` and the Windows **Manage** dialog work as for other providers. Stop hosting before deleting a tunnel. `server list` shows the sign-in state for each HTTPS relay; the first line of `status` refers to Microsoft Dev Tunnels. `server remove azure` removes the local registration and its credential after its mappings are removed. `logout` clears all mappings and all saved GitHub grants, not the registrations.

Both sides open outbound secure WebSockets. The relay forwards private TCP, not public web URLs. TLS protects each hop, **not the payload from the relay operator**. The selected origin also receives the relay app's GitHub access token during exchange, never your Microsoft grant or a GitHub refresh token. Use only deployments you trust. Use application-layer encryption if the traffic must stay confidential from the relay.

The relay keeps names, ports, API sessions and per-tunnel counters in memory only. Operators can collect [aggregate metrics](#relay-metrics) across all tunnels. Inactive names expire after 15 minutes. After a restart the service automatically reclaims hosted names and restores listeners from local mappings; applications must reopen interrupted TCP connections.

The dashboard stays signed in for seven days from sign-in, including across browser and relay restarts. Sign out on shared devices. The relay checks the current GitHub allowlist on each authenticated dashboard request. ASP.NET Core stores the cookie protection keys automatically on Azure App Service. If you host elsewhere, keep the [Data Protection key ring](https://learn.microsoft.com/aspnet/core/security/data-protection/configuration/default-settings) private and persistent across restarts.

#### Connect from the dashboard

If the operator [enables browser access](#enable-browser-access), click a published port under **My tunnels**. **Open with** suggests SSH for ports ending in `22` (like `2222`), HTTPS for ports ending in `443` (like `8443`), and HTTP for all others, including `80` and `8080`. You can change the protocol before connecting. These are **tunnel ports**, not necessarily the application's local ports. Only the host needs DevTunnelSvc installed.

In either viewer, use **-** and **+** to zoom out or in. Click the percentage to reset to 100% without reconnecting.

**Web preview:** enter the hostname expected by your application (default `localhost`). For HTTPS, use a hostname covered by its trusted certificate. The virtual browser runs [Gecko WASM](https://github.com/HeyPuter/firefox-wasm) locally in an isolated tab. It loads on demand, uses a temporary profile and can reach only the selected hostname and port through the tunnel. External assets, third-party login redirects, other ports and untrusted certificates won't work. Use a current desktop browser with WebAssembly threads and JSPI. For unsupported applications use `devtunnelsvc connect` and a native browser.

**SSH terminal:** open **SSH keys**, give the key a name and generate an RSA-3072 key or link an operator-provisioned key. Add the displayed public key to the target user's `authorized_keys`. Select the SSH port, username and key. On first connection verify the server's SHA-256 fingerprint with the administrator. Changed host keys are rejected; after independent verification you can forget a pin under **SSH keys**. The [Ghostty](https://github.com/coder/ghostty-web) terminal and SSH client run in the browser. The default SSH client uses Go's `x/crypto/ssh` compiled to WebAssembly for Curve25519, Ed25519 host keys, PTY and resize support. Your login key uses RSA SHA-2, not SHA-1.

**Trust:** GitHub is the only dashboard sign-in. There is no vault password or extra login prompt. Anyone with a signed-in browser can manage and use that account's keys. Key Vault generates and signs without returning a private key, but the relay's managed identity can request signatures. Trust the operator and anyone who can deploy to the app. Use dedicated keys and a restricted GitHub allowlist. Revoking a key in the dashboard closes its terminals and unlinks it; it doesn't delete the vault object or remove the public key on SSH servers. Sign out on shared devices.

Dashboard sign-out, session expiry, service restart and port withdrawal close browser connections. **Reconnect** requests a fresh connection. The CLI bearer and API remain separate from the dashboard login.

#### Run or deploy the WebSocket relay

The [ASP.NET Core 11 app](DevTunnelSvc/Relay) serves the dashboard, REST API and WebSockets on one origin. It needs **one running instance**: independent machines cannot be routed to the same in-memory registry by browser session affinity. Scale up, not out.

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

For a manual deployment into an existing group, run `az deployment group create --resource-group GROUP --template-file eng/relay.bicep --parameters appName=APP allowedGitHubUserIds='123456,789012'` with your own IDs and enter the secure parameter at the prompt. Publish with `dotnet publish DevTunnelSvc/Relay -c Release -o artifacts/relay` and deploy a ZIP of the **contents** of that directory.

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

Both viewers are **off by default**. To enable them without custom DNS or certificates, set both viewer hosts to the existing relay hostname, e.g. `devtunnelsvc-relay.azurewebsites.net`. Keep the OAuth callback unchanged. The viewer accepts only its one-use grant, the associated login and the selected tunnel port. Gecko uses a temporary browser profile. The viewer page restricts network requests to its assets and its own WebSocket, but shares the dashboard's origin. For an additional browser security boundary, bind a different HTTPS hostname for each viewer to **the same single-instance Web App**.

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

For a non-workflow build run `dotnet eng/relay-assets.cs --preview --terminal` **before publishing**, omitting disabled viewers. Only `--terminal` needs Go 1.26. The driver verifies pinned archives and Go modules and prepares local assets; no Node.js or runtime CDN is used. Set `Browser__DashboardHost`, `Browser__PreviewHost` and/or `Browser__TerminalHost`, `Browser__DataDirectory` (absolute, outside `wwwroot`) and, for SSH, `Browser__VaultUri`. Use the same HTTPS port for all origins. The browser builds and license/source links are listed in [notices](DevTunnelSvc/Relay/wwwroot/viewer/notices.txt). Review upstream Gecko updates before replacing the pinned experimental build.

**Experimental C# SSH client:** select **Use the experimental C# WebAssembly SSH client instead of Go** when running **Deploy relay**, or run `dotnet eng/relay-assets.cs --terminal-dotnet` locally. The [standalone WebAssembly client](DevTunnelSvc/BrowserSsh) builds with the .NET 11 SDK, without Go or Blazor. It uses Microsoft Dev Tunnels SSH and Bouncy Castle with the same Ghostty terminal, fingerprint prompts and server-side signing. The untrimmed download is larger and requires a server supporting P-256 ECDH, AES-256-CTR and an Ed25519, RSA SHA-2 or ECDSA P-256 host key. For `host-app`, use the SSH username `app` and verify the fingerprint shown by `devtunnelsvc status`. For login it prefers `rsa-sha2-512` and uses `rsa-sha2-256` when the server advertises only that RSA SHA-2 option. Leave the option unchecked or rebuild with `--terminal` to use Go.

The deployment workflow tests enabled viewers in Chromium with temporary keys, loopback applications, a test-only signing service and a disposable SSH daemon. To reproduce in a disposable Linux environment, build the assets, then run `dotnet build DevTunnelSvc.slnx -c Release -p:RelayBrowserTests=true`, `pwsh DevTunnelSvc.Tests/bin/Linux/Release/net11.0/playwright.ps1 install --with-deps chromium --only-shell` and `DEVTUNNELSVC_TEST_SSHD=1 dotnet test DevTunnelSvc.slnx -c Release -p:RelayBrowserTests=true --no-build --filter 'FullyQualifiedName~GhosttyConnects|FullyQualifiedName~GeckoLoadsApplication'` with `openssh-server` and `/run/sshd` available.

#### Relay protocol v1

See `/openapi/v1.json` on the relay for the REST contract. `POST /api/v1/auth/exchange` validates the GitHub bearer against the configured OAuth App and returns a 15-minute opaque relay bearer. The service renews it before expiry, passing `previousToken` in the JSON body. This rotates the bearer without disconnecting active sockets. If authorization lapses, the relay closes them. All other API requests and WebSocket handshakes require the relay bearer in the `Authorization` header.

Under `/api/v1`, `PUT /tunnels/{name}` ensures the allocation exists. A WebSocket at `/tunnels/{name}/host` claims the single host lease. Its first JSON notice is `{ "id": "<lease-guid>", "port": 0 }`. The same authenticated session publishes or withdraws ports with `PUT` or `DELETE` on `/hosts/{id}/ports/{port}`. The host's local target port never goes to the relay.

Clients subscribe at `/tunnels/{name}/ports/{port}/listen` and open a separate `/connect` WebSocket under the same port for each TCP connection. The host receives a notice with the port and a single-use stream ID and opens `/streams/{id}` within 15 seconds. Both sides send binary messages of up to 16 KiB; an empty message signals a TCP half-close. Limits per account are 64 names, 32 sessions, 64 listener subscriptions and 64 concurrent TCP streams, with up to 32 published ports per tunnel.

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

After the [normal Windows installation](#install), use the installed `devtunnelsvc.exe` in your **non-elevated** terminal. No separate installer, account name, or executable path is needed.

```powershell
devtunnelsvc service enable    # Switch to boot-time startup and sign in to GitHub for the service
devtunnelsvc service status    # Show the selected mode and worker state, even when stopped
devtunnelsvc service disable   # Switch back to the original per-user worker and tray
```

Changing modes interrupts active connections. Windows prompts for administrator approval only when registration must change. Your account remains the owner even if another administrator approves. Cancelling the prompt leaves the current worker running. The embedded registration helper downloads and verifies its own stable release from GitHub; it never runs the per-user executable elevated.

The CLI switches automatically, updates startup, starts the selected worker and opens the matching tray. `devtunnelsvc start`, `stop` and `status` still control or inspect that worker. Closing the independent tray doesn't stop the Windows Service; reopen it with `devtunnelsvc tray`. If GitHub sign-in is interrupted, retry with `devtunnelsvc login`.

**State and access:** Services shows `DevTunnelSvc (CONTOSO\alex)`. The CLI verifies the service's Windows identity before sending any request, including the GitHub grant. Only the configured owner and service identity are granted local control. The first GitHub login imports the owner's Microsoft tunnel mappings once and stores a **new**, service-account DPAPI grant. The old per-user grant is neither copied nor deleted. Service credentials, mappings, settings and `app.log` are private to the instance's `data` directory; the service cannot update the user's client or profile.

For SSH relays in this mode, an administrator provisions `known_hosts` and dedicated private keys under `data\.ssh` in the protected service instance. Register the server again with `server add`: omit `--key` for `id_rsa`, or pass a quoted `--key '~/.ssh/KEY_NAME'` for another provisioned file. The virtual account does not use or import the desktop user's keys, registrations, or SSH mappings.

**Updates:** `update --check`, `update --force`, tray confirmation and opt-in `auto-update enable` require no elevation. A private helper running as the service identity independently verifies the selected GitHub release, updates only its own `app` directory, and starts the installed service again even after an install failure. This works when nobody is signed in. A stopped service can activate a maintenance-only helper without opening tunnels. The user's CLI/tray independently verifies and installs its own copy: an open tray refreshes automatically, or the client catches up to the installed stable service version on next use. There is no shared executable to replace by hand. Active connections briefly drop; saved mappings reconnect. `devtunnelsvc run` refuses to start a competing foreground service.

**Return to sign-in startup:** `devtunnelsvc service disable` stops and unregisters the service and resumes your original per-user state. It doesn't copy back credentials or mappings. The private instance directory remains in place; to clear the service's grants and mappings, run `devtunnelsvc logout` **before** disabling. This also revokes elevated app approvals for your current Windows sign-in. Those personal mappings will show `Awaiting elevation` when you switch back. Enabling again creates a new private instance.

For contributors: [working rules](AGENTS.md), [architecture](ARCHITECTURE.md), [build and test](docs/testing.md), [quality checks](docs/quality.md) and [releases](docs/releases.md).
