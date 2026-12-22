#!/usr/bin/env dotnet
#:property PublishAot=false
#:include Repository.cs
using System.Diagnostics;
using System.Xml.Linq;

var fixture = Directory.CreateTempSubdirectory("devtunnel-architecture-");
try
{
    const string targets = "Directory.Build.targets";
    File.Copy(Path.Combine(Repository.Source, targets), Path.Combine(fixture.FullName, targets));
    Check("Windows", "ProjectReference", @"..\Core\DevTunnelSvc.Core.csproj");
    Check("BrowserSsh", "ProjectReference", "../RelayProtocol/DevTunnelSvc.RelayProtocol.csproj");
    Check("Core", "ProjectReference", @"..\Windows\DevTunnelSvc.Windows.csproj", "DTS001");
    Check("Relay", "ProjectReference", @"..\Core\DevTunnelSvc.Core.csproj", "DTS001");
    Check("RelayProtocol", "ProjectReference", @"..\Relay\DevTunnelSvc.Relay.csproj", "DTS001");
    Check("Core", "ProjectReference", @"..\Wrong\DevTunnelSvc.RelayProtocol.csproj", "DTS001");
    Check("Windows", "PackageReference", "Microsoft.WindowsAppSDK.WinUI");
    Check("Core", "PackageReference", "Microsoft.WindowsAppSDK.WinUI", "DTS002");
    Check("Windows", "PackageReference", "Avalonia.Win32");
    Check("BrowserSsh", "PackageReference", "Avalonia.Win32", "DTS002");
    Check("BrowserSsh", "PackageReference", "DeBlasis.GhosttyVt", "DTS002");
    Check("Core", "PackageReference", "Microsoft.Web.WebView2", "DTS002");
    Check("Linux", "PackageReference", "System.Security.Cryptography.ProtectedData", "DTS002");

    void Check(string name, string item, string reference, string? error = null)
    {
        var path = Path.Combine(fixture.CreateSubdirectory(name).FullName, $"DevTunnelSvc.{name}.csproj");
        new XElement("Project",
            new XElement("ItemGroup", new XElement(item, new XAttribute("Include", reference))),
            new XElement("Target", new XAttribute("Name", "IncludeTransitiveProjectReferences"),
                new XElement("ItemGroup", new XElement("ProjectReference", new XAttribute("Include", "Transitive.csproj")))),
            new XElement("Target", new XAttribute("Name", "PrepareForBuild")),
            new XElement("Import", new XAttribute("Project", @"..\" + targets))).Save(path);
        var build = new ProcessStartInfo("dotnet", ["msbuild", path, "-nologo", "-t:IncludeTransitiveProjectReferences;PrepareForBuild"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var result = Process.RunAndCaptureText(build);
        var output = result.StandardOutput + result.StandardError;
        if (error is null ? result.ExitStatus.ExitCode != 0 : result.ExitStatus.ExitCode == 0 || !output.Contains(error, StringComparison.Ordinal))
            throw new InvalidDataException($"Unexpected result for {name} -> {reference}: {output}");
    }
}
finally { fixture.Delete(true); }
