using System.Diagnostics;
using Microsoft.DevTunnels.Ssh;

namespace DevTunnelSvc.Apps;

internal static class SshCommand
{
    internal static async Task RunAsync(SshPrograms server, HostedApp program, SshStream stream, CommandOutput output,
        Func<IDictionary<string, string>>? environment, CancellationToken ct)
    {
        program.RequireAvailable();
        var start = StartInfo(program, environment);
        foreach (var (name, value) in server.Variables) start.Environment[name] = value;
        ct.ThrowIfCancellationRequested();
        using var io = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var command = server.Start(start);
        using var process = command.Child;
        // Process leaves redirected readers open once a caller has accessed them.
        using var outputReader = process.StandardOutput;
        using var errorReader = process.StandardError;
        var exit = EndGroupAsync(process, command.Group, io.Token);
        var input = SendInputAsync(stream, process, io.Token);
        var stdout = output.CopyAsync(outputReader.BaseStream, stderr: false, io.Token);
        var stderr = output.CopyAsync(errorReader.BaseStream, stderr: true, io.Token);
        try
        {
            await DrainAsync(exit, stdout, stderr, input, ct);
        }
        finally
        {
            await io.CancelAsync();
            try { await exit; }
            finally { await Task.WhenAll(input, stdout, stderr).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
        }
        await stream.Channel.CloseAsync((uint)process.ExitCode, ct);
    }

    private static async Task EndGroupAsync(Process leader, IDisposable group, CancellationToken ct)
    {
        // Don't wait for output EOF to terminate attached children: they can hold the pipes open after the shell exits.
        try { await leader.WaitForExitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { group.Dispose(); }
        await leader.WaitForExitAsync(CancellationToken.None);
    }

    private static ProcessStartInfo StartInfo(HostedApp program, Func<IDictionary<string, string>>? environment)
    {
        var info = new ProcessStartInfo(program.Executable)
        {
            WorkingDirectory = program.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (program.VerbatimCommandLine) info.Arguments = string.Join(' ', program.Arguments);
        else foreach (var argument in program.Arguments) info.ArgumentList.Add(argument);
        if (environment is not null)
        {
            info.Environment.Clear();
            foreach (var (name, value) in environment()) info.Environment.Add(name, value);
        }
        return info;
    }

    private static async Task SendInputAsync(Stream stream, Process process, CancellationToken ct)
    {
        // SSH EOF closes only the child's input; a filter can still produce its entire result.
        await using var input = process.StandardInput.BaseStream;
        var buffer = new byte[16384];
        int count;
        while ((count = await stream.ReadAsync(buffer, ct)) != 0)
        {
            try
            {
                await input.WriteAsync(buffer.AsMemory(0, count), ct);
                await input.FlushAsync(ct);
            }
            catch (IOException)
            {
                // A command may close stdin before exiting. Keep returning SSH window credit without losing its output.
                await stream.CopyToAsync(Stream.Null, ct);
                return;
            }
        }
    }

    private static async Task DrainAsync(Task exit, Task stdout, Task stderr, Task input, CancellationToken ct)
    {
        // Observe any failing pump immediately, but don't wait for a client EOF after the program exits.
        List<Task> pending = [exit, stdout, stderr, input];
        while (pending.Count > 1 || pending.Count == 1 && pending[0] != input)
        {
            var finished = await Task.WhenAny(pending).WaitAsync(ct);
            pending.Remove(finished);
            await finished;
        }
    }
}
