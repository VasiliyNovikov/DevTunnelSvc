using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using DevTunnelSvc.Tunnels;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;

namespace DevTunnelSvc.Apps;

internal sealed class ApprovalRequiredException() : InvalidOperationException("Awaiting elevation. Run the original --elevated command again.");

internal interface IAppEndpoint : IAsyncDisposable
{
    string Fingerprint { get; }
    Task? Ended { get; }
    Task ServeAsync(Stream client, CancellationToken ct);
}

internal sealed class AppEndpoint : IAppEndpoint
{
    private readonly AppAccess access;
    private readonly HostedApp app;
    private readonly SshPrograms? server;
    private readonly IKeyPair key;
    private readonly Func<IDictionary<string, string>>? environment;
    private readonly TraceSource trace = new("DevTunnelSvc.SshApp", SourceLevels.Off);

    internal static AppEndpoint ForUser(Mapping map, AppAccess access) => map.IsSshServer
        ? new(access.OpenServer(map.Ssh), access, UserEnvironment)
        : new(map.App ?? throw new ArgumentException("Missing hosted application."), access);

    // Porta.Pty treats empty overrides as deletions when inheriting. Supply the same complete
    // child environment for PTYs and pipes, starting from the caller's identity-specific baseline.
    private static Dictionary<string, string> UserEnvironment()
    {
        var result = new Dictionary<string, string>(SshOptions.NameComparer);
        foreach (DictionaryEntry pair in Environment.GetEnvironmentVariables())
            result[(string)pair.Key] = (string)pair.Value!;
        return result;
    }

    internal AppEndpoint(SshPrograms server, AppAccess access, Func<IDictionary<string, string>> environment)
        : this(server.Shell, access, () => server.ApplyVariables(environment())) => this.server = server;

    internal AppEndpoint(HostedApp app, AppAccess access, Func<IDictionary<string, string>>? environment = null)
    {
        this.access = access;
        this.app = app;
        this.environment = environment;
        key = access.OpenHostKey();
        try
        {
            app.RequireAvailable();
            Fingerprint = AppAccess.Fingerprint(key.GetPublicKeyBytes().Span);
        }
        catch { key.Dispose(); throw; }
    }

    public string Fingerprint { get; }
    public Task? Ended => null;

    internal static bool IsSessionError(Exception ex) => ex is IOException or SocketException or InvalidOperationException or
        SshConnectionException or SshChannelException or CryptographicException or UnauthorizedAccessException or
        ArgumentException or InvalidDataException or Win32Exception or TimeoutException;

    internal static async Task RunSessionAsync(Func<Task> run, Action<string> report)
    {
        try { await run(); }
        catch (OperationCanceledException) { /* Peer disconnect, handshake deadline or unhost. */ }
        // Concurrent session shutdown can report several failures. Don't mask unexpected ones.
        catch (Exception ex) when (IsSessionError(ex) ||
            ex is AggregateException { InnerExceptions.Count: > 0 } group && group.Flatten().InnerExceptions.All(IsSessionError))
        {
            report($"SSH app session failed: {AppLog.ErrorCode(ex)}");
        }
    }

    public async Task ServeAsync(Stream client, CancellationToken ct)
    {
        using var session = new AppSession(app, server, environment);
        await session.RunAsync(client, access, key, trace, ct);
    }

    public ValueTask DisposeAsync()
    {
        key.Dispose();
        trace.Close();
        return ValueTask.CompletedTask;
    }
}
