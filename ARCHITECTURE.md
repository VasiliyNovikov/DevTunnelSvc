# DevTunnelSvc architecture

The executable is both a short-lived CLI and a long-lived service. Exiting a CLI command must not tear down the connections it started. For user-facing behavior see the [README](README.md); for contributor rules start with [AGENTS.md](AGENTS.md).

## Where a change belongs

The last column names files in `DevTunnelSvc.Tests` without the `.cs` suffix. Some share a partial class: filter by method or actual class name, not filename.

| Change | Start here | Verify with |
| --- | --- | --- |
| Arguments, output, exit codes | `Commands`, `CliApplication` | `CliTests`, `LifetimeTests` |
| Control messages, persistence, recovery | `Control`, `ControlServer`, `TunnelService`, `MappingFile`, `MappingSession` | `ServiceTests` |
| Microsoft Dev Tunnels | `TunnelBackend`, `RelayConnections`, `MappedHost`, `MappedClient` | `ForwardingTests`, `HttpTests` |
| Custom providers | `TunnelProviders`, `SshTunnelProvider`, `RelayTunnelProvider` | `SshRelayTests`, `RelayTests` |
| WebSocket relay and viewers | `RelayApplication`, `TunnelRegistry`, `BrowserAccess`, `BrowserSsh` | `BrowserAccessTests`, `RelayVaultTests`, [browser fixtures](docs/testing.md#browser-viewers) |
| Hosted terminal lifetime | `AppTunnel`, `AppEndpoint`, `AppSession`, `AppElevation` | `AppHostingTests`, `AppElevationTests` |
| Sign-in and rotation | `DeviceLogin`, `SessionCredential`, `GitHubOAuth`, `CredentialFile` | `CredentialTests`, `HttpTests` |
| Native lifetime, startup, tray | `IHostPlatform`, `ServiceLifetime`, `WindowsPlatform`, `LinuxPlatform`, `TrayMenu` | `PlatformTests`, `WindowsUiTests`, `LinuxPlatformTests`, `TrayMenuTests` |
| [Update handoff](docs/releases.md#update-lifetime) | `ReleaseUpdate`, `UpdateHandoff`, `UpdateWorker`, `AutoUpdates` | `UpdateWorkerTests`, `AutoUpdateTests`, `eng/test-update.cs` |

## Dependency direction

`DevTunnelSvc/Directory.Build.targets` checks direct project references before the SDK adds transitive ones. Native hosts may reference **Core**. Core, **Relay** and **BrowserSsh** may reference **RelayProtocol**, which has no project dependencies. A linked source file or image is not a project reference: BrowserSsh shares `Ed25519ClientKey.cs` and Relay uses a Windows icon asset.

- **Core** is platform-neutral: CLI, service, SDK connections, update flow and UI-independent tray commands. Each native host passes `IHostPlatform` to `CliApplication`. Both publish as `devtunnelsvc`. Keep systemd in Linux and WinUI, DPAPI and SCM in Windows. Only Windows registers the tray and its private updater command.
- **Relay** is the independently deployed ASP.NET Core server. `Core/Relay` is its client. Keep shared wire definitions in **RelayProtocol** rather than making the client depend on the server. **BrowserSsh** is the optional .NET WebAssembly terminal; the default Go implementation is under `Relay/BrowserSsh`. Both use the relay's browser UI.

## Identity and lifetime

On Linux use a systemd user service. On Windows the default background process and tray run in the signed-in user's session. In opt-in Windows Service mode, SCM runs the worker under a per-owner virtual account without a personal password or scheduled task. `start` and `stop` target SCM. The independent desktop never owns tunnels. Authenticate the service SID before sending data over owner-restricted pipes. Keep its DPAPI grant, state and updatable image separate. Each identity verifies and installs its own updates; neither executes images supplied by the other.

The invoking CLI owns the browser and clipboard. Copy only GitHub's `user_code`, never the `device_code` or access token. The service owns the saved grant. Serialize refresh, replacement and logout: rotation invalidates the previous grant. Persist the new pair atomically before giving its token to the SDK.

The service, tray and updater share the per-user `app.log`. Append across starts and updates, serialize rotation across processes and log only known operations, states and error codes. Never log raw requests, replies or exception messages.

## Mapping lifetime

`install`, `start`, `run` and `stop` are root commands, not `service` subcommands. The CLI sends bounded, versioned requests over a same-user named pipe by default, or the authenticated SCM pipe in Windows Service mode. `ControlServer` serializes command execution; `TunnelService` owns active mappings. Keep the client listen port, tunnel port and host target independent: `localhost:5000` can reach tunnel port `8080` and then `localhost:3000`.

Persist successful mappings in the per-user state directory separately from credentials. Restore each independently: an offline peer cannot block another mapping or the control pipe. After a terminal disconnect, retry with fresh tunnel details and the saved ports. Cancel and await recovery when removing a mapping or stopping the service.

`stop` disposes connections but keeps mappings and credentials; `unhost` forgets one host mapping, `disconnect` one client mapping, and `logout` all mappings and the grant. Do not map CLI names mechanically to wire commands: a legacy `stop` request removes a mapping; the current shutdown request is `shutdown`.

`TunnelBackend` owns the Microsoft management client and `RelayConnections` opens relay sessions. A tunnel has one host connection with multiple routes on a shared `MappedHost`. Serialize route changes with SDK session configuration, which reruns on reconnect. Don't interrupt other routes. Adding a route after the connection ended must reconnect all routes. Dispose the ended host first: every host in this process registers the same relay endpoint, and disposing one deletes it.

The relay chooses the host protocol and gates v2 ([microsoft/dev-tunnels#656](https://github.com/microsoft/dev-tunnels/issues/656)). Never force a version or use default same-port forwarding. With v1 (default), list only routed tunnel ports, disable SDK local forwarding and connect each channel to its target. With v2, register explicit SSH forwards per route; targets must be distinct because SSH forwards to each local port once per session. `MappedClient` filters remote ports and supplies an exact loopback listener. Never re-enable automatic port selection.

Keep `ssh/SERVER/NAME` tunnels behind the same provider, mapping-session and catalog interfaces as Microsoft tunnels. Register only the key path locally. Verify `known_hosts` and publish named ports through SFTP and private OpenSSH stream-local forwards, never server shell commands or public TCP listeners.

Hosted apps are per-user only. `AppTunnel` owns the listener and endpoint; each SSH session gets its own terminal. Windows [elevated app approvals](README.md#windows-approve-an-elevated-app-for-this-sign-in) belong to the sign-in helper, not SCM. Persist the approval ID, not the elevated command or approved keys. A missing approval must not trigger a prompt during startup or an incoming connection.
