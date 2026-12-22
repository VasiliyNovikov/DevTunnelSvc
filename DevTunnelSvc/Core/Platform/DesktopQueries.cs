using System.Text.Json;
using System.Text.Json.Serialization;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

internal sealed record DesktopStatus(int ServicePid, bool Automatic, string? AvailableTag, bool SupportsCatalog = false);

[JsonSourceGenerationOptions(RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DesktopStatus))]
[JsonSerializable(typeof(TunnelListing))]
[JsonSerializable(typeof(TunnelSummary[]))]
internal sealed partial class CatalogJson : JsonSerializerContext;

// Slow read-only catalog queries have their own bounded, authenticated pipe. Mutations
// still use the CLI control pipe and remain serialized by the service.
internal sealed class DesktopQueries(ControlPipe name) : ITrayReleases
{
    private const string State = "tray-state", List = "tray-list", Check = "tray-check-update";
    private DesktopStatus? status;
    internal int ServicePid => status?.ServicePid ?? throw new InvalidOperationException("The selected service is not available.");
    public string? AvailableTag => status?.AvailableTag;
    internal TrayQueries Queries => new(() => status?.Automatic == true, this, ListAsync) { Refresh = RefreshAsync };

    private Task<string> SendAsync(string command, CancellationToken ct) =>
        Control.SendAsync(new(command) { IncludeTraffic = command == TunnelListing.Command }, name.Child("-desktop"), ct);

    internal async Task RefreshAsync(CancellationToken ct)
    {
        status = null;
        // Opening and authenticating the pipe also does synchronous Windows work. Publish
        // the resulting snapshot back on the caller's dispatcher, not on the I/O thread.
        status = await Task.Run(() => ReadStatusAsync(ct), ct);
    }

    private async Task<DesktopStatus> ReadStatusAsync(CancellationToken ct)
    {
        var message = await Control.ExchangeAsync(new(State), name.Child("-desktop"), 1500, TimeSpan.FromSeconds(2), ct);
        var current = JsonSerializer.Deserialize(message, CatalogJson.Default.DesktopStatus);
        return current is { ServicePid: > 0 } ? current : throw new InvalidDataException("Invalid tray status.");
    }

    public async Task<string?> CheckAsync(CancellationToken ct)
    {
        var selected = status ?? throw new InvalidOperationException("Open the tray menu again to select the running service.");
        var tag = await SendAsync(Check, ct);
        status = selected with { AvailableTag = tag.Length == 0 ? null : tag };
        return AvailableTag;
    }

    private async Task<TunnelListing> ListAsync(CancellationToken ct)
    {
        // Manage can open by double-click before the tray menu has read the capabilities.
        var current = status ?? await ReadStatusAsync(ct);
        if (current.SupportsCatalog)
            return JsonSerializer.Deserialize(await SendAsync(TunnelListing.Command, ct), CatalogJson.Default.TunnelListing)
                ?? throw new InvalidDataException("Invalid tunnel catalog.");
        return new(JsonSerializer.Deserialize(await SendAsync(List, ct), CatalogJson.Default.TunnelSummaryArray)
            ?? throw new InvalidDataException("Invalid tunnel list."));
    }

    internal static async Task ServeAsync(ControlPipe name, TrayQueries queries, Task controls, TextWriter errors, Action<string> log, CancellationTokenSource lifetime)
    {
        var desktop = ControlServer.RunAsync(name.Child("-desktop"), (r, ct) => DispatchAsync(r, queries, ct), errors, log, lifetime.Token);
        try { await Task.WhenAny(controls, desktop); }
        finally { await lifetime.CancelAsync(); await Task.WhenAll(controls, desktop); }
    }

    private static async Task<string> DispatchAsync(Request request, TrayQueries queries, CancellationToken ct)
    {
        request.RequireCompatible();
        return request.Command switch
        {
            State => JsonSerializer.Serialize(new DesktopStatus(Environment.ProcessId, queries.AutoUpdateEnabled(), queries.Releases.AvailableTag, SupportsCatalog: true),
                CatalogJson.Default.DesktopStatus),
            TunnelListing.Command or List => Catalog(request, await queries.ListTunnels(ct)),
            Check => await queries.Releases.CheckAsync(ct) ?? "",
            _ => throw new ArgumentException("Unknown desktop query.")
        };
    }

    private static string Catalog(Request request, TunnelListing listing)
    {
        // Released readers have a 32 KiB frame budget and don't display counters.
        if (!request.TrafficCatalog)
            listing = new([.. listing.Tunnels.Select(row => row with { Bytes = null, PortTraffic = null })], listing.Error);
        return request.Command == List ? LegacyList(listing) : JsonSerializer.Serialize(listing, CatalogJson.Default.TunnelListing);
    }

    // Older desktop clients expect an array; never send them the new catalog envelope.
    private static string LegacyList(TunnelListing listing) => listing.Error is { } error ? throw new InvalidOperationException(error) :
        JsonSerializer.Serialize(listing.Tunnels.ToArray(), CatalogJson.Default.TunnelSummaryArray);
}
