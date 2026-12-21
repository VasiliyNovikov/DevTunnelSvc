using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.Platform;

// WebView2 owns the dashboard cookie and antiforgery POST. It never receives a native
// callback. Pull only a display model or a requested one-use SSH ticket from the pinned origin.
internal sealed class TrayAccount
{
    private readonly string origin;
    private readonly string encodedOrigin;
    private readonly UserControl page;
    private readonly NativeWebView browser;
    private readonly IClipboard? clipboard;
    private readonly Action<string, DesktopTicket> start;
    private readonly ContentControl native;
    private int navigation;
    private string? pending;

    internal TrayAccount(Uri address, UserControl page, NativeWebView browser, IClipboard? clipboard, Action<string, DesktopTicket> start)
    {
        origin = address.GetLeftPart(UriPartial.Authority);
        encodedOrigin = JsonSerializer.Serialize(origin, AccountJson.Default.String);
        this.page = page;
        this.browser = browser;
        this.clipboard = clipboard;
        this.start = start;
        native = page.GetControl<ContentControl>("Native");
        page.DetachedFromVisualTree += (_, _) => navigation++;
    }

    internal void Navigating()
    {
        navigation++;
        native.IsVisible = false;
        native.Content = null;
        browser.IsVisible = true;
    }

    internal void Terminated()
    {
        Navigating();
        pending = null;
        page.GetControl<Grid>("Setup").IsVisible = true;
        page.GetControl<TextBlock>("Origin").Text = "The viewer stopped. Close this tab and reconnect.";
    }

    internal async Task ShowAsync()
    {
        var current = navigation;
        if (!IsAccount(browser.Source)) return;
        try { await ReadDocumentAsync(current); }
        catch (Exception ex) when (IsNavigationError(ex))
        {
            if (current == navigation) page.GetControl<TextBlock>("Origin").Text = "Could not load the connection controls. Reopen the connection.";
        }
    }

    private static bool IsNavigationError(Exception ex) =>
        ex is JsonException or InvalidOperationException or InvalidDataException or System.Runtime.InteropServices.COMException;

    private bool IsAccount(Uri? source) => source is { AbsolutePath: "/connect" or "/keys" } &&
        source.GetLeftPart(UriPartial.Authority) == origin;

    private async Task ReadDocumentAsync(int current)
    {
        var raw = await browser.InvokeScript($$"""
            location.origin === {{encodedOrigin}} && (window.portal
                ? { id: window.portal.id, page: window.portal.page }
                : { ticket: JSON.parse(document.body.dataset.ticket || 'null') })
            """);
        if (current != navigation || string.IsNullOrEmpty(raw)) return;
        var document = JsonSerializer.Deserialize(raw, AccountJson.Default.AccountDocument);
        if (document is not null) Apply(document, current);
    }

    private void Apply(AccountDocument document, int current)
    {
        if (document.Page is { } model && document.Id != Guid.Empty) ShowForm(model, document.Id, current);
        else if (document.Ticket is { } ticket) Start(ticket);
    }

    private void Start(DesktopTicket ticket)
    {
        if (pending is not { } title || browser.Source?.AbsolutePath != "/connect") return;
        pending = null;
        start(title, ticket);
    }

    private void ShowForm(PortalPage model, Guid id, int current)
    {
        pending = null;
        var form = new Portal(model);
        form.Requested += Submit;
        form.ShowAccount(model);
        browser.IsVisible = false;
        native.Content = form.Root;
        native.IsVisible = true;

        async void Submit(PortalRequest request)
        {
            if (current != navigation) return;
            if (request.Action == "copy")
            {
                await CopyAsync(form, model.Keys[request.Index]);
                return;
            }
            if (request is { Action: "connect", Protocol: "ssh" }) pending = $"{request.Value}@{model.Name}:{model.Port}";
            await SubmitAsync(form, request, id, current);
        }
    }

    private async Task SubmitAsync(Portal form, PortalRequest request, Guid id, int current)
    {
        form.Root.IsEnabled = false;
        if (await PostAsync(id, request) || current != navigation) return;
        pending = null;
        form.Fail("The form has expired. Reopen the connection.");
        form.Root.IsEnabled = true;
    }

    private async Task<bool> PostAsync(Guid id, PortalRequest request)
    {
        var json = JsonSerializer.Serialize(request, PortalJson.Default.PortalRequest);
        try
        {
            var result = await browser.InvokeScript($"location.origin === {encodedOrigin} && window.portal?.submit('{id}', {json})");
            return result == "true";
        }
        catch (Exception ex) when (IsNavigationError(ex)) { return false; }
    }

    private async Task CopyAsync(Portal form, PortalKey key)
    {
        try
        {
            if (clipboard is null || key.PublicKey is null)
                throw new InvalidOperationException();
            await clipboard.SetTextAsync(key.PublicKey);
            form.Status("Public key copied.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            form.Fail("Clipboard unavailable. Select and copy the public key manually.");
        }
    }
}

internal sealed record AccountDocument(Guid Id = default, PortalPage? Page = null, DesktopTicket? Ticket = null);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(AccountDocument))]
internal sealed partial class AccountJson : JsonSerializerContext;
