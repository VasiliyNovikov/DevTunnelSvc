using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;

namespace DevTunnelSvc.Relay;

internal sealed record BrowserLoginTicket(Guid Id, DateTimeOffset Expires);
internal sealed record HostPin(string Tunnel, int Port, string Fingerprint);
internal sealed record SshKey(Guid Id, string Label, string Name, string Version, byte[] PublicKey, bool Imported)
{
    internal string AuthorizedKey => $"ssh-rsa {Convert.ToBase64String(PublicKey)} {Label}";
}

internal sealed record BrowserProfile(BrowserLoginTicket[] Logins, SshKey[] Keys, HostPin[] Hosts, string[] Revoked)
{
    internal SshKey Key(Guid id) => Array.Find(Keys, key => key.Id == id) ?? throw new RelayError(404, "SSH key not found.");
    internal string? Fingerprint(string name, int port) => Array.Find(Hosts, h => h.Tunnel == name && h.Port == port)?.Fingerprint;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(BrowserProfile))]
internal sealed partial class ProfileJson : JsonSerializerContext;

// The relay is single-instance. Persist profile changes atomically, protected with
// an owner-specific purpose. Only public key material and vault references live here.
internal sealed class BrowserProfiles
{
    private readonly Lock gate = new();
    private readonly IDataProtectionProvider protection;
    private readonly string? root;
    private readonly ImportedKey[] imports;

    public BrowserProfiles(BrowserSites sites, IDataProtectionProvider protection, IWebHostEnvironment environment)
    {
        this.protection = protection;
        root = sites.Directory;
        imports = sites.Imports;
        if (root is null) return;
        var web = environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot");
        var relative = Path.GetRelativePath(web, root);
        if (relative.Split(Path.DirectorySeparatorChar)[0] != ".." && !Path.IsPathFullyQualified(relative))
            throw new InvalidOperationException("Keep browser profiles outside the web root.");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
        else Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    internal BrowserProfile Read(long user)
    {
        lock (gate)
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(PathFor(user)); }
            catch (FileNotFoundException) { return new([], [], [], []); }
            var profile = JsonSerializer.Deserialize(Protector(user).Unprotect(bytes), ProfileJson.Default.BrowserProfile)
                ?? throw new InvalidDataException("Invalid browser profile.");
            // Operator assignments can change between deployments. Never keep
            // granting access to a key that has been removed or reassigned.
            return profile with
            {
                Keys = [.. profile.Keys.Where(key => !key.Imported ||
                imports.Contains(new(user, key.Name, key.Version)))]
            };
        }
    }

    internal void Update(long user, Func<BrowserProfile, BrowserProfile> change)
    {
        lock (gate)
        {
            var current = Read(user);
            var updated = change(current);
            if (updated == current) return;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(updated, ProfileJson.Default.BrowserProfile);
            var path = PathFor(user);
            var pending = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(Protector(user).Protect(bytes));
                    file.Flush(flushToDisk: true);
                }
                File.Move(pending, path, overwrite: true);
            }
            finally { File.Delete(pending); }
        }
    }

    private string PathFor(long user) => Path.Combine(root ?? throw RelayError.Missing(), user.ToString(CultureInfo.InvariantCulture) + ".profile");
    private IDataProtector Protector(long user) => protection.CreateProtector("Relay.BrowserProfile.v1", user.ToString(CultureInfo.InvariantCulture));
}
