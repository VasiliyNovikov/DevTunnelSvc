using System.Runtime.ExceptionServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace DevTunnelSvc.Platform;

public sealed partial class TrayApplication : Application
{
    private Action? launched;

    public TrayApplication() => InitializeComponent();

    internal static Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.SetResult(Pump(work)); }
            catch (Exception ex) { result.SetException(ex); }
        })
        { IsBackground = true, Name = "DevTunnelSvc WinUI" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static T Pump<T>(Func<Task<T>> work)
    {
        Task<T>? running = null;
        Exception? failure = null;
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Start(init =>
        {
            var app = new TrayApplication();
            void Fail(Exception ex) { failure = ex; app.Exit(); }
            SynchronizationContext.SetSynchronizationContext(new TrayContext(DispatcherQueue.GetForCurrentThread(), Fail));
            app.UnhandledException += (_, e) => { e.Handled = true; Fail(e.Exception); };
            app.launched = async () =>
            {
                // Closing the last visible window must not terminate the tray, or a worker between prompts.
                var lifetime = new Window();
                try { running = work(); await running; }
                catch (Exception ex) { failure = ex; }
                finally { lifetime.Close(); app.Exit(); }
            };
        });
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
        return running is { IsCompletedSuccessfully: true } ? running.Result : throw new InvalidOperationException("The WinUI dispatcher exited unexpectedly.");
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args) => launched!();

    // Exceptions in posted async-void handlers must reach the service, not escape through a native dispatcher callback.
    private sealed class TrayContext(DispatcherQueue queue, Action<Exception> fail) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            if (!queue.TryEnqueue(() => { try { d(state); } catch (Exception ex) { fail(ex); } }))
                throw new InvalidOperationException("The tray dispatcher is no longer available.");
        }
    }
}
