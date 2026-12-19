using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.Platform;

internal sealed class TrayDialog
{
    private readonly TaskCompletionSource<bool> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Window Window { get; } = Ui.Load<Window>("Tray/TrayDialog");

    internal TrayDialog(TrayDialogContent content, string? action = null)
    {
        Window.Title = content.Title;
        UpdateText(content.Text);
        var (width, height) = action is not null || content.Scrollable ? (600, 320) : (440, 210);
        TrayWindowHost.Prepare(Window, width, height, resizable: false);
        var accept = Window.GetControl<Button>("Accept");
        var dismiss = Window.GetControl<Button>("Dismiss");
        if (action is not null)
        {
            accept.Content = action;
            accept.IsVisible = true;
            dismiss.Content = "Cancel";
        }
        accept.Click += (_, _) => { answer.TrySetResult(true); Window.Close(); };
        dismiss.Click += (_, _) => Window.Close();
        Window.Closed += (_, _) => answer.TrySetResult(false);
        Window.Opened += (_, _) => dismiss.Focus();
        SetArtwork(Window.GetControl<Image>("Artwork"));
    }

    private void SetArtwork(Image image)
    {
        Bitmap? current = null;
        void Draw(object? sender, EventArgs e)
        {
            var previous = current;
            image.Source = current = TrayWindowHost.Artwork((int)Math.Round(image.Width * Window.RenderScaling));
            previous?.Dispose();
        }
        Window.Opened += Draw;
        Window.ScalingChanged += Draw;
        Window.Closed += (_, _) => current?.Dispose();
    }

    internal void UpdateText(string text) => Window.GetControl<SelectableTextBlock>("Body").Text = text;

    internal static async Task<bool> PromptAsync(TrayDialogContent content, string? action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dialog = new TrayDialog(content, action);
        dialog.Window.Topmost = true;
        using var cancel = ct.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (!dialog.answer.Task.IsCompleted) dialog.Window.Close();
        }));
        dialog.Window.Show();
        return await dialog.answer.Task;
    }
}
