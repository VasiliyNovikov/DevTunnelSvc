using System.Net;
using System.Text.Json;
using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace DevTunnelSvc.Relay.Pages;

// The browser owns the page origin, authenticated POSTs and canvas hosts. Controls live in XAML.
internal static class WebDocument
{
    private const string WebAssemblyStartup =
        """<p id="startup" role="alert">The WebAssembly interface could not start. Check browser support and the relay UI assets.</p>""";

    internal static bool WantsJson(HttpContext context) => context.Request.Headers.Accept == "application/json";

    internal static ContentResult Portal(HttpContext context, PortalPage state, IEnumerable<Guid>? keys = null)
    {
        if (WantsJson(context))
        {
            var document = new PortalDocument(state, keys?.ToArray() ?? []);
            return new ContentResult
            {
                ContentType = "application/json; charset=utf-8",
                Content = JsonSerializer.Serialize(document, PortalJson.Default.PortalDocument)
            };
        }
        var token = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        var json = JsonSerializer.Serialize(state, PortalJson.Default.PortalPage);
        var ids = keys is null ? "" : string.Join(',', keys);
        return Html("DevTunnelSvc", $"""
            <body data-screen="{Encode(json)}" data-keys="{ids}">
            <form hidden id="post" method="post"><input type="hidden" name="{Encode(token.FormFieldName)}" value="{Encode(token.RequestToken)}"></form>
            <div id="workspace"></div>
            {WebAssemblyStartup}
            """, "/relay.js");
    }

    internal static ContentResult Launch(string destination, Guid code) => Html("Opening viewer", $"""
        <body>
        <form hidden method="post" id="launch" action="{Encode(destination)}">
            <input type="hidden" name="code" value="{code}">
        </form>
        <p id="startup" role="status">Opening viewer...</p>
        """, "/connect.js");

    internal static ContentResult Native(DesktopTicket ticket) => new()
    {
        ContentType = "text/html; charset=utf-8",
        Content = $"""<!doctype html><html><body data-ticket="{Encode(JsonSerializer.Serialize(ticket, PortalJson.Default.DesktopTicket))}"></body></html>"""
    };

    internal static ContentResult Viewer(string title, string? address, string reconnect, Guid? socket)
    {
        var terminal = address is null;
        var endpoint = socket.HasValue ? $"/view-socket/{socket}" : "";
        var script = terminal ? "/viewer/terminal.js" : "/viewer/browser.js";
        var surface = terminal
            ? """<div id="terminal"><div id="app" role="application"></div><textarea aria-label="Terminal input" autocapitalize="off" autocomplete="off" spellcheck="false"></textarea></div>"""
            : """<div id="app"></div><div id="viewport" hidden><canvas id="screen" tabindex="0" aria-label="Web preview"></canvas></div>""";
        return Html(title, $"""
            <body class="viewer" data-label="{Encode(title)}" data-address="{Encode(address)}"
                  data-reconnect="{Encode(reconnect)}" data-socket="{endpoint}">
            {surface}
            {WebAssemblyStartup}
            """, socket.HasValue ? script : "/demo.js");
    }

    private static string? Encode(string? text) => WebUtility.HtmlEncode(text);

    private static ContentResult Html(string title, string body, string script) => new()
    {
        ContentType = "text/html; charset=utf-8",
        Content = $"""
            <!doctype html>
            <html lang="en">
            <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <title>{Encode(title)}</title>
                <link rel="stylesheet" href="/relay.css">
            </head>
            {body}
            <script type="module" src="{script}"></script>
            </body>
            </html>
            """
    };
}
