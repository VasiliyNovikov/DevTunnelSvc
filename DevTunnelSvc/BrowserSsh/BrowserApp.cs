using System.Runtime.InteropServices.JavaScript;
using Avalonia;
using Avalonia.Browser;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.BrowserSsh;

internal static partial class BrowserApp
{
    internal static FontFamily Monospace { get; } = new("avares://DevTunnelSvc.BrowserSsh/Fonts#JetBrains Mono NL");

    [JSImport("subscribe", "surface")]
    internal static partial void Subscribe([JSMarshalAs<JSType.Function<JSType.String, JSType.String>>] Action<string, string> update);

    private static async Task Main(string[] args)
    {
        var surface = args.Single();
        var lifetime = await StartAsync(surface);
        switch (surface)
        {
            case "preview":
                await ShowPreviewAsync(lifetime);
                break;
            case "terminal":
                var terminal = new WebTerminal();
                lifetime.MainView = terminal.View.Root;
                await terminal.Display.Ready;
                break;
            default:
                lifetime.MainView = Workspace(surface);
                break;
        }
    }

    private static Control Workspace(string surface) => surface switch
    {
        "portal" => BrowserPortal.Create(),
        "licenses" => ViewerBar.Notices(),
        _ => throw new ArgumentException("Unknown browser surface.")
    };

    private static async Task<ISingleViewApplicationLifetime> StartAsync(string surface)
    {
        var builder = Ui.Build().WithInterFont();
        if (surface == "terminal") builder.With(TerminalFallbacks.Options);
        await builder.StartBrowserAppAsync("app");
        Application.Current!.Resources["MonospaceFontFamily"] = Monospace;
        return Application.Current?.ApplicationLifetime as ISingleViewApplicationLifetime
            ?? throw new InvalidOperationException("Missing browser UI lifetime.");
    }

    private static Task ShowPreviewAsync(ISingleViewApplicationLifetime lifetime)
    {
        var host = Ui.Load<NativeControlHost>("PreviewView");
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Loaded += (_, _) => loaded.TrySetResult();
        lifetime.MainView = BrowserTools.Create(host, terminal: false).Root;
        return loaded.Task;
    }
}
