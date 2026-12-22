using System.Security.Cryptography;
using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Demo;

internal sealed class DemoKeys
{
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, PortalKey> keys = new() { [Guid.NewGuid()] = new("demo", $"{SampleKey()} demo") };
    private readonly Dictionary<string, string> imports = new() { ["lab-key"] = SampleKey() };
    private readonly List<PortalHost> hosts = [Host(22), Host(2222)];

    // Match the size of a public key for wrapping and copying, but never produce a usable credential.
    private static string SampleKey() => $"ssh-rsa DEMO-ONLY-{Convert.ToBase64String(RandomNumberGenerator.GetBytes(396))}";
    private static PortalHost Host(int port) => new("lab-tools", port,
        "SHA256:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('='));

    internal PortalDocument Read(PortalPage page)
    {
        lock (gate)
        {
            var manage = page.Page == "keys";
            var list = keys.OrderBy(pair => pair.Value.Label, StringComparer.Ordinal).ToArray();
            return new(page with
            {
                Keys = [.. list.Select(pair => manage ? pair.Value : new PortalKey(pair.Value.Label))],
                Imports = manage ? [.. imports.Keys] : [],
                Hosts = manage ? [.. hosts] : []
            }, [.. list.Select(pair => pair.Key)]);
        }
    }

    internal bool Contains(Guid id)
    {
        lock (gate) return keys.ContainsKey(id);
    }

    internal bool Add(string? label, string? import)
    {
        lock (gate)
        {
            if (label is null || PortalFields.NameError(label) is not null || keys.Count >= 16 ||
                keys.Values.Any(key => key.Label == label)) return false;
            string? material;
            if (string.IsNullOrEmpty(import)) material = SampleKey();
            else if (!imports.Remove(import, out material)) return false;
            keys.Add(Guid.NewGuid(), new(label, $"{material} {label}"));
            return true;
        }
    }

    internal bool Revoke(Guid id)
    {
        lock (gate) return keys.Remove(id);
    }

    internal bool Forget(string? name, int port)
    {
        lock (gate) return hosts.RemoveAll(host => host.Name == name && host.Port == port) != 0;
    }
}
