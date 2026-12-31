using System.Text;
using DevTunnelSvc.Service;

namespace DevTunnelSvc.Updates;

// An unattended worker has no UI. Queue only printable notices, after replacement and before the tray restarts.
internal sealed class PendingChanges(string directory, Action<string> log)
{
    private const int Limit = 16 * 1024;
    private readonly string path = Path.Combine(directory, "pending-changes.txt");

    internal void Remember(ReleaseInfo release, string previous)
    {
        if (BreakingChanges.Since(release, previous) is not { } notice) return;
        Update(current =>
        {
            if (current.Length >= Limit) return current;
            var next = current + notice + "\n";
            return next.Length >= Limit ? next + BreakingChanges.More + "\n" : next;
        });
    }

    internal void Show(Action<string> notify) => Present((text, dismiss) =>
    {
        notify(text);
        dismiss();
    });

    internal void Present(Action<string, Action> present)
    {
        if (!File.Exists(path)) return;
        Access(() =>
        {
            var shown = Read();
            if (shown.Length != 0) present(shown.TrimEnd(), () => Dismiss(shown));
        });
    }

    // An update may arrive while a dialog is open or terminal output is paused. Never hold the writer across either.
    private void Dismiss(string shown) =>
        Update(current => current.StartsWith(shown, StringComparison.Ordinal) ? current[shown.Length..] : current);

    private void Update(Func<string, string> change) => Access(() =>
    {
        using var writer = StateFile.AcquireWriter(path);
        // A damaged queue must not suppress every future notice. Never replace a file we cannot access safely.
        string current;
        try { current = Read(); }
        catch (InvalidDataException ex) { Report(ex); current = ""; }
        var next = change(current);
        if (current == next) return;
        if (next.Length == 0) File.Delete(path);
        else StateFile.WriteAtomically(path, Encoding.ASCII.GetBytes(next));
    });

    private string Read()
    {
        StateFile.RejectLink(path);
        if (!File.Exists(path)) return "";
        using var file = StateFile.OpenSnapshot(path);
        StateFile.RequirePrivateFile(file, "Update notices must have mode 0600.");
        // One last notice and the release link can cross the queue limit.
        if (file.Length > Limit + BreakingChanges.MaxLength + BreakingChanges.More.Length + 1)
            throw new InvalidDataException("Oversized update notice.");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        var text = Encoding.ASCII.GetString(bytes);
        if (text.Any(c => c != '\n' && char.IsControl(c))) throw new InvalidDataException("Invalid update notice.");
        return text;
    }

    private void Access(Action use)
    {
        try
        {
            StateFile.EnsureDirectory(directory);
            use();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { Report(ex); }
    }

    private void Report(Exception error) => log($"Update notice unavailable: {AppLog.ErrorCode(error)}");
}
