using DevTunnelSvc.Protocol;

namespace DevTunnelSvc.Relay;

internal static class RelayEndpoints
{
    internal static void MapRelay(this WebApplication app)
    {
        app.MapPost(RelayApi.Exchange, RelayAuthorization.ExchangeAsync)
            .RequireRateLimiting("exchange").Produces<RelayAccess>().Produces(401).Produces(403)
            .WithDescription("Exchange this OAuth app's GitHub bearer for a relay bearer. Supply the previous relay token when renewing.");
        var api = app.MapGroup(RelayApi.Root).AddEndpointFilter(RelayAuthorization.AuthorizeAsync);
        api.MapGet("/tunnels", (HttpContext ctx, TunnelRegistry registry) => registry.List(ctx.Session().User));
        api.MapPost("/tunnels", (HttpContext ctx, TunnelAllocation body, TunnelRegistry registry) =>
            registry.Allocate(ctx.Session().User, body.Name, ensure: false));
        api.MapPut("/tunnels/{name}", (HttpContext ctx, string name, TunnelRegistry registry) =>
            registry.Allocate(ctx.Session().User, name, ensure: true));
        api.MapDelete("/tunnels/{name}", (HttpContext ctx, string name, TunnelRegistry registry) =>
        {
            registry.Delete(ctx.Session().User, name);
            return TypedResults.NoContent();
        });
        MapHosts(api);
        MapSockets(api, app.Services.GetRequiredService<RelaySockets>());
    }

    private static void MapHosts(RouteGroupBuilder api)
    {
        var hosts = api.MapGroup("/hosts/{host:guid}");
        hosts.MapMethods("/ports/{port:int}", [HttpMethods.Put, HttpMethods.Delete], (HttpContext ctx, Guid host, int port, TunnelRegistry registry) =>
        {
            if (HttpMethods.IsPut(ctx.Request.Method)) registry.Publish(ctx.Session(), host, port);
            else registry.Withdraw(ctx.Session(), host, port);
            return TypedResults.NoContent();
        });
        hosts.MapDelete("", (HttpContext ctx, Guid host, TunnelRegistry registry) =>
        {
            registry.Release(registry.Owner(ctx.Session(), host));
            return TypedResults.NoContent();
        });
    }

    private static void MapSockets(RouteGroupBuilder api, RelaySockets relay)
    {
        var sockets = api.MapGroup("").ExcludeFromDescription().AddEndpointFilter((invocation, next) =>
            invocation.HttpContext.WebSockets.IsWebSocketRequest ? next(invocation) : ValueTask.FromResult<object?>(Results.BadRequest()));
        sockets.MapGet("/tunnels/{name}/host", relay.HostAsync);
        sockets.MapGet("/tunnels/{name}/ports/{port:int}/listen", relay.WatchAsync);
        sockets.MapGet("/tunnels/{name}/ports/{port:int}/connect", relay.ConnectAsync);
        sockets.MapGet(DesktopWire.Path, DesktopViewer.OpenAsync);
        sockets.MapGet("/streams/{stream:guid}", relay.AcceptAsync);
    }
}
