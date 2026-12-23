using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SwordUnlock.Core;

public sealed record ToolResult(int ExitCode, string Output);

public sealed class SteamVr(string root)
{
    public string Root => root;
    string Tools => Path.Combine(root, "tools", "lighthouse", "bin", "win32");
    public string Lwu => Path.Combine(Tools, "lighthouse_watchman_update.exe");
    public string Console => Path.Combine(Tools, "lighthouse_console.exe");
    public string PathReg => Path.Combine(root, "bin", "win64", "vrpathreg.exe");
    public byte[] Firmware(string name)
    {
        string p = Path.Combine(root, "tools", "lighthouse", "firmware", "watchman_v3", name);
        return File.Exists(p) ? File.ReadAllBytes(p) : throw new FileNotFoundException($"SteamVR is missing {name}. Verify SteamVR's files in Steam, then try again.");
    }
    public bool Complete => File.Exists(Lwu) && File.Exists(Console) && File.Exists(PathReg);

    static string PathRegFile => Environment.GetEnvironmentVariable("VR_PATHREG_OVERRIDE") is { Length: > 0 } o ? o
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "openvr", "openvrpaths.vrpath");

    static IEnumerable<string> FromPathReg(string key)
    {
        JsonObject o;
        try { o = WatchmanConfig.Parse(File.ReadAllText(PathRegFile)); } catch { yield break; }
        if (o[key] is JsonArray a) foreach (var n in a) if ((string?)n is { Length: > 0 } s) yield return s;
    }

    public static IReadOnlyList<string> ExternalDrivers() => [.. FromPathReg("external_drivers")];

    public static string? SettingsFile() => FromPathReg("config").FirstOrDefault() is { } d ? Path.Combine(d, "steamvr.vrsettings") : null;

    public static SteamVr? Locate()
    {
        IEnumerable<string> Candidates()
        {
            if (Environment.GetEnvironmentVariable("STEAMVR_DIR") is { Length: > 0 } e) yield return e;
            foreach (string r in FromPathReg("runtime")) yield return r;
            var steam = new[] { Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string, Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string };
            foreach (string? s in steam)
            {
                if (s is null) continue;
                yield return Path.Combine(s, "steamapps", "common", "SteamVR");
                string vdf = Path.Combine(s, "steamapps", "libraryfolders.vdf"), text = "";
                try { text = File.ReadAllText(vdf); } catch { }
                foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\"")) yield return Path.Combine(m.Groups[1].Value.Replace(@"\\", @"\"), "steamapps", "common", "SteamVR");
            }
        }
        foreach (string c in Candidates()) { try { var v = new SteamVr(Path.GetFullPath(c)); if (v.Complete) return v; } catch (ArgumentException) { } }
        return null;
    }

    public static bool IsRunning() { var p = Process.GetProcessesByName("vrserver"); foreach (var x in p) x.Dispose(); return p.Length > 0; }

    /// <summary>Runs a vendor tool. A flash in progress is never killed: on timeout we stop waiting and report.</summary>
    public static ToolResult Run(string exe, string[] args, string? stdin = null, string? cwd = null, int timeoutMs = 60000, Action<string>? log = null)
    {
        var si = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = cwd ?? Path.GetTempPath() };
        foreach (string a in args) si.ArgumentList.Add(a);
        using var p = Process.Start(si) ?? throw new IOException($"Could not start {Path.GetFileName(exe)}.");
        var sb = new System.Text.StringBuilder();
        void Line(string? s) { if (string.IsNullOrWhiteSpace(s)) return; lock (sb) sb.AppendLine(s); log?.Invoke(s.Trim()); }
        p.OutputDataReceived += (_, e) => Line(e.Data); p.ErrorDataReceived += (_, e) => Line(e.Data);
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        if (stdin is not null) p.StandardInput.Write(stdin);
        p.StandardInput.Close();
        if (!p.WaitForExit(timeoutMs)) throw new TimeoutException($"{Path.GetFileName(exe)} is still working after {timeoutMs / 1000} s. Leave the controller plugged in.");
        p.WaitForExit();
        lock (sb) return new(p.ExitCode, sb.ToString());
    }
}
