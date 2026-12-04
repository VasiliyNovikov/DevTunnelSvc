using System.CommandLine;
using System.Text;
using DevTunnelSvc.Service;

namespace DevTunnelSvc.Platform;

internal static class CompletionScript
{
    internal static Command Command(string shell, string script)
    {
        var command = new Command(shell);
        command.SetAction(result => result.InvocationConfiguration.Output.WriteLine(script));
        return command;
    }

    internal static void Install(string directory, string name, string script)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException($"Refusing to replace a symbolic link at the shell completion path: {path}");
        var temp = Path.Combine(directory, $".devtunnelsvc-{Guid.NewGuid():N}.tmp");
        StateFile.WriteAtomically(path, Encoding.UTF8.GetBytes(script + "\n"), temp);
    }
}
