using System.Security.Cryptography;
using System.Text;
using DevTunnelSvc.Auth;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.RelayClient;

internal sealed record RelayServer(string Name, Uri Origin, Guid Registration)
{
    internal static Uri RequireOrigin(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsWellFormedOriginalString() || uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" || uri.Fragment.Length != 0)
            throw new ArgumentException("Use an HTTPS relay origin without a path, user info, query or fragment.");
        return new(uri.GetLeftPart(UriPartial.Authority));
    }

    internal void Validate()
    {
        TunnelKey.RequireName(Name);
        if (Registration == Guid.Empty || RequireOrigin(Origin?.OriginalString) != Origin)
            throw new InvalidDataException("Invalid relay registration.");
    }

    internal CredentialFile Credentials(string directory, CredentialProtection protection)
    {
        // Reusing an alias, or changing its origin on disk, must never redirect a saved grant.
        var binding = $"{Registration:N}:{Name}:{Origin.AbsoluteUri}";
        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(binding)));
        return new(directory, protection with { FileName = $"relay-{id}-{protection.FileName}" });
    }
}
