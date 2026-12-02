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

var project = Path.Combine(Repository.Root, "DevTunnelSvc", "DevTunnelSvc.csproj");
var rid = RuntimeInformation.RuntimeIdentifier;
var output = Path.Combine(Repository.Root, "artifacts", "winui-demo", rid);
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
using var demo = Process.Start(new ProcessStartInfo(executable, args))!;
if ((test || args is ["--capture", _]) && !demo.WaitForExit(60_000))
{
    demo.Kill(entireProcessTree: true);
    throw new TimeoutException("The isolated WinUI demo did not finish.");
}
demo.WaitForExit();
return demo.ExitCode;
