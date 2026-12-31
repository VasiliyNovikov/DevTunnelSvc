#!/usr/bin/env dotnet
#:property PublishAot=false
#:include FixtureFiles.cs
#:include Repository.cs
#:include ManagedServiceSmoke.cs
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using static FixtureFiles;

if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
{
    Console.Error.WriteLine("The published update smoke test requires Windows x64 or Arm64.");
    return 2;
}
if (args.Length != 0 && !(args is ["--managed-ci"] && ManagedServiceSmoke.IsDisposableRunner()))
    throw new InvalidOperationException("--managed-ci is restricted to a disposable GitHub-hosted Windows runner.");

var rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
var fixture = Repository.Project("Windows");
var work = Directory.CreateTempSubdirectory("devtunnel-update-smoke-");
try
{
    // Embed symbols only in the replacement so the bundles differ in layout, not just version.
    var oldImage = Publish(fixture, rid, work.CreateSubdirectory("v1"), "1.0.0", "portable");
    var newImage = Publish(fixture, rid, work.CreateSubdirectory("v2"), "2.0.0", "embedded");
    var helper = new FixtureCli(newImage, work.CreateSubdirectory("helper").FullName, Path.Combine(work.FullName, "bundles"));
    helper.CheckApprovedEnvironment();
    var archive = Path.Combine(work.FullName, "payload.zip");
    using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        zip.CreateEntryFromFile(newImage, "devtunnelsvc.exe");
    if (args is ["--managed-ci"]) ManagedServiceSmoke.Run(oldImage, archive, rid);
    foreach (var scenario in Enum.GetValues<Scenario>())
        TestUpdate(work, scenario, oldImage, newImage, archive, rid);
    return 0;
}
finally { work.Delete(recursive: true); }

static string Publish(string fixture, string rid, DirectoryInfo output, string version, string debugType)
{
    var info = new ProcessStartInfo("dotnet", ["publish", fixture, "-c", "Release", "-r", rid, "-p:WindowsFixture=UpdateSmoke",
        "--self-contained", "true", $"-p:Version={version}", $"-p:DebugType={debugType}", "-o", output.FullName, "--verbosity", "quiet"])
    { WorkingDirectory = Path.GetDirectoryName(fixture)! };
    var publish = Process.Run(info);
    if (publish.ExitCode != 0) throw new InvalidOperationException($"Publishing fixture {version} failed ({publish.ExitCode}).");
    return Path.Combine(output.FullName, "devtunnelsvc.exe");
}

static void TestUpdate(DirectoryInfo work, Scenario scenario, string oldImage, string newImage, string archive, string rid)
{
    // The fixture derives its pipe name from the state directory's final component.
    var state = work.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName;
    var install = work.CreateSubdirectory(scenario.ToString());
    var exe = Path.Combine(install.FullName, "devtunnelsvc.exe");
    File.Copy(oldImage, exe);
    File.Copy(archive, Path.Combine(state, "asset.zip"));
    WriteUpdateRelease(state, archive, rid, scenario == Scenario.BadDigest);

    var bundles = Path.Combine(scenario == Scenario.Automatic ? state : work.FullName, "bundles");
    var cli = new FixtureCli(exe, state, bundles);
    var startup = Path.Combine(state, "startup");
    var previousCommand = $"\"{exe}\" obsolete --startup-args";
    File.WriteAllText(startup, previousCommand);
    try
    {
        cli.Run(["start"]);
        var before = cli.Run(["smoke-pid"]);
        var rejectStart = scenario is Scenario.StartFailure or Scenario.TrayStartFailure;
        if (rejectStart) File.WriteAllText(Path.Combine(state, "reject-start"), "");
        string reply;
        if (scenario == Scenario.Automatic)
        {
            Expect(cli.Run(["auto-update", "status"]), "disabled");
            reply = cli.EnableAfterTempCleanup();
            Expect(reply, "connections will be interrupted", "Auto-update is enabled.");
            WaitForAutomaticUpdate(state, install);
        }
        else if (scenario is Scenario.Tray or Scenario.TrayStartFailure)
        {
            // Each tray scenario first refuses one update: a release superseded before the worker checked, or one blocked by another update.
            if (scenario == Scenario.Tray) RefuseWithoutStopping(cli, before, ["__tray-update", before, "v1.5.0"]);
            else WhileAnotherUpdateRuns(state, cli, before, ["__tray-update", before, "v2.0.0"]);
            Expect(Dialogs(state, 1)[0], "copy|OK|DevTunnelSvc Update Error|",
                scenario == Scenario.Tray ? "The latest release changed" : "Another DevTunnelSvc update is already running");
            cli.Run(["__tray-update", before, "v2.0.0"], rejectStart ? 1 : 0);
            // One confirmation and one outcome dialog for the selected version.
            var dialogs = Dialogs(state, 3);
            Expect(dialogs[^2], "copy|Install|DevTunnelSvc Update|Install v2.0.0");
            reply = dialogs[^1];
            Expect(reply, rejectStart ? "copy|OK|DevTunnelSvc Update Error|" : "copy|OK|DevTunnelSvc Update|Installed v2.0.0 and restarted");
        }
        else
        {
            if (scenario == Scenario.Success)
                Expect(WhileAnotherUpdateRuns(state, cli, before, ["update", "--force"]), "Another DevTunnelSvc update is already running");
            reply = cli.Run(["update", "--force"], scenario == Scenario.Success ? 0 : 1);
        }
        var log = File.ReadAllText(Path.Combine(state, "app.log"));
        Expect(log, $"[{before}] [service] Control pipe ready.", "[update] Launching stable update worker.",
            scenario == Scenario.Automatic ? $"Requesting automatic update of service PID {before}." : $"Stopping service PID {before}.");
        if (scenario is Scenario.Success or Scenario.TrayStartFailure) Expect(log, "[update] Another update is already running.");
        if (HashFile(exe) != HashFile(scenario == Scenario.BadDigest ? oldImage : newImage))
            throw new InvalidDataException($"Wrong installed executable after {scenario}.");
        if (install.EnumerateDirectories().Any()) throw new InvalidDataException($"Update helper left behind after {scenario}.");
        var registered = File.ReadAllText(startup);
        if (scenario == Scenario.BadDigest ? registered != previousCommand : registered == previousCommand)
            throw new InvalidDataException($"Unexpected startup registration after {scenario}.");
        CheckCompletionModules(state, scenario == Scenario.BadDigest ? null : cli.Run(["completion", "powershell"]));

        if (rejectStart)
        {
            Expect(reply, "exited with code 37", "Application log:");
            Expect(log, "start exit code: 37");
        }
        else
        {
            var after = cli.Run(["smoke-pid"]);
            if (after == before) throw new InvalidOperationException("The original service was not restarted.");
            Expect(cli.Run(["status"]), "Service running; signed out.");
            Expect(log, $"[{after}] [service] Control pipe ready.", "status exit code: 0");
            if (scenario == Scenario.BadDigest) Expect(reply, "SHA-256");
            else
            {
                if (scenario == Scenario.Automatic)
                {
                    Expect(cli.Run(["auto-update", "status"]), "enabled");
                    Expect(cli.Run(["auto-update", "disable"]), "disabled");
                }
                if (scenario == Scenario.Tray)
                {
                    cli.Run(["__tray-update", after]);
                    cli.Run(["__tray-update", after, "v3.0.0"]); // The selected release disappeared before the private copy checked.
                    var toast = $"{after}|DevTunnelSvc Update|Already up to date (2.0.0).";
                    var notices = File.ReadAllLines(Path.Combine(state, "toasts"));
                    if (!notices.SequenceEqual([toast, toast])) throw new InvalidDataException($"Unexpected tray notifications: {string.Join('\n', notices)}");
                    _ = Dialogs(state, 3);
                }
                else Expect(cli.Run(["update", "--force"]), "Already up to date");
                if (cli.Run(["smoke-pid"]) != after) throw new InvalidOperationException("Restarted an up-to-date service.");
                if (scenario == Scenario.Success)
                {
                    cli.StopIfRunning();
                    Expect(cli.LaunchRegistered(registered), "Service running; signed out.");
                }
            }
        }
    }
    finally { cli.StopIfRunning(); }
    Console.WriteLine($"Published update: {scenario} passed.");
}

static void CheckCompletionModules(string state, string? expected)
{
    const string module = "DevTunnelSvc.Completion";
    foreach (var edition in new[] { "WindowsPowerShell", "PowerShell" })
    {
        var path = Path.Combine(state, "Documents", edition, "Modules", module, module + ".psm1");
        if (expected is null ? File.Exists(path) : File.ReadAllText(path).TrimEnd() != expected.TrimEnd())
            throw new InvalidDataException($"Unexpected {edition} completion module after update.");
    }
}

// A refused update must leave the original service running.
static string RefuseWithoutStopping(FixtureCli cli, string before, string[] args)
{
    var reply = cli.Run(args, 1);
    if (cli.Run(["smoke-pid"]) != before) throw new InvalidOperationException($"'{string.Join(' ', args)}' stopped the service without updating it.");
    return reply;
}

// Hold the per-user update lock as another running update would.
static string WhileAnotherUpdateRuns(string state, FixtureCli cli, string before, string[] args)
{
    using var other = new FileStream(Path.Combine(state, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    return RefuseWithoutStopping(cli, before, args);
}

static void WaitForAutomaticUpdate(string state, DirectoryInfo installation)
{
    var clock = Stopwatch.StartNew();
    var log = "";
    while (clock.Elapsed < TimeSpan.FromSeconds(60))
    {
        using (var stream = new FileStream(Path.Combine(state, "app.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream)) log = reader.ReadToEnd();
        if (log.Contains("[update] Update worker completed.", StringComparison.Ordinal) && !installation.EnumerateDirectories().Any()) return;
        Thread.Sleep(150);
    }
    throw new TimeoutException($"The isolated automatic updater did not finish:\n{log}");
}

static void Expect(string actual, params string[] fragments)
{
    foreach (var expected in fragments)
        if (!actual.Contains(expected, StringComparison.Ordinal)) throw new InvalidDataException($"Missing '{expected}' in: {actual}");
}

// The fixture records every dialog. A mismatch shows them with the log that explains which process showed each one.
static string[] Dialogs(string state, int expected)
{
    var dialogs = File.ReadAllLines(Path.Combine(state, "dialogs"));
    if (dialogs.Length != expected)
        throw new InvalidDataException($"Expected {expected} dialogs:\n{string.Join('\n', dialogs)}\nApplication log:\n{File.ReadAllText(Path.Combine(state, "app.log"))}");
    return dialogs;
}

internal enum Scenario { Success, BadDigest, StartFailure, Automatic, Tray, TrayStartFailure }

internal sealed class FixtureCli(string image, string state, string bundles)
{
    internal string EnableAfterTempCleanup()
    {
        // A long-running service can lose unused libraries to Temp cleanup before its first update.
        var extraction = Directory.GetDirectories(Path.Combine(bundles, "devtunnelsvc")).Single();
        foreach (var name in new[] { "System.IO.MemoryMappedFiles.dll", "System.Net.Http.Json.dll", "ghostty-vt.dll" })
        {
            var library = Path.Combine(extraction, name);
            if (!File.Exists(library)) throw new InvalidDataException("Expected a fully extracted Windows bundle.");
            try { File.Delete(library); }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020)) { } // In use.
            if (!File.Exists(library)) throw new InvalidDataException($"Temp cleanup removed {name} from the running service.");
        }

        // A new apphost in the same cache would silently restore the deleted file before sending the command.
        var controller = new FixtureCli(image, state, Path.Combine(state, "controller-bundles"));
        return controller.WithInput(["auto-update", "enable"], "yes");
    }

    internal void CheckApprovedEnvironment()
    {
        // A replacement can inherit the original bootstrap's minimal environment, without SystemDrive.
        var start = new ProcessStartInfo(image, ["smoke-app-environment"]);
        start.Environment.Clear();
        start.Environment["SystemRoot"] = start.Environment["windir"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["PATH"] = Environment.SystemDirectory;
        start.Environment["TEMP"] = start.Environment["TMP"] = state;
        var actual = Invoke(start, null, []);
        var expected = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!Path.IsPathFullyQualified(actual) || !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The approved terminal did not receive the system ProgramData directory.");
    }

    internal string Run(string[] args, params int[] expectedExitCodes) => WithInput(args, null, expectedExitCodes);

    internal string WithInput(string[] args, string? input, params int[] expectedExitCodes) => Invoke(new(image, args), input, expectedExitCodes);

    internal string LaunchRegistered(string command)
    {
        var prefix = $"\"{image}\" ";
        if (!command.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("Startup does not point to the installed fixture.");
        return Invoke(new(image, command[prefix.Length..]), null, []);
    }

    private string Invoke(ProcessStartInfo info, string? input, int[] expectedExitCodes)
    {
        info.CreateNoWindow = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.RedirectStandardInput = input is not null;
        info.Environment["DEVTUNNELSVC_SMOKE_STATE"] = state;
        info.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = bundles;
        using var process = Process.Start(info)!;
        if (input is not null) { process.StandardInput.WriteLine(input); process.StandardInput.Close(); }
        using var drain = new CancellationTokenSource();
        var capture = process.ReadAllTextAsync(drain.Token);
        var command = info.ArgumentList.Count == 0 ? info.Arguments : string.Join(' ', info.ArgumentList);
        try
        {
            if (!process.WaitForExit(60_000))
            {
                Terminate(process, entireTree: true);
                throw new TimeoutException($"Timed out: {command}");
            }
            if (!capture.Wait(5_000)) throw new TimeoutException($"Child held the CLI streams open: {command}");
        }
        finally { drain.Cancel(); }
        var (stdout, stderr) = capture.GetAwaiter().GetResult();
        var text = (stdout + stderr).Trim();
        if (expectedExitCodes.Length == 0 ? process.ExitCode != 0 : !expectedExitCodes.Contains(process.ExitCode))
            throw new InvalidOperationException($"{command} returned {process.ExitCode}: {text}");
        return text;
    }

    internal void StopIfRunning()
    {
        var pid = Run(["smoke-pid"], 0, 1);
        if (pid.Length == 0) return;
        using var service = Process.GetProcessById(int.Parse(pid, NumberStyles.None, CultureInfo.InvariantCulture));
        _ = service.SafeHandle;
        if (!string.Equals(service.MainModule?.FileName, image, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"PID {pid} is not the isolated service.");
        try
        {
            Run(["stop"]);
            // The shutdown reply precedes tray teardown. Allow the same grace period as UpdateHandoff.
            if (!service.WaitForExit(30_000))
                throw new TimeoutException($"Isolated service PID {pid} did not stop.\nApplication log:\n{File.ReadAllText(Path.Combine(state, "app.log"))}");
        }
        finally { Terminate(service, entireTree: false); }
    }

    private static void Terminate(Process process, bool entireTree)
    {
        if (process.HasExited) return;
        process.Kill(entireProcessTree: entireTree);
        if (!process.WaitForExit(10_000)) throw new TimeoutException($"Could not terminate fixture process {process.Id}.");
    }
}
