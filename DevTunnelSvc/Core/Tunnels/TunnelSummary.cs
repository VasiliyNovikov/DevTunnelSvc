using System.Globalization;
using System.Text.Json.Serialization;

namespace DevTunnelSvc.Tunnels;

internal sealed record TunnelSummary(string Tunnel, ulong? HostConnections, ulong? ClientConnections,
    DateTime? Expiration, IReadOnlyList<int> TunnelPorts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Bytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<int, long>? PortTraffic = null)
{
    private static readonly string[] Header = ["TUNNEL", "HOSTS", "CLIENTS", "EXPIRES", "PORTS"];

    public static string FormatTable(IReadOnlyCollection<TunnelSummary> tunnels) => tunnels.Count == 0
        ? "No tunnels found. Run 'create' to create one."
        : TextTable.Format(Header, Ordered(tunnels).Select(t => t.Cells()));

    internal static IOrderedEnumerable<TunnelSummary> Ordered(IEnumerable<TunnelSummary> tunnels) =>
        tunnels.OrderBy(t => t.Tunnel, StringComparer.Ordinal);

    internal string[] Cells() =>
    [
        Tunnel,
        CountCell(HostConnections),
        CountCell(ClientConnections),
        Expiration?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture) ?? "-",
        TunnelPorts.Count == 0 ? "-" : string.Join(',', TunnelPorts.Order()),
    ];

    private static string CountCell(ulong? count) => count?.ToString(CultureInfo.InvariantCulture) ?? "-";
}
