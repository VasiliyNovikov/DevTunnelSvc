using System.Diagnostics;

namespace DevTunnelSvc.Platform;

internal static class LinuxDesktop
{
    internal static LoginDesktop Create(Func<string, string?> environment) => new(page => Browser(page, environment), () => Writers(environment));

    private static ProcessStartInfo? Browser(Uri page, Func<string, string?> environment)
    {
        var browser = environment("BROWSER");
        if (!string.IsNullOrWhiteSpace(browser))
            return new ProcessStartInfo(browser, (string[])[page.AbsoluteUri]);
        if (string.IsNullOrWhiteSpace(environment("DISPLAY")) && string.IsNullOrWhiteSpace(environment("WAYLAND_DISPLAY")))
            return null;
        return new ProcessStartInfo("xdg-open", (string[])[page.AbsoluteUri]);
    }

    private static IEnumerable<ProcessStartInfo> Writers(Func<string, string?> environment)
    {
        if (!string.IsNullOrWhiteSpace(environment("WAYLAND_DISPLAY")))
            yield return new("wl-copy", (string[])["--type", "text/plain"]);
        if (!string.IsNullOrWhiteSpace(environment("DISPLAY")))
        {
            yield return new("xclip", (string[])["-selection", "clipboard", "-in"]);
            yield return new("xsel", (string[])["--clipboard", "--input"]);
        }
    }
}
