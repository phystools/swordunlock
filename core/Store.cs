using System.Text;
using System.Text.Json.Nodes;

namespace SwordUnlock.Core;

public static class Paths
{
    /// <summary>User data. SWORDUNLOCK_DATA redirects it, which the tests use to stay away from real files.</summary>
    public static string Data { get; } = Environment.GetEnvironmentVariable("SWORDUNLOCK_DATA") is { Length: > 0 } d ? Path.GetFullPath(d)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwordUnlock");
    public static string Backups => Path.Combine(Data, "backups");
    public static string Install => Path.Combine(Data, "app");
    public static string Work => Path.Combine(Data, "work");
    public static string Settings => Path.Combine(Data, "settings.json");
    public static string Devices => Path.Combine(Data, "devices.json");
    public static string InstallState => Path.Combine(Data, "install_state.json");
    public static string PadHealth => Path.Combine(Data, "pad_health.json");
    public static string GyroBias(string serial) => Calibration(serial) + ".gyro";
    public static string Calibration(string serial) => Path.Combine(Data, $"calibration_{Safe(serial)}.json");
    public static string Safe(string s) => string.Concat(s.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-'));

    /// <summary>Crash-safe atomic file replacement via same-directory temp file + flush + replace.</summary>
    public static void WriteAtomic(string path, string content)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(Encoding.UTF8.GetBytes(content));
                fs.Flush(flushToDisk: true);
            }
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, path, overwrite: true); return; }
                catch (Exception e) when (attempt < 3 && (e is IOException or UnauthorizedAccessException)) { Thread.Sleep(15); }
            }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}

public sealed record AppSettings
{
    public bool Hover { get; init; } = true;
    public bool PadNoiseGuard { get; init; } = true;
    public bool FloatingGuard { get; init; } = true;
    public bool Udp { get; init; }
    public bool Osc { get; init; }
    public bool VrChat { get; init; }
    /// <summary>Passively reads MI_00 and MI_02 while SteamVR runs, so games get buttons, vibration and rotation as well as fingers.</summary>
    public bool Passthrough { get; init; } = true;

    public JsonObject ToJson() => new() { ["hover"] = Hover, ["pad_noise_guard"] = PadNoiseGuard, ["floating_guard"] = FloatingGuard, ["udp"] = Udp, ["osc"] = Osc, ["vrchat"] = VrChat, ["passthrough"] = Passthrough };
    public static AppSettings FromJson(JsonObject? o)
    {
        var d = new AppSettings();
        bool B(string k, bool def) => o?[k] is JsonValue v && v.TryGetValue(out bool b) ? b : def;
        return new() { Hover = B("hover", d.Hover), PadNoiseGuard = B("pad_noise_guard", d.PadNoiseGuard), FloatingGuard = B("floating_guard", d.FloatingGuard), Udp = B("udp", false), Osc = B("osc", false), VrChat = B("vrchat", false), Passthrough = B("passthrough", d.Passthrough) };
    }
    public static AppSettings Load() { try { return FromJson(WatchmanConfig.Parse(File.ReadAllText(Paths.Settings))); } catch { return new(); } }
    public void Save() { Directory.CreateDirectory(Paths.Data); File.WriteAllText(Paths.Settings, WatchmanConfig.ToText(ToJson())); }
}

/// <summary>Remembers which hand each serial is, so the service never needs MI_00 while SteamVR owns it.</summary>
public static class DeviceCache
{
    static readonly object Lock = new();
    static JsonObject Read() { try { return WatchmanConfig.Parse(File.ReadAllText(Paths.Devices)); } catch { return []; } }

    public static (Hand hand, ImuCal? imu)? Get(string serial)
    {
        lock (Lock)
        {
            if (Read()[serial] is not JsonObject o) return null;
            var h = WatchmanConfig.HandOf(o);
            return h == Hand.Unknown ? null : (h, WatchmanConfig.Imu(o));
        }
    }

    public static void Put(string serial, JsonObject cfg)
    {
        if (serial == "" || WatchmanConfig.HandOf(cfg) == Hand.Unknown) return;
        lock (Lock)
        {
            var all = Read();
            all[serial] = new JsonObject { ["tracked_controller_role"] = (string?)cfg["tracked_controller_role"], ["model_number"] = (string?)cfg["model_number"], ["imu"] = cfg["imu"]?.DeepClone() };
            Directory.CreateDirectory(Paths.Data);
            File.WriteAllText(Paths.Devices, WatchmanConfig.ToText(all));
        }
    }
}

/// <summary>
/// Cross-process ownership of one controller's MI_03. Windows lets two programs share the interface, but
/// interleaved commands corrupt replies. A file lock also disappears by itself if the owner crashes.
/// </summary>
public sealed class DeviceLock : IDisposable
{
    readonly FileStream _fs;
    DeviceLock(FileStream fs) => _fs = fs;
    public static DeviceLock? TryAcquire(string name)
    {
        string dir = Path.Combine(Paths.Data, "locks");
        Directory.CreateDirectory(dir);
        try { return new(new FileStream(Path.Combine(dir, Paths.Safe(name) + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
    public static DeviceLock Acquire(string name, int timeoutMs = 5000)
    {
        for (long end = Environment.TickCount64 + timeoutMs; ;)
        {
            if (TryAcquire(name) is { } l) return l;
            if (Environment.TickCount64 > end) throw new IOException("Another SwordUnlock window or service is using this controller. Close it and try again.");
            Thread.Sleep(100);
        }
    }
    public void Dispose() => _fs.Dispose();
}

public sealed record BackupFile(string Path, string Serial, Hand Hand, bool Factory, DateTime When);

public static class Backups
{
    /// <summary>
    /// Saves an untouched, read-only copy. A copy only counts as "factory" when it does not already carry
    /// SwordUnlock's own settings, so an unlocked controller is never mistaken for a pristine one.
    /// </summary>
    public static BackupFile Save(string rawJson, string serial, Hand hand, string? dir = null)
    {
        var cfg = WatchmanConfig.Parse(rawJson);
        Safety.AssertIdentity(cfg, serial, hand);
        dir ??= Paths.Backups; Directory.CreateDirectory(dir);
        bool factory = !Safety.GuardApplied(cfg);
        string path = System.IO.Path.Combine(dir, $"{(factory ? "factory" : "current")}_{hand.ToString().ToLowerInvariant()}_{Paths.Safe(serial)}_{DateTime.Now:yyyyMMdd_HHmmss_fff}.json");
        File.WriteAllText(path, rawJson);
        if (File.ReadAllText(path) != rawJson) throw new IOException("The backup could not be verified on disk.");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        return new(path, serial, hand, factory, DateTime.Now);
    }

    public static List<BackupFile> List(string serial, string? dir = null)
    {
        dir ??= Paths.Backups; var l = new List<BackupFile>();
        if (!Directory.Exists(dir)) return l;
        foreach (string f in Directory.GetFiles(dir, "*.json"))
            try
            {
                var c = WatchmanConfig.Parse(File.ReadAllText(f));
                if (WatchmanConfig.Serial(c) == serial) l.Add(new(f, serial, WatchmanConfig.HandOf(c), !Safety.GuardApplied(c), File.GetLastWriteTime(f)));
            }
            catch { }
        return [.. l.OrderBy(b => !b.Factory).ThenBy(b => b.When)]; // oldest factory copy first
    }
}
