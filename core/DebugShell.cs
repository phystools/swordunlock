using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SwordUnlock.Core;

/// <summary>
/// MI_03 (report 0x76) command shell. Enforces the 8-byte / 32 ms chunk rule and an allow-list, so no
/// caller can reach a protected pin, the bootloader, or any command the product does not need.
/// </summary>
public sealed partial class DebugShell(IReportPipe pipe) : IDisposable
{
    public const int ChunkBytes = 8, ChunkDelayMs = 32;
    readonly object _lock = new();

    [GeneratedRegex(@"^(|info|config|battery|power get|power set 0|reset|audio|audio info|audio f|audio g|audio p|audio rf (2|15) 0 0|audio rf 5 8 200|audio rf 12 \d{1,2} \d{1,3}|audio rf 13 \d{1,2} 0|audio rf 20 \d{1,3} \d{1,3}|audio peek 0x2001aef4 32)$")]
    private static partial Regex Allowed();

    public static bool IsAllowed(string cmd) => Allowed().IsMatch(cmd);

    public string Send(string cmd, int timeoutMs = 400)
    {
        if (!IsAllowed(cmd)) throw new InvalidOperationException($"Command '{cmd}' is blocked for hardware safety.");
        lock (_lock)
        {
            // The controller sometimes replays old characters into a new line, with SteamVR open or closed. It echoes
            // every character, so each piece is compared, and a wrong line is erased before Enter can run it.
            for (int attempt = 0; ; attempt++)
            {
                while (pipe.Read(4) is not null) { }
                byte[] raw = Encoding.ASCII.GetBytes(cmd + "\r"); bool echoes = false, bad = false; int i = 0; var line = new StringBuilder();
                bool repeat = Repeatable().IsMatch(cmd);
                // Reads send Enter with their last piece to save time. Anything that changes something is checked in full first.
                for (int n; !bad && (n = Math.Min(ChunkBytes, cmd.Length - i)) > 0 && (i + ChunkBytes < raw.Length || (!repeat && (echoes || i == 0))); i += n)
                {
                    Write(raw.AsSpan(i, n)); string got = Gap(); line.Append(got);
                    echoes |= got.Length > 0; bad = echoes && got != cmd.Substring(i, n);
                }
                if (bad) { Garbled++; Discard(line.ToString()); if (attempt < 4) continue; return ""; }
                Write(raw.AsSpan(i)); string text = Reply(timeoutMs);
                // The last piece carries Enter, so it can only be checked afterwards. Repeating is safe for these commands alone.
                if (attempt < 4 && repeat && ((echoes && !text.StartsWith(cmd[i..], StringComparison.Ordinal)) || (!echoes && SingleChunkGarbled(cmd, text)))) { Garbled++; continue; }
                return text;
            }
        }
    }

    static bool SingleChunkGarbled(string cmd, string text)
    {
        if (cmd.Length == 0 || text.Length == 0) return false;
        int nl = text.IndexOfAny(['\r', '\n']);
        if (nl < 0) return false;
        string first = text[..nl].TrimStart('#', ' ', '\t');
        if (first.Length == 0 || first.Equals(cmd, StringComparison.Ordinal)) return false;
        if (first.StartsWith("Unknown ", StringComparison.OrdinalIgnoreCase)) return false;
        return text.Contains("Unknown Command", StringComparison.Ordinal)
            || text.Contains("Unknown capscan cmd:", StringComparison.Ordinal);
    }

    /// <summary>How many damaged lines were caught and sent again.</summary>
    public int Garbled { get; private set; }

    [GeneratedRegex("^(info|config|battery|power get|audio|audio info|audio f|audio g|audio p|audio rf 12 .*|audio rf 13 1 0|audio rf 15 0 0|audio peek .*)$")]
    private static partial Regex Repeatable();

    void Write(ReadOnlySpan<byte> data) { byte[] pkt = new byte[2 + data.Length]; pkt[0] = 0x76; pkt[1] = (byte)data.Length; data.CopyTo(pkt.AsSpan(2)); pipe.Write(pkt); }

    /// <summary>The full pause every piece needs, spent listening for its echo.</summary>
    string Gap()
    {
        var sb = new StringBuilder(); long start = Stopwatch.GetTimestamp();
        for (double left; (left = ChunkDelayMs - Stopwatch.GetElapsedTime(start).TotalMilliseconds) > 0;)
            if (left > 3) { if (pipe.Read((int)left - 2) is { } p) Decode(p, sb); } else PreciseDelay((int)Math.Ceiling(left));
        while (pipe.Read(0) is { } p) Decode(p, sb);
        return sb.ToString();
    }

    /// <summary>
    /// Gets rid of a damaged line without running it. A backspace on an empty line appears to reset the controller, so
    /// the first four characters are always left; no command that changes anything is that short.
    /// </summary>
    void Discard(string echoed)
    {
        for (int left = Math.Min(LineLength(echoed) - 4, 64); left > 0; left -= ChunkBytes) { Write(Enumerable.Repeat((byte)8, Math.Min(left, ChunkBytes)).ToArray()); Gap(); }
        Write("\r"u8); Reply(200);
    }
    public static int LineLength(string echoed)
    {
        // After a stray Enter only text behind a fresh prompt is ours; anything else is still the shell's answer.
        int nl = echoed.LastIndexOf('\n'); string s = echoed[(nl + 1)..];
        if (nl >= 0) { if (!s.StartsWith('#')) return 0; s = s[1..].TrimStart(' '); }
        return s.Count(c => c >= ' ');
    }

    string Reply(int timeoutMs)
    {
        var sb = new StringBuilder();
        long end = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            int left = (int)(end - Environment.TickCount64);
            if (left <= 0) break;
            byte[]? p = pipe.Read(left);
            if (p is null) break;
            Decode(p, sb);
            if (EndsWithPrompt(sb)) break;
        }
        return sb.ToString();
    }

    static bool EndsWithPrompt(StringBuilder sb)
    {
        int i = sb.Length - 1;
        while (i >= 0 && char.IsWhiteSpace(sb[i])) i--;
        return i >= 0 && sb[i] == '#' && (i == 0 || sb[i - 1] == '\n');
    }

    static void Decode(byte[] p, StringBuilder sb)
    {
        if (p.Length < 2 || p[0] != 0x76) return;
        int n = Math.Min(p[1], p.Length - 2);
        for (int i = 0; i < n; i++) if (p[2 + i] != 0) sb.Append((char)p[2 + i]);
    }

    /// <summary>Never returns early: a short gap makes the firmware drop trailing arguments.</summary>
    static void PreciseDelay(int ms)
    {
        long end = Stopwatch.GetTimestamp() + ms * Stopwatch.Frequency / 1000;
        while (true)
        {
            long left = (end - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (left <= 0 && Stopwatch.GetTimestamp() >= end) return;
            Thread.Sleep(left > 2 ? 1 : 0);
        }
    }

    public void Dispose() => pipe.Dispose();
}

public sealed record FirmwareInfo(string Serial, string Hwid, string Board, string AppVersion, string AppDate, string Radio, int Fpga)
{
    public bool IsNov2018 => AppVersion == "0x5be6196a";
    public bool HasNrfScan => Radio == "0x5a873a13";
}

public sealed record ConfigInfo(int? ChargeLimitMv, bool? Trigger, bool? Debug, int? ZOn, int? ImuRate)
{
    public bool GuardOk => ChargeLimitMv == Safety.ChargeLimitMv;
}

public sealed record BatteryInfo(int VoltageMv, int Percent, double TempC, int CurrentMa, string Charger)
{
    public bool OkToFlash => VoltageMv >= Safety.MinFlashMv;
}

public sealed record ResetCauseInfo(uint Raw, int RstTyp)
{
    public string Hex => $"0x{Raw:x8}";
    public string TypeName => RstTyp switch
    {
        0 => "General",
        1 => "Backup",
        2 => "Watchdog",
        3 => "Software",
        4 => "User",
        _ => $"Unknown({RstTyp})",
    };
    public override string ToString() => $"RSTC_SR={Hex} (rsttyp={RstTyp}, {TypeName})";
}

/// <summary>Typed queries over the shell, tolerant of both 2018-05/06 and 2018-11 output formats.</summary>
public static partial class ShellQueries
{
    static string? G(string s, string pat) { var m = Regex.Match(s, pat, RegexOptions.IgnoreCase); return m.Success ? m.Groups[1].Value.Trim() : null; }
    static int I(string s, string pat) => int.TryParse(G(s, pat), out int v) ? v : 0;

    public static string Wake(this DebugShell sh) { sh.Send("", 200); return sh.Send("power set 0", 500); }

    public static FirmwareInfo ReadFirmware(this DebugShell sh)
    {
        for (int i = 0; ; i++)
        {
            var fw = ParseFirmware(sh.Send("info", 600));
            if (fw.AppVersion != "" || i == 2) return fw;
        }
    }

    public static FirmwareInfo ParseFirmware(string t) => new(
        G(t, @"S/N:\s*(LHR-\S+)") ?? "",
        G(t, @"(?:Hardware ID|HWID):\s*(0x[0-9a-f]+)")?.ToLowerInvariant() ?? "",
        G(t, @"(?:Hardware ID|HWID):\s*0x[0-9a-f]+\s*\(([^)]+)\)") ?? "",
        G(t, @"App(?:lication)? ver(?:sion)?:\s*(0x[0-9a-f]+)")?.ToLowerInvariant() ?? "",
        G(t, @"App(?:lication)? ver(?:sion)?:[^\r\n]*?(\d{4}-\d\d-\d\d)") ?? "",
        G(t, @"Radio ver(?:sion)?:\s*(0x[0-9a-f]+)")?.ToLowerInvariant() ?? "",
        I(t, @"FPGA ver(?:sion)?:\s*0x[0-9a-f]+\s+(\d+)"));

    public static ConfigInfo ReadConfig(this DebugShell sh)
    {
        for (int i = 0; ; i++)
        {
            string t = sh.Send("config", 1500);
            if (t.Contains("Config using") || i == 2) return ParseConfig(t);
        }
    }

    public static ConfigInfo ParseConfig(string t)
    {
        // Lines look like "36: name (0xhash) = 0:13:26.867 4208.0"; the timestamp is optional.
        int? N(string key)
        {
            var m = Regex.Match(t, @"\b" + key + @"\s+\(0x[0-9a-f]+\)\s*=\s*(?:\d+:\d\d:\d\d\.\d{3}\s+)?(-?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
            return m.Success ? (int)double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        }
        bool? B(string key)
        {
            var m = Regex.Match(t, @"\b" + key + @"\s+\(0x[0-9a-f]+\)\s*=\s*(?:\d+:\d\d:\d\d\.\d{3}\s+)?(TRUE|FALSE)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.Equals("TRUE", StringComparison.OrdinalIgnoreCase) : null;
        }
        return new(N("charge_voltage_limit_mv"), B("trigger"), B("debug"), N("trackpad_z_on"), N("imu_rate"));
    }

    public static BatteryInfo ReadBattery(this DebugShell sh)
    {
        for (int i = 0; ; i++)
        {
            var b = ParseBattery(sh.Send("battery", 800));
            if (b.VoltageMv > 0 || i == 2) return b;
        }
    }

    public static BatteryInfo ParseBattery(string t)
    {
        double temp = double.TryParse(G(t, @"external temp:\s*(-?[\d.]+)") ?? G(t, @"internal temp:\s*(-?[\d.]+)") ?? G(t, @"\btemp:\s*(-?[\d.]+)"),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
        int mv = I(t, @"\bvoltage:\s*(\d+)\s*mv"); if (mv == 0) mv = I(t, @"voltage_mv:\s*(\d+)");
        int pc = I(t, @"state of charge:\s*(\d+)"); if (pc == 0) pc = I(t, @"charge_state:\s*(\d+)");
        int ma = I(t, @"average current:\s*(-?\d+)"); if (ma == 0) ma = I(t, @"current_ma:\s*(-?\d+)");
        return new(mv, pc, temp, ma, G(t, @"charger:[\s\S]*?state:\s*([^\r\n]+)") ?? "unknown");
    }

    public static bool HasCapscan(this DebugShell sh) => sh.Send("audio", 500).Contains("CAPSCAN ", StringComparison.Ordinal);

    public static ResetCauseInfo? ReadResetCause(this DebugShell sh) => ParseResetCause(sh.Send("audio info", 500));

    public static ResetCauseInfo? ParseResetCause(string text)
    {
        var m = RstcLine().Match(text);
        if (!m.Success || !uint.TryParse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint raw)) return null;
        int typ = m.Groups[2].Success && int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed : (int)((raw >> 8) & 7u);
        return new(raw, typ);
    }

    /// <summary>Rotates the raw 8x8 Cirque matrix 90 degrees clockwise to match the physical pad.</summary>
    public static short[] RotateCirque(ReadOnlySpan<short> raw)
    {
        var g = new short[64];
        for (int r = 0; r < 8; r++) for (int c = 0; c < 8; c++) g[c * 8 + (7 - r)] = raw[r * 8 + c];
        return g;
    }

    /// <summary>Reads the processed 8x8 Cirque matrix and rotates it 90 degrees clockwise to match the physical pad.</summary>
    public static short[]? ReadCirque(this DebugShell sh) => ParseCirque(sh.Send("audio peek 0x2001aef4 32", 400));
    public static short[]? ParseCirque(string text)
    {
        var raw = new short[64]; int n = 0;
        foreach (Match line in CirqueLine().Matches(text))
            foreach (Capture w in line.Groups[1].Captures)
            {
                if (n >= 64) break;
                uint v = uint.Parse(w.Value, NumberStyles.HexNumber);
                raw[n++] = (short)(v & 0xFFFF); raw[n++] = (short)(v >> 16);
            }
        return n < 64 ? null : RotateCirque(raw);
    }

    [GeneratedRegex(@"2001a[ef][0-9a-f]{2}:(?:[ \t]+([0-9a-f]{8})\b)+", RegexOptions.IgnoreCase)]
    private static partial Regex CirqueLine();

    [GeneratedRegex(@"RSTC_SR\s*=\s*0x([0-9a-f]{1,8})(?:\s*\(\s*rsttyp\s*=\s*(\d+)\s*\))?", RegexOptions.IgnoreCase)]
    private static partial Regex RstcLine();
}
