using System.Drawing;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Graphics;

namespace DevTunnelSvc.Platform;

internal sealed class TrayFlyout : IDisposable
{
    private readonly Grid anchor = new();
    private readonly Window window;
    internal MenuFlyout? Current { get; private set; }

    internal TrayFlyout()
    {
        // A notification icon has no XamlRoot. A borderless anchor lets WinUI place its
        // windowed flyout at the Shell's screen coordinates even when Manage is closed.
        window = new Window { Content = anchor };
        var presenter = OverlappedPresenter.CreateForContextMenu();
        presenter.SetBorderAndTitleBar(false, false);
        window.AppWindow.SetPresenter(presenter);
        window.AppWindow.IsShownInSwitchers = false;
        anchor.Loaded += (_, _) => ShowAtAnchor();
        window.Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated) Dismiss(); };
    }

    internal void Show(Point point, Func<MenuFlyout> create)
    {
        if (Current is not null) return;
        var menu = create();
        Current = menu;
        menu.ShouldConstrainToRootBounds = false;
        menu.MenuFlyoutPresenterStyle = (Style)Application.Current.Resources["TrayMenuPresenterStyle"];
        menu.Closed += (_, _) =>
        {
            if (Current != menu) return;
            Current = null;
            window.AppWindow.Hide();
        };
        window.AppWindow.MoveAndResize(new RectInt32(unchecked((short)point.X), unchecked((short)point.Y), 1, 1));
        window.Activate();
        H.NotifyIcon.Core.WindowUtilities.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
        if (anchor.IsLoaded) ShowAtAnchor();
    }

    private void ShowAtAnchor()
    {
        if (Current is { IsOpen: false } menu)
            menu.ShowAt(anchor, new FlyoutShowOptions { Position = new Windows.Foundation.Point(0, 0) });
    }

    internal void Dismiss() => Current?.Hide();

    public void Dispose()
    {
        var menu = Current;
        Current = null;
        menu?.Hide();
        window.Close();
    }
}
