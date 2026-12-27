# DevTunnelSvc architecture

The executable is both a short-lived CLI and a long-lived service. Exiting a CLI command must not tear down the connections it started. For user-facing behavior see the [README](README.md); for contributor rules start with [AGENTS.md](AGENTS.md).

## Where a change belongs

The last column names files in `DevTunnelSvc.Tests` without the `.cs` suffix. Some share a partial class: filter by method or actual class name, not filename.

| Change | Start here | Verify with |
| --- | --- | --- |
| Arguments, output, exit codes | `Commands`, `CliApplication` | `CliTests`, `LifetimeTests` |
| Control messages, persistence, recovery | `Control`, `ControlServer`, `TunnelService`, `MappingFile`, `MappingSession` | `ServiceTests` |
| Relay selection, sign-in and forwarding | `RelayServers`, `RelayLogin`, `RelayTunnelProvider`, `HostedTunnel`, `RelayListener` | `ServiceTests`, `RelayTests` |
| WebSocket relay and viewers | `RelayApplication`, `TunnelRegistry`, `Allocation`, `TunnelStore`, `BrowserAccess`, `BrowserSsh` | `RelayPersistenceTests`, `BrowserAccessTests`, `RelayVaultTests`, [browser fixtures](docs/testing.md#browser-viewers) |
| Hosted SSH sessions | `AppTunnel`, `AppEndpoint`, `AppSession`, `SshPrograms`, `SshCommand`, `AppElevation` | `AppHostingTests`, `SshHostingTests`, `AppElevationTests` |
| Sign-in and rotation | `DeviceLogin`, `SessionCredential`, `GitHubOAuth`, `CredentialFile` | `CredentialTests`, `HttpTests` |
| Native lifetime, startup, tray | `IHostPlatform`, `ServiceLifetime`, `WindowsPlatform`, `LinuxPlatform`, `TrayMenu` | `PlatformTests`, `WindowsUiTests`, `LinuxPlatformTests`, `TrayMenuTests` |
| Shared tunnel UI and viewer tabs | `Views/Workspace.axaml`, `Portal`, `ViewerBar`, `TrayTabs`, `TrayViewer`, `BrowserApp` | `WindowsUiTests`, `BrowserAccessTests`, [browser fixtures](docs/testing.md#browser-viewers) |
| Native viewer authorization | `TrayAccount`, `RelayViewers`, `DesktopWire`, `DesktopViewer`, `BrowserAccess` | `NativeViewerUsesTheSelectedServiceSignInAndRejectsStaleTabs`, `DesktopSetup*`, `DesktopTickets*` |
| SSH viewer | `Core/SshViewer`, `DesktopSsh`, `NativeTerminal`, `WebTerminal`, `Views/TerminalDisplay.cs` | `WindowsUiTests`, `DesktopSshRequiresAOneUseProofAndTrustBeforeSigning`, `GhosttyConnects*` |
| Web previews | `WispViewer`, `DesktopPreview`, `NativePreview`, `PreviewBrowser`, `PreviewProxy`, `viewer/browser.js` | `DesktopPreview*`, `PreviewRouteRequires*`, `GeckoLoadsApplication*`, [synthetic demo](docs/testing.md#installers-ui-and-updates) |
| [Update handoff](docs/releases.md#update-lifetime) | `ReleaseUpdate`, `UpdateHandoff`, `UpdateWorker`, `AutoUpdates` | `UpdateWorkerTests`, `AutoUpdateTests`, `eng/test-update.cs` |

## Dependency direction

`DevTunnelSvc/Directory.Build.targets` checks direct project references before the SDK adds transitive ones. Native hosts may reference **Core**. Core, **Relay** and **BrowserSsh** may reference **RelayProtocol**, which has no project dependencies. A linked source file or image is not a project reference: BrowserSsh shares `Core/SshViewer` and `Ed25519ClientKey.cs` and Relay uses a Windows icon asset.

- **Core** is platform-neutral: CLI, service, relay connections, update flow and UI-independent tray commands. Each native host passes `IHostPlatform` to `CliApplication`. Both publish as `devtunnelsvc`. Keep systemd in Linux and the Win32 dispatcher, DPAPI and SCM in Windows. Only Windows registers the tray and its private updater command.
- **Relay** is the independently deployed ASP.NET Core server. `Core/Relay` is its client. Keep shared wire definitions in **RelayProtocol** rather than making the client depend on the server.
- **Views** links the same compiled Avalonia XAML and presentation code into **Windows** and **BrowserSsh**, the standalone browser application. Compose the compiled views with controllers, not platform-specific subclasses. Windows maps local actions to the control pipe. The relay controllers and `WebDocument` serve a document shell, not UI templates. The dashboard, sign-in, connection and key screens use an opaque frame with a `MessageChannel` for display data and actions. Only the parent resolves live links, key IDs and antiforgery POSTs. Never pass a cookie, launch code or ticket into the frame.

The dashboard, connection form and key manager update inside one running XAML frame. For navigation and form submissions the parent requests `PortalDocument` JSON, retains the key IDs and sends only `Screen`. Revision numbers prevent an action queued on an old screen from selecting a different key. Sign-out discards the catalog, identifiers and form token. Avalonia reports field errors locally. The relay repeats those checks.

BrowserSsh uses invariant globalization, so the connection form checks hostname syntax but leaves internationalized name conversion to the relay. `PortalFields.PreviewHost` supplies the ASCII hostname for both the relay grant and the Windows preview URL. Non-ASCII labels must round-trip through IDNA to match the lowercased, compatibility-normalized (NFKC) input. DNS label sizes and the Wisp limit apply to the ASCII name.

The opaque frame has no asynchronous clipboard permission. Keyboard edits use browser clipboard events. The **Paste** menu needs a separate user confirmation in the parent before it can read plain text. Its one-use reply belongs to the requesting frame, screen and selection, not whichever field has focus later.

Only a successful connection switches documents. The parent posts the prepared launch code to `/connect/launch` on the dashboard. The relay checks the issuing login and live route before returning the isolated transfer document. Only that document may post to the chosen viewer origin. No code goes in history or the XAML frame.

The dashboard opens a normal new tab for a live port. Each browser viewer is a top-level isolated document with its own single-use grant and exact socket policy. Gecko owns its own canvas in the preview's single `NativeControlHost`. The SSH terminal needs neither a nested document nor a separate rendering canvas. `WebTerminal` uses Ghostty WASM for VT state and input encoding. Avalonia draws the terminal cells and owns the toolbar and host fingerprint prompt.

Windows renders the connection form, key manager, terminal and license notices natively in Avalonia. The browser renders its screens with Avalonia WebAssembly, including the same notices in a standalone workspace. Only the application inside Windows **Web preview** uses WebView2. There is no desktop dashboard document, cookie or JavaScript command bridge.

`TrayAccount` resolves key, import and host choices against the displayed form. It sends `tray-viewer` through the authenticated control pipe, pinning the selected alias, HTTPS origin and local sign-in generation. Neither changing the default relay nor replacing an account can redirect a stale form. `RelayViewers` uses the service's existing relay bearer at `/api/v1/viewer`. The relay shares the dashboard's profile, validation and live route checks, but never creates a browser login. On connect the service keeps that socket open as the authorization for one tab, renewing the session even without a saved mapping. `DesktopSocket` presents only the one-use proof to the registered origin's WSS endpoint without cookies or an Origin header. Closing either socket releases the other. A service sign-out revokes these grants, not browser logins, and vice versa.

`NativeTerminal` owns native libghostty-vt, while `TerminalDisplay` and the C# SSH session (including host verification and relay signing) are shared with the browser. `TrayTabs` switches visibility without detaching either surface. Dismissing Manage hides the window while tabs are live. Closing a tab cancels only its session; exiting the tray waits for all of them. The shared viewer toolbar controls full screen. `TrayTabs` hides the tab strip and handles Escape from both Avalonia and the focused WebView2 controller.

`NativePreview` renders the app directly in a new InPrivate WebView2 environment. `PreviewBrowser` restricts navigation and resources to the chosen site. `PreviewProxy` verifies the local client belongs to that environment and checks the route through a loopback probe before opening the app. It accepts only the selected authority, never dials a browser-supplied destination and never terminates TLS. `DesktopPreview` carries those streams over the same Wisp protocol and captured route as Gecko. Wisp v1 has no download credits, so a full response queue closes only that stream instead of blocking other responses and upload credits. There is no saved listener or access to the dashboard profile.

## Identity and lifetime

On Linux use a systemd user service. On Windows the default background process and tray run in the signed-in user's session. In opt-in Windows Service mode, SCM runs the worker under a per-owner virtual account without a personal password or scheduled task. `start` and `stop` target SCM. The independent desktop never owns tunnels. Authenticate the service SID before sending data over owner-restricted pipes. Keep its DPAPI grant, state and updatable image separate. Each identity verifies and installs its own updates; neither executes images supplied by the other.

The invoking CLI owns the browser and clipboard. Copy only GitHub's `user_code`, never the `device_code` or access token. The service owns a separate grant for each relay registration. Serialize refresh, replacement and logout: rotation invalidates the previous grant. A requesting tab may close but cannot cancel an already-started GitHub or relay token rotation. Persist the new GitHub pair atomically before exchanging its access token with the registered origin. Never send a refresh token to the relay.

`RelayLogin` keeps the verified login name from the exchange in memory. `SessionCredential` saves a non-secret sign-in ID atomically with each new grant. Refresh preserves it so a managed desktop can reconnect across service restarts. Grants predating this field use the registration ID until replaced. `TunnelListing` reports names by registration, including servers with no tunnels. Manage uses the CLI's all-relay logout after confirmation, including the interactive user's approval cleanup in Windows Service mode.

On the authenticated desktop pipe, `tray-catalog` with `IncludeTraffic` opts into counters and a bounded 4 MiB **reply**. `tray-viewer` allows a 128 KiB viewer message plus JSON escaping for the public keys and host pins. Requests, ordinary control replies and older catalog readers keep the 32 KiB limit. Do not send per-port history to a reader that did not request it.

The service, tray and updater share the per-user `app.log`. Append across starts and updates, serialize rotation across processes and log only known operations, states and error codes. Never log raw requests, replies or exception messages.

## Mapping lifetime

`install`, `start`, `run` and `stop` are root commands, not `service` subcommands. The CLI sends bounded, versioned requests over a same-user named pipe by default, or the authenticated SCM pipe in Windows Service mode. `ControlServer` serializes command execution; `TunnelService` owns active mappings. Keep the client listen port, tunnel port and host target independent: `localhost:5000` can reach tunnel port `8080` and then `localhost:3000`.

Persist successful mappings in the per-user state directory separately from credentials. Restore each independently: an offline peer cannot block another mapping or the control pipe. After a terminal disconnect, retry with fresh tunnel details and the saved ports. Cancel and await recovery when removing a mapping or stopping the service.

`stop` disposes connections but keeps mappings and credentials; `unhost` forgets one host mapping, `disconnect` one client mapping, and `logout` all mappings and the grant. Do not map CLI names mechanically to wire commands: a legacy `stop` request removes a mapping; the current shutdown request is `shutdown`.

The control loop exits on a successful shutdown, even if the caller disconnects before receiving the reply. Losing a caller during any other command must not stop the service.

`tray-viewer` setup is admitted in order but its relay round trip does not block the control loop. Before transferring the connected pipe to a viewer, `ControlServer` opens a successor with the same owner and access policy. Up to 16 setups can wait with a listener reserved for control. Closing a tab cancels that request. Login replacement, logout and shutdown cancel and drain outstanding setups before replacing credentials or releasing subscriptions. Established viewer sessions do not occupy control pipes.

`RelayServers` owns the ordered registrations in `relays.json`. The first entry is the default; changing it reorders the existing registrations without replacing their identities. Resolve short CLI names to `SERVER/NAME` before elevation, publication or persistence. Changing the default must never retarget a saved mapping or a login in progress. The tray and `status` cover every registration; CLI `list` selects one.

`RelayTunnelProvider` opens sessions using the [WebSocket protocol](README.md#relay-protocol-v1). `HostedTunnel` serializes route changes on one `RelayHost` lease per tunnel. A reconnect restores every route; removing one doesn't interrupt the others. `RelayListener` reserves the requested loopback port, never a nearby port. `RelayStreams` cancels and awaits the TCP streams owned by each mapping.

Only plain `host` accepts `--target-ip`. An explicit destination uses the `host-ip` control command and saved mapping kind so a loopback-only service cannot silently publish the wrong target. The destination belongs to that route, not the shared lease. Clients and the relay select only the tunnel port; hosted SSH listeners and their targets stay on loopback.

The [updater migrations](docs/releases.md#upgrade-migrations) convert v1 mappings to v2 before restore. `MappingFile` reads only the current format. The v3 control pipe and v1 approval helper have their own transport IDs; they are not CLI aliases. Keep the helper's ID stable across an update so a saved approval can still attach or be revoked.

The WebSocket relay restores only offline metadata, never leases, routes or API sessions. `RelayTunnel.Ports` is the live set; `PortTraffic` is for display and can describe the last published set while offline. On service shutdown cancel recovery and release each shared relay lease as a unit: withdrawing ports individually would look like explicit `unhost` commands and lose the final set. Keep counting at `StreamPair` for CLI, preview and SSH so all paths use the granted tunnel port. Restoring counters must not emit new traffic metrics.

Hosted SSH is per-user only. `AppTunnel` owns the listener and endpoint. `host-app` accepts only a PTY-backed shell request for its fixed program. Only the distinct `host-ssh` mapping supplies `SshPrograms` for a shell, `exec` or the system SFTP subsystem. `AppTerminal` owns PTYs, while `SshCommand` pipes bytes without a terminal and `CommandOutput` accounts for stdout and stderr against one SSH window.

An ordinary SSH mapping with `SshOptions` uses `host-ssh-configured` on the control pipe and in storage so an older worker cannot silently drop startup settings. It still reports `host-ssh` in status. Apply the host's variables to each child, never to the service or relay mapping. Profile loading changes the native shell and command invocation, not SFTP.

The native hosts select the programs and own each non-terminal command's process group. Stop the Windows job or Linux process group, not a tree of parent PIDs: a service can explicitly leave the group to outlive the SSH transport.

Windows [elevated approvals](README.md#windows-approve-an-elevated-app-for-this-sign-in) belong to the sign-in helper, not SCM. Bind each approval to its route and access type. A fixed app uses a v1 offer; an SSH server uses a v2 offer without settings or a v3 offer with reviewed `SshOptions`. Neither SSH offer accepts a caller-supplied program. The helper selects and pins its own programs, including the optional SFTP helper, and checks the same selection on handoff. Persist the mapping kind and approval ID, not the elevated command, settings or approved keys. A missing approval must not trigger a prompt during startup or an incoming connection.
