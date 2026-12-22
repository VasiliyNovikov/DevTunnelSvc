#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
#:include DemoOptions.cs
using System.Diagnostics;
using System.Runtime.InteropServices;

if (!OperatingSystem.IsWindows() || !DemoOptions.Valid(args))
{
    Console.Error.WriteLine(DemoOptions.Usage);
    return 2;
}

var project = Repository.Project("Windows");
var rid = RuntimeInformation.RuntimeIdentifier;
var output = Path.Combine(Repository.Root, "artifacts", "avalonia-demo", rid);
var test = args is ["--test"];
var directory = Path.Combine(output, test ? "test" : "publish");
string[] buildArgs = test ? ["build"] : ["publish", "-r", rid, "--self-contained", "true"];
var build = Process.Run("dotnet", [.. buildArgs, project, "-c", "Release", test ? "-p:WindowsFixture=DemoTest" : "-p:WindowsFixture=Demo",
    "-o", directory, "--verbosity", "quiet"]);
if (build.ExitCode != 0) return build.ExitCode;
var executable = Path.Combine(directory, "devtunnelsvc.exe");
if (!test)
{
    var demoFile = Path.Combine(Directory.CreateDirectory(Path.Combine(output, "standalone")).FullName, "DevTunnelSvc-Demo.exe");
    File.Copy(executable, demoFile, overwrite: true);
    executable = demoFile;
}
Console.WriteLine("DevTunnelSvc Demo: synthetic data only. Right-click its tray icon for all actions; Exit closes only the demo.");
var automated = test || args is [.., "--capture", _];
if (!automated) return RunDemo(args);

// Activating another tray window dismisses the open flyout. Only the UI phase needs the desktop.
using var focus = new Mutex(false, "DevTunnelSvc.Tests.TrayFocus", new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = true });
try
{
    if (!focus.WaitOne(TimeSpan.FromMinutes(2))) throw new TimeoutException("Timed out waiting for another tray exercise.");
}
catch (AbandonedMutexException) { /* The previous driver exited; this thread now owns the mutex. */ }
try
{
    if (args is not ["--viewers", var origin, "--capture", var path]) return RunDemo(args);
    // A new process is essential: WebView2 can retain an InPrivate session between windows.
    var profile = Guid.NewGuid().ToString("N");
    var first = RunDemo(["--viewers", origin, "webview2", profile, "--capture", path]);
    return first == 0 ? RunDemo(["--viewers", origin, "terminal", profile, "--capture", path]) : first;
}
finally { focus.ReleaseMutex(); }

int RunDemo(string[] arguments)
{
    using var demo = Process.Start(new ProcessStartInfo(executable, arguments))!;
    if (automated && !demo.WaitForExit(args is ["--viewers", ..] ? 150_000 : 60_000))
    {
        demo.Kill(entireProcessTree: true);
        throw new TimeoutException("The isolated Avalonia demo did not finish.");
    }
    demo.WaitForExit();
    return demo.ExitCode;
}
