using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;
using DevTunnelSvc.Updates;
using Microsoft.Extensions.Time.Testing;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class AutoUpdateTests : IDisposable
{
    private readonly DirectoryInfo state = Directory.CreateTempSubdirectory("devtunnel-auto-update-");
    private readonly CancellationTokenSource limit = new(TimeSpan.FromSeconds(8));
    private readonly ConcurrentQueue<string> events = new();
    private static readonly ReleaseInfo NewRelease = new("v2.0.0", []);

    public void Dispose() { limit.Dispose(); state.Delete(true); }

    private AutoUpdates Create(AutoUpdateActions actions) => new(state.FullName, actions, events.Enqueue, limit.Token);

    private Task<string> Send(AutoUpdates updates, string command) => updates.DispatchAsync(new(command),
        (_, _) => throw new AssertFailedException("Unexpected tunnel command."), limit.Token);

    private sealed class PollClock : FakeTimeProvider
    {
        private readonly Channel<TimeSpan> delays = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // A completed poll doesn't imply that the next delay is armed yet.
            var timer = base.CreateTimer(callback, state, dueTime, period);
            delays.Writer.TryWrite(dueTime);
            return timer;
        }

        internal ValueTask<TimeSpan> NextDelayAsync(CancellationToken ct) => delays.Reader.ReadAsync(ct);
    }

    [TestMethod]
    public async Task OnlyValidTicketsForTheSelectedInstanceLaunchMaintenance()
    {
        List<Guid> launched = [];
        await using var updates = Create(Cli.NoBackgroundUpdates with { PrepareMaintenance = launched.Add });
        var id = Guid.NewGuid();
        var request = new Request("prepare-maintenance", id.ToString("N"), ServicePid: Environment.ProcessId);
        Task<string> Dispatch(Request r) => updates.DispatchAsync(r, (_, _) => throw new AssertFailedException(), limit.Token);
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => Dispatch(request with { Tunnel = "arbitrary arguments" }));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Dispatch(request with { ServicePid = -1 }));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => Dispatch(request with { Version = 0 }));
        Assert.AreEqual(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), await Dispatch(request));
        Assert.AreEqual(id, launched.Single());
    }

    [TestMethod]
    public async Task OverlappingChecksCannotRepublishAnOlderReleaseAndFailedChecksDoNotEraseAKnownUpdate()
    {
        var first = new TaskCompletionSource<ReleaseInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = first.Task;
        var releases = new ReleaseDiscovery(_ => next);
        var older = releases.CheckAsync(limit.Token);
        next = Task.FromResult<ReleaseInfo?>(NewRelease);
        Assert.AreEqual(NewRelease.TagName, await releases.CheckAsync(limit.Token));
        first.SetResult(null);
        Assert.AreEqual(NewRelease.TagName, await older);
        next = Task.FromException<ReleaseInfo?>(new HttpRequestException("offline"));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => releases.CheckAsync(limit.Token));
        Assert.AreEqual(NewRelease.TagName, releases.AvailableTag);
        next = Task.FromResult<ReleaseInfo?>(null);
        Assert.IsNull(await releases.CheckAsync(limit.Token));
        Assert.IsNull(releases.AvailableTag);
    }

    [TestMethod]
    public async Task OptInChecksImmediatelyAndEveryFiveMinutesAcrossCurrentOfflineAndNewReleases()
    {
        var clock = new PollClock();
        var launches = new List<int>();
        var polls = 0;
        var actions = new AutoUpdateActions(() => { }, _ => ++polls switch
        {
            1 => Task.FromResult<ReleaseInfo?>(null),
            2 => throw new HttpRequestException("private HTTP details"),
            _ => Task.FromResult<ReleaseInfo?>(NewRelease)
        }, (pid, _) => { launches.Add(pid); return Task.CompletedTask; }, clock);
        await using var updates = Create(actions);
        Assert.AreEqual(AutoUpdateConsent.Disabled, await Send(updates, AutoUpdateConsent.Status));
        Assert.AreEqual(0, polls);
        Assert.AreEqual(AutoUpdateConsent.Enabled, await Send(updates, AutoUpdateConsent.Enable));
        for (var expected = 1; expected <= 3; expected++)
        {
            var delay = await clock.NextDelayAsync(limit.Token);
            Assert.AreEqual(TimeSpan.FromMinutes(5), delay);
            Assert.AreEqual(expected, polls);
            if (expected < 3) clock.Advance(delay);
        }
        Assert.AreEqual(NewRelease.TagName, updates.Releases.AvailableTag);
        Assert.AreEqual(AutoUpdateConsent.Enabled, await Send(updates, AutoUpdateConsent.Enable));
        Assert.AreEqual(AutoUpdateConsent.Disabled, await Send(updates, AutoUpdateConsent.Disable));
        Assert.AreEqual(3, polls);
        CollectionAssert.AreEqual(new[] { Environment.ProcessId }, launches);
        var log = string.Join('\n', events);
        Assert.Contains("HttpRequestException", log);
        Assert.DoesNotContain("private HTTP details", log);
        await using var restarted = Create(Cli.NoBackgroundUpdates);
        Assert.AreEqual(AutoUpdateConsent.Disabled, await Send(restarted, AutoUpdateConsent.Status));
    }

    [TestMethod]
    public async Task OptInSurvivesRestartButAnAttemptedInstallDoesNotCauseARestartLoop()
    {
        var clock = new PollClock();
        var polls = 0;
        var actions = Cli.NoBackgroundUpdates with
        {
            Clock = clock,
            RequireSupported = () => { },
            FindNewer = _ => { polls++; return Task.FromResult<ReleaseInfo?>(null); }
        };
        await using (var original = Create(actions))
        {
            await Send(original, AutoUpdateConsent.Enable);
            await clock.NextDelayAsync(limit.Token);
            Assert.AreEqual(1, polls);
        }
        await using (var restored = Create(actions))
        {
            Assert.AreEqual(AutoUpdateConsent.Enabled, await Send(restored, AutoUpdateConsent.Status));
            await clock.NextDelayAsync(limit.Token);
            Assert.AreEqual(2, polls);
            var request = new Request(AutoUpdates.Shutdown, ServicePid: Environment.ProcessId);
            Assert.AreEqual("stopping", await restored.DispatchAsync(request, (forwarded, _) =>
            {
                Assert.AreEqual(request with { Command = "shutdown-for-update" }, forwarded);
                return Task.FromResult("stopping");
            }, limit.Token));
        }
        clock.Advance(TimeSpan.FromMinutes(2));
        await using var afterAttempt = Create(actions);
        var remaining = await clock.NextDelayAsync(limit.Token);
        Assert.AreEqual(TimeSpan.FromMinutes(3), remaining);
        Assert.IsTrue(afterAttempt.Enabled);
        clock.Advance(remaining - TimeSpan.FromSeconds(1));
        Assert.AreEqual(2, polls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(TimeSpan.FromMinutes(5), await clock.NextDelayAsync(limit.Token));
        Assert.AreEqual(3, polls);
    }

    [TestMethod]
    public async Task OptOutCancelsAnInFlightCheckAndDeniesDetachedWorkersWithoutStoppingTheService()
    {
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launched = false;
        async Task<ReleaseInfo?> LateRelease(CancellationToken ct)
        {
            checking.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            return NewRelease;
        }
        var pipe = $"devtunnel-auto-{Guid.NewGuid():N}";
        var actions = new AutoUpdateActions(() => { }, LateRelease, (_, _) => { launched = true; return Task.CompletedTask; }, TimeProvider.System);
        var service = ServiceLifetime.RunAsync(TextWriter.Null, pipe, state.FullName, new(state.FullName), actions, Cli.Credentials, HttpStub.OfflineRelay, limit.Token);
        Task<string> Request(Request request, CancellationToken ct) => Control.SendAsync(request, pipe, ct);
        Task<string> Apply(int pid) => new UpdateHandoff(Request, () => throw new AssertFailedException("Unexpected service start."), AutoServicePid: pid)
            .ApplyAsync(NewRelease.TagName, _ => throw new AssertFailedException("Unexpected install."), limit.Token);
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Request(new(AutoUpdateConsent.Enable, Version: 1), limit.Token));
            await Request(new(AutoUpdateConsent.Enable), limit.Token);
            await checking.Task.WaitAsync(limit.Token);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Apply(Environment.ProcessId + 1));
            Assert.AreEqual(AutoUpdateConsent.Disabled, await Request(new(AutoUpdateConsent.Disable), limit.Token));
            Assert.IsFalse(launched);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Apply(Environment.ProcessId));
            Assert.Contains("Service running", await Request(new("status"), limit.Token));
        }
        finally { await limit.CancelAsync(); await service; }
    }

    [TestMethod]
    public void ReleasedConsentAndAttemptTimeSurviveAnUpdateSettingsRewrite()
    {
        var path = Path.Combine(state.FullName, "auto-update.json");
        StateFile.WriteAtomically(path, """{"version":1,"enabled":true,"lastAttemptUtc":"2026-01-02T03:04:05+00:00"}"""u8.ToArray());
        var file = new AutoUpdateFile(state.FullName);
        var attempted = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var settings = file.Read();
        Assert.IsNotNull(settings);
        Assert.IsTrue(settings.Enabled);
        Assert.AreEqual(attempted, settings.LastAttemptUtc);

        file.Save(settings.Enabled, attempted.AddMinutes(5));
        var saved = ReleasedContract.ReadStateV1(path);
        Assert.IsTrue(saved.GetProperty("enabled").GetBoolean());
        Assert.AreEqual(attempted.AddMinutes(5), saved.GetProperty("lastAttemptUtc").GetDateTimeOffset());
    }

    [TestMethod]
    [DataRow("""{"version":2,"enabled":true}""")]
    [DataRow("""{"version":1}""")]
    [DataRow("invalid private data")]
    public async Task InvalidPersistedConsentFailsClosedAndDoesNotBlockControl(string json)
    {
        StateFile.WriteAtomically(Path.Combine(state.FullName, "auto-update.json"), Encoding.UTF8.GetBytes(json));
        await using var updates = Create(Cli.NoBackgroundUpdates);
        Assert.AreEqual(AutoUpdateConsent.Disabled, await Send(updates, AutoUpdateConsent.Status));
        Assert.Contains("automatic updates are off", events.Single());
        Assert.DoesNotContain(json, events.Single());
        await Send(updates, AutoUpdateConsent.Disable);
        Assert.IsNull(new AutoUpdateFile(state.FullName).Read());
    }
}
