using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Shape = Avalonia.Controls.Shapes.Path;

namespace DevTunnelSvc.Views;

internal sealed class ViewerBar
{
    internal UserControl Root { get; } = Ui.Load<UserControl>("Views/Viewer");
    private readonly Action<ViewerBar, string> action;
    private readonly Action<double> zoom;
    private int percent = 100;

    internal ViewerBar(Control surface, string label, bool terminal, bool clipboard, Action<ViewerBar, string> action,
        Action<double> zoom, Control? keyboardTarget = null)
    {
        this.action = action;
        this.zoom = zoom;
        Root.GetControl<ContentControl>("Surface").Content = surface;
        Root.GetControl<TextBlock>("Label").Text = label;
        ToolTip.SetTip(Root.GetControl<TextBlock>("Label"), label);
        Root.GetControl<StackPanel>("Navigation").IsVisible = !terminal;
        Root.GetControl<TextBox>("Address").IsVisible = !terminal;
        Root.GetControl<StackPanel>("Clipboard").IsVisible = terminal && clipboard;
        Root.GetControl<Button>("Paste").IsEnabled = false;
        Root.SizeChanged += (_, e) => Root.Classes.Set("narrow", e.NewSize.Width < 860);
        Root.GetControl<Grid>("Bar").AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is not Button { Name: { } name }) return;
            Invoke(name);
            if (name is not ("Reconnect" or "Licenses")) keyboardTarget?.Focus();
        });
    }

    internal void EnablePaste(bool enabled) => Root.GetControl<Button>("Paste").IsEnabled = enabled;

    internal static ScrollViewer Notices()
    {
        using var stream = typeof(ViewerBar).Assembly.GetManifestResourceStream("viewer-notices.txt")
            ?? throw new InvalidDataException("Missing viewer notices.");
        using var reader = new StreamReader(stream);
        var view = Ui.Load<ScrollViewer>("Views/Notices");
        view.GetControl<SelectableTextBlock>("Notices").Text = reader.ReadToEnd();
        return view;
    }

    private void Invoke(string name)
    {
        switch (name)
        {
            case "ZoomIn": Zoom(percent + 10); break;
            case "ZoomOut": Zoom(percent - 10); break;
            case "Reset": Zoom(100); break;
            default: action(this, name); break;
        }
    }

    private void Zoom(int value)
    {
        percent = Math.Clamp(value, 50, 200);
        Root.GetControl<Button>("ZoomIn").IsEnabled = percent < 200;
        Root.GetControl<Button>("ZoomOut").IsEnabled = percent > 50;
        var reset = Root.GetControl<Button>("Reset");
        reset.Content = $"{percent}%";
        reset.IsEnabled = percent != 100;
        zoom(percent / 100d);
    }

    internal void EnableZoom()
    {
        Root.GetControl<StackPanel>("Zoom").IsEnabled = true;
        Zoom(100);
    }

    internal void Fullscreen(bool enabled)
    {
        var button = Root.GetControl<Button>("Fullscreen");
        var name = enabled ? "Exit full screen" : "Full screen";
        ToolTip.SetTip(button, name);
        AutomationProperties.SetName(button, name);
        Root.GetControl<Shape>("Expand").IsVisible = !enabled;
        Root.GetControl<Shape>("Collapse").IsVisible = enabled;
    }

    internal void Status(string text, bool failed = false)
    {
        var status = Root.GetControl<TextBlock>("Status");
        status.Text = text;
        status.Classes.Set("error", failed);
    }

    internal Task<bool> TrustAsync(string fingerprint, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(() => PromptAsync(fingerprint, ct));

    private async Task<bool> PromptAsync(string fingerprint, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompt = Root.GetControl<Border>("Trust");
        var approve = Root.GetControl<Button>("Approve");
        var reject = Root.GetControl<Button>("Reject");
        void Decide(object? sender, EventArgs e) => answer.TrySetResult(sender == approve);
        approve.Click += Decide;
        reject.Click += Decide;
        Root.GetControl<SelectableTextBlock>("Fingerprint").Text = fingerprint;
        prompt.IsVisible = true;
        reject.Focus();
        try { return await answer.Task.WaitAsync(ct); }
        finally
        {
            prompt.IsVisible = false;
            approve.Click -= Decide;
            reject.Click -= Decide;
        }
    }
}
