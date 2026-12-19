using System.Runtime.InteropServices.JavaScript;
using Avalonia.Media;
using Avalonia.Media.Fonts;

namespace DevTunnelSvc.BrowserSsh;

// Browser WASM cannot consult the user's installed fonts. Fetch these only on
// a missing glyph, outside the SSH launch deadline and the normal dashboard load.
internal sealed partial class TerminalFallbacks : FontCollectionBase
{
    public override Uri Key { get; } = new("fonts:Terminal");

    internal static FontManagerOptions Options => new()
    {
        FontFallbacks =
        [
            new() { FontFamily = new("fonts:Terminal#Noto Emoji") },
            new() { FontFamily = new("fonts:Terminal#Noto Sans CJK SC") }
        ]
    };

    [JSImport("origin", "terminal")]
    private static partial string Origin();

    [JSImport("fontsLoaded", "terminal")]
    private static partial void FontsLoaded(bool success);

    internal static async Task LoadAsync()
    {
        try
        {
            await RegisterAsync();
            FontsLoaded(success: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
        {
            FontsLoaded(success: false);
        }
    }

    private static async Task RegisterAsync()
    {
        using var http = new HttpClient { BaseAddress = new Uri($"{Origin()}/vendor/ghostty-0.4.0/") };
        var files = await Task.WhenAll(http.GetByteArrayAsync("cjk-f8d1575.otf"), http.GetByteArrayAsync("emoji-b979dba.ttf"));
        var collection = new TerminalFallbacks();
        try
        {
            foreach (var bytes in files)
            {
                using var stream = new MemoryStream(bytes);
                if (!collection.TryAddGlyphTypeface(stream, out _)) throw new InvalidDataException("Invalid terminal font.");
            }
            FontManager.Current.AddFontCollection(collection);
        }
        catch { ((IDisposable)collection).Dispose(); throw; }
    }
}
