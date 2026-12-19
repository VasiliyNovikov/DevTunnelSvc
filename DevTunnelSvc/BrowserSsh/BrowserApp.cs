using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Browser;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.BrowserSsh;

internal static class BrowserApp
{
    private static async Task Main(string[] args)
    {
        await Ui.Build().StartBrowserAppAsync("app");
        if (Application.Current?.ApplicationLifetime is not ISingleViewApplicationLifetime lifetime)
            throw new InvalidOperationException("Missing browser UI lifetime.");
        if (args is ["catalog"])
        {
            lifetime.MainView = BrowserCatalog.Create().Root;
            return;
        }
        if (args is ["preview"])
        {
            var host = Ui.Load<NativeControlHost>("PreviewView");
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Loaded += (_, _) => loaded.TrySetResult();
            lifetime.MainView = host;
            await loaded.Task;
            return;
        }
        if (args is not ["terminal"]) throw new ArgumentException("Unknown browser surface.");
        var terminal = new TerminalDisplay();
        lifetime.MainView = terminal.Root;
        await terminal.Ready;
    }
}

internal static partial class BrowserCatalog
{
    [JSImport("subscribe", "catalog")]
    private static partial void Subscribe([JSMarshalAs<JSType.Function<JSType.String>>] Action<string> refresh);

    [JSImport("request", "catalog")]
    private static partial void Request(string action, string name, int port);

    internal static Workspace Create()
    {
        var view = new Workspace();
        view.ShowRows([], "Loading tunnels...");
        view.CreateTunnel.Click += (_, _) => Request("create", "", 0);
        view.Reload.Click += (_, _) => Request("refresh", "", 0);
        view.Delete += name => Request("delete", name, 0);
        view.Connect += port => Request("connect", port.Tunnel, port.Number);
        Subscribe(json =>
        {
            var rows = JsonSerializer.Deserialize(json, WorkspaceJson.Default.TunnelRowArray)
                ?? throw new InvalidDataException("Missing dashboard catalog.");
            view.ShowRows(rows, "Create a tunnel to get started.");
        });
        return view;
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(TunnelRow[]))]
internal sealed partial class WorkspaceJson : JsonSerializerContext;
