using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;

// Only the disposable hosted VM creates an account or service. The random password
// is for the test client process token, never supplied to the product installer.
[SupportedOSPlatform("windows")]
internal sealed class ManagedServiceSmoke
{
    private readonly string user = "dts" + Guid.NewGuid().ToString("N")[..12];
    private readonly string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) + "a!";
    private readonly string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "dts-test-" + Guid.NewGuid().ToString("N"));
    private string Feed => Path.Combine(root, "feed");
    private string sid = "", client = "";
    private string Service => "DevTunnelSvc-" + sid;
    private string ServiceKey => @"SYSTEM\CurrentControlSet\Services\" + Service;
    private string ServiceImage => Path.Combine((string)Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + ServiceKey, "DevTunnelSvcHome", null)!, "app", "devtunnelsvc.exe");

    internal static bool IsDisposableRunner() => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted";

    internal static void Run(string oldImage, string archive, string rid)
    {
        if (!IsDisposableRunner()) throw new InvalidOperationException("Managed service smoke test requires the hosted runner.");
        new ManagedServiceSmoke().Test(oldImage, archive, rid);
    }

    private void Test(string oldImage, string archive, string rid)
    {
        Directory.CreateDirectory(Feed);
        File.Copy(archive, Path.Combine(Feed, "asset.zip"));
        var oldZip = Path.Combine(root, "initial.zip");
        using (var zip = ZipFile.Open(oldZip, ZipArchiveMode.Create)) zip.CreateEntryFromFile(oldImage, "devtunnelsvc.exe");
        var create = Shell("""
            $p=ConvertTo-SecureString $env:DTS_PASSWORD -AsPlainText -Force
            $u=New-LocalUser -Name $env:DTS_USER -Password $p
            $group=Get-LocalGroup -SID 'S-1-5-32-545'
            if (!(Get-LocalGroupMember $group | Where-Object { $_.SID -eq $u.SID })) { Add-LocalGroupMember $group -Member $u }
            $u.SID.Value
            """);
        create.Environment["DTS_PASSWORD"] = password;
        sid = Execute(create);
        try
        {
            foreach (var automatic in new[] { false, true })
            {
                var dir = Path.Combine(root, automatic ? "auto" : "manual");
                Directory.CreateDirectory(dir);
                client = Path.Combine(dir, "devtunnelsvc.exe");
                File.Copy(oldImage, client);
                Execute(new ProcessStartInfo("icacls.exe", [dir, "/grant", $"*{sid}:(OI)(CI)M"]));
                Install(oldZip);
                try { Exercise(automatic, archive, rid); }
                catch { ShowServiceDiagnostic(); throw; }
                finally
                {
                    Execute(Shell("& $env:DTS_INSTALLER -OwnerSid $env:DTS_OWNER -UserExecutable $env:DTS_CLIENT -Remove"));
                    Require(User(["service", "status"]), "mode: disabled");
                }
            }
        }
        finally { Execute(Shell("Remove-LocalUser -Name $env:DTS_USER")); }
    }

    private void Install(string oldZip)
    {
        var p = Shell("& $env:DTS_INSTALLER -OwnerSid $env:DTS_OWNER -UserExecutable $env:DTS_CLIENT -PackagePath $env:DTS_ZIP -Sha256 $env:DTS_HASH");
        p.Environment["DTS_ZIP"] = oldZip;
        p.Environment["DTS_HASH"] = FixtureFiles.HashFile(oldZip);
        Execute(p);
    }

    private void Exercise(bool automatic, string archive, string rid)
    {
        using (var key = Registry.LocalMachine.OpenSubKey(ServiceKey, writable: true)!)
        {
            if (!string.Equals(key.GetValue("ObjectName") as string, @"NT SERVICE\" + Service, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SCM did not register a virtual account.");
            var environment = (string[])key.GetValue("Environment")!;
            key.SetValue("Environment", (string[])[.. environment, "DEVTUNNELSVC_MANAGED_FIXTURE=" + Feed], RegistryValueKind.MultiString);
        }
        Execute(new ProcessStartInfo("icacls.exe", [Feed, "/grant", $@"NT SERVICE\{Service}:(OI)(CI)RX", $"*{sid}:(OI)(CI)RX"]));
        FixtureFiles.WriteUpdateRelease(Feed, archive, rid, bad: !automatic);
        Require(User(["service", "status"]), "Windows Service: Stopped");
        Require(User(["start"]), "signed out");
        Require(User(["service", "status"]), "Windows Service: Running");
        Require(User(["smoke-login"]), "Signed in");
        CheckIsolation();
        var before = User(["smoke-pid"]);
        Require(User(["update", "--check"]), "v2.0.0");
        if (User(["smoke-pid"]) != before) throw new InvalidDataException("A read-only check restarted SCM.");
        if (automatic)
        {
            Require(User(["auto-update", "enable"], input: "yes"), "enabled");
            WaitUntil(() => FileVersionInfo.GetVersionInfo(ServiceImage).ProductVersion == "2.0.0" && Running(), "unattended service replacement");
            if (FileVersionInfo.GetVersionInfo(client).ProductVersion != "1.0.0") throw new InvalidDataException("Service wrote the owner's client.");
        }
        else
        {
            Require(User(["update", "--force"], success: false), "SHA-256");
            Require(User(["status"]), "signed in");
            if (User(["smoke-pid"]) == before) throw new InvalidDataException("The failed install did not restart the old service.");
            User(["stop"]);
            FixtureFiles.WriteUpdateRelease(Feed, archive, rid, bad: false);
            Require(User(["update", "--check"]), "v2.0.0");
            if (Running()) throw new InvalidDataException("A read-only check started a stopped service.");
            Require(User(["update", "--force"]), "v2.0.0");
        }
        Require(User(["status"]), "signed in");
        if (FileVersionInfo.GetVersionInfo(client).ProductVersion != "2.0.0" || User(["smoke-pid"]) == before)
            throw new InvalidDataException("Wrong client version or service instance after update.");
        CheckIsolation();
        Console.WriteLine($"Real Windows virtual service: {(automatic ? "unattended update and client catch-up" : "failed install, stopped-service update and restart")} passed.");
    }

    private bool Running() => Execute(Shell("(Get-Service -Name $env:DTS_SERVICE).Status.ToString()")) == "Running";

    private void CheckIsolation()
    {
        var auth = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ServiceImage))!, "data", "auth");
        var grant = Directory.GetFiles(auth, "relay-*-github.dpapi").Single();
        User(["smoke-isolation", Path.GetFileName(grant)]);
    }

    private void ShowServiceDiagnostic()
    {
        Console.Error.WriteLine(Execute(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), ["queryex", Service])));
        var log = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ServiceImage))!, "data", "app.log");
        if (File.Exists(log)) Console.Error.WriteLine(string.Join('\n', File.ReadLines(log).TakeLast(20)));
    }

    private string User(string[] args, bool success = true, string? input = null)
    {
        var dir = Path.GetDirectoryName(client)!;
        var p = new ProcessStartInfo(client, args) { UserName = user, Domain = ".", PasswordInClearText = password, LoadUserProfile = true, WorkingDirectory = dir };
        p.Environment.Clear();
        p.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        p.Environment["TEMP"] = p.Environment["TMP"] = dir;
        p.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(dir, "bundles");
        p.Environment["DEVTUNNELSVC_MANAGED_FIXTURE"] = Feed;
        return Execute(p, success, input);
    }

    private ProcessStartInfo Shell(string command)
    {
        var psHome = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0");
        var p = new ProcessStartInfo(Path.Combine(psHome, "powershell.exe"),
            ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference='Stop'; " + command]);
        p.Environment["PSModulePath"] = Path.Combine(psHome, "Modules");
        p.Environment["DTS_USER"] = user;
        p.Environment["DTS_OWNER"] = sid;
        p.Environment["DTS_SERVICE"] = Service;
        p.Environment["DTS_CLIENT"] = client;
        p.Environment["DTS_INSTALLER"] = Path.Combine(Repository.Root, "DevTunnelSvc", "Windows", "ServiceRegistration.ps1");
        return p;
    }

    private static string Execute(ProcessStartInfo info, bool success = true, string? input = null)
    {
        info.UseShellExecute = false;
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.RedirectStandardInput = input is not null;
        using var child = Process.Start(info)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var error = child.StandardError.ReadToEndAsync();
        if (input is not null) { child.StandardInput.WriteLine(input); child.StandardInput.Close(); }
        if (!child.WaitForExit(180000)) throw new TimeoutException("Timed out waiting for " + Path.GetFileName(info.FileName));
        var text = (output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult()).Trim();
        if ((child.ExitCode == 0) != success) throw new InvalidOperationException($"Fixture exited {child.ExitCode}: {text}");
        return text;
    }

    private static void WaitUntil(Func<bool> ready, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException("Timed out waiting for " + what);
            Thread.Sleep(500);
        }
    }

    private static void Require(string result, string expected)
    {
        if (!result.Contains(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"Missing '{expected}' in {result}.");
    }
}
