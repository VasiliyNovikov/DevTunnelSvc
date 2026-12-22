using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Controls;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.Platform;

internal sealed class TrayAccount(ViewerAddress address, TrayTabs tabs, ViewerRequest send, ViewerClipboard? clipboard,
    UserControl page, Action<string, Uri?, DesktopTicket> start)
{
    private readonly ContentControl content = page.GetControl<ContentControl>("Native");
    private readonly Button reload = page.GetControl<Button>("Connect");
    private CancellationToken closed;
    private string? protocol;
    private Portal? current;

    internal void Attach(string? preferred)
    {
        var lifetime = new CancellationTokenSource();
        closed = lifetime.Token;
        page.DetachedFromVisualTree += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
        page.GetControl<TextBlock>("Origin").Text = address.Origin.GetLeftPart(UriPartial.Authority);
        protocol = preferred;
        reload.Click += (_, _) => Open();
        page.Loaded += (_, _) => Open();
    }

    private void Open() => Submit(new(DesktopAction.Open, address.Name, address.Port, protocol));

    private void Submit(DesktopRequest request)
    {
        if (closed.IsCancellationRequested || !reload.IsEnabled) return;
        reload.IsEnabled = false;
        if (current is null) content.Content = TrayEditor.Hint("Opening connection...");
        else current.Root.IsEnabled = false;
        tabs.Track(SubmitAsync(request));
    }

    private async Task SubmitAsync(DesktopRequest request)
    {
        try
        {
            if (request is { Action: DesktopAction.Connect, Protocol: "http" or "https" }) PreviewBrowser.RequireRuntime();
            Present(request, await send(request, closed));
        }
        catch (Exception ex) when (Unavailable(ex)) { Fail(ex); }
        finally
        {
            reload.IsEnabled = true;
            if (current is not null) current.Root.IsEnabled = true;
        }
    }

    private void Present(DesktopRequest request, DesktopReply reply)
    {
        if (closed.IsCancellationRequested) return;
        if (reply.Document is { } document) Show(document);
        else if (reply.Ticket is { } ticket) Start(request, ticket);
        else throw new InvalidDataException("Unexpected viewer response.");
    }

    private static bool Unavailable(Exception error) => error is InvalidOperationException or InvalidDataException or IOException or
        UnauthorizedAccessException or Win32Exception or OperationCanceledException or JsonException or COMException or
        NotSupportedException or NotImplementedException;

    private void Fail(Exception error)
    {
        if (closed.IsCancellationRequested) return;
        var message = error is InvalidOperationException ? AppLog.Detail(error) :
            $"Could not contact the viewer. Open the connection again. ({AppLog.ErrorCode(error)})";
        if (current is not null) current.Fail(message);
        else content.Content = TrayEditor.Hint(message);
    }

    private void Start(DesktopRequest request, DesktopTicket ticket)
    {
        var title = $"{address.Name}:{address.Port}";
        if (request.Protocol == "ssh") start($"{request.Value}@{title}", null, ticket);
        else start(title, PreviewSite.Create(request), ticket);
        current = null;
    }

    private void Show(PortalDocument document)
    {
        var form = new Portal(document.Screen);
        form.ShowAccount(document.Screen);
        form.Root.GetControl<Button>("Tunnels").Content = "Tunnels";
        form.Root.GetControl<Button>("Logout").IsVisible = false;
        form.Requested += action =>
        {
            if (form == current && form.Root.IsEnabled) Handle(form, document, action);
        };
        current = form;
        content.Content = form.Root;
    }

    private void Handle(Portal form, PortalDocument document, PortalRequest action)
    {
        switch (action.Action)
        {
            case "home": tabs.ShowTunnels(); break;
            case "keys":
                protocol = "ssh";
                Submit(new(DesktopAction.Keys));
                break;
            case "copy": tabs.Track(CopyAsync(form, document.Screen.Keys[action.Index])); break;
            default: Submit(DesktopRequest.Select(document, action)); break;
        }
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
