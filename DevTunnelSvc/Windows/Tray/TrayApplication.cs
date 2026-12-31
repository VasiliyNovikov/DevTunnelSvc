using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.Platform;

internal static class TrayApplication
{
    internal static FontFamily Monospace { get; } = new("Cascadia Mono, Consolas");

    // ProcessTerminated reports the failure on the tab. Avalonia can still dispatch
    // a pending bounds update or cleanup against the already closed WebView2.
    private static bool ClosedWebView(Exception error) =>
        error is COMException { HResult: unchecked((int)0x8007139F) } &&
        error.TargetSite?.Module.Assembly == typeof(NativeWebView).Assembly;

    internal static Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.SetResult(Pump(work)); }
            catch (Exception ex) { result.SetException(ex); }
        })
        { IsBackground = true, Name = "DevTunnelSvc Avalonia" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static T Pump<T>(Func<Task<T>> work)
    {
        using var extraction = WindowsBundle.ProtectExtraction();
        Ui.Build().UseWin32().UseSkia().UseHarfBuzz().SetupWithoutStarting();
        Application.Current!.Resources["ContentControlThemeFontFamily"] = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Application.Current.Resources["MonospaceFontFamily"] = Monospace;
        using var lifetime = new CancellationTokenSource();
        var dispatcher = Dispatcher.UIThread;
        Exception? failure = null;
        void Fail(object? sender, DispatcherUnhandledExceptionEventArgs e)
        {
            e.Handled = true;
            if (ClosedWebView(e.Exception)) return;
            failure = e.Exception;
            lifetime.Cancel();
        }
        // The tray and update worker outlive their last visible window.
        dispatcher.UnhandledException += Fail;
        var running = dispatcher.InvokeAsync(work);
        try
        {
            _ = running.ContinueWith(_ => lifetime.Cancel(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            dispatcher.MainLoop(lifetime.Token);
        }
        finally { dispatcher.UnhandledException -= Fail; }
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        return running.GetAwaiter().GetResult();
    }
}
