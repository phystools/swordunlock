using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwordUnlock.Core;

public sealed record PadHealthEntry(DateTimeOffset? PadPauseUntilUtc, int CrashCount, string? LastRstcSr);

/// <summary>Live state of one controller. Owns MI_03. Beside SteamVR it only listens to MI_00 / MI_02, read-only.</summary>
sealed class HandWorker : IDisposable
{
    readonly TelemetryEngine _e; readonly SwordUsbDevice _dev; readonly DeviceLock _lock; readonly CancellationTokenSource _cts = new();
    readonly Thread _cap; Thread? _imuT, _btnT; CancellationTokenSource? _side;
    readonly CurlFilter[] _f = [new(), new(), new(), new(), new()];
    public string Serial => _dev.Serial; public string Instance => _dev.Instance;
    public Hand Hand { get; private set; }
    public FingerModel Fingers { get; }
    public string Status { get; private set; } = "Connecting";
    public double CapHz { get; private set; }
    public bool Failed { get; private set; }
    public bool Calm => _e.IsCalm(Serial);
    public bool Compact { get; private set; }
    public ResetCauseInfo? ResetCause { get; private set; }
    volatile bool _guardDirty = true; volatile ButtonState? _btn; ImuDecoder? _imu; long _imuAt, _capAt; volatile bool _btnOpen; byte _recenters;
    ImuCal? _cal; short[] _grid = new short[64]; double? _hoverZ; ushort[] _raw = new ushort[16]; double _menu, _sys, _pull, _squeeze; (double X, double Y) _over; readonly ThumbTracker _thumb = new(); readonly PadNoiseGuard _padGuard = new();
    BatteryInfo? _batt; bool _guardOk;
    readonly object _s = new();

    /// <param name="calm">Skips pad pictures, for a controller that dropped out recently.</param>
    public HandWorker(TelemetryEngine e, SwordUsbDevice dev, DeviceLock l, bool calm)
    {
        _ = calm; _e = e; _dev = dev; _lock = l;
        Fingers = new(FingerCal.Load(dev.Serial));
        _cap = new(CapLoop) { IsBackground = true, Name = "mi03" }; _cap.Start();
    }

    public void GuardChanged() => _guardDirty = true;
    public void Recenter() => _recenters++;

    void CapLoop()
    {
        var ct = _cts.Token;
        try
        {
            using var sh = new DebugShell(new HidDevice(_dev.Interfaces[3]));
            sh.Wake();
            if (sh.ReadResetCause() is { } rstc) { ResetCause = rstc; _e.RecordResetCause(Serial, rstc); }
            if (DeviceCache.Get(Serial) is { } known) (Hand, _cal) = known;
            else
            {
                // First sight of this controller: MI_00 is read once, and only while SteamVR does not own it.
                while (SteamVr.IsRunning()) { Status = "New controller: close SteamVR once so its hand can be identified"; if (ct.WaitHandle.WaitOne(1000)) return; }
                using var h0 = new HidDevice(_dev.Interfaces[0]);
                var cfg = WatchmanConfig.ReadOnboard(h0) ?? throw new IOException("Could not read the controller's configuration.");
                DeviceCache.Put(Serial, cfg);
                (Hand, _cal) = (WatchmanConfig.HandOf(cfg), WatchmanConfig.Imu(cfg));
            }
            if (Hand == Hand.Unknown) throw new IOException("The controller does not say which hand it is.");
            var link = new CapLink(sh);
            Compact = link.DetectCompact();
            long lastBatt = 0, rateAt = Clock.Us; int n = 0, miss = 0, since = 0, lastSeq = -1; var was = ThumbAt.Away;
            while (!ct.IsCancellationRequested)
            {
                long now = Clock.Us;
                if (now - lastBatt > 30_000_000 || lastBatt == 0) { lastBatt = now; var b = sh.ReadBattery(); lock (_s) _batt = b; }
                if (_guardDirty)
                {
                    _guardDirty = false;
                    bool ok = link.SetGuard(_e.Settings.FloatingGuard);
                    _guardOk = ok && _e.Settings.FloatingGuard;
                    Fingers.GuardApplied(ok);
                    if (ok && link.CompactSupported == true) link.PrimeScan();
                }
                bool hover = _e.Settings.Hover, calm = Calm, wantPad = hover && !calm;
                // The last picture must not leave a hovering thumb behind once hover is switched off or paused.
                if (!wantPad) { _padGuard.Reset(); lock (_s) { if (_hoverZ is not null) { _grid = new short[64]; _hoverZ = null; _over = default; } } }
                var f = link.ReadPoll(wantPad);
                Compact = link.CompactSupported == true;
                if (f is not null && f.Seq != lastSeq)
                {
                    lastSeq = f.Seq; miss = 0; n++;
                    bool onPad = _btnOpen && _btn is { } pb && (pb.Mask & (ButtonState.PadTouch | ButtonState.PadClick)) != 0;
                    double[] v = Fingers.Update(f.Raw, onPad); long t = Clock.Us;
                    lock (_s) { _raw = f.Raw; for (int i = 0; i < 4; i++) _f[i + 1].Push(v[i], t); _menu = v[4]; _sys = v[5]; _capAt = t; }
                    Status = "Live";
                }
                else if (f is null && ++miss == 8) { Status = "Finger sensors not answering"; _guardDirty = true; }
                else if (miss > 8) ct.WaitHandle.WaitOne(300);

                if (f?.Pad is { } compactGrid)
                {
                    if (wantPad)
                    {
                        bool touching = _btnOpen && _btn is { } cb && (cb.Mask & (ButtonState.PadTouch | ButtonState.PadClick)) != 0;
                        var ps = _padGuard.Process(compactGrid, touching, _e.Settings.PadNoiseGuard);
                        lock (_s) { _grid = ps.Grid; _hoverZ = ps.HoverZ; _over = ps.Center; }
                    }
                }
                else if (!Compact)
                {
                    // Legacy capscan v1: read the pad matrix via `audio peek` on the throttled schedule.
                    ThumbAt at;
                    lock (_s) at = ThumbTracker.Where(_btn, _hoverZ, _menu, _sys);
                    bool lifted = was is ThumbAt.Pad or ThumbAt.Button && at is ThumbAt.Near or ThumbAt.Away && was != at; was = at;
                    int every = calm ? 0 : TelemetryEngine.MatrixEvery(_e.WantMatrix, hover, at); since++;
                    if (every > 0 && (since >= every || lifted) && (since = 0) == 0)
                    {
                        if (sh.ReadCirque() is { } g)
                        {
                            bool touching = _btnOpen && _btn is { } cb && (cb.Mask & (ButtonState.PadTouch | ButtonState.PadClick)) != 0;
                            var ps = _padGuard.Process(g, touching, _e.Settings.PadNoiseGuard);
                            lock (_s) { _grid = ps.Grid; _hoverZ = ps.HoverZ; _over = ps.Center; }
                        }
                        // The firmware runs its shell above its own watchdog task, so it always gets a rest after this long command.
                        ct.WaitHandle.WaitOne(TelemetryEngine.PadRestMs);
                    }
                }
                if (Clock.Us - rateAt > 2_000_000) { CapHz = n * 1e6 / (Clock.Us - rateAt); rateAt = Clock.Us; n = 0; }
            }
        }
        catch (Exception ex) { Status = ex.Message; }
        finally { Failed = true; }
    }

    /// <summary>Opens or releases MI_00 / MI_02 as SteamVR stops or starts.</summary>
    public void UpdateSideChannels(bool steamVr)
    {
        if (Hand == Hand.Unknown) return;
        bool any = !steamVr || _e.Settings.Passthrough, imu = any && _cal is not null, btn = any;
        if ((_imuT is { IsAlive: true }) != imu || (_btnT is { IsAlive: true }) != btn || (any && _sideVr != steamVr))
        {
            StopSide();
            _sideVr = steamVr; _side = new(); var ct = _side.Token;
            if (imu) { _imu = LoadBias() is { } g ? new(_cal!) { Bias = g } : new(_cal!); _imuT = Listen(0, steamVr, ct, r => { if (_imu!.Feed(r)) _imuAt = Clock.Us; }); }
            // GENERIC_READ with full sharing: a listener that cannot take the interface away from SteamVR.
            if (btn) _btnT = Listen(2, steamVr, ct, r => { if (ButtonState.Parse(r) is { } b) _btn = b; });
        }
    }

    bool _sideVr;
    Thread Listen(int mi, bool readOnly, CancellationToken ct, Action<byte[]> on)
    {
        var t = new Thread(() =>
        {
            try { using var h = new HidDevice(_dev.Interfaces[mi], readOnly); if (mi == 2) _btnOpen = true; while (!ct.IsCancellationRequested) if (h.Read(100) is { } r) on(r); }
            catch (IOException) { if (mi == 2) _btnOpen = false; ct.WaitHandle.WaitOne(3000); }
        }) { IsBackground = true, Name = $"mi0{mi}" };
        t.Start(); return t;
    }

    double[]? LoadBias()
    {
        try { var v = File.ReadAllText(Paths.GyroBias(Serial)).Split(' ').Select(x => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray(); return v.Length == 3 && v.All(x => Math.Abs(x) < 0.05) ? v : null; }
        catch (Exception e) when (e is IOException or FormatException or UnauthorizedAccessException) { return null; }
    }
    void SaveBias()
    {
        if (_imu is not { Learned: > 0 } i) return;
        try { Directory.CreateDirectory(Paths.Data); File.WriteAllText(Paths.GyroBias(Serial), string.Join(' ', i.Bias.Select(x => x.ToString("R", System.Globalization.CultureInfo.InvariantCulture)))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void StopSide() { _side?.Cancel(); _imuT?.Join(4000); _btnT?.Join(4000); SaveBias(); _imu = null; _imuT = _btnT = null; _btn = null; _btnOpen = false; _imuAt = 0; }

    // Games can ask for vibration every frame. That must never hold up the loop that publishes rotation, so requests
    // go to a thread of their own and only the newest one is kept.
    Thread? _rumbleT; readonly AutoResetEvent _rumbleSet = new(false); (double S, double Hz, double Amp)? _rumble;
    public void Rumble(double seconds, double hz, double amp)
    {
        lock (_rumbleSet) _rumble = (seconds, hz, amp);
        if (_rumbleT is null)
        {
            _rumbleT = new(() =>
            {
                WaitHandle[] w = [_rumbleSet, _cts.Token.WaitHandle];
                while (WaitHandle.WaitAny(w) == 0) { (double S, double Hz, double Amp)? r; lock (_rumbleSet) { r = _rumble; _rumble = null; } if (r is { } v) Buzz(v.S, v.Hz, v.Amp); }
            }) { IsBackground = true, Name = "rumble" };
            _rumbleT.Start();
        }
        _rumbleSet.Set();
    }

    public bool Buzz(double seconds, double hz, double amp)
    {
        if (SteamVr.IsRunning() && !_e.Settings.Passthrough) return false;
        try
        {
            int period = (int)Math.Clamp(1e6 / Math.Clamp(hz <= 0 ? 160 : hz, 40, 500), 2000, 25000);
            int on = (int)Math.Clamp(period / 2 * Math.Clamp(amp, 0.05, 1), 50, 5000), off = Math.Clamp(period - on, 50, 5000);
            int count = (int)Math.Clamp(Math.Max(seconds, 0.02) * 1e6 / (on + off), 1, 200);
            byte[] p = [0, 0x8F, 7, 0, (byte)on, (byte)(on >> 8), (byte)off, (byte)(off >> 8), (byte)count, (byte)(count >> 8)];
            using var h = new HidDevice(_dev.Interfaces[2]);
            return h.SetFeature(p, 65);
        }
        catch (IOException) { return false; }
    }

    public unsafe SwordHandState Snapshot(double dt)
    {
        var s = new SwordHandState(); long now = Clock.Us;
        lock (_s)
        {
            bool live = _capAt != 0 && now - _capAt < 2_000_000, btn = _btnOpen && _btn is not null /* reports come only on change, so the last one stays true */, imu = _imuAt != 0 && now - _imuAt < 500_000;
            s.Connected = live ? (byte)1 : (byte)0; s.Role = (byte)Hand;
            s.GuardFloating = _guardOk ? (byte)1 : (byte)0; s.ThumbHoverOn = !_e.Settings.Hover ? (byte)0 : Calm ? (byte)2 : (byte)1;
            Encoding.ASCII.GetBytes(Serial.AsSpan(0, Math.Min(Serial.Length, 23)), new Span<byte>(s.Serial, 24));
            s.TimestampUs = (ulong)now;
            _f[0].Push(_thumb.Step(btn ? _btn : null, _e.Settings.Hover, _hoverZ, _over, _menu, _sys, Hand == Hand.Left, dt), now);
            s.Reserved[2] = HandSkeleton.Pack(_thumb.X); s.Reserved[3] = HandSkeleton.Pack(_thumb.Y);
            for (int i = 0; i < 5; i++) s.Curl[i] = (float)_f[i].Step(dt, now);
            // A pressed switch proves the finger is bent, even when the skin sensor reads low: a full trigger pull measured about half.
            double k = 1 - Math.Exp(-dt / .03); uint mask = btn ? _btn!.Mask : 0;
            _pull += ((mask & ButtonState.Trigger) != 0 ? k * (1 - _pull) : -k * _pull); _squeeze += ((mask & ButtonState.Grip) != 0 ? k * (.9 - _squeeze) : -k * _squeeze);
            s.Curl[1] = Math.Max(s.Curl[1], (float)_pull); s.Curl[2] = Math.Max(s.Curl[2], (float)_squeeze);
            s.CapMenu = (float)_menu; s.CapSys = (float)_sys; s.ThumbHoverZ = (float)(_hoverZ ?? 0);
            for (int i = 0; i < 16; i++) { s.Raw[i] = _raw[i]; s.Delta[i] = (short)Math.Clamp(Fingers.Delta[i], short.MinValue, short.MaxValue); }
            for (int i = 0; i < 64; i++) s.Cirque[i] = _grid[i];
            var q = imu && _imu is { } im ? im.Filter.Q : (1, 0, 0, 0);
            s.Quat[0] = (float)q.W; s.Quat[1] = (float)q.X; s.Quat[2] = (float)q.Y; s.Quat[3] = (float)q.Z;
            if (btn) { s.BtnMask = _btn!.Mask; s.PadX = _btn.PadX; s.PadY = _btn.PadY; }
            if (_batt is { } b) { s.BattMv = (ushort)b.VoltageMv; s.BattPct = (byte)Math.Clamp(b.Percent, 0, 100); }
            s.Reserved[1] = _recenters; s.Reserved[0] = (byte)((imu ? SwordHandState.ImuLive : 0) | (btn ? SwordHandState.ButtonsLive : 0));
        }
        return s;
    }

    public void Dispose() { _cts.Cancel(); StopSide(); _rumbleT?.Join(2000); _cap.Join(5000); _lock.Dispose(); }
}

/// <summary>Sleeps for a few milliseconds without Windows' usual 15.6 ms rounding.</summary>
sealed partial class FineTimer : IDisposable
{
    readonly nint _h = CreateWaitableTimerExW(0, 0, 2, 0x1F0003);
    public unsafe void Wait(int ms) { long due = -ms * 10_000L; if (_h == 0 || SetWaitableTimer(_h, &due, 0, 0, 0, 0) == 0) Thread.Sleep(ms); else WaitForSingleObject(_h, 100); }
    public void Dispose() { if (_h != 0) CloseHandle(_h); }
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial nint CreateWaitableTimerExW(nint sa, nint name, uint flags, uint access);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static unsafe partial int SetWaitableTimer(nint h, long* due, int period, nint fn, nint arg, int resume);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial uint WaitForSingleObject(nint h, uint ms);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial int CloseHandle(nint h);
}

/// <summary>The whole tracking runtime: discovery, polling, shared memory, control pipe, UDP / OSC. Hosted by the service, or by the app when no service runs.</summary>
public sealed class TelemetryEngine : IDisposable
{
    public const string PipeName = "SwordUnlockControlV1";
    /// <summary>
    /// Finger scans between two pad pictures; 0 is never. A picture costs more than a finger scan (about 160 ms), so it is read often only
    /// while a thumb hovers. A touch, or Menu and System, are tracked without it. With hover off it is never read, also not for the live view.
    /// </summary>
    public static int MatrixEvery(bool viewer, bool hover, ThumbAt at) => !hover ? 0 : at switch
    {
        ThumbAt.Near => 2, ThumbAt.Away => viewer ? 2 : 5, _ => viewer ? 4 : 0,
    };
    public const int PadRestMs = 32;

    /// <summary>
    /// A controller that crashes repeatedly parks itself in its bootloader. After a dropout, pad pictures stay off for 15 minutes
    /// (persisted atomically per serial across app/service restarts): fingers, buttons and touch keep working, only hover over the pad is lost.
    /// </summary>
    public sealed class Dropouts
    {
        public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(15);
        const long CooldownUs = 15 * 60_000_000L, ReconnectWindowUs = 8_000_000L;

        sealed class Entry { public DateTimeOffset? PadPauseUntilUtc; public int CrashCount; public string? LastRstcSr; }

        readonly object _lock = new();
        readonly string? _path;
        readonly Func<DateTimeOffset> _utcNow;
        readonly Action<string>? _log;
        readonly Dictionary<string, long> _gone = new(StringComparer.OrdinalIgnoreCase), _untilUs = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _inBoot = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

        public Dropouts(string? path = null, Func<DateTimeOffset>? utcNow = null, Action<string>? log = null)
        {
            _path = path;
            _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
            _log = log;
            Load();
        }

        public void Lost(string serial, long nowUs)
        {
            if (string.IsNullOrWhiteSpace(serial)) return;
            lock (_lock) _gone[serial] = nowUs;
        }

        public void InBootloader(string serial, long nowUs)
        {
            if (string.IsNullOrWhiteSpace(serial)) return;
            lock (_lock)
            {
                _untilUs[serial] = nowUs + CooldownUs;
                var e = GetOrAddLocked(serial);
                DateTimeOffset nowUtc = _utcNow(), untilUtc = nowUtc + Cooldown;
                if (_inBoot.Add(serial))
                {
                    e.CrashCount++;
                    e.PadPauseUntilUtc = untilUtc;
                    SaveLocked();
                    LogLocked($"[{serial}] bootloader detected: pad hover paused until {untilUtc.ToUniversalTime():O} (crash_count={e.CrashCount})");
                }
                else if (e.PadPauseUntilUtc is null || untilUtc - e.PadPauseUntilUtc.Value >= TimeSpan.FromSeconds(60))
                {
                    e.PadPauseUntilUtc = untilUtc;
                    SaveLocked();
                }
            }
        }

        /// <summary>Back within seconds means it restarted by itself; a person with a cable takes longer.</summary>
        public bool Calm(string serial, long nowUs)
        {
            if (string.IsNullOrWhiteSpace(serial)) return false;
            lock (_lock)
            {
                _inBoot.Remove(serial);
                DateTimeOffset nowUtc = _utcNow();
                if (_gone.Remove(serial, out long t) && nowUs - t < ReconnectWindowUs)
                {
                    _untilUs[serial] = nowUs + CooldownUs;
                    var e = GetOrAddLocked(serial);
                    e.CrashCount++;
                    e.PadPauseUntilUtc = nowUtc + Cooldown;
                    SaveLocked();
                    LogLocked($"[{serial}] spontaneous restart ({(nowUs - t) / 1e6:0.0}s): pad hover paused until {e.PadPauseUntilUtc.Value.ToUniversalTime():O} (crash_count={e.CrashCount})");
                }
                return IsCalmLocked(serial, nowUs, nowUtc, anchorMonotonic: true);
            }
        }

        /// <summary>Read-only check for whether the 15-minute pad-poll cooldown is still active for this serial.</summary>
        public bool IsCalm(string serial, long nowUs)
        {
            if (string.IsNullOrWhiteSpace(serial)) return false;
            lock (_lock) return IsCalmLocked(serial, nowUs, _utcNow(), anchorMonotonic: false);
        }

        public void RecordResetCause(string serial, ResetCauseInfo rstc)
        {
            if (string.IsNullOrWhiteSpace(serial)) return;
            lock (_lock)
            {
                var e = GetOrAddLocked(serial);
                bool changed = e.LastRstcSr != rstc.Hex || (_path is not null && !File.Exists(_path));
                e.LastRstcSr = rstc.Hex;
                if (changed) SaveLocked();
                bool paused = e.PadPauseUntilUtc is { } u && _utcNow() < u;
                LogLocked($"[{serial}] connect {rstc} (crash_count={e.CrashCount}, pad_paused={paused})");
            }
        }

        public PadHealthEntry? Get(string serial)
        {
            if (string.IsNullOrWhiteSpace(serial)) return null;
            lock (_lock) return _entries.TryGetValue(serial, out var e) ? new(e.PadPauseUntilUtc, e.CrashCount, e.LastRstcSr) : null;
        }

        bool IsCalmLocked(string serial, long nowUs, DateTimeOffset nowUtc, bool anchorMonotonic)
        {
            if (_untilUs.TryGetValue(serial, out long u))
            {
                if (nowUs >= u) { _untilUs.Remove(serial); return false; }
                if (_entries.TryGetValue(serial, out var cur) && cur.PadPauseUntilUtc is { } eu && nowUtc >= eu) { _untilUs.Remove(serial); return false; }
                return true;
            }
            if (_entries.TryGetValue(serial, out var persisted) && persisted.PadPauseUntilUtc is { } untilUtc)
            {
                TimeSpan rem = untilUtc - nowUtc;
                if (rem <= TimeSpan.Zero) return false;
                if (anchorMonotonic) _untilUs[serial] = nowUs + (long)(rem.TotalSeconds * 1_000_000);
                return true;
            }
            return false;
        }

        Entry GetOrAddLocked(string serial)
        {
            if (!_entries.TryGetValue(serial, out var e)) _entries[serial] = e = new();
            return e;
        }

        void Load()
        {
            if (string.IsNullOrEmpty(_path) || !File.Exists(_path)) return;
            try
            {
                var root = WatchmanConfig.Parse(File.ReadAllText(_path));
                foreach (var kv in root)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is not JsonObject o) continue;
                    DateTimeOffset? until = o["pad_pause_until_utc"] is JsonValue uv && uv.TryGetValue(out string? us)
                        && DateTimeOffset.TryParse(us, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
                        ? dt : null;
                    int count = o["crash_count"] is JsonValue cv && cv.TryGetValue(out int c) && c >= 0 ? c : 0;
                    string? rstc = o["last_rstc_sr"] is JsonValue rv && rv.TryGetValue(out string? rs) && !string.IsNullOrWhiteSpace(rs) ? rs : null;
                    _entries[kv.Key] = new Entry { PadPauseUntilUtc = until, CrashCount = count, LastRstcSr = rstc };
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
        }

        void SaveLocked()
        {
            if (string.IsNullOrEmpty(_path)) return;
            var root = new JsonObject();
            foreach (var (serial, e) in _entries.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                root[serial] = new JsonObject
                {
                    ["pad_pause_until_utc"] = e.PadPauseUntilUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                    ["crash_count"] = e.CrashCount,
                    ["last_rstc_sr"] = e.LastRstcSr,
                };
            try { Paths.WriteAtomic(_path, WatchmanConfig.ToText(root)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        void LogLocked(string msg)
        {
            Trace.WriteLine("[SwordUnlock] " + msg);
            _log?.Invoke(msg);
            if (string.IsNullOrEmpty(_path)) return;
            try
            {
                string logPath = Path.ChangeExtension(_path, ".log");
                string? dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 65536) File.Move(logPath, logPath + ".1", overwrite: true);
                File.AppendAllText(logPath, $"{_utcNow().ToUniversalTime():O} {msg}{Environment.NewLine}", Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
    readonly Dropouts _drops = new(Paths.PadHealth);
    internal bool IsCalm(string serial) => _drops.IsCalm(serial, Clock.Us);
    internal void RecordResetCause(string serial, ResetCauseInfo rstc) => _drops.RecordResetCause(serial, rstc);
    public AppSettings Settings { get; private set; } = AppSettings.Load();
    internal volatile bool WantMatrix;
    readonly DeviceLock _single; readonly CancellationTokenSource _cts = new();
    readonly Dictionary<string, HandWorker> _w = new(StringComparer.OrdinalIgnoreCase);
    readonly ShmFile _shm = ShmFile.Create(ShmFile.TelemetryName, 648), _hap = ShmFile.Create(ShmFile.HapticName, 36);
    readonly Thread _pub, _disc; int _paused; public event Action? ShutdownRequested;
    readonly UdpClient _udp = new();

    TelemetryEngine(DeviceLock l)
    {
        _single = l; _hap.InitHaptics();
        _disc = new(Discover) { IsBackground = true, Name = "discover" }; _disc.Start();
        _pub = new(Publish) { IsBackground = true, Name = "publish", Priority = ThreadPriority.AboveNormal }; _pub.Start();
        _ = Task.Run(PipeLoop);
    }

    /// <summary>Null when another process already runs the engine.</summary>
    public static TelemetryEngine? TryStart() => DeviceLock.TryAcquire("engine") is { } l ? new(l) : null;

    void Discover()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                bool vr = SteamVr.IsRunning();
                var all = Volatile.Read(ref _paused) > 0 ? [] : HidBus.Enumerate(); foreach (var b in all.Where(d => d.Bootloader)) _drops.InBootloader(b.Serial, Clock.Us);
                var devs = all.Where(d => !d.Bootloader && d.HasDebug && d.Serial != "").ToList();
                lock (_w)
                {
                    foreach (var k in _w.Where(k => k.Value.Failed || devs.All(d => d.Instance != k.Key)).Select(k => k.Key).ToList()) { if (Volatile.Read(ref _paused) == 0) _drops.Lost(_w[k].Serial, Clock.Us); _w[k].Dispose(); _w.Remove(k); }
                    foreach (var d in devs)
                        if (!_w.ContainsKey(d.Instance) && DeviceLock.TryAcquire(d.Serial) is { } l) _w[d.Instance] = new(this, d, l, _drops.Calm(d.Serial, Clock.Us));
                    foreach (var w in _w.Values) w.UpdateSideChannels(vr);
                }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException) { }
            _cts.Token.WaitHandle.WaitOne(1000);
        }
    }

    void Publish()
    {
        long prev = Clock.Us; int tick = 0; uint hl = 0, hr = 0; bool first = true; using var tickTimer = new FineTimer();
        while (!_cts.IsCancellationRequested)
        {
            tickTimer.Wait(5);
            long now = Clock.Us; double dt = Math.Clamp((now - prev) / 1e6, 0.001, 0.03); prev = now;
            var s = new SwordShm { Flags = 1 };
            HandWorker? L = null, R = null;
            if (Monitor.TryEnter(_w, 0))
                try { foreach (var w in _w.Values) if (w.Hand == Hand.Left) L ??= w; else if (w.Hand == Hand.Right) R ??= w; _last = (L, R); } finally { Monitor.Exit(_w); }
            else (L, R) = _last;
            if (L is not null) s.Left = L.Snapshot(dt);
            if (R is not null) s.Right = R.Snapshot(dt);
            _shm.Publish(s);
            var h = _hap.ReadHaptics();
            if (!first && Settings.Passthrough)
            {
                if (h.LeftCount != hl && L is not null) L.Rumble(h.LeftSeconds, h.LeftHz, h.LeftAmp);
                if (h.RightCount != hr && R is not null) R.Rumble(h.RightSeconds, h.RightHz, h.RightAmp);
            }
            hl = h.LeftCount; hr = h.RightCount; first = false;
            if ((++tick & 1) == 0 && (Settings.Udp || Settings.Osc || Settings.VrChat)) Broadcast(s);
        }
        _shm.Publish(default);
    }
    (HandWorker?, HandWorker?) _last;

    unsafe void Broadcast(in SwordShm s)
    {
        bool both = s.Left.Connected == 1 && s.Right.Connected == 1;
        foreach (var (h, name) in new[] { (s.Left, "left"), (s.Right, "right") })
        {
            if (h.Connected == 0) continue;
            try
            {
                if (Settings.Udp)
                {
                    var fingers = new JsonObject { ["thumb"] = R(h.Curl[0]), ["index"] = R(h.Curl[1]), ["middle"] = R(h.Curl[2]), ["ring"] = R(h.Curl[3]), ["pinky"] = R(h.Curl[4]), ["cap_menu"] = R(h.CapMenu), ["cap_sys"] = R(h.CapSys) };
                    var o = new JsonObject { ["hand"] = name, ["ts"] = h.TimestampUs / 1e6, ["quat"] = new JsonArray(R(h.Quat[0]), R(h.Quat[1]), R(h.Quat[2]), R(h.Quat[3])), ["btn_mask"] = h.BtnMask, ["pad_xy"] = new JsonArray(R(h.PadX), R(h.PadY)), ["battery_pct"] = (int)h.BattPct, ["battery_mv"] = (int)h.BattMv, ["fingers"] = fingers };
                    Send(9001, Encoding.UTF8.GetBytes(o.ToJsonString()));
                }
                float[] c = [h.Curl[0], h.Curl[1], h.Curl[2], h.Curl[3], h.Curl[4]];
                if (Settings.Osc)
                {
                    float[] cap = [h.CapMenu >= .35f ? 1 : 0, h.CapSys >= .35f ? 1 : 0];
                    // The original single-hand addresses stay valid when one controller is connected.
                    foreach (string root in both ? new[] { $"/sword/{name}" } : ["/sword", $"/sword/{name}"]) { Send(9000, Osc(root + "/fingers", c)); Send(9000, Osc(root + "/cap_buttons", cap)); }
                }
                if (Settings.VrChat)
                {
                    string side = name == "left" ? "Left" : "Right"; string[] f = ["Thumb", "Index", "Middle", "Ring", "Pinky"];
                    for (int i = 0; i < 5; i++) Send(9000, Osc($"/avatar/parameters/Sword{side}{f[i]}", c[i]));
                }
            }
            catch (SocketException) { }
        }
        static JsonNode R(float v) => JsonValue.Create(Math.Round((double)v, 4));
    }
    void Send(int port, byte[] b) => _udp.Send(b, b.Length, new IPEndPoint(IPAddress.Loopback, port));

    public static byte[] Osc(string addr, params float[] v)
    {
        var ms = new MemoryStream();
        void Str(string s) { ms.Write(Encoding.ASCII.GetBytes(s)); do ms.WriteByte(0); while (ms.Length % 4 != 0); }
        Str(addr); Str("," + new string('f', v.Length));
        foreach (float f in v) { byte[] b = BitConverter.GetBytes(f); Array.Reverse(b); ms.Write(b); }
        return ms.ToArray();
    }

    public void Apply(AppSettings s)
    {
        bool g = s.FloatingGuard != Settings.FloatingGuard; Settings = s; s.Save();
        if (g) lock (_w) foreach (var w in _w.Values) w.GuardChanged();
    }

    /// <summary>Handles one control request. Used by the pipe and directly by an in-process host.</summary>
    public JsonObject Handle(JsonObject q)
    {
        HandWorker? H() { string? h = (string?)q["hand"]; lock (_w) return _w.Values.FirstOrDefault(w => w.Hand.ToString().Equals(h, StringComparison.OrdinalIgnoreCase)); }
        switch ((string?)q["cmd"])
        {
            case "status":
                var hands = new JsonArray();
                lock (_w) foreach (var w in _w.Values) hands.Add((JsonNode)new JsonObject { ["hand"] = w.Hand.ToString(), ["serial"] = w.Serial, ["status"] = w.Status, ["hz"] = Math.Round(w.CapHz, 1), ["calm"] = w.Calm, ["compact"] = w.Compact, ["rstc_sr"] = w.ResetCause?.Hex, ["crash_count"] = _drops.Get(w.Serial)?.CrashCount ?? 0 });
                return new() { ["ok"] = true, ["settings"] = Settings.ToJson(), ["hands"] = hands, ["paused"] = Volatile.Read(ref _paused) > 0 };
            case "settings": Apply(AppSettings.FromJson(q["settings"] as JsonObject)); return Ok(true);
            case "matrix": WantMatrix = (bool?)q["on"] ?? false; return Ok(true);
            case "zero": H()?.Fingers.Zero(); return Ok(H() is not null);
            case "recenter": H()?.Recenter(); return Ok(H() is not null);
            case "reloadcal": { var w = H(); w?.Fingers.SetCal(FingerCal.Load(w.Serial)); return Ok(w is not null); }
            case "buzz": return Ok(H()?.Buzz(0.15, 160, 1) ?? false);
            case "shutdown": ShutdownRequested?.Invoke(); return Ok(true);
            default: return Ok(false);
        }
        static JsonObject Ok(bool b) => new() { ["ok"] = b };
    }

    /// <summary>Releases every controller until <see cref="Resume"/>; used while flashing.</summary>
    public void Pause() { Interlocked.Increment(ref _paused); lock (_w) { foreach (var w in _w.Values) w.Dispose(); _w.Clear(); } }
    public void Resume() => Interlocked.Decrement(ref _paused);

    async Task PipeLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream p;
            try { p = new(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly); }
            catch (IOException) { await Task.Delay(500); continue; }
            try { await p.WaitForConnectionAsync(_cts.Token); } catch { p.Dispose(); continue; }
            _ = Task.Run(async () =>
            {
                bool paused = false;
                try
                {
                    using (p)
                    {
                        using var r = new StreamReader(p, leaveOpen: true); using var w = new StreamWriter(p, leaveOpen: true) { AutoFlush = true };
                        while (await r.ReadLineAsync(_cts.Token) is { } line)
                        {
                            JsonObject reply;
                            try
                            {
                                var q = WatchmanConfig.Parse(line);
                                // A pause belongs to its connection, so a crashed app can never leave tracking off.
                                if ((string?)q["cmd"] == "pause") { if (!paused) { Pause(); paused = true; } reply = new() { ["ok"] = true }; }
                                else if ((string?)q["cmd"] == "resume") { if (paused) { Resume(); paused = false; } reply = new() { ["ok"] = true }; }
                                else reply = Handle(q);
                            }
                            catch (Exception e) { reply = new() { ["ok"] = false, ["error"] = e.Message }; }
                            await w.WriteLineAsync(reply.ToJsonString());
                        }
                    }
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
                finally { if (paused) Resume(); }
            });
        }
    }

    public void Dispose()
    {
        _cts.Cancel(); _pub.Join(2000); _disc.Join(6000);
        lock (_w) { foreach (var w in _w.Values) w.Dispose(); _w.Clear(); }
        _udp.Dispose(); _shm.Dispose(); _hap.Dispose(); _single.Dispose();
    }
}

/// <summary>Talks to a running service.</summary>
public sealed class ServiceClient : IDisposable
{
    readonly NamedPipeClientStream _p; readonly StreamReader _r; readonly StreamWriter _w; readonly object _l = new();
    ServiceClient(NamedPipeClientStream p) { _p = p; _r = new(p); _w = new(p) { AutoFlush = true }; }
    public static ServiceClient? Connect(int ms = 300)
    {
        var p = new NamedPipeClientStream(".", TelemetryEngine.PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        try { p.Connect(ms); return new(p); } catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException) { p.Dispose(); return null; }
    }
    public JsonObject Ask(JsonObject q) { lock (_l) { _w.WriteLine(q.ToJsonString()); return WatchmanConfig.Parse(_r.ReadLine() ?? throw new IOException("The tracking service stopped.")); } }
    public void Dispose() { try { _p.Dispose(); } catch (IOException) { } }
}
