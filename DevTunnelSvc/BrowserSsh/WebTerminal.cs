using System.Net.WebSockets;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DevTunnelSvc.SshViewer;
using DevTunnelSvc.Views;

[assembly: SupportedOSPlatform("browser")]

namespace DevTunnelSvc.BrowserSsh;

internal sealed partial class WebTerminal : IViewerTerminal
{
    private static WebTerminal? current;
    private bool fontsRequested;
    internal TerminalDisplay Display { get; } = new(new("avares://DevTunnelSvc.BrowserSsh/Fonts#JetBrains Mono NL"));
    internal ViewerBar View { get; }
    public int Rows => Display.Rows;
    public int Columns => Display.Columns;

    internal WebTerminal()
    {
        current = this;
        View = BrowserTools.Create(Display.Root, terminal: true);
        Display.Resized += () => Fit(Columns, Rows, Display.Font.Width, Display.Font.Height, Display.Root.Bounds.Height);
        Attach(Paint, Display.Zoom);
    }

    [JSImport("attach", "terminal")]
    private static partial void Attach([JSMarshalAs<JSType.Function<JSType.String>>] Action<string> paint,
        [JSMarshalAs<JSType.Function<JSType.Number>>] Action<double> zoom);

    [JSImport("fit", "terminal")]
    private static partial void Fit(int columns, int rows, double cellWidth, double cellHeight, double height);

    [JSImport("failed", "terminal")]
    private static partial void Failure(string message);

    [JSImport("trustPrompt", "terminal")]
    private static partial void DescribeHost(string fingerprint);

    [JSImport("write", "terminal")]
    private static partial void Output(byte[] bytes);

    [JSImport("ready", "terminal")]
    private static partial void Connected(
        [JSMarshalAs<JSType.Function<JSType.String>>] Action<string> write,
        [JSMarshalAs<JSType.Function<JSType.Number, JSType.Number>>] Action<int, int> resize);

    public void Write(byte[] bytes) => Output(bytes);
    public void Failed(string message) => Failure(message);
    public void Ready(Action<byte[]> send, Action<int, int> resize)
    {
        Connected(text => send(Encoding.UTF8.GetBytes(text)), resize);
        View.EnablePaste(enabled: true);
    }
    public async Task<bool> TrustAsync(string fingerprint, CancellationToken ct)
    {
        var decision = View.TrustAsync(fingerprint, ct);
        DescribeHost(fingerprint);
        try { return await decision; }
        finally { DescribeHost(""); }
    }

    [JSExport]
    internal static async Task RunAsync(string url)
    {
        using var socket = new ClientWebSocket();
        var terminal = current ?? throw new InvalidOperationException();
        try
        {
            using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
                await socket.ConnectAsync(new Uri(url), timeout.Token);
            await ViewerSession.RunAsync(socket, terminal, CancellationToken.None);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            terminal.Failed(ViewerSession.ConnectionEnded);
        }
        finally { terminal.View.EnablePaste(enabled: false); }
    }

    private async void Paint(string json)
    {
        var runs = JsonSerializer.Deserialize(json, ScreenJson.Default.TerminalRunArray)
            ?? throw new InvalidDataException("Missing terminal frame.");
        Display.Paint(runs);
        if (fontsRequested || !runs.Any(Display.Font.MissingGlyph)) return;
        fontsRequested = true;
        await TerminalFallbacks.LoadAsync();
        Display.Refresh();
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(TerminalRun[]))]
internal sealed partial class ScreenJson : JsonSerializerContext;
