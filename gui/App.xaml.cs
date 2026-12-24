using System.Reflection;
using System.Windows;
using SwordUnlock.Core;

namespace SwordUnlock.Gui;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string[] a = e.Args;
        string? Opt(string n) { int i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
        if (a is ["--openxr-hklm", "add" or "remove", var json])
        {
            // Runs elevated, so it only ever accepts our own layer manifest.
            int rc = 1;
            if (Path.GetFileName(json) == Integration.LayerJson && Path.IsPathFullyQualified(json) && (a[1] == "remove" || File.Exists(json))) { Integration.SetMachineLayer(json, a[1] == "add"); rc = 0; }
            Shutdown(rc); return;
        }
        if (Opt("--extract") is { } to)
        {
            foreach (var (rel, data) in Assets.InstallFiles()) { string p = Path.Combine(to, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, data); }
            Shutdown(0); return;
        }
        if (Opt("--dry-run") is { } report) { File.WriteAllText(report, DryRun()); Shutdown(0); return; }
        DispatcherUnhandledException += (_, x) => { MessageBox.Show(x.Exception.Message, "SwordUnlock", MessageBoxButton.OK, MessageBoxImage.Warning); x.Handled = true; };
        new MainWindow(a.Contains("--demo"), Opt("--capture")).Show();
    }

    static string DryRun()
    {
        var sb = new System.Text.StringBuilder("SwordUnlock dry run. Nothing was changed.\n\n"); var vr = SteamVr.Locate();
        sb.AppendLine(vr is null ? "SteamVR: not found" : "SteamVR: found");
        if (vr is not null) { FirmwarePatcher.BuildAppFw(vr.Firmware(FirmwarePatcher.AppFile), Assets.Payloads); FirmwarePatcher.BuildRadio(vr.Firmware(FirmwarePatcher.RadioFile), Assets.Payloads); sb.AppendLine("Firmware images: built and checked"); }
        foreach (var d in HidBus.Enumerate())
        {
            var r = UnlockEngine.Inspect(d);
            sb.AppendLine($"\n{r.Hand} controller, unlocked: {r.Unlocked} {r.Problem}");
            foreach (var (s, need, what) in UnlockEngine.Plan(r, HoverMode.Software)) sb.AppendLine($"  {(need ? "would run" : "would skip")}: {s}, {what}");
        }
        return sb.ToString();
    }
}

static class Assets
{
    public static byte[] Get(string n)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(n) ?? throw new FileNotFoundException(n);
        var b = new byte[s.Length]; s.ReadExactly(b); return b;
    }
    static Payloads? _p;
    public static Payloads Payloads => _p ??= new(Get("capscan.bin"), Get("hook.bin"), Get("rftap_hook.bin"), Get("rfpace_hook.bin"), Get("bmvrc_hook.bin"), Get("nrfscan.bin"), Get("nrf_hook.bin"), Get("attiny1617_capsense_64p.bin"));
    public static IEnumerable<(string, byte[])> InstallFiles() =>
    [
        (Integration.ServiceExe, Get("swordunlock_service.exe")),
        (@"drivers\swordunlock\driver.vrdrivermanifest", Get("driver.vrdrivermanifest")),
        (@"drivers\swordunlock\bin\win64\driver_swordunlock.dll", Get("driver_swordunlock.dll")),
        (@"drivers\swordunlock\resources\settings\default.vrsettings", Get("default.vrsettings")),
        (@"drivers\swordunlock\resources\input\swordunlock_profile.json", Get("swordunlock_profile.json")),
        (@"openxr\swordunlock_openxr_layer.dll", Get("swordunlock_openxr_layer.dll")),
        (@"openxr\" + Integration.LayerJson, Get(Integration.LayerJson)),
        ("THIRD_PARTY_NOTICES.txt", Get("THIRD_PARTY_NOTICES.txt")),
    ];
}
