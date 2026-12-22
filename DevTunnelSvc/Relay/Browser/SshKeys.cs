using Azure;
using Azure.Identity;
using Azure.Security.KeyVault.Keys;
using Azure.Security.KeyVault.Keys.Cryptography;
using DevTunnelSvc.Protocol;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Utilities;
using Org.BouncyCastle.Math;

namespace DevTunnelSvc.Relay;

internal sealed record SigningKey(string Name, string Version, byte[] PublicKey);

internal interface ISshVault
{
    Task<SigningKey> CreateAsync(CancellationToken ct);
    Task<SigningKey> ReadAsync(ImportedKey key, CancellationToken ct);
    Task<byte[]> SignAsync(SshKey key, string algorithm, byte[] login, CancellationToken ct);
}

internal sealed class AzureSshVault(KeyClient client) : ISshVault
{
    internal static AzureSshVault Connect(string? vault) =>
        new(new KeyClient(Endpoint(vault), new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned)));

    internal static Uri Endpoint(string? vault)
    {
        if (!Uri.TryCreate(vault, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.Host.EndsWith(".vault.azure.net", StringComparison.OrdinalIgnoreCase) || uri.AbsoluteUri != $"https://{uri.Host}/")
            throw new InvalidOperationException("Set Browser:VaultUri to an Azure Key Vault HTTPS origin.");
        return uri;
    }

    public Task<SigningKey> CreateAsync(CancellationToken ct) => InvokeAsync(async () =>
    {
        var options = new CreateRsaKeyOptions("terminal-" + Guid.NewGuid().ToString("N"))
        {
            KeySize = 3072,
            KeyOperations = { KeyOperation.Sign }
        };
        return Public((await client.CreateRsaKeyAsync(options, ct)).Value);
    });

    public Task<SigningKey> ReadAsync(ImportedKey key, CancellationToken ct) =>
        InvokeAsync(async () => Public((await client.GetKeyAsync(key.Name, key.Version, ct)).Value));

    private static SigningKey Public(KeyVaultKey key)
    {
        if (key.KeyType != KeyType.Rsa || key.Key.N is not { Length: 256 or 384 or 512 } ||
            !key.KeyOperations.Contains(KeyOperation.Sign) || key.Properties.Enabled == false)
            throw new RelayError(400, "Expected an enabled RSA signing key.");
        var rsa = new RsaKeyParameters(false, new BigInteger(1, key.Key.N), new BigInteger(1, key.Key.E));
        return new(key.Name, key.Properties.Version, OpenSshPublicKeyUtilities.EncodePublicKey(rsa));
    }

    public Task<byte[]> SignAsync(SshKey key, string algorithm, byte[] login, CancellationToken ct) => InvokeAsync(async () =>
    {
        var signer = client.GetCryptographyClient(key.Name, key.Version);
        var operation = algorithm switch
        {
            "rsa-sha2-512" => SignatureAlgorithm.RS512,
            "rsa-sha2-256" => SignatureAlgorithm.RS256,
            _ => throw new RelayError(400, "Unsupported signing algorithm.")
        };
        return (await signer.SignDataAsync(operation, login, ct)).Signature;
    });

    private static async Task<T> InvokeAsync<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (Exception ex) when (ex is RequestFailedException or AuthenticationFailedException or HttpRequestException)
        {
            throw new RelayError(502, "Key Vault operation failed. Check the signing key and managed identity permissions.");
        }
    }
}

internal sealed class SshKeys(BrowserSites sites, BrowserProfiles profiles, BrowserAccess access, ISshVault vault) : IDisposable
{
    private readonly SemaphoreSlim changes = new(1, 1);
    internal ImportedKey[] Available(long user, BrowserProfile profile) =>
        [.. sites.Imports.Where(i => i.Owner == user && !profile.Revoked.Contains(i.Version) &&
            !profile.Keys.Any(k => k.Name == i.Name && k.Version == i.Version))];

    internal PortalDocument Document(long user)
    {
        var profile = profiles.Read(user);
        return new(new("keys")
        {
            Keys = [.. profile.Keys.Select(key => new PortalKey(key.Label, key.AuthorizedKey))],
            Imports = [.. Available(user, profile).Select(key => key.Name)],
            Hosts = [.. profile.Hosts.Select(pin => new PortalHost(pin.Tunnel, pin.Port, pin.Fingerprint))]
        }, [.. profile.Keys.Select(k => k.Id)]);
    }

    internal async Task AddAsync(long user, string? label, string? import, CancellationToken ct)
    {
        if (PortalFields.NameError(label) is { } error) throw new RelayError(400, error);
        await changes.WaitAsync(ct);
        try
        {
            var profile = profiles.Read(user);
            if (profile.Keys.Length >= 16) throw new RelayError(429, "SSH key limit reached.");
            if (profile.Keys.Any(k => k.Label == label)) throw new RelayError(409, PortalFields.DuplicateKeyName);
            var key = string.IsNullOrEmpty(import) ? await vault.CreateAsync(ct) : await vault.ReadAsync(
                Array.Find(Available(user, profile), i => i.Name == import) ?? throw RelayError.Missing(), ct);
            var added = new SshKey(Guid.NewGuid(), label!, key.Name, key.Version, key.PublicKey, !string.IsNullOrEmpty(import));
            profiles.Update(user, p => p with { Keys = [.. p.Keys, added] });
        }
        finally { changes.Release(); }
    }

    internal void Revoke(long user, Guid id)
    {
        profiles.Update(user, p =>
        {
            var selected = p.Key(id);
            return p with
            {
                Keys = [.. p.Keys.Where(k => k != selected)],
                Revoked = selected.Imported ? [.. p.Revoked, selected.Version] : p.Revoked
            };
        });
        access.Revoke(user, id);
    }

    internal void Forget(long user, string name, int port)
    {
        profiles.Update(user, p => p with { Hosts = [.. p.Hosts.Where(h => h.Tunnel != name || h.Port != port)] });
        access.Forget(user, name, port);
    }

    internal Task<byte[]> SignAsync(ViewerGrant grant, SshKey key, SshLogin request, byte[] login, CancellationToken ct)
    {
        var route = grant.Route;
        profiles.Update(route.User, profile =>
        {
            ct.ThrowIfCancellationRequested();
            profile.Key(key.Id);
            var existing = profile.Fingerprint(route.Name, route.Port);
            if (existing == request.Host) return profile;
            if (existing is not null || grant.HostFingerprint is not null)
                throw new RelayError(403, "The SSH host key changed.");
            if (profile.Hosts.Length >= 128) throw new RelayError(429, "SSH host limit reached.");
            return profile with { Hosts = [.. profile.Hosts, new(route.Name, route.Port, request.Host)] };
        });
        return vault.SignAsync(key, request.Algorithm, login, ct);
    }

    public void Dispose() => changes.Dispose();
}
