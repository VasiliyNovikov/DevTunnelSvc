using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Service;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.Messages;
using ECDsa = System.Security.Cryptography.ECDsa;
using HostKey = Microsoft.DevTunnels.Ssh.Algorithms.ECDsa.KeyPair;

namespace DevTunnelSvc.Apps;

internal sealed record SshHostIdentity(string Root, bool ServiceOwned = false)
{
    internal SshPrograms.Factory? CreateServer { get; init; }
}

internal sealed record AppPublicKey(string Algorithm, string Blob)
{
    internal static bool Supported(string algorithm) => algorithm is "ssh-rsa" or Ed25519ClientKey.Algorithm or
        "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521";

    internal string Describe()
    {
        if (!Supported(Algorithm) || !Base64.IsValid(Blob)) throw new InvalidDataException("Invalid SSH key for review.");
        var bytes = Convert.FromBase64String(Blob);
        var reader = new Microsoft.DevTunnels.Ssh.IO.SshDataReader(bytes);
        if (reader.ReadString(System.Text.Encoding.ASCII) != Algorithm || reader.Available == 0)
            throw new InvalidDataException("SSH key type does not match its encoding.");
        return $"{Algorithm} {AppAccess.Fingerprint(bytes)}";
    }
}

internal sealed class AppAccess(string directory, CredentialProtection protection, Func<IReadOnlySet<AppPublicKey>> authorizedKeys)
{
    private readonly Lock keyGate = new();
    private readonly string keyPath = Path.Combine(directory, "app-host-key");
    private readonly Func<SshOptions?, SshPrograms>? server;

    internal SshPrograms OpenServer(SshOptions? options) =>
        server?.Invoke(options) ?? throw new InvalidOperationException("Hosting SSH requires the per-user service.");

    internal AppAccess(string directory, SshHostIdentity home, CredentialProtection protection)
        : this(directory, protection, () => ReadKeys(home))
    {
        if (!home.ServiceOwned && home.CreateServer is { } create) server = options => create(home.Root, options);
    }

    internal static string Fingerprint(ReadOnlySpan<byte> key) => "SHA256:" + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');

    internal static SshSessionConfiguration Configuration()
    {
        var config = new SshSessionConfiguration();
        config.AuthenticationMethods.Clear();
        config.AuthenticationMethods.Add(AuthenticationMethods.PublicKey);
        config.PublicKeyAlgorithms.Add(SshAlgorithms.PublicKey.ECDsaSha2Nistp521);
        config.PublicKeyAlgorithms.Add(new Ed25519ClientKey());
        return config;
    }

    internal void Authenticate(object? sender, SshAuthenticatingEventArgs e)
    {
        if (e.Username != "app" || e.PublicKey is null ||
            e.AuthenticationType is not (SshAuthenticationType.ClientPublicKeyQuery or SshAuthenticationType.ClientPublicKey)) return;
        // The SDK verifies the signature on the second request. Ordinary apps reread the file; elevated apps use the reviewed set.
        var key = new AppPublicKey(e.PublicKey.KeyAlgorithmName, e.PublicKey.GetPublicKeyBytes().ToBase64());
        if (authorizedKeys().Contains(key))
            e.AuthenticationTask = Task.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal(new ClaimsIdentity(AuthenticationMethods.PublicKey)));
    }

    internal static IReadOnlySet<AppPublicKey> ReadKeys(SshHostIdentity home)
    {
        if (home.ServiceOwned) throw new InvalidOperationException("Hosting apps requires the per-user service, not Windows Service mode.");
        var folder = Path.Combine(home.Root, ".ssh");
        var path = Path.Combine(folder, "authorized_keys");
        if (!File.Exists(path)) throw new FileNotFoundException("Add an SSH public key to ~/.ssh/authorized_keys before hosting an app.");
        StateFile.RejectLink(folder);
        StateFile.RejectLink(path);
        using var file = StateFile.OpenSnapshot(path);
        const UnixFileMode writable = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        if (!OperatingSystem.IsWindows() && ((File.GetUnixFileMode(folder) | File.GetUnixFileMode(file.SafeFileHandle)) & writable) != 0)
            throw new UnauthorizedAccessException("Remove group/other write permission from ~/.ssh and authorized_keys.");
        if (file.Length > 256 * 1024) throw new InvalidDataException("SSH authorized_keys exceeds the size limit.");
        using var reader = new StreamReader(file);
        return ParseAuthorizedKeys(reader);
    }

    private static HashSet<AppPublicKey> ParseAuthorizedKeys(TextReader reader)
    {
        HashSet<AppPublicKey> keys = [];
        while (reader.ReadLine() is { } line)
        {
            // Never strip key options: a restricted key must not acquire unrestricted app access.
            var fields = line.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || !Base64.IsValid(fields[1])) continue;
            if (AppPublicKey.Supported(fields[0])) keys.Add(new(fields[0], fields[1]));
        }
        if (keys.Count == 0) throw new InvalidDataException("No plain RSA, ECDSA or Ed25519 public keys in ~/.ssh/authorized_keys.");
        return keys;
    }

    internal IKeyPair OpenHostKey()
    {
        _ = authorizedKeys();
        // Multiple saved apps can restore at the same time. They must present the same persistent host identity.
        lock (keyGate)
        {
            StateFile.EnsureDirectory(directory);
            StateFile.RejectLink(keyPath);
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            try
            {
                if (File.Exists(keyPath)) Load(key);
                else Save(key);
                return new HostKey(key);
            }
            catch { key.Dispose(); throw; }
        }
    }

    private void Save(ECDsa key)
    {
        var bytes = key.ExportPkcs8PrivateKey();
        try { StateFile.WriteAtomically(keyPath, protection.Protect(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void Load(ECDsa key)
    {
        using var file = StateFile.OpenSnapshot(keyPath);
        StateFile.RequirePrivateFile(file, "The application host key must have mode 0600.");
        if (file.Length is <= 0 or > 16384) throw new InvalidDataException("Invalid SSH app host key size.");
        var stored = new byte[file.Length];
        file.ReadExactly(stored);
        var bytes = protection.Unprotect(stored);
        try { key.ImportPkcs8PrivateKey(bytes, out _); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
