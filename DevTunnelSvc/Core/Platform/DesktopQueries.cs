using System.Text.Json;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Platform;

internal sealed record DesktopStatus(int ServicePid, bool Automatic, string? AvailableTag);

// Slow read-only cloud queries have their own bounded, same-user pipe. Mutations
// still use the CLI control pipe and remain serialized by the service.
internal sealed class DesktopQueries(ControlPipe name) : ITrayReleases
{
    private const string State = "tray-state", List = "tray-list", Check = "tray-check-update";
    private DesktopStatus? status;
    internal int ServicePid => status?.ServicePid ?? throw new InvalidOperationException("The selected service is not available.");
    public string? AvailableTag => status?.AvailableTag;
    internal TrayQueries Queries => new(() => status?.Automatic == true, this, ListAsync) { Refresh = RefreshAsync };

    private Task<string> SendAsync(string command, CancellationToken ct) => Control.SendAsync(new(command), name.Child("-desktop"), ct);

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
        var current = JsonSerializer.Deserialize(message, StatusJson.Default.DesktopStatus);
        return current is { ServicePid: > 0 } ? current : throw new InvalidDataException("Invalid tray status.");
    }

    public async Task<string?> CheckAsync(CancellationToken ct)
    {
        var selected = status ?? throw new InvalidOperationException("Open the tray menu again to select the running service.");
        var tag = await SendAsync(Check, ct);
        status = selected with { AvailableTag = tag.Length == 0 ? null : tag };
        return AvailableTag;
    }

    private async Task<IReadOnlyList<TunnelSummary>> ListAsync(CancellationToken ct) =>
        JsonSerializer.Deserialize(await SendAsync(List, ct), StatusJson.Default.TunnelSummaryArray)
            ?? throw new InvalidDataException("Invalid tunnel list.");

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
            State => JsonSerializer.Serialize(new DesktopStatus(Environment.ProcessId, queries.AutoUpdateEnabled(), queries.Releases.AvailableTag),
                StatusJson.Default.DesktopStatus),
            List => JsonSerializer.Serialize((await queries.ListTunnels(ct)).ToArray(), StatusJson.Default.TunnelSummaryArray),
            Check => await queries.Releases.CheckAsync(ct) ?? "",
            _ => throw new ArgumentException("Unknown desktop query.")
        };
    }
}
