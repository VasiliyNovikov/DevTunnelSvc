#if WINDOWS
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DevTunnelSvc.Platform;
using DevTunnelSvc.Service;
using DevTunnelSvc.Tunnels;

namespace DevTunnelSvc.Tests;

[TestClass]
public sealed class WinFormsTrayTests
{
    private static TrayIcon CreateTray(string pipe, TaskCompletionSource<Exception?> stopped, Action<NotifyIcon> initialize) =>
        new(pipe, _ => { }, TrayMenuTests.NoQueries, stopped.SetResult, initialize);

    [TestMethod]
    public async Task TrayMenuExitAndServiceShutdownBothDisposeTheIconOnItsStaThread()
    {
        foreach (var clickExit in new[] { true, false })
        {
            var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposedOnOwner = false;
            using (var tray = CreateTray("unused", stopped, icon =>
            {
                var owner = Environment.CurrentManagedThreadId;
                Assert.AreEqual(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
                Assert.IsNotNull(icon.Icon);
                var popup = icon.ContextMenuStrip!;
                Assert.AreEqual("&Manage,Check for &updates,Auto-up&date,&About,,E&xit", string.Join(',', popup.Items.Cast<ToolStripItem>().Select(item => item.Text)));
                icon.Disposed += (_, _) => disposedOnOwner = Environment.CurrentManagedThreadId == owner;
                if (clickExit) SynchronizationContext.Current!.Post(_ => popup.Items[5].PerformClick(), null);
            }))
            {
                if (clickExit) Assert.IsNull(await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            Assert.IsTrue(disposedOnOwner);
            Assert.IsNull(await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [TestMethod]
    public async Task TrayFailuresBeforeAndAfterReadinessReachTheService()
    {
        var failure = new IOException("Explorer unavailable");
        Assert.AreSame(failure, Assert.ThrowsExactly<IOException>(() =>
            new TrayIcon("unused", _ => { }, TrayMenuTests.NoQueries, _ => Assert.Fail(), _ => throw failure)));
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var tray = CreateTray("unused", stopped,
            _ => SynchronizationContext.Current!.Post(_ => throw failure, null));
        Assert.AreSame(failure, await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServiceStopAndTrayExitInterruptAManageClickWithoutBlockingTheMenu(bool clickExit)
    {
        using var pipe = new TestPipe(5);
        using var server = pipe.Listen();
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new TaskCompletionSource<(SynchronizationContext Thread, ContextMenuStrip Menu)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var tray = CreateTray(pipe.Name, stopped, icon =>
        {
            var popup = icon.ContextMenuStrip!;
            var thread = SynchronizationContext.Current!;
            ui.SetResult((thread, popup));
            thread.Post(_ => popup.Items[0].PerformClick(), null);
        }))
        {
            Assert.AreEqual(LocalStatus.Command, (await pipe.ReadRequestAsync(server)).Command);
            var (thread, popup) = await ui.Task.WaitAsync(pipe.Token);
            var canUseMenu = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            thread.Post(_ =>
            {
                popup.Opening += (_, e) =>
                {
                    canUseMenu.SetResult(!e.Cancel && !popup.Items[0].Enabled && popup.Items[3].Enabled && popup.Items[5].Enabled);
                    e.Cancel = true; // Exercise Opening without displaying a menu on the developer's desktop.
                };
                popup.Show(Point.Empty);
                if (clickExit) popup.Items[5].PerformClick();
            }, null);
            Assert.IsTrue(await canUseMenu.Task.WaitAsync(pipe.Token));
            if (clickExit) Assert.IsNull(await stopped.Task.WaitAsync(pipe.Token));
        }
        Assert.IsNull(await stopped.Task.WaitAsync(pipe.Token));
    }

    [STATestMethod]
    [DoNotParallelize]
    public void HiddenTrayOwnerIsNotAppCloakedEvenWhenWinFormsDefersVisibleWindows()
    {
        var previous = Application.DefaultFormRevealMode;
        try
        {
            Application.SetDefaultFormRevealMode(FormRevealMode.Deferred);
            using var owner = TrayWindowHost.CreateOwner();
            Assert.IsFalse(owner.Visible);
            Assert.AreEqual(FormRevealMode.Classic, owner.FormRevealMode);
            var hr = DwmGetWindowAttribute(owner.Handle, 14, out var cloak, sizeof(int)); // DWMWA_CLOAKED
            if (hr == unchecked((int)0x80263001)) return; // No DWM compositor in this session.
            Marshal.ThrowExceptionForHR(hr);
            Assert.AreEqual(0, cloak & 1, "The never-shown owner must not pass an application cloak to its dialogs.");
        }
        finally { Application.SetDefaultFormRevealMode(previous); }
    }

    [STATestMethod]
    public void ManageRefreshesBothListsInOneOwnedWindowAndPreservesPortDirection()
    {
        using var icon = TrayDialog.LoadArtwork(16);
        TrayManageDialog status;
        static Task NoConnection(Request _, Action<LocalStatus> refresh, CancellationToken ct) => throw new AssertFailedException("Unexpected Connect.");
        using (var owner = TrayWindowHost.CreateOwner())
        {
            status = TrayManageDialog.GetOrCreate(owner, icon, new(true, [new(true, "blue.use2", 8080, 3000, "Connected"), new(false, "blue.use2", 8080, 5000, "Restoring")]), NoConnection);
            Assert.AreEqual("DevTunnelSvc Manage", status.Text);
            status.SetTunnels([new("zulu.euw", null, 2, null, [8080, 80]), new("alpha.use2", 1, null, null, [])], null);
            var layout = (TableLayoutPanel)status.Controls[0];
            var lists = layout.Controls.OfType<ListView>().ToArray();
            Assert.HasCount(2, lists);
            Assert.IsTrue(lists.All(list => list.View == System.Windows.Forms.View.Details));
            static string Cells(ListViewItem row) => string.Join('|', row.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(cell => cell.Text));
            Assert.AreEqual("alpha.use2|1|-|-|-", Cells(lists[0].Items[0]));
            Assert.AreEqual("zulu.euw|-|2|-|80,8080", Cells(lists[0].Items[1]));
            Assert.AreEqual("Host|blue.use2|8080|localhost:3000|-|Connected", Cells(lists[1].Items[0]));
            Assert.AreEqual("Client|blue.use2|8080|-|localhost:5000|Restoring", Cells(lists[1].Items[1]));
            status.SetTunnels([], "Network unavailable");
            Assert.HasCount(2, lists[1].Items);
            Assert.Contains("Network unavailable", layout.GetControlFromPosition(0, 1)!.Text);
            Assert.AreSame(status, TrayManageDialog.GetOrCreate(owner, icon, new(false, []), NoConnection));
            Assert.IsTrue(lists.All(list => list.Items.Count == 0));
            Assert.Contains("signed out", layout.GetControlFromPosition(0, 0)!.Text);
            Assert.Contains("sign in", layout.GetControlFromPosition(0, 1)!.Text);
        }
        Assert.IsTrue(status.IsDisposed);
    }

    [STATestMethod]
    [DataRow(9f)]
    [DataRow(14f)]
    public void ConnectButtonLinesUpWithBothPortFieldsAtDifferentFontSizes(float fontSize)
    {
        using var font = new Font("Segoe UI", fontSize);
        using var panel = new TrayConnectPanel(_ => throw new AssertFailedException()) { Width = 1000 };
        panel.CreateControl();
        panel.Font = font;
        panel.SelectTunnel(new("web-demo.euw", 1, 0, null, [8080]));
        panel.PerformLayout();
        var button = panel.ConnectButton;
        foreach (var field in panel.Controls.Cast<System.Windows.Forms.Control>().Where(c => c is ComboBox or TextBox))
        {
            Assert.IsLessThanOrEqualTo(1, Math.Abs(field.Top - button.Top), $"Top edge: {field.Bounds} vs {button.Bounds}");
            Assert.IsLessThanOrEqualTo(1, Math.Abs(field.Bottom - button.Bottom), $"Bottom edge: {field.Bounds} vs {button.Bounds}");
        }
    }

    [STATestMethod]
    public void SelectingATunnelOffersItsPortsAndSendsTheChosenLocalListener()
    {
        using var owner = TrayWindowHost.CreateOwner();
        using var icon = TrayDialog.LoadArtwork(16);
        List<Request> sent = [];
        var dialog = TrayManageDialog.GetOrCreate(owner, icon, new(true, []), (request, refresh, _) =>
        {
            sent.Add(request);
            Assert.IsNotNull(request.Tunnel);
            refresh(new(true, [new(false, request.Tunnel, request.TunnelPort, request.LocalPort, "Connected")]));
            return Task.CompletedTask;
        });
        dialog.SetTunnels([new("multi.euw", 1, 0, null, [8080, 22]), new("solo.euw", 1, 0, null, [443]), new("empty.euw", 0, 0, null, [])], null);
        using var layout = DetachLayout(dialog);
        var list = (ListView)layout.GetControlFromPosition(0, 2)!;
        var panel = layout.Controls.OfType<TrayConnectPanel>().Single();
        var (ports, local) = PortFields(panel);
        var submit = panel.Controls.OfType<Button>().Single();
        _ = list.Handle;
        void Select(string name) => list.Items.Cast<ListViewItem>().Single(row => row.Text == name).Selected = true;

        Assert.IsFalse(submit.Enabled);
        Select("solo.euw");
        Assert.AreEqual(443, ports.SelectedItem);
        Assert.AreEqual("443", local.Text);
        Assert.IsTrue(submit.Enabled);
        submit.PerformClick();
        Assert.IsEmpty(ports.Items);
        Assert.IsFalse(ports.Enabled || local.Enabled || submit.Enabled);
        Select("multi.euw");
        Assert.AreEqual("22,8080", string.Join(',', ports.Items.Cast<int>()));
        Assert.AreEqual(-1, ports.SelectedIndex);
        Assert.IsFalse(local.Enabled);
        ports.SelectedItem = 8080;
        Assert.AreEqual("8080", local.Text);
        foreach (var invalid in new[] { "", "0", "65536", "abc" })
        {
            local.Text = invalid;
            Assert.IsFalse(submit.Enabled);
            submit.PerformClick();
        }
        local.Text = "5000";
        submit.PerformClick();
        Assert.AreEqual(22, ports.SelectedItem);
        Assert.AreEqual("22", local.Text);
        var mappings = (ListView)layout.GetControlFromPosition(0, 5)!;
        Assert.AreEqual("localhost:5000", mappings.Items[0].SubItems[4].Text);
        Select("empty.euw");
        Assert.IsFalse(ports.Enabled || local.Enabled || submit.Enabled);
        CollectionAssert.AreEqual(new Request[] { new("connect", "solo.euw", 443, 443), new("connect", "multi.euw", 8080, 5000) }, sent);
    }

    [STATestMethod]
    public void MappedClientPortIsUnavailableUntilDisconnectedWithoutLosingAnEditedListener()
    {
        var client = new LocalMappingStatus(false, "tools-demo.use2", 22, 443, "Restoring");
        LocalMappingStatus[] remaining = [client with { Host = true, TunnelPort = 443 }, client with { Tunnel = "tools-demo.euw", TunnelPort = 443, LocalPort = 4443 }];
        using var owner = TrayWindowHost.CreateOwner();
        using var icon = TrayDialog.LoadArtwork(16);
        var dialog = TrayManageDialog.GetOrCreate(owner, icon, new(true, [client, .. remaining]), (request, refresh, _) =>
        {
            Assert.AreEqual(new Request("disconnect-tunnel-port", "connect:tools-demo.use2:22"), request);
            refresh(new(true, remaining));
            return Task.CompletedTask;
        });
        dialog.SetTunnels([new(client.Tunnel, 1, 2, null, [22, 443])], null);
        using var layout = DetachLayout(dialog);
        layout.CreateControl();
        var lists = layout.Controls.OfType<ListView>().ToArray();
        lists[0].Items[0].Selected = true;
        var (ports, listener) = PortFields(layout.Controls.OfType<TrayConnectPanel>().Single());
        Assert.HasCount(1, ports.Items);
        Assert.AreEqual(443, ports.SelectedItem);
        listener.Text = "8443";

        lists[1].Items[0].Selected = true;
        DisconnectButton(layout).PerformClick();
        Assert.AreEqual("22,443", string.Join(',', ports.Items.Cast<int>()));
        Assert.AreEqual(443, ports.SelectedItem);
        Assert.AreEqual("8443", listener.Text);
    }

    [STATestMethod]
    public void DisconnectTargetsOnlyTheSelectedClientByTunnelPortWithoutACloudList()
    {
        var host = new LocalMappingStatus(true, "blue.use2", 8080, 3000, "Connected");
        var client = new LocalMappingStatus(false, host.Tunnel, 8080, 5000, "Restoring");
        var other = client with { TunnelPort = 5000, LocalPort = 5050 };
        var requests = new List<Request>();
        using var icon = TrayDialog.LoadArtwork(16);
        using var owner = TrayWindowHost.CreateOwner();
        var dialog = TrayManageDialog.GetOrCreate(owner, icon, new(true, [host, client, other]), (request, refresh, _) =>
        {
            requests.Add(request);
            refresh(new(true, [host, other]));
            return Task.CompletedTask;
        });
        dialog.SetTunnels([], "Offline");
        using var layout = DetachLayout(dialog);
        var mappings = (ListView)layout.GetControlFromPosition(0, 5)!;
        var disconnect = DisconnectButton(layout);
        _ = mappings.Handle;
        Assert.IsFalse(disconnect.Enabled);
        mappings.Items[0].Selected = true;
        Assert.IsFalse(disconnect.Enabled);
        disconnect.PerformClick();
        mappings.Items[1].Selected = true;
        Assert.IsTrue(disconnect.Enabled);
        disconnect.PerformClick();
        Assert.AreEqual(new Request("disconnect-tunnel-port", "connect:blue.use2:8080"), requests.Single());
        CollectionAssert.AreEqual(new[] { host, other }, mappings.Items.Cast<ListViewItem>().Select(row => row.Tag).ToArray());
        Assert.IsFalse(disconnect.Enabled);
    }

    private static (ComboBox Ports, TextBox Listener) PortFields(TrayConnectPanel panel) =>
        (panel.Controls.OfType<ComboBox>().Single(), panel.Controls.OfType<TextBox>().Single());

    private static Button DisconnectButton(TableLayoutPanel layout) =>
        ((FlowLayoutPanel)layout.GetControlFromPosition(0, 6)!).Controls.OfType<Button>().Single(b => b.Text == "&Disconnect");

    private static TableLayoutPanel DetachLayout(Form dialog)
    {
        // PerformClick ignores buttons parented to a hidden form. Exercise the wired controls without showing a window.
        var layout = (TableLayoutPanel)dialog.Controls[0];
        dialog.Controls.Remove(layout);
        return layout;
    }

    [STATestMethod]
    public void OpeningMenuReflectsDiscoveredVersionsAndOptInWithoutCheckingTheNetwork()
    {
        using var icon = TrayDialog.LoadArtwork(16);
        using var owner = TrayWindowHost.CreateOwner();
        var autoUpdate = false;
        Updates.ReleaseInfo? found = new("v2.0.0", []);
        var checks = 0;
        var queries = TrayMenuTests.NoQueries with { AutoUpdateEnabled = () => autoUpdate, Releases = new(_ => { checks++; return Task.FromResult<Updates.ReleaseInfo?>(found); }) };
        using var actions = new TrayMenu("unused", () => { }, queries, _ => throw new AssertFailedException(), (_, _) => throw new AssertFailedException(),
            content => TrayDialog.GetOrCreate(owner, icon, content), _ => { });
        using var menu = TrayIcon.CreatePopup(actions, _ => throw new AssertFailedException(), CancellationToken.None);
        menu.Opening += (_, e) => { Assert.IsFalse(e.Cancel); e.Cancel = true; };
        void ExpectLabel(string label, bool refresh = false)
        {
            if (refresh) queries.Releases.CheckAsync(CancellationToken.None).GetAwaiter().GetResult();
            menu.Show(Point.Empty);
            Assert.AreEqual(label, menu.Items[1].Text);
        }
        ExpectLabel("Check for &updates");
        Assert.IsFalse(((ToolStripMenuItem)menu.Items[2]).Checked);
        Assert.AreEqual(0, checks);
        autoUpdate = true;
        ExpectLabel("&Update to v2.0.0", refresh: true);
        Assert.IsTrue(((ToolStripMenuItem)menu.Items[2]).Checked);
        Assert.AreEqual(1, checks);
        found = null;
        ExpectLabel("Check for &updates", refresh: true);
        menu.Items[3].PerformClick();
        Assert.AreEqual("About DevTunnelSvc", owner.OwnedForms.Single().Text);
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    [STATestMethod]
    public void ConsentDialogDefaultsToCancelAndRequiresChoosingEnable()
    {
        using var icon = TrayDialog.LoadArtwork(16);
        using var form = new TrayDialog(icon, new("DevTunnelSvc Auto-update", Updates.AutoUpdateConsent.Question), confirmAction: "Enable");
        var buttons = DialogButtons((TableLayoutPanel)form.Controls[0]);
        Assert.AreEqual(DialogResult.Yes, buttons.Single(button => button.Text == "Enable").DialogResult);
        Assert.AreSame((Button)form.CancelButton!, form.ActiveControl);
        Assert.AreSame(form.AcceptButton, form.CancelButton);
        Assert.AreEqual("Cancel", ((Button)form.CancelButton!).Text);
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow("Already up to date (1.2.3).", null, false)]
    [DataRow("Install failed.\nThe service was restarted.", null, true)]
    [DataRow("Install v2.0.0?\nActive mappings will stop.", "Install", false)]
    public void StandaloneUpdatePromptsFollowSystemThemeWithoutCapturingTheUpdaterThread(string text, string? confirm, bool error)
    {
        var previousMode = Application.ColorMode;
        var previousContext = SynchronizationContext.Current;
        var caller = Environment.CurrentManagedThreadId;
        var content = new TrayDialogContent(error ? "DevTunnelSvc Update Error" : "DevTunnelSvc Update", text, error);
        try
        {
            Application.SetColorMode(SystemColorMode.Classic); // A fresh worker hasn't inherited the service's WinForms settings.
            var callerContext = SynchronizationContext.Current;
            var answer = TrayWindowHost.Prompt(content, confirm, (dialog, owner) =>
            {
                Assert.AreNotEqual(caller, Environment.CurrentManagedThreadId);
                Assert.AreEqual(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
                Assert.AreEqual(SystemColorMode.System, Application.ColorMode);
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
                    && DwmGetWindowAttribute(dialog.Handle, 20, out var darkTitle, sizeof(int)) == 0) // DWMWA_USE_IMMERSIVE_DARK_MODE
                    Assert.AreEqual(Application.IsDarkModeEnabled, darkTitle != 0);
                Assert.AreEqual(FormRevealMode.Classic, owner.FormRevealMode);
                Assert.IsTrue(owner.TopMost);
                Assert.AreEqual(content.Title, dialog.Text);
                var layout = (TableLayoutPanel)dialog.Controls[0];
                var body = layout.GetControlFromPosition(1, 0)!;
                _ = body.Handle;
                Assert.AreEqual(content.Text, body.Text.ReplaceLineEndings("\n"));
                Assert.AreEqual(error, body is RichTextBox);
                Assert.AreEqual(SystemColors.Control.ToArgb(), body.BackColor.ToArgb());
                if (!SystemInformation.HighContrast)
                    Assert.AreEqual(Application.IsDarkModeEnabled, body.BackColor.GetBrightness() < body.ForeColor.GetBrightness());
                var buttons = DialogButtons(layout);
                Assert.AreEqual(confirm is null ? "OK" : "Cancel", ((Button)dialog.AcceptButton!).Text);
                return confirm is null ? DialogResult.OK : buttons.Single(b => b.Text == confirm).DialogResult;
            });
            Assert.AreEqual(confirm is null ? DialogResult.OK : DialogResult.Yes, answer);
            Assert.AreSame(callerContext, SynchronizationContext.Current);
        }
        finally { Application.SetColorMode(previousMode); SynchronizationContext.SetSynchronizationContext(previousContext); }
    }

    private static IEnumerable<Button> DialogButtons(TableLayoutPanel layout) => layout.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>();

    [STATestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void DialogPreservesLiteralTextKeyboardDismissalAndAppropriatelySizedArtwork(bool status)
    {
        using var icon = TrayDialog.LoadArtwork(16);
        var message = status ? string.Join("\r\n", Enumerable.Repeat(@"Mapping & route -> localhost:8080", 80)) : "A & B";
        using var form = new TrayDialog(icon, new("Example", message, status));
        var layout = (TableLayoutPanel)form.Controls[0];
        var picture = (PictureBox)layout.GetControlFromPosition(0, 0)!;
        _ = picture.Handle; // Exercise the real controls without showing a window on the developer's desktop.
        Assert.IsNotNull(picture.Image);
        Assert.AreEqual(picture.ClientSize.Width, picture.Image.Width);
        Assert.IsGreaterThan(icon.Width, picture.Image.Width);
        var body = layout.GetControlFromPosition(1, 0)!;
        if (status)
        {
            var report = (RichTextBox)body;
            report.SelectAll();
            Assert.AreEqual(message, report.SelectedText.ReplaceLineEndings("\r\n"));
            Assert.IsTrue(report.ReadOnly && report.WordWrap);
            Assert.AreEqual(RichTextBoxScrollBars.Vertical, report.ScrollBars); // Not ForcedVertical.
        }
        else
        {
            Assert.AreEqual(message, body.Text);
            Assert.IsFalse(((Label)body).UseMnemonic);
        }
        Assert.AreSame(form.AcceptButton, form.CancelButton);
        Assert.AreEqual("OK", ((Button)form.AcceptButton!).Text);
    }
}
#endif
