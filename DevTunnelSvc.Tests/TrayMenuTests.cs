using System.Diagnostics;
using System.Text.Json;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Protocol;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;
using DevTunnelSvc.Updates;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class TrayMenuTests
{
    private readonly List<TrayDialogContent> dialogs = [];
    internal static readonly TrayQueries NoQueries = new(() => false, new ReleaseDiscovery(_ => throw new AssertFailedException("Unexpected release check.")),
        _ => throw new AssertFailedException("Unexpected tunnel list."));

    private static TrayMenu Menu(string pipe, Action exit, Action<TrayDialogContent> show, Action<string> log, TrayQueries? queries = null,
        Func<LocalStatus, TrayChange, TrayStatusTarget>? open = null, Func<string, Process>? launch = null, Action? notify = null) =>
        new(pipe, Control.SendAsync, exit, queries ?? NoQueries, launch ?? (_ => throw new AssertFailedException("Unexpected updater.")),
            open ?? ((_, _) => throw new AssertFailedException("Unexpected Manage window.")), show, notify ?? UnexpectedToast, log);

    private static void UnexpectedToast() => Assert.Fail("Unexpected up-to-date toast.");

    [TestMethod]
    public async Task SeparateDesktopReadsServiceOwnedStateWithoutBlockingTheControlPipe()
    {
        var pendingList = new TaskCompletionSource<TunnelListing>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new TrayQueries(() => true, new ReleaseDiscovery(_ => Task.FromResult<ReleaseInfo?>(new("v2.0.0", []))),
            ct => { entered.SetResult(); return pendingList.Task.WaitAsync(ct); });
        await WithDesktopAsync(model, async (pipe, serving) =>
        {
            var client = new DesktopQueries(pipe.Name);
            await client.RefreshAsync(pipe.Token);
            Assert.IsTrue(client.Queries.AutoUpdateEnabled());
            Assert.AreEqual(Environment.ProcessId, client.ServicePid);
            Assert.AreEqual("v2.0.0", await client.CheckAsync(pipe.Token));
            // A double-click can open Manage before the notification menu ever requests service status.
            var listing = new DesktopQueries(pipe.Name).Queries.ListTunnels(pipe.Token);
            await entered.Task.WaitAsync(pipe.Token);
            Assert.AreEqual("status", await pipe.SendAsync(new("status")));
            var counts = new Dictionary<int, long> { [443] = 202_630_000, [8080] = 0 };
            pendingList.SetResult(new([new("lab/web", 1, 0, null, [443, 8080], 202_634_130, counts)], "Another relay is offline.")
            { Accounts = { ["lab"] = "test-user" } });
            var report = await listing;
            Assert.AreEqual("test-user", report.Accounts["lab"]);
            var tunnel = report.Tunnels.Single();
            Assert.IsTrue(tunnel.TunnelPorts.SequenceEqual([443, 8080]));
            Assert.AreEqual(202_634_130, tunnel.Bytes);
            Assert.AreEqual(202_630_000, tunnel.PortTraffic![443]);
            Assert.AreEqual(0, tunnel.PortTraffic[8080]);
            Assert.AreEqual("Another relay is offline.", report.Error);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Control.SendAsync(new("shutdown"), pipe.Name + "-desktop", pipe.Token));
            Assert.IsFalse(serving.IsCompleted);
            await pipe.SendAsync(new("shutdown"));
            await serving.WaitAsync(pipe.Token);
        });
    }

    private static Task ClickManage(TrayMenu menu, CancellationToken ct) => menu.SelectAsync(TrayMenu.Command.Manage, ct);

    [TestMethod]
    public async Task DesktopCatalogCarriesAllRegisteredRelaysAndPortCounters()
    {
        var ports = Enumerable.Range(65536 - RelayApi.PortLimit, RelayApi.PortLimit).ToArray();
        var traffic = ports.ToDictionary(port => port, port => long.MaxValue / ports.Length - port);
        var tunnels = (from server in Enumerable.Range(1, 32)
                       from name in Enumerable.Range(1, 64)
                       select new TunnelSummary(FormattableString.Invariant($"{server:D32}/{name:D32}"),
                           1, 0, null, ports, traffic.Values.Sum(), traffic)).ToArray();
        var listing = new TunnelListing(tunnels);
        var model = NoQueries with { ListTunnels = _ => Task.FromResult(listing) };
        await WithDesktopAsync(model, async (pipe, _) =>
        {
            var report = await new DesktopQueries(pipe.Name).Queries.ListTunnels(pipe.Token);
            Assert.HasCount(tunnels.Length, report.Tunnels);
            var last = report.Tunnels[^1];
            Assert.AreEqual(tunnels[^1].Tunnel, last.Tunnel);
            Assert.AreEqual(traffic[65535], last.PortTraffic![65535]);
            CollectionAssert.AreEqual(ports, last.TunnelPorts.ToArray());

            // v0.1.50 asks for the smaller catalog and still has a 32 KiB reader.
            listing = new(tunnels[..64]);
            using var request = ReleasedContract.ControlFrame("""
                {"Command":"tray-catalog","Tunnel":null,"TunnelPort":0,"LocalPort":0,"SignIn":null,"Version":3,"ServicePid":null}
                """);
            using var client = new ControlPipe(pipe.Name + "-desktop").Open();
            await client.ConnectAsync(pipe.Token);
            await request.CopyToAsync(client, pipe.Token);
            var previous = JsonElement.Parse(await Control.ReadReplyAsync(client, pipe.Token)).GetProperty("Tunnels");
            Assert.AreEqual(64, previous.GetArrayLength());
            Assert.IsFalse(previous[0].TryGetProperty("PortTraffic", out JsonElement _));
            Assert.AreEqual(32, previous[0].GetProperty("TunnelPorts").GetArrayLength());
        });
    }

    [TestMethod]
    public async Task DesktopWithoutCatalogCapabilityUsesTheLegacyArray()
    {
        var catalog = new TunnelListing([new("relay/lab/cloud", 1, 0, null, [443])]);
        var model = NoQueries with { ListTunnels = _ => Task.FromResult(catalog) };
        await WithDesktopAsync(model, async (pipe, _) =>
        {
            // Advertise a released status payload without SupportsCatalog, and forward
            // only the old array request to the current service.
            using var legacy = new TestPipe(10);
            Task<string> Dispatch(Request request, CancellationToken ct) => request.Command switch
            {
                "tray-state" => Task.FromResult("""{"ServicePid":1,"Automatic":false,"AvailableTag":null}"""),
                "tray-list" => Control.SendAsync(request, pipe.Name + "-desktop", ct),
                _ => throw new AssertFailedException("Requested an unsupported desktop capability.")
            };
            var server = ControlServer.RunAsync(legacy.Name + "-desktop", Dispatch, TextWriter.Null, _ => { }, legacy.Token);
            var oldWire = new DesktopQueries(legacy.Name).Queries;
            try
            {
                Assert.AreEqual("relay/lab/cloud", (await oldWire.ListTunnels(pipe.Token)).Tunnels.Single().Tunnel);
                catalog = catalog with { Error = "Relay offline." };
                Assert.Contains("Relay offline", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => oldWire.ListTunnels(pipe.Token))).Message);
            }
            finally { await legacy.StopAsync(server); }
        });
    }

    private static async Task WithDesktopAsync(TrayQueries model, Func<TestPipe, Task, Task> exercise)
    {
        using var pipe = new TestPipe(10);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(pipe.Token);
        var controls = ControlServer.RunAsync(pipe.Name, (r, _) => Task.FromResult(r.Command), TextWriter.Null, _ => { }, lifetime.Token);
        var serving = DesktopQueries.ServeAsync(pipe.Name, model, controls, TextWriter.Null, _ => { }, lifetime);
        try { await exercise(pipe, serving); }
        finally { await lifetime.CancelAsync(); await serving; }
    }

    [TestMethod]
    public async Task ManageShowsTheCatalogAndErrorsForRegisteredRelays()
    {
        using var pipe = new TestPipe(5);
        using var server = pipe.Listen();
        var tunnel = new TunnelSummary("lab/sample", 1, 0, null, [8080]);
        var reader = new TrayStatusReader(pipe.Name, _ => Task.FromResult(new TunnelListing([tunnel], "Other relay offline.")), _ => { });
        var result = new TaskCompletionSource<(TunnelSummary, string?)>();
        var open = reader.ShowAsync(_ => new(list => result.SetResult((list.Tunnels.Single(), list.Error)), CancellationToken.None), pipe.Token);
        Assert.AreEqual(LocalStatus.Command, (await pipe.ReadRequestAsync(server)).Command);
        var report = new LocalStatus(false, [], HasRelays: true);
        await Control.WriteAsync(server, new Reply(true, JsonSerializer.Serialize(report, StatusJson.Default.LocalStatus)), ControlJson.Default.Reply, pipe.Token);
        await open;
        Assert.AreEqual((tunnel, "Other relay offline."), await result.Task.WaitAsync(pipe.Token));
    }

    private TrayMenu ManageMenu(TestPipe pipe, Func<CancellationToken, Task<IReadOnlyList<TunnelSummary>>> list,
        Func<LocalStatus, TrayChange, TrayStatusTarget> open) =>
        Menu(pipe.Name, () => Assert.Fail("Unexpected tray exit."), dialogs.Add, _ => { }, NoQueries with { ListTunnels = async ct => new(await list(ct)) }, open);

    [TestMethod]
    [DataRow("""{"SignedIn":true,"Mappings":[],"Servers":[null]}""")]
    [DataRow("""{"SignedIn":true,"Mappings":[null],"Servers":[]}""")]
    public void IncompleteRowsAreRejectedBeforeOpeningManage(string payload) =>
        Assert.ThrowsExactly<InvalidDataException>(() => LocalStatus.Parse(payload));

    [TestMethod]
    public async Task StatusProbeDiscardsLargeOutputAndReturnsTheInstalledClisExitCode()
    {
        var probe = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", "[Console]::Write('x' * 262144); exit 7"])
            : new ProcessStartInfo("/bin/sh", ["-c", "head -c 262144 /dev/zero; exit 7"]);
        using var sink = File.OpenNullHandle();
        probe.StandardOutputHandle = sink;
        probe.CreateNoWindow = true;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.AreEqual(7, await ServiceLifetime.ExitCodeAsync(probe, limit.Token));
    }

    [TestMethod]
    public async Task MenuDispatchesAboutAndExit()
    {
        List<string> events = [];
        var exits = 0;
        using var menu = Menu("unused", () => exits++, dialogs.Add, events.Add);
        await menu.SelectAsync(TrayMenu.Command.About, CancellationToken.None);
        var about = dialogs.Single();
        Assert.AreEqual("About DevTunnelSvc", about.Title);
        Assert.Contains(CliApplication.Version, about.Text);
        Assert.Contains("WebSocket relay", about.Text);
        Assert.IsFalse(about.Scrollable);
        await menu.SelectAsync(TrayMenu.Command.Exit, CancellationToken.None);
        Assert.AreEqual(1, exits);
        Assert.AreEqual("Tray menu: About.,Tray menu: Exit.", string.Join(',', events));
    }

    [TestMethod]
    public async Task PendingMenuRefreshIsSharedAndAFailureCanBeRetriedWithoutOpeningADialog()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var queries = NoQueries with { Refresh = _ => ++reads == 1 ? first.Task : Task.CompletedTask };
        List<string> events = [];
        using var menu = Menu("unused", () => Assert.Fail(), dialogs.Add, events.Add, queries);
        var pending = menu.RefreshAsync(CancellationToken.None);
        Assert.AreSame(pending, menu.RefreshAsync(CancellationToken.None));
        first.SetException(new IOException("private service details"));
        Assert.IsFalse(await pending);
        Assert.IsEmpty(dialogs);
        Assert.Contains("IOException", events.Single());
        Assert.DoesNotContain("private service details", events.Single());
        Assert.IsTrue(await menu.RefreshAsync(CancellationToken.None));
        Assert.AreEqual(2, reads);
    }

    [TestMethod]
    public async Task TrayRequiresTheSameConsentAsTheCliAndOptOutNeedsNoDialog()
    {
        var state = Directory.CreateTempSubdirectory("devtunnel-tray-consent-");
        using var pipe = new TestPipe(8);
        var actions = Cli.NoBackgroundUpdates with { RequireSupported = () => { }, FindNewer = _ => Task.FromResult<ReleaseInfo?>(null) };
        var server = ServiceLifetime.RunAsync(TextWriter.Null, pipe.Name, state.FullName, new(state.FullName), actions, Cli.Credentials, HttpStub.OfflineRelay, pipe.Token);
        try
        {
            using var menu = Menu(pipe.Name, () => Assert.Fail(), _ => Assert.Fail(), _ => { });
            Task<string> Status() => pipe.SendAsync(new(AutoUpdateConsent.Status));
            foreach (var accept in new[] { false, true })
            {
                var prompted = false;
                await menu.ConfigureAutoUpdateAsync(true, (question, _) =>
                {
                    prompted = true;
                    Assert.AreEqual(AutoUpdateConsent.Question, question);
                    return Task.FromResult(accept);
                }, pipe.Token);
                Assert.IsTrue(prompted);
                Assert.AreEqual(accept ? AutoUpdateConsent.Enabled : AutoUpdateConsent.Disabled, await Status());
            }
            await menu.ConfigureAutoUpdateAsync(false, (_, _) => throw new AssertFailedException("Unexpected confirmation."), pipe.Token);
            Assert.AreEqual(AutoUpdateConsent.Disabled, await Status());
        }
        finally { await pipe.StopAsync(server); state.Delete(true); }
    }

    [TestMethod]
    public async Task ManageShowsAFreshReportOnEachSelectionAndLeavesTheServiceRunningOnFailure()
    {
        using var pipe = new TestPipe(10);
        List<LocalStatus> local = [];
        List<string> cloud = [];
        var tunnel = new TunnelSummary("lab/blue", null, 2, null, [8080]);
        var offline = false;
        using var menu = ManageMenu(pipe, _ => offline ? throw new IOException("offline") : Task.FromResult<IReadOnlyList<TunnelSummary>>([tunnel]), (report, _) =>
        {
            local.Add(report);
            return new(list => cloud.Add(list.Error ?? list.Tunnels.Single().Tunnel), CancellationToken.None);
        });
        using var server = pipe.Listen();
        var signedOut = JsonSerializer.Serialize(new LocalStatus(false, []), StatusJson.Default.LocalStatus);
        var active = new LocalMappingStatus(true, "lab/blue", 8080, 3000, "Connected");
        var signedIn = JsonSerializer.Serialize(new LocalStatus(true, [active]), StatusJson.Default.LocalStatus);
        foreach (var reply in new Reply[] { new(true, signedOut), new(false, "Cannot read status."), new(true, signedIn), new(true, signedIn) })
        {
            offline = cloud.Count != 0;
            var selection = ClickManage(menu, pipe.Token);
            Assert.AreEqual(new Request(LocalStatus.Command), await pipe.ReadRequestAsync(server));
            Assert.AreSame(selection, ClickManage(menu, pipe.Token), "A second Manage click must not send another query.");
            await Control.WriteAsync(server, reply, ControlJson.Default.Reply, pipe.Token);
            await selection.WaitAsync(pipe.Token);
            server.Disconnect();
        }
        Assert.AreEqual(new TrayDialogContent("DevTunnelSvc", "Cannot read status.", true), dialogs.Single());
        Assert.IsFalse(local[0].SignedIn);
        Assert.IsTrue(local[2].SignedIn);
        Assert.AreEqual(active, local[2].Mappings.Single());
        Assert.AreEqual("lab/blue|Could not list tunnels: offline", string.Join('|', cloud));
    }

    [TestMethod]
    public async Task ManageConnectRefreshesAfterSuccessAndAllowsRetryAfterAServiceError()
    {
        using var pipe = new TestPipe(10);
        using var server = pipe.Listen();
        TrayChange? connect = null;
        var tunnel = new TunnelSummary("lab/sample", 1, 0, null, [443]);
        using var menu = ManageMenu(pipe, _ => Task.FromResult<IReadOnlyList<TunnelSummary>>([tunnel]), (_, submit) =>
        {
            connect = submit;
            return new(list => Assert.AreSame(tunnel, list.Tunnels.Single()), CancellationToken.None);
        });
        async Task ReplyTo(Request expected, Reply reply)
        {
            Assert.AreEqual(expected, await pipe.ReadRequestAsync(server));
            await Control.WriteAsync(server, reply, ControlJson.Default.Reply, pipe.Token);
            server.Disconnect();
        }
        static Reply Report(params LocalMappingStatus[] mappings) =>
            new(true, JsonSerializer.Serialize(new LocalStatus(true, mappings), StatusJson.Default.LocalStatus));

        var status = new Request(LocalStatus.Command);
        var open = ClickManage(menu, pipe.Token);
        await ReplyTo(status, Report());
        await open;
        Assert.IsNotNull(connect);
        var request = new Request("connect", tunnel.Tunnel, 443, 5443);
        List<LocalStatus> refreshed = [];
        Task Submit(CancellationToken closed) => connect((send, _) => send(request), local => { refreshed.Add(local); return null; }, closed);
        Assert.IsFalse(await connect((_, _) => throw new AssertFailedException("Started an action after Manage closed."),
            _ => throw new AssertFailedException("Refreshed a closed view."), new CancellationToken(canceled: true)));
        var attempt = Submit(CancellationToken.None);
        Assert.IsFalse(menu.CanOpenManage);
        Assert.AreSame(attempt, Submit(CancellationToken.None));
        Assert.AreSame(attempt, ClickManage(menu, pipe.Token), "Don't start a competing status query while connecting.");
        await ReplyTo(request, new(false, "Listen port in use."));
        await attempt;
        Assert.IsEmpty(refreshed);
        Assert.AreEqual("Listen port in use.", dialogs.Single().Text);

        var retry = Submit(CancellationToken.None);
        var connected = new LocalMappingStatus(false, tunnel.Tunnel, 443, 5443, "Connected");
        await ReplyTo(request, new(true, "Forwarding."));
        await ReplyTo(status, Report(connected));
        await retry;
        Assert.AreEqual(connected, refreshed.Single().Mappings.Single());
        Assert.IsTrue(menu.CanOpenManage);

        using var closing = new CancellationTokenSource();
        var pending = Submit(closing.Token);
        Assert.AreEqual(request, await pipe.ReadRequestAsync(server));
        await closing.CancelAsync();
        await pending.WaitAsync(pipe.Token);
        Assert.HasCount(1, refreshed);
        Assert.HasCount(1, dialogs);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PublishingWhileTheCatalogLoadsDoesNotWaitForOrDisplayTheStaleList(bool staleError)
    {
        using var pipe = new TestPipe(10);
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new TaskCompletionSource<IReadOnlyList<TunnelSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource<TunnelSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new Request("host", "relay/lab/new", 8080, 3000);
        var tunnel = new TunnelSummary("lab/new", 1, 0, null, [8080]);
        var changes = new List<Request>();
        var serving = ControlServer.RunAsync(pipe.Name, (request, _) =>
        {
            if (request.Command != LocalStatus.Command) changes.Add(request);
            return Task.FromResult("""{"SignedIn":true,"Mappings":[]}""");
        }, TextWriter.Null, _ => { }, pipe.Token);
        var staleResults = 0;
        TrayChange? apply = null;
        using var menu = ManageMenu(pipe, token => loading.TrySetResult() ? stale.Task.WaitAsync(token)
            : Task.FromResult<IReadOnlyList<TunnelSummary>>([tunnel]), (_, submit) =>
        {
            apply = submit;
            return new(_ => staleResults++, pipe.Token);
        });
        try
        {
            var first = ClickManage(menu, pipe.Token);
            await loading.Task.WaitAsync(pipe.Token);
            Assert.IsFalse(menu.CanOpenManage);
            Assert.IsNotNull(apply);
            Assert.IsTrue(await apply((send, _) => send(host), local =>
            {
                Assert.IsEmpty(local.Servers, "A service without the new status fields must still be readable.");
                return new(list => published.SetResult(list.Tunnels.Single()), pipe.Token);
            }, pipe.Token));
            Assert.IsFalse(first.IsCompleted);
            Assert.AreSame(tunnel, await published.Task.WaitAsync(pipe.Token));
            Assert.AreEqual(host, changes.Single());
            if (staleError) stale.SetException(new IOException("Old catalog failed."));
            else stale.SetResult([]);
            await menu.PendingManage.WaitAsync(pipe.Token);
            Assert.AreEqual(0, staleResults);
            Assert.IsEmpty(dialogs);
        }
        finally { await pipe.StopAsync(serving); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ClosingManageOrExitingTheTrayCancelsCloudLookupWithoutUpdatingTheClosedView(bool closeWindow)
    {
        using var pipe = new TestPipe(8);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(pipe.Token);
        using var closed = new CancellationTokenSource();
        using var server = pipe.Listen();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = false;
        var queries = NoQueries with
        {
            ListTunnels = async ct =>
        {
            reading.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally { cancelled = ct.IsCancellationRequested; }
            return new([]);
        }
        };
        var opened = false;
        using var menu = Menu(pipe.Name, shutdown.Cancel, dialogs.Add, _ => { }, queries, (local, _) =>
        {
            opened = local.SignedIn;
            return new(_ => Assert.Fail("Updated a closed Manage window."), closed.Token);
        });
        var pending = ClickManage(menu, shutdown.Token);
        await pipe.ReadRequestAsync(server);
        await Control.WriteAsync(server, new Reply(true, JsonSerializer.Serialize(new LocalStatus(true, []), StatusJson.Default.LocalStatus)), ControlJson.Default.Reply, pipe.Token);
        await reading.Task.WaitAsync(pipe.Token);
        Assert.IsTrue(opened, "Local status should be visible before the cloud returns.");
        await menu.SelectAsync(TrayMenu.Command.About, shutdown.Token);
        Assert.IsFalse(pending.IsCompleted);
        if (closeWindow) await closed.CancelAsync();
        else await menu.SelectAsync(TrayMenu.Command.Exit, shutdown.Token);
        await pending.WaitAsync(pipe.Token);
        Assert.IsTrue(cancelled);
        Assert.AreEqual("About DevTunnelSvc", dialogs.Single().Title);
    }

    [TestMethod]
    public async Task UpdateChecksRetainTheDiscoveredVersionAndLaunchOnlyTheSelectedReleaseOnce()
    {
        var launches = 0;
        var check = new TaskCompletionSource<ReleaseInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var queries = NoQueries with { Releases = new ReleaseDiscovery(_ => { calls++; return check.Task; }) };
        string? launched = null;
        var toasts = 0;
        using var menu = Menu("unused", () => Assert.Fail(), dialogs.Add, _ => { }, queries, launch: version =>
        {
            launched = version;
            return ++launches == 1 ? throw new InvalidOperationException("Cannot launch updater.") : Process.GetCurrentProcess();
        }, notify: () => toasts++);
        var first = menu.SelectUpdateAsync(null, CancellationToken.None);
        Assert.AreSame(first, menu.SelectUpdateAsync(null, CancellationToken.None));
        check.SetResult(null);
        await first;
        Assert.AreEqual(1, calls);
        Assert.AreEqual(1, toasts);
        Assert.IsEmpty(dialogs);
        Assert.AreEqual(0, launches);
        Assert.IsNull(menu.AvailableTag);
        check = new();
        check.SetResult(new("v2.0.0", []));
        await menu.SelectUpdateAsync(null, CancellationToken.None);
        Assert.AreEqual(new TrayDialogContent("DevTunnelSvc", "Cannot launch updater.", true), dialogs[^1]);
        Assert.AreEqual("v2.0.0", menu.AvailableTag);
        Assert.IsFalse(menu.Updating);
        check = new();
        check.SetResult(new("v3.0.0", []));
        await menu.SelectUpdateAsync("v2.0.0", CancellationToken.None);
        Assert.Contains("Update to v3.0.0", dialogs[^1].Text);
        Assert.AreEqual(1, launches);
        await menu.SelectUpdateAsync(menu.AvailableTag, CancellationToken.None);
        await menu.SelectUpdateAsync(menu.AvailableTag, CancellationToken.None);
        Assert.IsTrue(menu.Updating);
        Assert.AreEqual("v3.0.0", launched);
        Assert.AreEqual(2, launches);
        Assert.AreEqual(1, toasts);
    }

    [TestMethod]
    public async Task OtherCommandsRemainAvailableAndExitCanCancelPendingManage()
    {
        using var pipe = new TestPipe(5);
        using var shutdown = new CancellationTokenSource();
        using var menu = Menu(pipe.Name, shutdown.Cancel, dialogs.Add, _ => { });
        using var server = pipe.Listen();
        var selection = ClickManage(menu, shutdown.Token);
        await pipe.ReadRequestAsync(server);
        await menu.SelectAsync(TrayMenu.Command.About, shutdown.Token);
        Assert.IsFalse(selection.IsCompleted);
        await menu.SelectAsync(TrayMenu.Command.Exit, shutdown.Token);
        Assert.IsTrue(shutdown.IsCancellationRequested);
        await selection.WaitAsync(pipe.Token);
        await ClickManage(menu, shutdown.Token);
        Assert.AreEqual("About DevTunnelSvc", dialogs.Single().Title);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(321)]
    public void UpdateWorkerIsTheSameExecutableWithTheOriginalServicePidAndNoConsole(int? desktopPid)
    {
        const string exe = @"C:\Apps with spaces\devtunnelsvc.exe";
        using var process = TrayMenu.StartWorker(exe, 123, "v2.0.0", info =>
        {
            Assert.AreEqual(exe, info.FileName);
            Assert.AreEqual("__tray-update,123,v2.0.0" + (desktopPid.HasValue ? ",--tray-pid,321" : ""), string.Join(',', info.ArgumentList));
            Assert.IsTrue(info.CreateNoWindow);
            Assert.IsFalse(info.UseShellExecute);
            return Process.GetCurrentProcess();
        }, desktopPid);
        Assert.AreEqual(Environment.ProcessId, process.Id);
        Assert.Contains("start the update helper", Assert.ThrowsExactly<InvalidOperationException>(() => TrayMenu.StartWorker(exe, 123, "v2.0.0", _ => null)).Message);
    }

    [TestMethod]
    public async Task OnlyCompletedUpdatesAndFailuresShowWorkerFeedback()
    {
        List<string> info = [], errors = [];
        Task Inform(string text) { info.Add(text); return Task.CompletedTask; }
        Task Fail(string text) { errors.Add(text); return Task.CompletedTask; }
        Assert.AreEqual(0, await TrayUpdate.WithFeedbackAsync(() => Task.FromResult<string?>(null), Inform, Fail));
        Assert.IsEmpty(info);
        Assert.AreEqual(0, await TrayUpdate.WithFeedbackAsync(() => Task.FromResult<string?>("Installed v2.0.0."), Inform, Fail));
        Assert.AreEqual(1, await TrayUpdate.WithFeedbackAsync(() => throw new IOException("offline"), Inform, Fail));
        Assert.AreEqual("Installed v2.0.0.", info.Single());
        Assert.AreEqual("offline", errors.Single());
    }

    [TestMethod]
    public async Task UpdateWaitsForTheStoppedProcessToExitBeforeTakingTheLease()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = TrayUpdate.WaitForExitAsync(token => { Assert.IsTrue(token.CanBeCanceled); waiting.SetResult(); return exit.Task.WaitAsync(token); });
        await waiting.Task.WaitAsync(limit.Token);
        Assert.IsFalse(stop.IsCompleted);
        exit.SetResult();
        await stop.WaitAsync(limit.Token);
    }

    [TestMethod]
    [DataRow(0, 0, "start,status")]
    [DataRow(17, 0, "start,start,status")]
    [DataRow(0, 17, "start,status,start,status")]
    public async Task StartVerifiesReadinessAfterTheInstalledHelperExits(int firstStart, int firstStatus, string expected)
    {
        const string installed = @"C:\Apps with spaces\devtunnelsvc.exe";
        List<string> commands = [];
        Task<int> Start(ProcessStartInfo info, CancellationToken ct)
        {
            Assert.AreEqual(installed, info.FileName);
            var command = string.Join(' ', info.ArgumentList);
            var first = !commands.Contains(command);
            commands.Add(command);
            Assert.IsTrue(info.CreateNoWindow);
            Assert.IsTrue(ct.CanBeCanceled);
            return Task.FromResult(first ? (command == "status" ? firstStatus : firstStart) : 0);
        }
        await UpdateHandoff.StartInstalledAsync(installed, Start);
        AssertCommands(expected, commands);
    }

    [TestMethod]
    [DataRow(true, "start", "start,start")]
    [DataRow(false, "status", "start,status,start,status")]
    public async Task FailedRestartReportsWhetherTheStarterOrTheIndependentProbeFailed(bool failStart, string failedCommand, string expected)
    {
        List<string> commands = [];
        Task<int> Run(ProcessStartInfo info, CancellationToken _)
        {
            var command = string.Join(' ', info.ArgumentList);
            commands.Add(command);
            return Task.FromResult(failStart || command == "status" ? 29 : 0);
        }
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => UpdateHandoff.StartInstalledAsync("installed", Run));
        Assert.Contains($"'{failedCommand}' command exited with code 29", failure.Message);
        AssertCommands(expected, commands);
    }

    private static void AssertCommands(string expected, List<string> commands) => CollectionAssert.AreEqual(expected.Split(','), commands);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CurrentOrDeclinedReleaseLeavesAllMappingsAlone(bool available)
    {
        var events = new List<string>();
        var release = available ? new ReleaseInfo("v2.0.0", []) : null;
        var update = NoInstall(_ => { events.Add("check"); return Task.FromResult(release); }, text =>
        {
            events.Add("confirm");
            Assert.Contains("v2.0.0", text);
            Assert.Contains("1.0.0", text);
            Assert.Contains("stop all active port mappings", text);
            Assert.Contains("Saved mappings will reconnect", text);
            return false;
        });
        var message = await update.RunAsync("1.0.0", CancellationToken.None);
        Assert.IsNull(message);
        Assert.AreEqual(available ? "check,confirm" : "check", string.Join(',', events));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task ConfirmedUpdateStopsInstallsThatReleaseAndRestartsEvenOnInstallFailure(bool badInstall, bool badRestart)
    {
        var release = new ReleaseInfo("v2.3.4", []);
        var events = new List<string>();
        var update = new TrayUpdate(_ => { events.Add("check"); return Task.FromResult<ReleaseInfo?>(release); },
            text => { Assert.Contains(release.TagName, text); events.Add("confirm"); return Task.FromResult(true); },
            _ => { events.Add("stop"); return Task.CompletedTask; }, (confirmed, ct) =>
            {
                Assert.AreSame(release, confirmed);
                Assert.IsTrue(ct.CanBeCanceled);
                events.Add("install");
                return badInstall ? throw new InvalidDataException("digest mismatch") : Task.CompletedTask;
            }, () =>
            {
                events.Add("start");
                return badRestart ? throw new IOException("start failed") : Task.CompletedTask;
            });
        if (badInstall || badRestart)
        {
            var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => update.RunAsync("1.0.0", CancellationToken.None));
            Assert.Contains(badInstall ? "digest mismatch" : "Installed v2.3.4", failure.Message);
            Assert.Contains(badRestart ? "start failed" : "service was restarted", failure.Message);
        }
        else Assert.Contains("Installed v2.3.4 and restarted", (await update.RunAsync("1.0.0", CancellationToken.None))!);
        Assert.AreEqual("check,confirm,stop,install,start", string.Join(',', events));
    }

    [TestMethod]
    public async Task CheckOrShutdownFailureNeverStartsAnInstall()
    {
        var release = new ReleaseInfo("v2.0.0", []);
        var failCheck = true;
        var update = NoInstall(_ => failCheck ? throw new HttpRequestException("offline") : Task.FromResult<ReleaseInfo?>(release),
            _ => !failCheck, _ => throw new IOException("different service"));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => update.RunAsync("1.0.0", CancellationToken.None));
        failCheck = false;
        await Assert.ThrowsExactlyAsync<IOException>(() => update.RunAsync("1.0.0", CancellationToken.None));
        using var cancel = new CancellationTokenSource();
        var cancelled = NoInstall(_ => Task.FromResult<ReleaseInfo?>(release), _ => { cancel.Cancel(); return true; });
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.RunAsync("1.0.0", cancel.Token));
    }

    private static TrayUpdate NoInstall(Func<CancellationToken, Task<ReleaseInfo?>> check, Func<string, bool> confirm, Func<CancellationToken, Task>? stop = null) =>
        new(check, text => Task.FromResult(confirm(text)), stop ?? (_ => throw new AssertFailedException("Unexpected stop.")),
            (_, _) => throw new AssertFailedException("Unexpected install."), () => throw new AssertFailedException("Unexpected restart."));
}
