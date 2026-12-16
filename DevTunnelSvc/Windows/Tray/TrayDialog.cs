using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace DevTunnelSvc.Platform;

public sealed partial class TrayDialog : Window
{
    private readonly TaskCompletionSource<bool> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TrayDialog(TrayDialogContent content, string? action = null)
    {
        InitializeComponent();
        Title = content.Title;
        Body.Text = content.Text;
        var (width, height) = action is not null || content.Scrollable ? (600, 320) : (440, 210);
        TrayWindowHost.Prepare(this, width, height, resizable: false);
        if (action is not null)
        {
            Accept.Content = action;
            Accept.Visibility = Visibility.Visible;
            Dismiss.Content = "Cancel";
        }
        Accept.Click += (_, _) => { answer.TrySetResult(true); Close(); };
        Dismiss.Click += (_, _) => Close();
        Closed += (_, _) => answer.TrySetResult(false);
        var root = (FrameworkElement)Content;
        root.KeyboardAccelerators.Add(Escape());
        root.Loaded += (_, _) =>
        {
            Dismiss.Focus(FocusState.Programmatic);
            TrayWindowHost.SetArtwork(Artwork);
            var xaml = root.XamlRoot;
            xaml.Changed += OnRootChanged;
            Closed += (_, _) => xaml.Changed -= OnRootChanged;
        };
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => TrayWindowHost.SetArtwork(Artwork);

    private KeyboardAccelerator Escape()
    {
        var escape = new KeyboardAccelerator { Key = VirtualKey.Escape };
        escape.Invoked += (_, e) => { e.Handled = true; Close(); };
        return escape;
    }

    internal void UpdateText(string text) => Body.Text = text;

    internal static async Task<bool> PromptAsync(TrayDialogContent content, string? action, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dialog = new TrayDialog(content, action);
        ((OverlappedPresenter)dialog.AppWindow.Presenter).IsAlwaysOnTop = true;
        var queue = dialog.DispatcherQueue;
        using var cancel = ct.Register(() => queue.TryEnqueue(() => { if (!dialog.answer.Task.IsCompleted) dialog.Close(); }));
        dialog.Activate();
        return await dialog.answer.Task;
    }
}
