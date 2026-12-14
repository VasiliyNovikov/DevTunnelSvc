using DevTunnelSvc.Protocol;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace DevTunnelSvc.Relay;

internal static class RelayDocument
{
    internal static void Configure(OpenApiOptions options) => options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "DevTunnelSvc Relay";
        document.Components ??= new();
        document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
        {
            ["github"] = Bearer("GitHub access token issued to the relay OAuth App. Never send a refresh token."),
            ["relay"] = Bearer("Short-lived relay token returned by the exchange endpoint.")
        };
        foreach (var (path, item) in document.Paths)
        {
            var scheme = new OpenApiSecuritySchemeReference(path == RelayApi.Exchange ? "github" : "relay", document);
            if (item.Operations is null) continue;
            foreach (var operation in item.Operations.Values)
                operation.Security = [new OpenApiSecurityRequirement { [scheme] = [] }];
        }
        return Task.CompletedTask;
    });

    private static OpenApiSecurityScheme Bearer(string description) =>
        new() { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = description };
}
