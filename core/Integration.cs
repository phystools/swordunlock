using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace SwordUnlock.Core;

/// <summary>
/// Installs and removes the SteamVR driver, OpenXR layer and autostart entry. Records what was there before,
/// so uninstalling restores it exactly instead of guessing.
/// </summary>
public sealed class Integration
{
    public const string LayerJson = "XR_API_LAYER_PHYSTOOLS_swordunlock_hand_tracking.json", ServiceExe = "swordunlock_service.exe", RunValue = "SwordUnlockService";
    public string Dir { get; init; } = Paths.Install;
    public string StateFile { get; init; } = Paths.InstallState;
    public string OpenXrKey { get; init; } = @"SOFTWARE\Khronos\OpenXR\1\ApiLayers\Implicit";
    public string RunKey { get; init; } = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    public string DriverDir => Path.Combine(Dir, "drivers", "swordunlock");
    public string LayerPath => Path.Combine(Dir, "openxr", LayerJson);
    public string ServicePath => Path.Combine(Dir, ServiceExe);

    JsonObject State() { try { return WatchmanConfig.Parse(File.ReadAllText(StateFile)); } catch { return []; } }
    void Save(JsonObject s) { Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!); File.WriteAllText(StateFile, WatchmanConfig.ToText(s)); }
    public bool Installed => File.Exists(StateFile) && File.Exists(Path.Combine(DriverDir, "driver.vrdrivermanifest"));

    /// <param name="files">Relative install path to content.</param>
    public void Install(SteamVr vr, IEnumerable<(string Path, byte[] Data)> files, bool autostart, Action<string> log)
    {
        if (SteamVr.IsRunning()) throw new InvalidOperationException("Close SteamVR first, then install the drivers.");
        foreach (var (rel, data) in files)
        {
            string p = Path.GetFullPath(Path.Combine(Dir, rel));
            if (!p.StartsWith(Path.GetFullPath(Dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Bad payload path.");
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            if (!File.Exists(p) || !File.ReadAllBytes(p).AsSpan().SequenceEqual(data)) File.WriteAllBytes(p, data);
        }
        log("Files copied.");

        var st = State();
        RegisterOpenVr(vr, st); Save(st); log("SteamVR driver registered.");
        RegisterOpenXr(st); Save(st); log("OpenXR hand-tracking layer registered.");
        using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
            if (autostart) run.SetValue(RunValue, $"\"{ServicePath}\""); else run.DeleteValue(RunValue, false);
        log(autostart ? "Tracking service starts with Windows." : "Tracking service will not start with Windows.");
    }

    void RegisterOpenVr(SteamVr vr, JsonObject st)
    {
        var r = SteamVr.Run(vr.PathReg, ["adddriver", DriverDir]);
        if (!SteamVr.ExternalDrivers().Any(Same)) throw new IOException($"SteamVR did not accept the driver. {r.Output}".Trim());

        string file = SteamVr.SettingsFile() ?? throw new IOException("SteamVR has no settings folder yet. Start SteamVR once, close it, and try again.");
        bool existed = File.Exists(file);
        byte[] before = existed ? File.ReadAllBytes(file) : [];
        JsonObject o = existed ? ParseSettings(before) : [];
        if (o["steamvr"] is JsonObject s0 && s0["activateMultipleDrivers"]?.GetValueKind() == JsonValueKind.True) return;
        if (o["steamvr"] is not JsonObject s) o["steamvr"] = s = [];
        st["settings"] ??= new JsonObject { ["file"] = file, ["existed"] = existed, ["before"] = Convert.ToBase64String(before), ["previous"] = s["activateMultipleDrivers"]?.DeepClone() };
        s["activateMultipleDrivers"] = true;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        AtomicWrite(file, WatchmanConfig.ToText(o));
        st["settings"]!["after"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
    }

    bool Same(string p) => string.Equals(Path.GetFullPath(p).TrimEnd('\\'), Path.GetFullPath(DriverDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    static JsonObject ParseSettings(byte[] b)
    {
        try { return JsonNode.Parse(b.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? b.AsSpan(3) : b, null, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject ?? []; }
        catch (JsonException) { throw new InvalidDataException("SteamVR's settings file could not be read, so it was left alone. Start SteamVR once to repair it."); }
    }
    static void AtomicWrite(string f, string text) { string t = f + ".swordunlock.tmp"; File.WriteAllText(t, text); File.Move(t, f, true); }

    void RegisterOpenXr(JsonObject st)
    {
        // Remember the first key level we had to create, so uninstall removes exactly those.
        if (st["openxr_created"] is null)
        {
            string? created = null, cur = "";
            foreach (string part in OpenXrKey.Split('\\'))
            {
                cur = cur == "" ? part : cur + "\\" + part;
                using var k = Registry.CurrentUser.OpenSubKey(cur);
                if (k is null) { created = cur; break; }
            }
            st["openxr_created"] = created ?? "";
        }
        using var key = Registry.CurrentUser.CreateSubKey(OpenXrKey);
        key.SetValue(LayerPath, 0, RegistryValueKind.DWord);
    }

    /// <summary>Machine-wide registration, for games that run as administrator. The caller must be elevated.</summary>
    public static void SetMachineLayer(string jsonPath, bool on)
    {
        const string K = @"SOFTWARE\Khronos\OpenXR\1\ApiLayers\Implicit";
        if (on) { using var k = Registry.LocalMachine.CreateSubKey(K); k.SetValue(jsonPath, 0, RegistryValueKind.DWord); }
        else { using var k = Registry.LocalMachine.OpenSubKey(K, true); k?.DeleteValue(jsonPath, false); }
    }
    public bool MachineLayerRegistered { get { using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Khronos\OpenXR\1\ApiLayers\Implicit"); return k?.GetValue(LayerPath) is not null; } }

    public void Uninstall(SteamVr? vr, Action<string> log)
    {
        if (SteamVr.IsRunning()) throw new InvalidOperationException("Close SteamVR first, then uninstall.");
        var st = State();
        if (vr is not null && SteamVr.ExternalDrivers().Any(Same))
        {
            SteamVr.Run(vr.PathReg, ["removedriver", DriverDir]);
            if (SteamVr.ExternalDrivers().Any(Same)) throw new IOException("SteamVR did not release the driver.");
            log("SteamVR driver unregistered.");
        }
        RestoreSettings(st, log);

        using (var k = Registry.CurrentUser.OpenSubKey(OpenXrKey, true)) k?.DeleteValue(LayerPath, false);
        if ((string?)st["openxr_created"] is { Length: > 0 } top) DeleteEmptyChain(OpenXrKey, top);
        log("OpenXR layer unregistered.");
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true)) run?.DeleteValue(RunValue, false);

        foreach (string d in new[] { Path.Combine(Dir, "drivers"), Path.Combine(Dir, "openxr") }) if (Directory.Exists(d)) Directory.Delete(d, true);
        foreach (string f in new[] { ServicePath, Path.Combine(Dir, "THIRD_PARTY_NOTICES.txt") }) if (File.Exists(f)) File.Delete(f);
        if (Directory.Exists(Dir) && !Directory.EnumerateFileSystemEntries(Dir).Any()) Directory.Delete(Dir);
        if (File.Exists(StateFile)) File.Delete(StateFile);
        log("Files removed. Your calibration backups were kept.");
    }

    void RestoreSettings(JsonObject st, Action<string> log)
    {
        if (st["settings"] is JsonObject s && (string?)s["file"] is { } file && File.Exists(file))
        {
            byte[] now = File.ReadAllBytes(file);
            bool existed = (bool)s["existed"]!;
            if (Convert.ToHexString(SHA256.HashData(now)) == (string?)s["after"])
            {
                if (existed) File.WriteAllBytes(file, Convert.FromBase64String((string)s["before"]!)); else File.Delete(file);
                log("SteamVR settings restored exactly."); return;
            }
            // SteamVR rewrote the file since; undo only our own keys.
            var o = ParseSettings(now);
            if (SteamVr.ExternalDrivers().Count > 0) log("Another SteamVR add-on is installed, so multiple-driver support stays on.");
            else if (o["steamvr"] is JsonObject sv)
            {
                if (s["previous"] is { } prev) sv["activateMultipleDrivers"] = prev.DeepClone(); else sv.Remove("activateMultipleDrivers");
                if (sv.Count == 0) o.Remove("steamvr");
            }
            o.Remove("driver_swordunlock");
            AtomicWrite(file, WatchmanConfig.ToText(o));
            log("SwordUnlock's SteamVR settings removed.");
        }
        else if (SteamVr.SettingsFile() is { } f && File.Exists(f))
        {
            var o = ParseSettings(File.ReadAllBytes(f));
            if (o.Remove("driver_swordunlock")) AtomicWrite(f, WatchmanConfig.ToText(o));
        }
    }

    static void DeleteEmptyChain(string leaf, string top)
    {
        for (string cur = leaf; cur.Length >= top.Length; cur = cur[..cur.LastIndexOf('\\')])
        {
            using (var k = Registry.CurrentUser.OpenSubKey(cur)) if (k is not null && (k.SubKeyCount > 0 || k.ValueCount > 0)) return;
            Registry.CurrentUser.DeleteSubKey(cur, false);
            if (!cur.Contains('\\')) return;
        }
    }
}
