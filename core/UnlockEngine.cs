using System.Text.Json.Nodes;

namespace SwordUnlock.Core;

public enum StepState { Pending, Running, Done, Skipped, Failed }
public enum UnlockStep { Preflight, Backup, Config, MainChip, RadioChip, FingerChip }

public sealed record ControllerReport(SwordUsbDevice Usb)
{
    public string Serial { get; init; } = Usb.Serial;
    public Hand Hand { get; init; }
    public FirmwareInfo? Firmware { get; init; }
    public ConfigInfo? Config { get; init; }
    public BatteryInfo? Battery { get; init; }
    public bool Capscan { get; init; }
    public CapStatus Cap { get; init; }
    public JsonObject? Json { get; init; }
    public string? Problem { get; init; }
    public bool Unlocked => Capscan && Firmware is { HasNrfScan: true } && Cap == CapStatus.Active && Config is { GuardOk: true, Trigger: false };
}

/// <summary>
/// Runs the verified USB unlock. Every step re-finds the controller by serial and re-checks its hand, and
/// every step is skipped when the controller already reports the finished state.
/// </summary>
public sealed class UnlockEngine(SteamVr vr, Payloads payloads, Action<string> log)
{
    public event Action<UnlockStep, StepState, string>? StepChanged;
    public event Action<CapLink.Progress>? PageProgress;
    void Set(UnlockStep s, StepState st, string msg) { StepChanged?.Invoke(s, st, msg); log($"{s}: {msg}"); }

    // ---- Read-only inspection ----

    /// <summary>Reads everything and changes nothing. Waking the power level is volatile and is what makes the configuration readable.</summary>
    public static ControllerReport Inspect(SwordUsbDevice d)
    {
        if (d.Bootloader) return new(d) { Problem = "In bootloader mode" };
        var r = new ControllerReport(d);
        using var l = DeviceLock.TryAcquire(d.Serial == "" ? d.Instance : d.Serial);
        if (l is null) return r with { Problem = "In use by the tracking service" };
        try
        {
            if (d.HasDebug)
            {
                using var sh = new DebugShell(new HidDevice(d.Interfaces[3]));
                sh.Wake();
                var fw = sh.ReadFirmware();
                bool cs = fw.IsNov2018 && sh.HasCapscan();
                r = r with { Firmware = fw, Config = sh.ReadConfig(), Battery = sh.ReadBattery(), Capscan = cs, Serial = d.Serial != "" ? d.Serial : fw.Serial, Cap = cs && fw.HasNrfScan ? new CapLink(sh).Probe() : CapStatus.Unknown };
            }
            if (SteamVr.IsRunning())
                return r with { Hand = DeviceCache.Get(r.Serial)?.hand ?? Hand.Unknown, Problem = "SteamVR is running" };
            using var h0 = new HidDevice(d.Interfaces[0]);
            var cfg = WatchmanConfig.ReadOnboard(h0);
            if (cfg is null) return r with { Problem = "Could not read the controller's configuration" };
            if (r.Serial == "") r = r with { Serial = WatchmanConfig.Serial(cfg) };
            DeviceCache.Put(r.Serial, cfg);
            return r with { Json = cfg, Hand = WatchmanConfig.HandOf(cfg) };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return r with { Problem = e.Message }; }
    }

    /// <summary>What a run would do, in order. Used by the dry run and shown before the user confirms.</summary>
    public static List<(UnlockStep Step, bool Needed, string What)> Plan(ControllerReport r, HoverMode hover) =>
    [
        (UnlockStep.Preflight, true, r.Battery is { } b ? $"Battery {b.VoltageMv} mV, {(b.OkToFlash ? "enough to flash" : $"must reach {Safety.MinFlashMv} mV first")}" : "Check SteamVR, battery and hand"),
        (UnlockStep.Backup, true, "Save this controller's own configuration"),
        (UnlockStep.Config, r.Json is null || !ConfigCurrent(r.Json, hover), "Battery guard 4208 mV, trigger off, 1000 Hz motion"),
        (UnlockStep.MainChip, !r.Capscan, "Main controller chip (ATSAMG55)"),
        (UnlockStep.RadioChip, r.Firmware is not { HasNrfScan: true }, "Radio chip (nRF52832)"),
        (UnlockStep.FingerChip, r.Cap != CapStatus.Active, "Finger-sensor chip (ATtiny1617), about 15 minutes"),
    ];

    static bool ConfigCurrent(JsonObject c, HoverMode h) => Safety.GuardApplied(c)
        && c["firmware_config"]?["trackpad_z_on"]?.ToJsonString() is { } z && double.Parse(z, System.Globalization.CultureInfo.InvariantCulture) == (h == HoverMode.Hardware ? 500 : 1200);

    // ---- Device access ----

    static SwordUsbDevice? Find(string serial) => HidBus.Enumerate().FirstOrDefault(d => !d.Bootloader && d.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase));
    static int BootCount() => HidBus.Enumerate().Count(d => d.Bootloader);

    static T Wait<T>(Func<T?> f, int ms, string fail, CancellationToken ct = default) where T : class
    {
        for (long end = Environment.TickCount64 + ms; ;)
        {
            if (f() is { } v) return v;
            if (Environment.TickCount64 > end) throw new IOException(fail);
            ct.WaitHandle.WaitOne(300); ct.ThrowIfCancellationRequested();
        }
    }

    static SwordUsbDevice WaitDebug(string serial, int ms = 25000)
    {
        var d = Wait(() => Find(serial) is { HasDebug: true } x ? x : null, ms, "The controller did not come back over USB. Unplug it, plug it in again, and re-run this step.");
        Thread.Sleep(800);
        return d;
    }

    static T WithShell<T>(string serial, Func<DebugShell, T> f)
    {
        using var sh = new DebugShell(new HidDevice(WaitDebug(serial).Interfaces[3]));
        sh.Wake();
        return f(sh);
    }

    JsonObject VerifiedOnboard(string serial, Hand hand)
    {
        WithShell(serial, _ => 0); // MI_00 only answers after PM level 0
        using var h0 = new HidDevice(WaitDebug(serial).Interfaces[0]);
        var c = WatchmanConfig.ReadOnboard(h0) ?? throw new IOException("Could not read the controller's configuration.");
        Safety.AssertIdentity(c, serial, hand);
        return c;
    }

    static void RequireSteamVrClosed() { if (SteamVr.IsRunning()) throw new InvalidOperationException("Close SteamVR before changing the controller."); }

    // ---- The guided unlock ----

    public void Run(string serial, Hand hand, HoverMode hover, CancellationToken ct)
    {
        using var held = DeviceLock.Acquire(serial);
        var cur = UnlockStep.Preflight;
        try
        {
            Set(cur, StepState.Running, "Checking the controller");
            Preflight(serial, hand);
            Set(cur, StepState.Done, "Ready");
            ct.ThrowIfCancellationRequested();

            cur = UnlockStep.Backup; Set(cur, StepState.Running, "Reading the factory calibration");
            var backup = Backup(serial, hand);
            Set(cur, StepState.Done, Path.GetFileName(backup.Path));
            ct.ThrowIfCancellationRequested();

            cur = UnlockStep.Config;
            var own = WatchmanConfig.Parse(File.ReadAllText(backup.Path));
            if (ConfigCurrent(own, hover)) Set(cur, StepState.Skipped, "Battery guard already active");
            else { Set(cur, StepState.Running, "Applying the 4208 mV battery guard"); Upload(Safety.ApplySafeConfig(own, hover), serial, hand); Set(cur, StepState.Done, "Battery guard active"); }
            ct.ThrowIfCancellationRequested();

            cur = UnlockStep.MainChip;
            if (WithShell(serial, s => s.ReadFirmware().IsNov2018 && s.HasCapscan())) Set(cur, StepState.Skipped, "Already up to date");
            else
            {
                Set(cur, StepState.Running, "Flashing, about 1 minute. Keep the cable connected");
                FlashMain(serial, FirmwarePatcher.BuildAppFw(vr.Firmware(FirmwarePatcher.AppFile), payloads), Safety.HwidUnlocked);
                WithShell(serial, s =>
                {
                    if (!s.HasCapscan()) throw new IOException("The main chip restarted without the new firmware.");
                    if (!s.ReadConfig().GuardOk) throw new IOException("The battery guard is not active after flashing. Unplug the controller and contact support before charging it.");
                    return 0;
                });
                Set(cur, StepState.Done, "Verified, battery guard active");
            }
            ct.ThrowIfCancellationRequested();

            cur = UnlockStep.RadioChip;
            if (WithShell(serial, s => s.ReadFirmware().HasNrfScan)) Set(cur, StepState.Skipped, "Already up to date");
            else
            {
                Set(cur, StepState.Running, "Flashing, about 1 minute. Keep the cable connected");
                VerifiedOnboard(serial, hand);
                RunFlash(serial, Safety.FlashTarget.Nrf52, FirmwarePatcher.BuildRadio(vr.Firmware(FirmwarePatcher.RadioFile), payloads), "radio.bin");
                Thread.Sleep(3500);
                if (!WithShell(serial, s => s.ReadFirmware().HasNrfScan)) throw new IOException("The radio chip did not report the new firmware. Run this step again.");
                Set(cur, StepState.Done, "Verified");
            }
            ct.ThrowIfCancellationRequested();

            cur = UnlockStep.FingerChip;
            WithShell(serial, s =>
            {
                var link = new CapLink(s);
                var st = link.Probe();
                if (st == CapStatus.Active) { Set(cur, StepState.Skipped, "Already up to date"); return 0; }
                if (st == CapStatus.BusyStreaming) throw new CapLink.BusyStreamingException();
                Safety.AssertBattery(s.ReadBattery());
                Set(cur, StepState.Running, $"Flashing {payloads.AttinyPages.Length / CapLink.PageSize} pages, about 15 minutes");
                link.Flash(payloads.AttinyPages, new Sync<CapLink.Progress>(p => PageProgress?.Invoke(p)), log, ct);
                int bad = 0;
                for (int ch = 1; ch <= 14; ch++) if (link.Diagnose(ch) is not { Vb: > 0 and < 1023 }) { bad++; log($"Sensor channel {ch} gave no usable reading."); }
                Set(cur, StepState.Done, bad == 0 ? "Verified, all sensors answering" : $"Verified, but {bad} sensor channels need a look");
                return 0;
            });
        }
        catch (OperationCanceledException) { Set(cur, StepState.Failed, "Stopped. Finished steps are kept, so you can continue later"); throw; }
        catch (Exception e) { Set(cur, StepState.Failed, e.Message); throw; }
    }

    sealed class Sync<T>(Action<T> a) : IProgress<T> { public void Report(T v) => a(v); }

    void Preflight(string serial, Hand hand)
    {
        RequireSteamVrClosed();
        if (hand == Hand.Unknown) throw new InvalidOperationException("Choose which hand to unlock.");
        // Checked before anything is touched: missing or altered SteamVR files should fail here, not mid-flash.
        FirmwarePatcher.BuildAppRaw(vr.Firmware(FirmwarePatcher.AppFile), payloads);
        FirmwarePatcher.BuildRadio(vr.Firmware(FirmwarePatcher.RadioFile), payloads);
        if (payloads.AttinyPages.Length == 0 || payloads.AttinyPages.Length % CapLink.PageSize != 0 || payloads.AttinyPages.Length > 0x4000 - CapLink.AppBase)
            throw new InvalidDataException("Finger-sensor firmware has an unexpected size.");
        if (BootCount() > 0) throw new InvalidOperationException("Another controller is in bootloader mode. Unplug it first.");
        var d = Find(serial) ?? throw new IOException("The controller is no longer connected.");
        if (!d.HasDebug)
        {
            // Volatile: gone after a power cycle, nothing is written to flash.
            using (var h0 = new HidDevice(d.Interfaces[0])) h0.SetFeature([0x12, 0x01]);
            Thread.Sleep(3500);
        }
        VerifiedOnboard(serial, hand);
        Safety.AssertBattery(WithShell(serial, s => s.ReadBattery()));
    }

    public BackupFile Backup(string serial, Hand hand)
    {
        string work = NewWork();
        try
        {
            // Bare file name plus working directory: the vendor console cannot take a quoted path.
            SteamVr.Run(vr.Console, [], $"serial {serial}\ndownloadconfig backup.json\nquit\n", work, 40000);
            string f = Path.Combine(work, "backup.json"), text = "";
            if (File.Exists(f)) text = File.ReadAllText(f);
            var onboard = VerifiedOnboard(serial, hand);
            try { Safety.AssertIdentity(WatchmanConfig.Parse(text), serial, hand); }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or InvalidDataException)
            {
                log("Using the direct USB copy for the backup.");
                text = WatchmanConfig.ToText(onboard);
            }
            return Backups.Save(text, serial, hand);
        }
        finally { Clean(work); }
    }

    void Upload(JsonObject cfg, string serial, Hand hand)
    {
        RequireSteamVrClosed();
        Safety.AssertUploadable(cfg, serial, hand);
        VerifiedOnboard(serial, hand);
        string work = NewWork();
        try
        {
            File.WriteAllText(Path.Combine(work, "safe.json"), WatchmanConfig.ToText(cfg));
            SteamVr.Run(vr.Console, [], $"serial {serial}\nuploadconfig safe.json\nquit\n", work, 40000, log);
        }
        finally { Clean(work); }
        Thread.Sleep(700);
        if (!Safety.GuardApplied(VerifiedOnboard(serial, hand))) throw new IOException("The controller did not keep the battery guard. Nothing was flashed.");
        // The guard only takes effect after a restart.
        WithShell(serial, s => s.Send("reset", 200));
        Thread.Sleep(3500);
        if (!WithShell(serial, s => s.ReadConfig()).GuardOk) throw new IOException("The battery guard is not active after a restart. Nothing was flashed.");
    }

    void RunFlash(string serial, Safety.FlashTarget t, byte[] image, string name)
    {
        RequireSteamVrClosed();
        Safety.AssertBattery(WithShell(serial, s => s.ReadBattery()));
        if (BootCount() > 0) throw new InvalidOperationException("Another controller is in bootloader mode. Unplug it first.");
        string work = NewWork();
        try
        {
            string f = Path.Combine(work, name); File.WriteAllBytes(f, image);
            var r = SteamVr.Run(vr.Lwu, Safety.FlashArgs(serial, t, f), null, work, 300000, log);
            log($"Updater finished with code {r.ExitCode}.");
        }
        finally { Clean(work); }
    }

    void FlashMain(string serial, byte[] fw, string hwid)
    {
        RunFlash(serial, Safety.FlashTarget.Application, fw, "app.fw");
        // A controller whose old hardware ID the new firmware does not list parks safely in the bootloader until the ID is set.
        for (long end = Environment.TickCount64 + 25000; Environment.TickCount64 < end; Thread.Sleep(500))
        {
            int boot = BootCount();
            if (boot == 1 && Find(serial) is null)
            {
                log($"Setting hardware ID {hwid}.");
                SteamVr.Run(vr.Lwu, Safety.BoardRevisionArgs(hwid), null, null, 60000, log);
                break;
            }
            if (boot > 1) throw new IOException("Two controllers are in bootloader mode. Unplug the other one, then run this step again.");
            if (boot == 0 && Find(serial) is { HasDebug: true }) { Thread.Sleep(2500); if (BootCount() == 0) break; }
        }
        WaitDebug(serial);
    }

    /// <summary>For a controller found parked in the bootloader. Only acts when it is the only one attached.</summary>
    public Recovery.Outcome RecoverBootloader()
    {
        RequireSteamVrClosed();
        return Recovery.Run(a => log($"Updater finished with code {SteamVr.Run(vr.Lwu, a, null, null, 60000, log).ExitCode}."),
            () => { var d = HidBus.Enumerate(); int boot = d.Count(x => x.Bootloader); return (boot, d.Count - boot); }, Thread.Sleep, log);
    }

    /// <summary>
    /// Returns the main chip to Valve's 2018-05-18 firmware with this controller's own calibration. The 4208 mV
    /// guard stays on: stock limits are too high for this battery.
    /// </summary>
    public void Rollback(string serial, Hand hand, BackupFile backup, bool resetFingerChip)
    {
        using var held = DeviceLock.Acquire(serial);
        byte[] stock = vr.Firmware(FirmwarePatcher.StockAppFile);
        FirmwarePatcher.VerifyStockApp(stock);
        Preflight(serial, hand);
        var safe = Safety.ApplySafeConfig(WatchmanConfig.Parse(File.ReadAllText(backup.Path)), HoverMode.TouchOnly);
        Safety.AssertUploadable(safe, serial, hand);
        Backup(serial, hand);
        if (resetFingerChip) WithShell(serial, s => { if (s.ReadFirmware() is { IsNov2018: true, HasNrfScan: true } && s.HasCapscan()) new CapLink(s).RebootToBootloader(); return 0; });
        Upload(safe, serial, hand);
        FlashMain(serial, stock, Safety.HwidStock);
        Upload(safe, serial, hand);
        log("Stock main firmware restored. The battery guard stays on.");
    }

    static string NewWork() { string d = Path.Combine(Paths.Work, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    static void Clean(string d) { try { Directory.Delete(d, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}
