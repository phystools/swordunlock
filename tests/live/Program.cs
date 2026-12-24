// Read-only checks against attached controllers. Never flashes, uploads, or enters a bootloader.
//   live inspect        print what the installer would detect and plan
//   live watch <sec>    print shared-memory telemetry from a running service
using SwordUnlock.Core;
if (args is ["watch", ..])
{
    int sec = args.Length > 1 ? int.Parse(args[1]) : 10; long end = Environment.TickCount64 + sec * 1000; ShmFile? f = null; int reads = 0, bad = 0; var seqs = new HashSet<string>();
    while (Environment.TickCount64 < end)
    {
        f ??= ShmFile.Open(ShmFile.TelemetryName); if (f is null) { Thread.Sleep(200); continue; }
        if (!f.TryRead(out var s)) { bad++; Thread.Sleep(5); continue; }
        reads++; Line("L", s.Left); Line("R", s.Right); Thread.Sleep(500);
    }
    Console.WriteLine($"reads={reads} failed={bad}");
    using var c = ServiceClient.Connect(); if (c is not null) Console.WriteLine(Redact(c.Ask(new() { ["cmd"] = "status" }).ToJsonString()));
    return 0;
}
if (args is ["share"])
{
    // Can the button and motion interfaces be opened passively while something else (SteamVR) has them?
    foreach (var d in HidBus.Enumerate().Where(d => !d.Bootloader)) foreach (int mi in new[] { 0, 2 })
        try { using var h = new HidDevice(d.Interfaces[mi], true); int n = 0; for (long end = Environment.TickCount64 + 1500; Environment.TickCount64 < end;) if (h.Read(100) is not null) n++; Console.WriteLine($"MI_0{mi}: opened read-only, {n} reports in 1.5 s, SteamVR running: {SteamVr.IsRunning()}"); }
        catch (IOException e) { Console.WriteLine($"MI_0{mi}: {e.Message}"); }
    return 0;
}
if (args is ["bench"])
{
    // Times raw finger-scan transfers, to see where the readout rate goes. Uses only the commands normal tracking uses.
    foreach (var d in HidBus.Enumerate().Where(d => !d.Bootloader && d.HasDebug))
    {
        using var only = DeviceLock.TryAcquire(d.Serial); if (only is null) { Console.WriteLine("In use by the app or service."); continue; }
        using var sh = new DebugShell(new HidDevice(d.Interfaces[3])); sh.Wake(); var link = new CapLink(sh); link.ReadFrame();
        var sw = System.Diagnostics.Stopwatch.StartNew(); double last = 0; string prev = "";
        for (int i = 0; i < 24; i++)
        {
            string t = sh.Send("audio rf 13 1 0"); double now = sw.Elapsed.TotalMilliseconds;
            var m = System.Text.RegularExpressions.Regex.Match(t, @"mbox=(\d+)->(\d+)"); string hex = string.Concat(System.Text.RegularExpressions.Regex.Matches(t, @"rx\[\d+\.\.\d+\]:((?: [0-9a-f]{2})+)").Select(x => x.Groups[1].Value)).Trim();
            int at = hex.IndexOf("ca fe 0d"); string f = at >= 0 ? hex.Substring(at, Math.Min(hex.Length - at, 45)) : "-";
            Console.WriteLine($"{now - last,6:0} ms  mbox {m.Value,-16} RF_IN {System.Text.RegularExpressions.Regex.Matches(t, "RF_IN").Count}  {f} {(f == prev ? "(same)" : "")}"); last = now; prev = f;
        }
        sw.Restart(); int ok = 0; for (int i = 0; i < 30; i++) if (link.ReadFrame() is not null) ok++; Console.WriteLine($"ReadFrame: {ok}/30 good, {ok / sw.Elapsed.TotalSeconds:0.0} Hz");
        double pad = 0; for (int i = 0; i < 6; i++) { link.ReadFrame(); link.ReadFrame(); sw.Restart(); sh.ReadCirque(); pad += sw.Elapsed.TotalMilliseconds; Thread.Sleep(TelemetryEngine.PadRestMs); } Console.WriteLine($"thumb pad matrix: {pad / 6:0} ms each");
    }
    return 0;
}
if (args is ["buttons", ..])
{
    // Untouched noise check through the same FingerModel / CapButtonGuard / PadNoiseGuard / ThumbTracker path the service uses.
    // Read-only apart from the runtime 'C' guard setting the service also sends on connect; never flashes.
    int want = args.Length > 1 ? int.Parse(args[1]) : 100;
    foreach (var d in HidBus.Enumerate().Where(d => !d.Bootloader && d.HasDebug))
    {
        using var only = DeviceLock.TryAcquire(d.Serial); if (only is null) { Console.WriteLine("In use by the app or service."); continue; }
        var known = DeviceCache.Get(d.Serial); bool left = known?.Item1 == Hand.Left;
        using var sh = new DebugShell(new HidDevice(d.Interfaces[3])); sh.Wake(); var link = new CapLink(sh) { };
        bool compact = link.DetectCompact(); bool guard = link.SetGuard(true); if (guard && link.CompactSupported == true) link.PrimeScan();
        var cal = FingerCal.Load(d.Serial); var fm = new FingerModel(cal); var pg = new PadNoiseGuard(); var tt = new ThumbTracker(); var none = new ButtonState(0, 0, 0);
        ButtonState? btn = null; bool btnOpen = false; using var stopBtn = new CancellationTokenSource();
        var btnThread = new Thread(() => { try { using var h2 = new HidDevice(d.Interfaces[2], true); btnOpen = true; while (!stopBtn.IsCancellationRequested) if (h2.Read(100) is { } r && ButtonState.Parse(r) is { } b) btn = b; } catch (IOException) { } }) { IsBackground = true };
        btnThread.Start(); Thread.Sleep(300);
        int padFrames = 0, hoverFrames = 0; double maxZ = 0;
        int frames = 0, sysOn = 0, menuOn = 0, thumbOn = 0, tries = 0, lastSeq = -1; double hz = 0; var d7 = new List<double>(); var d4 = new List<double>(); double maxSys = 0, maxMenu = 0, maxThumb = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (frames < want && tries++ < want * 4)
        {
            var f = link.ReadPoll(compact); if (f is null || f.Seq == lastSeq) continue; lastSeq = f.Seq;
            var b0 = btn ?? none; bool onPad = (b0.Mask & (ButtonState.PadTouch | ButtonState.PadClick)) != 0; if (onPad) padFrames++;
            var v = fm.Update(f.Raw, onPad); double z = 0; (double, double) c = default;
            if (f.Pad is { } grid) { var ps = pg.Process(grid, onPad); z = ps.HoverZ; c = ps.Center; if (ps.HoverActive) hoverFrames++; maxZ = Math.Max(maxZ, z); if (args is [_, _, "dump"] && frames % 10 == 0) Console.WriteLine($"   f{frames}: interference {PadView.Interference(grid)} rawCenter {PadView.Center(grid).Sum:0} guard z {ps.HoverZ:0} rejected {ps.Rejected} active {ps.HoverActive} | " + string.Join(' ', Enumerable.Range(0, 8).Select(r => string.Join(',', grid.Skip(r * 8).Take(8))))); }
            double down = tt.Step(b0, true, f.Pad is null ? null : z, c, v[4], v[5], left, 1 / 30.0);
            frames++; if (v[5] > 0) sysOn++; if (v[4] > 0) menuOn++; if (down > 0) thumbOn++;
            maxSys = Math.Max(maxSys, v[5]); maxMenu = Math.Max(maxMenu, v[4]); maxThumb = Math.Max(maxThumb, down); d7.Add(f.Raw[7]); d4.Add(f.Raw[4]);
        }
        hz = frames / sw.Elapsed.TotalSeconds; stopBtn.Cancel(); btnThread.Join(1000);
        static (double Rms, double Ptp) Stat(List<double> x) { if (x.Count == 0) return (0, 0); double m = x.Average(); return (Math.Sqrt(x.Sum(y => (y - m) * (y - m)) / x.Count), x.Max() - x.Min()); }
        var (r7, p7) = Stat(d7); var (r4, p4) = Stat(d4);
        Console.WriteLine($"{(known is null ? "?" : known.Value.Item1.ToString())} | serial LHR-<hidden> | {(compact ? "audio f" : "legacy")} | guard ack {guard} | calibrated {cal is not null} | {frames} frames @ {hz:0.0} Hz");
        Console.WriteLine($"   raw CH7 System RMS {r7:0.000} ptp {p7:0} | raw CH4 Menu RMS {r4:0.000} ptp {p4:0}");
        Console.WriteLine($"   System guard: idle_rms {fm.SystemGuard.IdleRms:0.00}, dead {fm.SystemGuard.DeadZone:0.0} | Menu guard: idle_rms {fm.MenuGuard.IdleRms:0.00}, dead {fm.MenuGuard.DeadZone:0.0}");
        Console.WriteLine($"   false System {sysOn}/{frames} (max cap_sys {maxSys:0.000}) | false Menu {menuOn}/{frames} (max cap_menu {maxMenu:0.000}) | phantom thumb {thumbOn}/{frames} (max {maxThumb:0.000})");
        Console.WriteLine($"   MI_02 open {btnOpen}, PadTouch/PadClick frames {padFrames}/{frames} | PadNoiseGuard hover-active {hoverFrames}/{frames}, max hover Z {maxZ:0}, rejected {pg.RejectedFrames}");
    }
    return 0;
}
if (args is ["guide", ..]) return Guide(args[1], args is [_, _, "dry"], args is [_, _, var only] && only != "dry" ? only.Split(',') : null);
if (args is ["buzz"])
{
    using var c = ServiceClient.Connect(2000); if (c is null) { Console.WriteLine("No service."); return 1; }
    var t = System.Diagnostics.Stopwatch.StartNew(); for (int i = 0; i < 20; i++) c.Ask(new() { ["cmd"] = "buzz", ["hand"] = "Left" }); Console.WriteLine($"one vibration command: {t.Elapsed.TotalMilliseconds / 20:0.0} ms");
    // A game rumbling at 90 Hz through shared memory must not disturb the published rotation stream.
    using (var tel = ShmFile.Open(ShmFile.TelemetryName)) using (var hap = ShmFile.Open(ShmFile.HapticName))
        foreach (bool rumble in new[] { false, true })
        {
            ulong prev = 0; double worst = 0; int n = 0; long end = Environment.TickCount64 + 3000, next = 0;
            while (Environment.TickCount64 < end)
            {
                if (rumble && Clock.Us >= next) { next = Clock.Us + 11_000; hap!.RequestLeft(0.02f, 160, 0.3f); }
                if (tel!.TryRead(out var s) && s.Left.TimestampUs != prev) { if (prev != 0) worst = Math.Max(worst, (s.Left.TimestampUs - prev) / 1000.0); prev = s.Left.TimestampUs; n++; }
                Thread.SpinWait(200);
            }
            Console.WriteLine($"rumble {(rumble ? "90 Hz" : "off")}: {n / 3} updates/s, longest gap {worst:0.0} ms");
        }
    foreach (string h in new[] { "Left", "Right" }) Console.WriteLine($"{h} vibration accepted: {c.Ask(new() { ["cmd"] = "buzz", ["hand"] = h })["ok"]}, SteamVR running: {SteamVr.IsRunning()}");
    return 0;
}
if (args is ["simulate", ..])
{
    // Publishes two fixed hands so drivers can be checked without two controllers. Refuses to run beside the service.
    using var only = DeviceLock.TryAcquire("engine"); if (only is null) { Console.WriteLine("The tracking service is running."); return 1; }
    using var f = ShmFile.Create(ShmFile.TelemetryName, 648); using var hap = ShmFile.Create(ShmFile.HapticName, 36); hap.InitHaptics();
    for (long end = Environment.TickCount64 + int.Parse(args[1]) * 1000; Environment.TickCount64 < end; Thread.Sleep(7)) Sim(f);
    var hs = hap.ReadHaptics(); Console.WriteLine($"haptic requests from games: left {hs.LeftCount} ({hs.LeftSeconds:0.00} s, {hs.LeftHz:0} Hz, {hs.LeftAmp:0.00}), right {hs.RightCount}");
    f.Publish(default); return 0;
}
foreach (var d in HidBus.Enumerate())
{
    var r = UnlockEngine.Inspect(d);
    Console.WriteLine($"{r.Hand} | {d.Mode} | serial {(r.Serial == "" ? "?" : "LHR-<hidden>")} | app {r.Firmware?.AppDate} {r.Firmware?.Hwid} | radio {r.Firmware?.Radio} | FPGA v{r.Firmware?.Fpga} | {r.Battery} | {r.Config} | capscan {r.Capscan} | finger chip {r.Cap} | unlocked {r.Unlocked} | {r.Problem}");
    foreach (var (s, need, what) in UnlockEngine.Plan(r, HoverMode.Software)) Console.WriteLine($"   {(need ? "run " : "skip")} {s}: {what}");
    if (r.Hand is Hand.Left or Hand.Right && r.Json is { } j)
    {
        var other = r.Hand == Hand.Left ? Hand.Right : Hand.Left;
        try { Safety.AssertUploadable(Safety.ApplySafeConfig(j, HoverMode.Software), r.Serial, other); Console.WriteLine("   HAND LOCK FAILED"); return 1; }
        catch (InvalidOperationException) { Console.WriteLine($"   hand lock: a {other} request is refused"); }
    }
}
return 0;
static unsafe void Sim(ShmFile f)
{
    var s = new SwordShm { Flags = 1 }; float[] l = [.1f, .2f, .5f, .8f, 1], r = [1, .9f, .6f, .3f, 0];
    s.Left.Connected = s.Right.Connected = 1; s.Left.Role = 1; s.Right.Role = 2; s.Left.TimestampUs = s.Right.TimestampUs = (ulong)Clock.Us; s.Left.BattPct = 55; s.Right.BattPct = 66;
    for (int i = 0; i < 5; i++) { s.Left.Curl[i] = l[i]; s.Right.Curl[i] = r[i]; }
    s.Left.Quat[0] = s.Right.Quat[0] = 1; s.Left.Reserved[0] = s.Right.Reserved[0] = 3; s.Right.BtnMask = ButtonState.Trigger | ButtonState.PadTouch; s.Right.PadX = .5f; s.Right.PadY = -.25f;
    // Left hand presses one control after another: nothing, Menu, pad centre, pad pushed right, grip, trigger.
    int step = Clock.Us / 100_000 % 10 < 3 ? 0 : (int)(Clock.Us / 1_000_000 % 6); const uint Click = ButtonState.PadTouch | ButtonState.PadClick;
    s.Left.BtnMask = step switch { 1 => ButtonState.Menu, 2 or 3 => Click, 4 => ButtonState.Grip, 5 => ButtonState.Trigger, _ => 0 }; s.Left.PadX = step == 3 ? .9f : .05f;
    f.Publish(s);
}
static string Redact(string s) => System.Text.RegularExpressions.Regex.Replace(s, "LHR-[0-9A-Fa-f]+", "LHR-<hidden>");
static unsafe void Line(string n, SwordHandState h)
{
    if (h.Role == 0) return;
    Console.WriteLine($"{n} conn={h.Connected} role={h.Role} guard={h.GuardFloating} curl={h.Curl[0]:0.00} {h.Curl[1]:0.00} {h.Curl[2]:0.00} {h.Curl[3]:0.00} {h.Curl[4]:0.00} menu={h.CapMenu:0.00} sys={h.CapSys:0.00} hover={h.ThumbHoverZ:0} q=({h.Quat[0]:0.000},{h.Quat[1]:0.000},{h.Quat[2]:0.000},{h.Quat[3]:0.000}) btn={h.BtnMask:x} live={h.Reserved[0]} batt={h.BattMv}mV {h.BattPct}%");
}

// Walks a person through every control and records what the tracking service saw. Read-only apart from one vibration.
static int Guide(string log, bool dry, string[]? only)
{
    using var f = ShmFile.Open(ShmFile.TelemetryName); using var c = ServiceClient.Connect(3000); if (f is null || c is null) { Console.WriteLine("The tracking service is not running."); Thread.Sleep(5000); return 1; }
    using var w = new StreamWriter(log) { AutoFlush = true }; var h = new Snap(new float[4], new float[5], new short[16], 0, 0, 0, 0, 0, 0, 0); double yaw0 = 0;
    (double Up, double Yaw) Aim() { double q0 = h.Quat[0], x = h.Quat[1], y = h.Quat[2], z = h.Quat[3]; double fx = -2 * (x * z + q0 * y), fy = -2 * (y * z - q0 * x), fz = -(1 - 2 * (x * x + y * y)); return (fy, Math.Atan2(-fx, -fz) * 180 / Math.PI); }
    double Turn() { double d = Aim().Yaw - yaw0; while (d > 180) d -= 360; while (d < -180) d += 360; return d; }
    bool On(uint m) => (h.BtnMask & m) != 0; double Fist() => (h.Curl[2] + h.Curl[3] + h.Curl[4]) / 3;
    const uint Any = ButtonState.Trigger | ButtonState.Grip | ButtonState.Menu | ButtonState.System | ButtonState.PadClick;
    (string Key, string Say, Func<bool> Done, double Hold)[] steps =
    [
        ("trigger", "Pull the TRIGGER", () => On(ButtonState.Trigger), 0), ("grip", "Squeeze the GRIP button", () => On(ButtonState.Grip), 0), ("menu", "Press the MENU button", () => On(ButtonState.Menu), 0),
        ("system", "Tap the SYSTEM button once", () => On(ButtonState.System), 0), ("padcentre", "CLICK the MIDDLE of the trackpad", () => On(ButtonState.PadClick) && Math.Sqrt(h.PadX * h.PadX + h.PadY * h.PadY) < .5, 0),
        ("padright", "CLICK the RIGHT edge of the trackpad", () => On(ButtonState.PadClick) && h.PadX > .5, 0), ("padup", "TOUCH the TOP edge of the trackpad (no click)", () => On(ButtonState.PadTouch) && !On(ButtonState.PadClick) && h.PadY > .5, .3),
        ("open", "OPEN your fingers: rest the controller on your palm, touch nothing, hold still", () => true, 4), ("fist", "CLOSE all fingers firmly around the handle", () => Fist() > .7, 1), ("point", "Lift only your INDEX finger off the trigger, keep the others closed", () => h.Curl[1] < .3 && Fist() > .5, 1),
        ("ceiling", "Point the controller at the CEILING", () => Aim().Up > .8, .3), ("forward", "Point it straight at the SCREEN, hold still", () => Math.Abs(Aim().Up) < .4, 2), ("left", "Turn it to your LEFT", () => Turn() > 50, .2),
        ("hover", "Hold your THUMB 1 cm ABOVE the middle of the trackpad without touching", () => h.Hover > 60 && !On(ButtonState.PadTouch), .5), ("thumbup", "Now lift your THUMB well away from the pad", () => h.Hover < 60 && h.Curl[0] < .15, 1),
        ("felt", "It just vibrated 3 times. Felt it? TRIGGER = yes, GRIP = no", () => On(ButtonState.Trigger | ButtonState.Grip), 0), ("hold", "HOLD the SYSTEM button for two seconds", () => On(ButtonState.System), 1.5),
    ];
    if (only is not null) steps = [.. steps.Where(x => only.Contains(x.Key))];
    if (!dry) Console.Title = "SwordUnlock button test"; Console.WriteLine("\n  Pick up the LEFT controller. Each step moves on by itself. It skips after 25 seconds.\n");
    int pass = 0, n = 0; long lastLog = 0;
    foreach (var st in steps)
    {
        n++; long t0 = Clock.Us, since = 0; uint last = 0; bool ok = false, released = false; double maxFist = 0;
        if (st.Key == "felt") for (int i = 0; i < 3; i++) { c.Ask(new() { ["cmd"] = "buzz", ["hand"] = "Left" }); Thread.Sleep(350); }
        Console.Write($"  {n,2}/{steps.Length}  {st.Say} ... ");
        while (Clock.Us - t0 < (dry ? 300_000 : 25_000_000))
        {
            Thread.Sleep(5); if (!f.TryRead(out var m)) continue; h = Snap.From(m.Left); long now = Clock.Us; maxFist = Math.Max(maxFist, Fist());
            if (h.BtnMask != last || now - lastLog > 100_000)
            {
                last = h.BtnMask; lastLog = now; var a = Aim(); var d = new System.Text.StringBuilder(); for (int i = 0; i < 16; i++) d.Append(h.Delta[i]).Append(i < 15 ? "," : "");
                w.WriteLine($"{Environment.TickCount64} {st.Key} live={h.Live} btn={h.BtnMask:x} pad={h.PadX:0.00},{h.PadY:0.00} curl={h.Curl[0]:0.00},{h.Curl[1]:0.00},{h.Curl[2]:0.00},{h.Curl[3]:0.00},{h.Curl[4]:0.00} hover={h.Hover:0} cap={h.CapMenu:0.00},{h.CapSys:0.00} up={a.Up:0.00} yaw={a.Yaw:0} d={d}");
            }
            released |= !On(Any); if (!released) continue;   // a button still held from the last step does not count
            if (!st.Done()) { since = 0; continue; }
            if (since == 0) since = now; if (now - since < st.Hold * 1e6) continue;
            ok = true; break;
        }
        if (st.Key == "open") c.Ask(new() { ["cmd"] = "zero", ["hand"] = "Left" }); if (st.Key == "forward") yaw0 = Aim().Yaw;
        string note = st.Key == "felt" && ok ? (On(ButtonState.Trigger) ? " (felt)" : " (not felt)") : ""; if (ok) pass++;
        w.WriteLine($"RESULT {st.Key} {(ok ? "ok" : "TIMEOUT")}{note} after {(Clock.Us - t0) / 1e6:0.0} s, highest fist {maxFist:0.00}"); Console.WriteLine(ok ? "OK" : "skipped");
        if (!dry) { try { Console.Beep(ok ? 1200 : 400, 80); } catch { } Thread.Sleep(400); }
    }
    Console.WriteLine($"\n  Done, {pass} of {steps.Length}. Thank you! You can put the controller down. This window closes by itself."); if (!dry) Thread.Sleep(5000);
    return 0;
}

sealed record Snap(float[] Quat, float[] Curl, short[] Delta, uint BtnMask, float PadX, float PadY, float Hover, float CapMenu, float CapSys, byte Live)
{
    public static unsafe Snap From(SwordHandState s) => new(new Span<float>(s.Quat, 4).ToArray(), new Span<float>(s.Curl, 5).ToArray(), new Span<short>(s.Delta, 16).ToArray(), s.BtnMask, s.PadX, s.PadY, s.ThumbHoverZ, s.CapMenu, s.CapSys, s.Reserved[0]);
}
