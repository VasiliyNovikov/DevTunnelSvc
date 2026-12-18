using System.Threading.Channels;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.IO;
using Microsoft.DevTunnels.Ssh.Messages;
using Porta.Pty;

namespace DevTunnelSvc.Apps;

internal sealed class AppTerminal(Func<IDictionary<string, string>>? environment = null, IReadOnlyDictionary<string, string>? variables = null)
{
    private readonly Lock gate = new();
    private readonly Channel<string> signals = Channel.CreateBounded<string>(8);
    private IPtyConnection? running;
    private string? term;
    private int columns = 80, rows = 24;

    internal bool Requested => term is not null;

    internal bool Request(TerminalRequestMessage request)
    {
        var name = string.IsNullOrEmpty(request.Term) ? "xterm-256color" : request.Term;
        if (Requested || name.Length > 64 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+')) return false;
        if (!Resize(request.Columns, request.Rows)) return false;
        term = name;
        return true;
    }

    internal bool Resize(uint width, uint height)
    {
        // RFC 4254: ignore zero dimensions. Bound allocations in the underlying console host.
        if (width > 1024 || height > 1024) return false;
        lock (gate)
        {
            if (width != 0) columns = (int)width;
            if (height != 0) rows = (int)height;
            running?.Resize(columns, rows);
        }
        return true;
    }

    internal bool Signal(string? name) => name is "INT" or "TERM" or "HUP" or "KILL" && signals.Writer.TryWrite(name);

    internal PtyOptions StartOptions(HostedApp app)
    {
        var options = new PtyOptions
        {
            App = app.Executable,
            CommandLine = app.Arguments,
            VerbatimCommandLine = app.VerbatimCommandLine,
            Cwd = app.WorkingDirectory,
            UseAsyncIo = true,
            InheritEnvironment = environment is null
        };
        if (environment is not null) options.Environment = environment();
        if (variables is not null)
            foreach (var (name, value) in variables) options.Environment[name] = value;
        options.Environment["TERM"] = term!;
        lock (gate) (options.Cols, options.Rows) = (columns, rows);
        return options;
    }

    internal async Task RunAsync(HostedApp app, SshStream stream, CancellationToken ct)
    {
        app.RequireAvailable();
        var options = StartOptions(app);
        using var terminal = await PtyProvider.SpawnAsync(options, ct);
        try
        {
            lock (gate)
            {
                running = terminal;
                if (columns != options.Cols || rows != options.Rows) terminal.Resize(columns, rows);
            }
            await ForwardAsync(terminal, stream, ct);
            await ReportExitAsync(terminal, stream.Channel, ct);
        }
        finally
        {
            lock (gate) running = null;
            if (!terminal.HasExited) await terminal.KillAsync();
        }
    }

    private async Task ForwardAsync(IPtyConnection terminal, SshStream stream, CancellationToken ct)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        terminal.ProcessExited += (_, _) => exited.TrySetResult();
        if (terminal.HasExited) exited.TrySetResult();
        using var io = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var input = SendInputAsync(stream, terminal, io.Token);
        var output = terminal.ReaderStream.CopyToAsync(stream, io.Token);
        try
        {
            // SSH EOF only ends input. Drain the final screen update before returning the exit status.
            if (await Task.WhenAny(input, output) == input) await input;
            await output;
            await exited.Task.WaitAsync(ct);
        }
        finally
        {
            await io.CancelAsync();
            await Task.WhenAll(input, output).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // Serialize interrupts with keystrokes on the PTY's one input pipe, including signals queued during startup.
    private async Task SendInputAsync(Stream stream, IPtyConnection terminal, CancellationToken ct)
    {
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var buffer = new byte[16384];
        Task<int>? read = stream.ReadAsync(buffer, pending.Token).AsTask();
        var signal = signals.Reader.ReadAsync(pending.Token).AsTask();
        try
        {
            while (true)
            {
                if (read is null || await Task.WhenAny(signal, read) == signal)
                {
                    if (!await ApplySignalAsync(terminal, await signal, ct)) return;
                    signal = signals.Reader.ReadAsync(pending.Token).AsTask();
                    continue;
                }
                var count = await read;
                if (count == 0)
                {
                    read = null; // Channel requests can still arrive after SSH EOF.
                    continue;
                }
                await terminal.WriterStream.WriteAsync(buffer.AsMemory(0, count), ct);
                read = stream.ReadAsync(buffer, pending.Token).AsTask();
            }
        }
        finally
        {
            await pending.CancelAsync();
            await Task.WhenAll(read ?? Task.CompletedTask, signal).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task<bool> ApplySignalAsync(IPtyConnection terminal, string name, CancellationToken ct)
    {
        if (name == "INT")
        {
            await terminal.WriterStream.WriteAsync("\u0003"u8.ToArray(), ct);
            return true;
        }
        // Only the PTY owner can safely terminate its job/group without racing process ID reuse.
        await terminal.KillAsync(grace: name == "KILL" ? TimeSpan.Zero : null);
        return false;
    }

    private static Task ReportExitAsync(IPtyConnection terminal, SshChannel channel, CancellationToken ct)
    {
        if (terminal.ExitSignal == 0) return channel.CloseAsync((uint)terminal.ExitCode, ct);
        // Linux x64 and arm64 signal numbers with names defined by RFC 4254 section 6.10.
        string?[] names = [null, "HUP", "INT", "QUIT", "ILL", null, "ABRT", null, "FPE", "KILL", "USR1", "SEGV", "USR2", "PIPE", "ALRM", "TERM"];
        return names.ElementAtOrDefault(terminal.ExitSignal) is { } name
            ? channel.CloseAsync(name, null, ct) : channel.CloseAsync((uint)(128 + terminal.ExitSignal), ct);
    }
}

internal sealed class WindowChange : ChannelRequestMessage
{
    internal uint Columns { get; private set; }
    internal uint Rows { get; private set; }

    protected override void OnRead(ref SshDataReader reader)
    {
        base.OnRead(ref reader);
        Columns = reader.ReadUInt32();
        Rows = reader.ReadUInt32();
        _ = reader.ReadUInt32(); // Pixel dimensions are optional hints.
        _ = reader.ReadUInt32();
    }
}
