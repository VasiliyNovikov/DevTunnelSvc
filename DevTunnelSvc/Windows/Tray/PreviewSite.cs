using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Platform;

internal static class PreviewSite
{
    internal static Uri Create(DesktopRequest request)
    {
        if (request.Protocol is not ("http" or "https") || request.Port is < 1 or > 65535 ||
            PortalFields.HostnameError(request.Value) is not null)
            throw new InvalidDataException("Invalid preview address.");
        return new UriBuilder(request.Protocol, request.Value, request.Port).Uri;
    }

    internal static bool Allows(Uri site, Uri url) => url.UserInfo.Length == 0 &&
        url.Port == site.Port && url.IdnHost == site.IdnHost && MatchesScheme(site.Scheme, url.Scheme);

    // Inline subdocuments don't open a connection. Their network requests still use the site filter and proxy.
    internal static bool AllowsFrame(Uri site, Uri frame) => frame.Scheme switch
    {
        "about" => frame.AbsolutePath is "blank" or "srcdoc",
        "data" => true,
        "blob" => IsSiteBlob(site, frame),
        _ => Allows(site, frame)
    };

    private static bool IsSiteBlob(Uri site, Uri frame) =>
        Uri.TryCreate(frame.AbsolutePath, UriKind.Absolute, out var owner) && owner.Scheme == site.Scheme && Allows(site, owner);

    private static bool MatchesScheme(string site, string request) =>
        site == request || (site, request) is ("https", "wss") or ("http", "ws");
}
