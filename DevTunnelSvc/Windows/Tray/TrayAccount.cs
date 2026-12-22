using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Platform;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.Platform;

// WebView2 owns the dashboard cookie and antiforgery POST. It never receives a native
// callback. Pull only a display model or a requested one-use ticket from the pinned origin.
internal sealed class TrayAccount
{
    private readonly string origin;
    private readonly string encodedOrigin;
    private readonly UserControl page;
    private readonly NativeWebView browser;
    private readonly ViewerClipboard? clipboard;
    private readonly Action showTunnels;
    private readonly Action<string, Uri?, DesktopTicket> start;
    private readonly ContentControl native;
    private int navigation;
    private (PortalPage Page, PortalRequest Request)? pending;

    internal static NativeWebView CreateBrowser(Uri address, string dataDirectory)
    {
        var browser = new NativeWebView { AdapterPreference = [WebViewAdapterType.WebView2] };
        browser.EnvironmentRequested += (_, args) =>
        {
            if (args is not WindowsWebView2EnvironmentRequestedEventArgs options) return;
            options.UserDataFolder = dataDirectory;
            // InPrivate loses the expiring cookie without revoking its login, eventually exhausting the account's slots.
            options.ProfileName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.GetLeftPart(UriPartial.Authority))));
        };
        return browser;
    }

    internal TrayAccount(Uri address, UserControl page, NativeWebView browser, ViewerClipboard? clipboard,
        Action showTunnels, Action<string, Uri?, DesktopTicket> start)
    {
        origin = address.GetLeftPart(UriPartial.Authority);
        encodedOrigin = JsonSerializer.Serialize(origin, AccountJson.Default.String);
        this.page = page;
        this.browser = browser;
        this.clipboard = clipboard;
        this.showTunnels = showTunnels;
        this.start = start;
        native = page.GetControl<ContentControl>("Native");
        page.DetachedFromVisualTree += (_, _) => navigation++;
    }

    internal void Navigating()
    {
        ClearForm();
        browser.IsVisible = true;
    }

    private void ClearForm()
    {
        navigation++;
        native.IsVisible = false;
        native.Content = null;
    }

    internal void Terminated()
    {
        var host = page.GetControl<ContentControl>("Page");
        if (host.Content != browser) return;
        ClearForm();
        pending = null;
        page.GetControl<Button>("Back").IsEnabled = false;
        page.GetControl<Button>("Connect").IsEnabled = false;
        page.GetControl<TextBlock>("Origin").Text = "The viewer stopped. Close this tab and reconnect.";
        host.Content = null;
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
            location.origin === {{encodedOrigin}} && (window.portal?.attach()
                ?? { ticket: JSON.parse(document.body.dataset.ticket || 'null') })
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
        if (pending is not { } choice || browser.Source?.AbsolutePath != "/connect") return;
        pending = null;
        var label = $"{choice.Page.Name}:{choice.Page.Port}";
        if (choice.Request.Protocol == "ssh") start($"{choice.Request.Value}@{label}", null, ticket);
        else start(label, PreviewSite.Create(choice.Request, choice.Page.Port), ticket);
    }

    private void ShowForm(PortalPage model, Guid id, int current)
    {
        pending = null;
        var form = new Portal(model);
        form.Requested += Submit;
        form.ShowAccount(model);
        form.Root.GetControl<Button>("Tunnels").Content = "Tunnels";
        form.Root.GetControl<Button>("Logout").Content = "Sign out of viewer";
        // WebView2 can report a failed navigation for a fully rendered 4xx form response.
        page.GetControl<TextBlock>("Origin").Text = origin;
        browser.IsVisible = false;
        native.Content = form.Root;
        native.IsVisible = true;

        async void Submit(PortalRequest request)
        {
            if (current != navigation) return;
            if (request.Action == "home")
            {
                showTunnels();
                return;
            }
            if (request.Action == "copy")
            {
                await CopyAsync(form, model.Keys[request.Index]);
                return;
            }
            await SubmitAsync(form, model, request, id, current);
        }
    }

    private async Task SubmitAsync(Portal form, PortalPage model, PortalRequest request, Guid id, int current)
    {
        if (request.Action == "connect") pending = (model, request);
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
            form.Status($"Public key copied to the {clipboard.Name}.");
        }
        catch (Exception ex) when (ViewerClipboard.IsUnavailable(ex))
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
