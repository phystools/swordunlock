using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SwordUnlock.Core;

namespace SwordUnlock.Gui;

public partial class MainWindow : Window
{
    readonly Link _link = new(); readonly bool _demo; readonly string? _capture; readonly Integration _int = new();
    readonly DispatcherTimer _slow = new() { Interval = TimeSpan.FromSeconds(1) }; readonly Stopwatch _clock = Stopwatch.StartNew();
    SteamVr? _vr; List<ControllerReport> _reports = []; JsonObject? _status; SwordShm _shm; TimeSpan _lastFrame; int _frames, _fps, _tick; bool _busy, _writing, _polling; string _usb = "";
    CancellationTokenSource? _stop; readonly Dictionary<UnlockStep, (TextBlock mark, TextBlock text)> _steps = [];
    static readonly (UnlockStep s, string name)[] StepNames = [(UnlockStep.Preflight, "Check"), (UnlockStep.Backup, "Backup"), (UnlockStep.Config, "Battery guard"), (UnlockStep.MainChip, "Main chip"), (UnlockStep.RadioChip, "Radio chip"), (UnlockStep.FingerChip, "Finger-sensor chip")];

    public MainWindow(bool demo, string? capture)
    {
        _demo = demo; _capture = capture;
        InitializeComponent();
        foreach (var (s, name) in StepNames)
        {
            var mark = new TextBlock { Width = 74, Foreground = Res("Muted") }; var text = new TextBlock { Foreground = Res("Muted") };
            var row = new DockPanel { Margin = new(0, 4, 0, 4) }; row.Children.Add(mark); row.Children.Add(new TextBlock { Text = name, Width = 150 }); row.Children.Add(text);
            StepList.Children.Add(row); _steps[s] = (mark, text);
        }
        ShowSettings(AppSettings.Load());
        NavHome.IsChecked = true;
        Loaded += async (_, _) => await Start();
        _slow.Tick += async (_, _) => await Slow(); CompositionTarget.Rendering += Frame;
    }
    Brush Res(string k) => (Brush)FindResource(k);

    async Task Start()
    {
        _vr = await Task.Run(SteamVr.Locate);
        if (_capture is null) try { Directory.CreateDirectory(Paths.Data); File.WriteAllText(Path.Combine(Paths.Data, "app_path.txt"), Environment.ProcessPath); } catch (IOException) { }
        await Refresh(); _slow.Start(); ShowVr();
        if (_capture is not null) await Capture(_capture);
    }

    // ---- Navigation and live data ----

    void Nav(object s, RoutedEventArgs e)
    {
        (RadioButton n, UIElement p)[] m = [(NavHome, PageHome), (NavUnlock, PageUnlock), (NavView, PageView), (NavVr, PageVr), (NavTools, PageTools)];
        foreach (var (n, p) in m) p.Visibility = n.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavVr.IsChecked == true) ShowVr(); if (NavTools.IsChecked == true) ShowBackups();
        bool view = NavView.IsChecked == true; _ = Task.Run(() => _link.Ask(new() { ["cmd"] = "matrix", ["on"] = view }));
    }

    void Frame(object? s, EventArgs e)
    {
        var t = ((RenderingEventArgs)e).RenderingTime; if (t == _lastFrame) return; _lastFrame = t; _frames++;
        if (PageView.Visibility != Visibility.Visible) return;
        if (_demo) _shm = Demo.At(_clock.Elapsed.TotalSeconds); else if (_link.Read(out var now)) _shm = now;
        View.Update(_shm);
        if (++_tick % 3 == 0) { LeftPanel.Update("Left", _shm.Left, HandStatus(Hand.Left).text, HandStatus(Hand.Left).hz); RightPanel.Update("Right", _shm.Right, HandStatus(Hand.Right).text, HandStatus(Hand.Right).hz); }
    }

    (string? text, double hz) HandStatus(Hand h)
    {
        if (_demo) return (null, 7.4);
        if (_status?["hands"] is JsonArray a) foreach (var x in a) if ((string?)x!["hand"] == h.ToString()) return ((string?)x["status"], (double?)x["hz"] ?? 0);
        return (null, 0);
    }

    async Task Slow()
    {
        _fps = _frames; _frames = 0; Fps.Text = $"{_fps} FPS";
        if (_polling || _busy) return; _polling = true;
        try
        {
            string usb = await Task.Run(() => string.Join("|", HidBus.Enumerate().Select(d => d.Instance + d.Interfaces.Count + d.Bootloader).Order()));
            if (usb != _usb) await Refresh();
            int edits = _edits;
            _status = await Task.Run(() => { if (!_demo) _link.Ensure(); return _link.Ask(new() { ["cmd"] = "status" }); });
            Source.Text = _demo ? "Demo data" : _link.ViaService ? "Tracking service running" : _link.Ready ? "Tracking in this window" : "Tracking off";
            // A reply asked for before the last click would flip the box back.
            if (edits == _edits && _status?["settings"] is JsonObject o) ShowSettings(AppSettings.FromJson(o));
        }
        catch (IOException) { }
        finally { _polling = false; }
    }

    bool _showing; int _edits;
    void ShowSettings(AppSettings s) { _showing = true; SetHover.IsChecked = s.Hover; SetPadNoiseGuard.IsChecked = s.PadNoiseGuard; SetGuard.IsChecked = s.FloatingGuard; SetUdp.IsChecked = s.Udp; SetOsc.IsChecked = s.Osc; SetVrc.IsChecked = s.VrChat; Mirror.IsChecked = s.Passthrough; _showing = false; }
    void Setting_Click(object s, RoutedEventArgs e)
    {
        if (_showing || !IsLoaded) return;
        _edits++;
        var n = new AppSettings { Hover = SetHover.IsChecked == true, PadNoiseGuard = SetPadNoiseGuard.IsChecked == true, FloatingGuard = SetGuard.IsChecked == true, Udp = SetUdp.IsChecked == true, Osc = SetOsc.IsChecked == true, VrChat = SetVrc.IsChecked == true, Passthrough = Mirror.IsChecked == true };
        if (_link.Ask(new() { ["cmd"] = "settings", ["settings"] = n.ToJson() }) is null) n.Save();
    }
    void Details_Click(object s, RoutedEventArgs e) { if (LeftPanel is null || RightPanel is null) return; bool on = ShowDetails.IsChecked == true; LeftPanel.Details = RightPanel.Details = on; }
    void Recenter_Click(object s, RoutedEventArgs e) { View.Recenter(_shm); foreach (string h in new[] { "Left", "Right" }) _link.Ask(new() { ["cmd"] = "recenter", ["hand"] = h }); }
    void Zero_Click(object s, RoutedEventArgs e) { foreach (string h in new[] { "Left", "Right" }) _link.Ask(new() { ["cmd"] = "zero", ["hand"] = h }); }

    // ---- Controllers ----

    async void Refresh_Click(object s, RoutedEventArgs e) => await Refresh();
    async Task Refresh()
    {
        if (_busy) return; _busy = true; RefreshBtn.IsEnabled = false; RefreshBtn.Content = "Checking";
        try
        {
            (_usb, _reports) = await Task.Run(() =>
            {
                using var _ = _link.Pause(); var all = HidBus.Enumerate();
                return (string.Join("|", all.Select(d => d.Instance + d.Interfaces.Count + d.Bootloader).Order()), all.Select(UnlockEngine.Inspect).ToList());
            });
        }
        catch (IOException) { }
        finally { _busy = false; RefreshBtn.IsEnabled = true; RefreshBtn.Content = "Check again"; }
        ShowCards(); ShowPlan();
        bool l = _reports.Any(r => r.Hand == Hand.Left), rr = _reports.Any(r => r.Hand == Hand.Right);
        PickLeft.IsEnabled = ToolLeft.IsEnabled = l; PickRight.IsEnabled = ToolRight.IsEnabled = rr; PickBoth.IsEnabled = l && rr;
        if (l && PickRight.IsChecked != true && PickBoth.IsChecked != true) { PickLeft.IsChecked = true; ToolLeft.IsChecked ??= true; }
        if (l && !rr) { PickLeft.IsChecked = true; ToolLeft.IsChecked = true; } else if (rr && !l) { PickRight.IsChecked = true; ToolRight.IsChecked = true; } else if (l && rr && ToolRight.IsChecked != true) ToolLeft.IsChecked = true;
        if (!l && !rr) PickLeft.IsChecked = PickRight.IsChecked = PickBoth.IsChecked = ToolLeft.IsChecked = ToolRight.IsChecked = false;
        RecoverBtn.IsEnabled = _reports.Count(r => r.Usb.Bootloader) == 1; Pick(this, new());
    }

    string Hide(string serial) => _capture is not null ? "hidden" : serial;
    void ShowCards()
    {
        Cards.Children.Clear();
        if (_vr is null) Cards.Children.Add(Card("SteamVR not found", "Install SteamVR from Steam. Its official firmware files and update tools are needed to unlock.", null, "Bad"));
        if (System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(p => p.Port == 8765)) Cards.Children.Add(Card("The old web viewer is running", "It reads the same finger sensors, so readings can fail. Close its console window.", null, "Bad"));
        if (_reports.Count == 0) Cards.Children.Add(Card("No controller connected", "Connect a Pimax Sword with a USB data cable and switch it on.", null, "Muted"));
        foreach (var r in _reports)
        {
            string state = r.Usb.Bootloader ? "In bootloader mode" : r.Unlocked ? "Unlocked" : r.Problem ?? (r.Capscan ? "Partly unlocked" : "Factory firmware");
            var rows = new List<(string, string)> { ("Serial", Hide(r.Serial)), ("Connection", r.Usb.Bootloader ? "bootloader" : r.Usb.HasDebug ? "USB, debug interface on" : "USB, debug interface off") };
            if (r.Battery is { } b) rows.Add(("Battery", $"{b.Percent}%, {b.VoltageMv / 1000.0:0.00} V, {b.TempC:0} °C, {b.Charger}{(b.OkToFlash ? "" : $". Charge to {Safety.MinFlashMv / 1000.0:0.00} V before unlocking")}"));
            if (r.Config is { } c) rows.Add(("Charge limit", c.GuardOk ? $"{c.ChargeLimitMv} mV, safe" : $"{(c.ChargeLimitMv is { } mv ? mv + " mV" : "not read")}, guard not active"));
            if (r.Firmware is { } f) { rows.Add(("Main chip", $"{f.AppDate}{(r.Capscan ? " with finger scanning" : "")}, hardware ID {f.Hwid}")); rows.Add(("Radio chip", f.HasNrfScan ? "with finger bridge" : "factory")); rows.Add(("Finger-sensor chip", r.Cap switch { CapStatus.Active => "answering", CapStatus.Blank => "needs firmware", CapStatus.BusyStreaming => "stuck, remove the battery for 2 seconds", _ => "not checked" })); rows.Add(("Lighthouse FPGA", $"v{f.Fpga}")); }
            Cards.Children.Add(Card(r.Hand == Hand.Unknown ? "Controller" : $"{r.Hand} controller", state, rows, r.Unlocked ? "Good" : r.Problem is null && !r.Usb.Bootloader ? "Accent" : "Bad"));
        }
    }
    Border Card(string title, string state, List<(string, string)>? rows, string color)
    {
        var p = new StackPanel(); p.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("H2") }); p.Children.Add(new TextBlock { Text = state, Foreground = Res(color), Margin = new(0, 0, 0, rows is null ? 0 : 10) });
        foreach (var (k, v) in rows ?? []) { var d = new DockPanel { Margin = new(0, 2, 0, 2) }; d.Children.Add(new TextBlock { Text = k, Width = 150, Foreground = Res("Muted") }); d.Children.Add(new TextBlock { Text = v }); p.Children.Add(d); }
        return new Border { Style = (Style)FindResource("Card"), Child = p, MinWidth = 560 };
    }

    // ---- Unlock ----

    HoverMode Hover => HoverHard.IsChecked == true ? HoverMode.Hardware : HoverOff.IsChecked == true ? HoverMode.TouchOnly : HoverMode.Software;
    List<ControllerReport> Picked() => [.. _reports.Where(r => (r.Hand == Hand.Left && (PickLeft.IsChecked == true || PickBoth.IsChecked == true)) || (r.Hand == Hand.Right && (PickRight.IsChecked == true || PickBoth.IsChecked == true))).OrderBy(r => r.Hand)];
    void Pick(object s, RoutedEventArgs e)
    {
        if (StartBtn is null || RollBtn is null) return;
        if (!_writing) ShowPlan();
        StartBtn.IsEnabled = !_busy && _vr is not null && Consent.IsChecked == true && Picked().Count > 0; RollBtn.IsEnabled = !_busy && _vr is not null && RollConsent.IsChecked == true && ToolReport() is not null;
    }
    void ShowPlan()
    {
        if (_steps.Count == 0) return; var p = Picked();
        foreach (var (s, _) in StepNames)
        {
            var plans = p.Select(r => UnlockEngine.Plan(r, Hover).First(x => x.Step == s)).ToList(); bool need = plans.Any(x => x.Needed);
            Mark(s, plans.Count == 0 ? "" : need ? "To do" : "Done", plans.Count == 0 ? "" : (plans.FirstOrDefault(x => x.Needed) is { What: { } w } ? w : plans[0].What), need ? "Muted" : "Good");
        }
        if (!_writing) UnlockMsg.Text = p.Count == 0 ? "Connect a controller to begin." : p.All(r => r.Unlocked) ? "Already unlocked. Running again only makes a backup and re-checks each chip." : "";
    }
    void Mark(UnlockStep s, string mark, string text, string color) { var (m, t) = _steps[s]; m.Text = mark; m.Foreground = Res(color); t.Text = text; }
    void Log(string s) => Dispatcher.BeginInvoke(() => { LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {s}\n"); LogBox.ScrollToEnd(); });

    UnlockEngine Engine()
    {
        var e = new UnlockEngine(_vr!, Assets.Payloads, Log);
        e.StepChanged += (s, st, m) => Dispatcher.BeginInvoke(() => Mark(s, st switch { StepState.Running => "Working", StepState.Done => "Done", StepState.Skipped => "Done", StepState.Failed => "Stopped", _ => "" }, m, st switch { StepState.Running => "Accent", StepState.Failed => "Bad", _ => "Good" }));
        e.PageProgress += p => Dispatcher.BeginInvoke(() =>
        {
            PageBar.Visibility = PageText.Visibility = Visibility.Visible; PageBar.Maximum = p.Total; PageBar.Value = p.Page;
            double left = p.Page > 0 ? p.Elapsed.TotalMinutes / p.Page * (p.Total - p.Page) : 15; PageText.Text = $"Page {p.Page} of {p.Total}, about {Math.Max(1, Math.Round(left))} min left";
        });
        return e;
    }

    /// <summary>Runs one controller job with tracking paused. Returns null on success, else the reason.</summary>
    async Task<string?> Job(Action<UnlockEngine> work)
    {
        _busy = _writing = true; Pick(this, new()); string? err = null;
        try { var e = Engine(); await Task.Run(() => { using var _ = _link.Pause(); work(e); }); }
        catch (OperationCanceledException) { err = "Stopped. Finished steps are kept."; }
        catch (Exception x) { err = x.Message; Log(x.Message); }
        finally { _busy = _writing = false; PageBar.Visibility = PageText.Visibility = Visibility.Collapsed; }
        await Refresh(); return err;
    }

    async void Start_Click(object s, RoutedEventArgs e)
    {
        var list = Picked(); var hover = Hover; _stop = new(); var ct = _stop.Token;
        StopBtn.Visibility = Visibility.Visible; StopBtn.IsEnabled = true; UnlockMsg.Foreground = Res("Muted"); UnlockMsg.Text = "Keep the cable connected.";
        string? err = await Job(u => { foreach (var r in list) { Log($"{r.Hand} controller"); u.Run(r.Serial, r.Hand, hover, ct); } });
        StopBtn.Visibility = Visibility.Collapsed; Consent.IsChecked = false;
        UnlockMsg.Foreground = Res(err is null ? "Good" : "Bad"); UnlockMsg.Text = err ?? "Unlocked. Open Live view to see your fingers, then install the drivers under SteamVR and OpenXR.";
    }
    void Stop_Click(object s, RoutedEventArgs e) { _stop?.Cancel(); StopBtn.IsEnabled = false; UnlockMsg.Text = "Stopping at the next safe point."; }
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_writing) { e.Cancel = true; MessageBox.Show(this, "A controller is being written. Wait for this step to finish before closing.", "SwordUnlock"); return; }
        _slow.Stop(); CompositionTarget.Rendering -= Frame; _link.Dispose(); base.OnClosing(e);
    }

    // ---- SteamVR and OpenXR ----

    void ShowVr()
    {
        bool on = _int.Installed; InstallBtn.Content = on ? "Reinstall" : "Install"; UninstallBtn.IsEnabled = on; InstallBtn.IsEnabled = _vr is not null;
        VrState.Text = on ? "Installed. Start the tracking service, then SteamVR. Your hands appear once a controller is connected by USB." : "Adds a SteamVR driver with Index-style finger skeletons, OpenXR hand tracking, and a small tracking service. Uninstalling restores your SteamVR settings.";
        bool m = _int.MachineLayerRegistered; HklmBtn.IsEnabled = on || m; HklmBtn.Content = m ? "Remove for all users" : "Register for all users";
    }
    async void Install_Click(object s, RoutedEventArgs e)
    {
        bool auto = Autostart.IsChecked == true;
        await VrJob(() => _int.Install(_vr!, Assets.InstallFiles(), auto, Log), "Installed. Start SteamVR to use it.");
        if (_int.Installed) try { Process.Start(new ProcessStartInfo(_int.ServicePath) { UseShellExecute = false }); } catch (Win32Exception x) { VrMsg.Text = x.Message; }
    }
    async void Uninstall_Click(object s, RoutedEventArgs e)
    {
        if (_int.MachineLayerRegistered) { VrMsg.Text = "Remove the all-users registration below first."; return; }
        await VrJob(() => _int.Uninstall(_vr, Log), "Uninstalled. Your calibration backups were kept.");
    }
    async Task VrJob(Action a, string ok)
    {
        _busy = true; InstallBtn.IsEnabled = UninstallBtn.IsEnabled = false; VrMsg.Text = "Working"; string msg = ok;
        try { await Task.Run(() => { _link.Hold(); try { a(); } finally { _link.Release(); } }); }
        catch (Exception x) { msg = x.Message; }
        _busy = false; ShowVr(); VrMsg.Text = msg;
    }
    void Hklm_Click(object s, RoutedEventArgs e)
    {
        try { using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--openxr-hklm {(_int.MachineLayerRegistered ? "remove" : "add")} \"{_int.LayerPath}\"") { UseShellExecute = true, Verb = "runas" }); p?.WaitForExit(20000); }
        catch (Win32Exception) { VrMsg.Text = "Administrator approval was declined. Nothing changed."; }
        ShowVr();
    }

    // ---- Tools ----

    Hand ToolSide => ToolLeft.IsChecked == true ? Hand.Left : ToolRight.IsChecked == true ? Hand.Right : Hand.Unknown;
    ControllerReport? ToolReport() => _reports.FirstOrDefault(r => r.Hand == ToolSide && r.Hand != Hand.Unknown);
    void ToolHand(object s, RoutedEventArgs e) { ShowBackups(); ShowCal(); Pick(s, e); }
    void ShowCal()
    {
        if (CalText is null || !CalBtn.IsEnabled) return;
        CalText.Text = ToolReport() is not { } r || FingerCal.Load(r.Serial) is not { } c ? "Using built-in ranges. Calibrate for fingers that match your hand: eight poses, about 40 seconds." : c.Poses is { Length: >= 8 } ? "Using your own calibration. Run it again if the fingers look off." : "Using your own calibration. Run it again to add your thumb on Menu and System.";
        CalBtn.Content = "Calibrate";
    }
    void GoCal_Click(object s, RoutedEventArgs e) => NavTools.IsChecked = true;
    void ShowBackups()
    {
        if (BackupList is null) return; BackupList.Children.Clear();
        var l = ToolReport() is { } r ? Backups.List(r.Serial) : [];
        foreach (var b in l) BackupList.Children.Add(new TextBlock { Text = $"{b.When:yyyy-MM-dd HH:mm}   {(b.Factory ? "Factory calibration" : "Copy made after unlocking")}", Margin = new(0, 2, 0, 2) });
        if (l.Count == 0) BackupList.Children.Add(new TextBlock { Text = "No backups yet.", Foreground = Res("Muted") });
    }
    async void Backup_Click(object s, RoutedEventArgs e)
    {
        if (ToolReport() is not { } r || _vr is null) { ToolMsg.Text = "Connect a controller first."; return; }
        ToolMsg.Text = await Job(u => u.Backup(r.Serial, r.Hand)) ?? "Backup saved."; ShowBackups();
    }
    void OpenBackups_Click(object s, RoutedEventArgs e) { Directory.CreateDirectory(Paths.Backups); Process.Start("explorer.exe", $"\"{Paths.Backups}\"").Dispose(); }
    async void Rollback_Click(object s, RoutedEventArgs e)
    {
        if (ToolReport() is not { } r) return;
        var b = Backups.List(r.Serial).FirstOrDefault(); if (b is null) { ToolMsg.Text = "There is no backup for this controller. Choose Back up now first."; return; }
        bool finger = ResetFinger.IsChecked == true; NavUnlock.IsChecked = true; UnlockMsg.Text = "Restoring. Keep the cable connected.";
        string? err = await Job(u => u.Rollback(r.Serial, r.Hand, b, finger)); RollConsent.IsChecked = false; UnlockMsg.Text = err ?? "Factory firmware restored. The battery guard is still on.";
    }
    async void Recover_Click(object s, RoutedEventArgs e)
    {
        var done = Recovery.Outcome.Restarted; ToolMsg.Text = "Restarting the controller. Keep it plugged in.";
        ToolMsg.Text = await Job(u => done = u.RecoverBootloader()) ?? (done == Recovery.Outcome.Restarted ? "The controller started normally. Nothing was written." : "The controller started normally after its hardware ID was written again.");
    }
    void Buzz_Click(object s, RoutedEventArgs e) => _link.Ask(new() { ["cmd"] = "buzz", ["hand"] = ToolSide.ToString() });
    void CalReset_Click(object s, RoutedEventArgs e)
    {
        if (ToolReport() is not { } r) return;
        try { File.Delete(Paths.Calibration(r.Serial)); } catch (IOException) { }
        _link.Ask(new() { ["cmd"] = "reloadcal", ["hand"] = r.Hand.ToString() }); _link.Ask(new() { ["cmd"] = "zero", ["hand"] = r.Hand.ToString() }); CalText.Text = "Using built-in ranges.";
    }
    async void Cal_Click(object s, RoutedEventArgs e)
    {
        if (ToolReport() is not { } r) { CalText.Text = "Connect a controller first."; return; }
        CalBtn.IsEnabled = false; CalBar.Visibility = Visibility.Visible;
        try
        {
            var poses = new List<double[]>();
            foreach (var (say, _) in FingerFit.Poses)
            {
                if (await Sample($"{poses.Count + 1} of {FingerFit.Poses.Length}. {say}", r.Hand) is not { } p) { CalText.Text = "The finger sensors did not answer. Check the cable and try again. Nothing was changed."; return; }
                poses.Add(p);
            }
            var (cal, weak) = FingerFit.Fit(poses);
            var fingers = weak.Where(FingerFit.Names.Contains).ToList(); var buttons = weak.Except(fingers).ToList();
            if (fingers.Count == 4) { CalText.Text = "No finger moved between the steps, so nothing was saved."; return; }
            cal.Save(r.Serial); _link.Ask(new() { ["cmd"] = "reloadcal", ["hand"] = r.Hand.ToString() });
            CalText.Text = "Saved for this controller." + (fingers.Count == 0 ? "" : $" Lifting your {string.Join(" and ", fingers)} looked almost the same as gripping. For better results, run it again and lift {(fingers.Count == 1 ? "that finger" : "those fingers")} further.") + (buttons.Count == 0 ? "" : $" Your thumb was not felt on {string.Join(" or ", buttons)}, so built-in ranges are used there.");
        }
        finally { CalBtn.IsEnabled = true; CalBar.Visibility = Visibility.Collapsed; }
    }
    async Task<double[]?> Sample(string text, Hand h)
    {
        var sum = new double[16]; int n = 0; var w = Stopwatch.StartNew(); const double Settle = 2.5, Total = 5;
        while (w.Elapsed.TotalSeconds < Total)
        {
            double t = w.Elapsed.TotalSeconds; CalText.Text = t < Settle ? $"{text}. Recording in {Math.Ceiling(Settle - t)}" : $"{text}. Recording"; CalBar.Value = t / Total;
            if (t >= Settle && _link.Read(out var x)) Add(h == Hand.Left ? x.Left : x.Right);
            await Task.Delay(50);
        }
        return n < 10 ? null : [.. sum.Select(v => v / n)];
        unsafe void Add(SwordHandState a) { if (a.Connected == 0) return; for (int i = 0; i < 16; i++) sum[i] += a.Raw[i]; n++; }
    }

    // ---- Page pictures for the documentation; serial numbers are hidden ----

    async Task Capture(string dir)
    {
        Directory.CreateDirectory(dir);
        foreach (var (n, name) in new[] { (NavHome, "controllers"), (NavUnlock, "unlock"), (NavView, "live"), (NavVr, "vr"), (NavTools, "tools") })
        {
            n.IsChecked = true; await Task.Delay(n == NavView ? 6000 : 700);
            if (n == NavView) File.WriteAllText(Path.Combine(dir, "fps.txt"), $"{_fps}");   // before saving pictures slows the page down
            Save(name); if (n != NavView) continue;
            foreach (var (view, yaw, pitch) in new[] { ("live-front", 180, 20), ("live-side", 75, 10) }) { View.Look(yaw, pitch); await Task.Delay(900); Save(view); }
        }
        Close();

        void Save(string name)
        {
            var bmp = new RenderTargetBitmap((int)Root.ActualWidth, (int)Root.ActualHeight, 96, 96, PixelFormats.Pbgra32); bmp.Render(Root);
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(bmp)); using var f = File.Create(Path.Combine(dir, name + ".png")); enc.Save(f);
        }
    }
}

/// <summary>Synthetic motion for screenshots and for checking both hands without two controllers. Always labelled in the window.</summary>
static class Demo
{
    public static unsafe SwordShm At(double t)
    {
        var s = new SwordShm { Magic = SwordShm.MagicValue, Version = 1 }; Hand(ref s.Left, 1, t); Hand(ref s.Right, 2, t + 1.3); return s;
    }
    static unsafe void Hand(ref SwordHandState h, byte role, double t)
    {
        h.Connected = 1; h.Role = role; h.GuardFloating = 1; h.BattMv = 3920; h.BattPct = 71; h.Reserved[0] = 3; double[] c = [.. Enumerable.Range(0, 5).Select(i => .5 - .5 * Math.Cos(t * 1.4 - i * .5))];
        for (int i = 0; i < 5; i++) h.Curl[i] = (float)c[i]; int at = (int)(t / 4.5) % 3; h.CapMenu = at == 1 ? (float)c[0] : 0; h.CapSys = at == 2 ? (float)c[0] : 0;   // the thumb visits the pad, Menu and System in turn
        var (tx, ty) = at == 0 ? (.5 * Math.Sin(t * 1.1), .4 * Math.Cos(t * .9)) : at == 1 ? (HandSkeleton.MenuX, HandSkeleton.MenuY) : (HandSkeleton.SystemX, HandSkeleton.SystemY); double sx = role == 1 ? -1 : 1;
        h.Reserved[2] = HandSkeleton.Pack(tx); h.Reserved[3] = HandSkeleton.Pack(ty); if (at == 0 && c[0] > .8) { h.BtnMask = ButtonState.PadTouch; h.PadX = (float)(tx * sx); h.PadY = (float)ty; }
        double[] d = new double[16]; d[1] = c[1] * 322; d[6] = c[2] * 535; for (int i = 9; i < 14; i++) d[i] = c[3] * 67; d[5] = d[8] = d[14] = c[4] * 70; for (int i = 0; i < 16; i++) h.Delta[i] = (short)d[i];
        for (int i = 0; i < 64; i++) { double x = i % 8 - 3.5 - tx * sx * 3.5, y = i / 8 - 3.5 + ty * 3.5; h.Cirque[i] = (short)((at == 0 ? 260 : 0) * c[0] * Math.Exp(-(x * x + y * y) / 5)); }
        var q = System.Numerics.Quaternion.CreateFromYawPitchRoll((float)(.25 * Math.Sin(t * .6)), .45f, (float)(.15 * Math.Sin(t * .9))); h.Quat[0] = q.W; h.Quat[1] = q.X; h.Quat[2] = q.Y; h.Quat[3] = q.Z;
    }
}
