using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.Messages;
using ECDsa = System.Security.Cryptography.ECDsa;
using HostKey = Microsoft.DevTunnels.Ssh.Algorithms.ECDsa.KeyPair;

namespace DevTunnelSvc.Apps;

internal sealed class AppAccess(string directory, SshKeyHome home, CredentialProtection protection)
{
    private readonly Lock keyGate = new();
    private readonly string keyPath = Path.Combine(directory, "app-host-key");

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
        // The SDK verifies the signature on the second request. Recheck the file in case access was revoked.
        var key = (e.PublicKey.KeyAlgorithmName, e.PublicKey.GetPublicKeyBytes().ToBase64());
        if (AuthorizedKeys().Contains(key))
            e.AuthenticationTask = Task.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal(new ClaimsIdentity(AuthenticationMethods.PublicKey)));
    }

    private HashSet<(string Algorithm, string Key)> AuthorizedKeys()
    {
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

    private static HashSet<(string Algorithm, string Key)> ParseAuthorizedKeys(TextReader reader)
    {
        HashSet<(string, string)> keys = [];
        while (reader.ReadLine() is { } line)
        {
            // Never strip key options: a restricted key must not acquire unrestricted app access.
            var fields = line.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || !Base64.IsValid(fields[1])) continue;
            if (fields[0] is "ssh-rsa" or Ed25519ClientKey.Algorithm or "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521")
                keys.Add((fields[0], fields[1]));
        }
        if (keys.Count == 0) throw new InvalidDataException("No plain RSA, ECDSA or Ed25519 public keys in ~/.ssh/authorized_keys.");
        return keys;
    }

    internal IKeyPair OpenHostKey()
    {
        if (home.ServiceOwned) throw new InvalidOperationException("Hosting apps requires the per-user service, not Windows Service mode.");
        _ = AuthorizedKeys();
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
