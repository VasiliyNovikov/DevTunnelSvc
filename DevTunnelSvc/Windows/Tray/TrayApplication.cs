using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using DevTunnelSvc.Views;

namespace DevTunnelSvc.Platform;

internal static class TrayApplication
{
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
        Ui.Build().UseWin32().UseSkia().UseHarfBuzz().SetupWithoutStarting();
        Application.Current!.Resources["ContentControlThemeFontFamily"] = new FontFamily("Segoe UI Variable Text, Segoe UI");
        using var lifetime = new CancellationTokenSource();
        var dispatcher = Dispatcher.UIThread;
        Exception? failure = null;
        void Fail(object? sender, DispatcherUnhandledExceptionEventArgs e)
        {
            e.Handled = true;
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
