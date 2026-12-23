using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace SwordUnlock.Core;

public sealed record CapFrame(byte Seq, ushort[] Raw);

/// <summary>Result of a compact single-chunk `audio f` (fingers + rotated 8x8 pad) or `audio g` (fingers-only) poll.</summary>
public sealed record CompactFrame(byte Seq, ushort[] Raw, short[]? Pad)
{
    public CapFrame ToCapFrame() => new(Seq, Raw);
}

public enum CapStatus { Unknown, Active, Blank, BusyStreaming, NoBridge }

/// <summary>ATtiny1617 link through capscan (SAMG55) and nrfscan (nRF52832). Port of the hardware-verified host/swordunlock/flash_capsense.py.</summary>
public sealed partial class CapLink(DebugShell shell)
{
    static readonly byte[] SyncOk = [0x14, 0x10, 0xA5];
    static readonly byte[] SigOk = [0x14, 0x1E, 0x94, 0x20, 0x10, 0xA5];
    bool _primed;
    bool? _compact;

    /// <summary>Whether the attached main-chip firmware supports single-chunk `audio f` / `audio g`, or null if not yet probed.</summary>
    public bool? CompactSupported => _compact;

    /// <summary>Overridable so the simulator tests do not wait out real NVM timings.</summary>
    public Action<int> Delay { get; init; } = Thread.Sleep;

    readonly record struct Reply(byte[]? Data, uint Before, uint After, bool HasBox)
    {
        public bool FreshSince(uint mark) => !HasBox || unchecked((int)(After - mark)) > 0;
    }

    static Reply Parse(string t)
    {
        uint a = 0, b = 0; bool has = false;
        var m = Mbox().Match(t);
        if (m.Success) { a = uint.Parse(m.Groups[1].Value); b = uint.Parse(m.Groups[2].Value); has = true; }
        var r = RxLine().Matches(t);
        if (r.Count < 2) return new(null, a, b, has);
        var raw = new byte[64]; int n = 0;
        foreach (Match line in r) foreach (Capture c in line.Groups[1].Captures) if (n < 64) raw[n++] = byte.Parse(c.Value, NumberStyles.HexNumber);
        if (n < 64) return new(null, a, b, has);
        for (int i = 0; i + 48 <= 64; i++) if (raw[i] == 0xCA && raw[i + 1] == 0xFE) return new(raw[i..(i + 48)], a, b, has);
        return new(null, a, b, has);
    }

    byte[]? Xfer(int sub, int a1 = 0, int a2 = 0, int settleMs = 0)
    {
        bool Match(byte[] d) => d[2] == sub && (sub is not (12 or 20) || (d[3] == a1 && (a1 >= 0x80 || d[4] == a2)));
        var r = Parse(shell.Send($"audio rf {sub} {a1} {a2}"));
        if (r.Data is not null && r.FreshSince(r.Before) && Match(r.Data)) return r.Data;
        uint mark = r.Before;
        for (int i = 0; i < 5; i++)
        {
            if (settleMs > 0) Delay(settleMs);
            var q = Parse(shell.Send("audio rf 15 0 0"));
            if (q.Data is not null && (!r.HasBox || q.FreshSince(mark)) && Match(q.Data)) return q.Data;
            Delay(30);
        }
        return null;
    }

    byte[] Uart(params byte[] tx)
    {
        _primed = false;
        for (int i = 0; i < tx.Length; i++)
        {
            bool ok = false;
            for (int t = 0; t < 3 && !ok; t++)
                if (Xfer(12, i, tx[i]) is { } b && b[5] == 0xAA) ok = true;
            if (!ok) return [];
        }
        return Rx(Xfer(13, tx.Length, 0, 40));
    }

    static byte[] Rx(byte[]? b) => b is null ? [] : b[8..(8 + Math.Min((int)b[5], 40))];

    public int? StreamEdges() => Xfer(2)?[12 + 24];

    public string Identify() => System.Text.Encoding.ASCII.GetString(Uart((byte)'?'));

    public CapStatus Probe()
    {
        int? edges = StreamEdges();
        if (edges is null) return CapStatus.NoBridge;
        if (edges > 10) return CapStatus.BusyStreaming;
        for (int i = 0; i < 3; i++) if (Identify().Contains("CAP1617v1")) return CapStatus.Active;
        return CapStatus.Blank;
    }

    public bool SetGuard(bool floating)
    {
        byte g = floating ? (byte)1 : (byte)0;
        for (int i = 0; i < 3; i++)
        {
            byte[] r = Uart((byte)'C', 8, 0x12, 2, g);
            if (r.Length >= 6 && r[0] == 0xAA && r[1] == 0x58 && r[2] == 8 && r[3] == 0x12 && r[4] == 2 && r[5] == g) return true;
        }
        return false;
    }

    /// <summary>
    /// Auto-detects whether the attached main-chip firmware supports single-chunk `audio f` / `audio g`.
    /// Legacy capscan v1 lacks `|f|g` in the `audio` help banner and replies `Unknown capscan cmd` to `audio g`.
    /// </summary>
    public bool DetectCompact()
    {
        for (int i = 0; i < 2; i++)
        {
            string help = shell.Send("audio", 500);
            if (help.Contains("|f|g", StringComparison.Ordinal)) { _compact = true; return true; }
            if (help.Contains("CAPSCAN ", StringComparison.Ordinal)) { _compact = false; return false; }
        }
        string probe = shell.Send("audio g", 500);
        if (ParseCompactG(probe) is not null || probe.Contains("G ERR", StringComparison.Ordinal)) { _compact = true; return true; }
        _compact = false;
        return false;
    }

    /// <summary>Loads 'S' into the radio's TX buffer slot 0 so the next scan succeeds on the first attempt.</summary>
    public bool PrimeScan()
    {
        if (Xfer(12, 0, 'S') is { } p && p[5] == 0xAA) { _primed = true; return true; }
        _primed = false;
        return false;
    }

    /// <summary>One 16-channel scan via legacy `audio rf 13 1 0`. 'S' stays primed in the radio's TX buffer.</summary>
    public CapFrame? ReadFrame()
    {
        if (!_primed && !PrimeScan()) return null;
        byte[] r = Rx(Xfer(13, 1));
        var f = ParseFrame(r);
        if (f is null) _primed = false;
        return f;
    }

    /// <summary>Single-chunk (8 B) fingers-only scan (`audio g`). Downgrades only on an exact ungarbled capscan v1 refusal.</summary>
    public CapFrame? ReadCompactG(int timeoutMs = 400)
    {
        string text = shell.Send("audio g", timeoutMs);
        if (IsUnsupportedCompactReply(text, 'g')) { _compact = false; return null; }
        return ParseCompactG(text);
    }

    /// <summary>Single-chunk (8 B) fingers + tear-free 8x8 pad scan (`audio f`). Downgrades only on an exact ungarbled capscan v1 refusal.</summary>
    public CompactFrame? ReadCompactF(int timeoutMs = 400)
    {
        string text = shell.Send("audio f", timeoutMs);
        if (IsUnsupportedCompactReply(text, 'f')) { _compact = false; return null; }
        return ParseCompactF(text);
    }

    /// <summary>Single-chunk (8 B) tear-free 8x8 pad-only scan (`audio p`), zero RF/ATtiny traffic.</summary>
    public short[]? ReadCompactP(int timeoutMs = 400) => ParseCompactP(shell.Send("audio p", timeoutMs));

    /// <summary>
    /// Unified poll: uses single-chunk `audio f` (when wantPad) or `audio g` (when !wantPad) on compact-capable
    /// firmware, falling back automatically to legacy `audio rf 13 1 0` on capscan v1.
    /// </summary>
    public CompactFrame? ReadPoll(bool wantPad, int timeoutMs = 400)
    {
        if (_compact is null) DetectCompact();
        if (_compact == true)
        {
            CompactFrame? cf = wantPad
                ? ReadCompactF(timeoutMs)
                : (ReadCompactG(timeoutMs) is { } cg ? new(cg.Seq, cg.Raw, null) : null);
            if (cf is not null || _compact == true) return cf;
        }
        return ReadFrame() is { } lf ? new(lf.Seq, lf.Raw, null) : null;
    }

    /// <summary>
    /// Returns true only for an exact, ungarbled capscan v1 refusal (`Unknown capscan cmd: f` / `g`).
    /// Never downgrades on top-level `Unknown Command` (e.g. `ekaudio f`) or garbled subcommands (e.g. `audio fek`).
    /// </summary>
    public static bool IsUnsupportedCompactReply(string text, char sub)
    {
        var m = UnsupportedCompactLine().Match(text);
        if (!m.Success || char.ToLowerInvariant(m.Groups[1].Value[0]) != char.ToLowerInvariant(sub)) return false;
        string before = text[..m.Index].Trim().TrimStart('#').Trim();
        return before.Length == 0 || before.Equals($"audio {sub}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>CRC-8/SMBUS (poly=0x07, init=0x00, no reflect, no xorout), matching capscan `audio f` / `audio g`.</summary>
    public static byte Crc8(ReadOnlySpan<byte> data)
    {
        byte crc = 0;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc & 0x80) != 0 ? (byte)((crc << 1) ^ 0x07) : (byte)(crc << 1);
        }
        return crc;
    }

    /// <summary>Parses a compact `audio g` line (`G &lt;seq:2hex&gt; &lt;fingers:64hex&gt; &lt;crc8:2hex&gt;`) and verifies CRC-8.</summary>
    public static CapFrame? ParseCompactG(string text)
    {
        var m = CompactGLine().Match(text);
        if (!m.Success) return null;
        Span<byte> buf = stackalloc byte[34];
        buf[0] = (byte)'G';
        if (!TryParseHex(m.Groups[1].ValueSpan, buf.Slice(1, 1))
            || !TryParseHex(m.Groups[2].ValueSpan, buf.Slice(2, 32))) return null;
        Span<byte> crcBuf = stackalloc byte[1];
        if (!TryParseHex(m.Groups[3].ValueSpan, crcBuf) || Crc8(buf) != crcBuf[0]) return null;
        var raw = new ushort[16];
        for (int i = 0; i < 16; i++) raw[i] = BinaryPrimitives.ReadUInt16LittleEndian(buf[(2 + 2 * i)..]);
        return new(buf[1], raw);
    }

    /// <summary>
    /// Parses a compact `audio f` line (`F &lt;seq:2hex&gt; &lt;fingers:64hex&gt; &lt;pad:128hex&gt; &lt;crc8:2hex&gt;`),
    /// verifies CRC-8, restores quantized int8 pad cells (`val * 4` -&gt; int16), and rotates 90 deg CW.
    /// </summary>
    public static CompactFrame? ParseCompactF(string text)
    {
        var m = CompactFLine().Match(text);
        if (!m.Success) return null;
        Span<byte> buf = stackalloc byte[98];
        buf[0] = (byte)'F';
        if (!TryParseHex(m.Groups[1].ValueSpan, buf.Slice(1, 1))
            || !TryParseHex(m.Groups[2].ValueSpan, buf.Slice(2, 32))
            || !TryParseHex(m.Groups[3].ValueSpan, buf.Slice(34, 64))) return null;
        Span<byte> crcBuf = stackalloc byte[1];
        if (!TryParseHex(m.Groups[4].ValueSpan, crcBuf) || Crc8(buf) != crcBuf[0]) return null;
        var raw = new ushort[16];
        for (int i = 0; i < 16; i++) raw[i] = BinaryPrimitives.ReadUInt16LittleEndian(buf[(2 + 2 * i)..]);
        Span<short> unrotated = stackalloc short[64];
        for (int i = 0; i < 64; i++) unrotated[i] = (short)((sbyte)buf[34 + i] * 4);
        return new(buf[1], raw, ShellQueries.RotateCirque(unrotated));
    }

    /// <summary>
    /// Parses a compact `audio p` line (`P &lt;pad:128hex&gt; &lt;crc8:2hex&gt;`), verifies CRC-8 over `[0x50] + pad[0..63]`,
    /// restores quantized int8 pad cells (`val * 4` -&gt; int16), and rotates 90 deg CW.
    /// </summary>
    public static short[]? ParseCompactP(string text)
    {
        var m = CompactPLine().Match(text);
        if (!m.Success) return null;
        Span<byte> buf = stackalloc byte[65];
        buf[0] = (byte)'P';
        if (!TryParseHex(m.Groups[1].ValueSpan, buf.Slice(1, 64))) return null;
        Span<byte> crcBuf = stackalloc byte[1];
        if (!TryParseHex(m.Groups[2].ValueSpan, crcBuf) || Crc8(buf) != crcBuf[0]) return null;
        Span<short> unrotated = stackalloc short[64];
        for (int i = 0; i < 64; i++) unrotated[i] = (short)((sbyte)buf[1 + i] * 4);
        return ShellQueries.RotateCirque(unrotated);
    }

    static bool TryParseHex(ReadOnlySpan<char> hex, Span<byte> dst)
    {
        if (hex.Length != dst.Length * 2) return false;
        for (int i = 0; i < dst.Length; i++)
        {
            int hi = HexVal(hex[2 * i]), lo = HexVal(hex[2 * i + 1]);
            if ((hi | lo) < 0) return false;
            dst[i] = (byte)((hi << 4) | lo);
        }
        return true;
    }

    static int HexVal(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    public static CapFrame? ParseFrame(ReadOnlySpan<byte> r)
    {
        if (r.Length != 37 || r[0] != 0xAA || r[1] != 0x55 || r[3] != 16) return null;
        byte crc = 0; foreach (byte v in r[..36]) crc ^= v;
        if (crc != r[36]) return null;
        var raw = new ushort[16];
        for (int i = 0; i < 16; i++) raw[i] = BinaryPrimitives.ReadUInt16LittleEndian(r[(4 + 2 * i)..]);
        return new(r[2], raw);
    }

    public (int Va, int Vb, int Vdc)? Diagnose(int ch)
    {
        byte[] r = Uart((byte)'D', (byte)ch);
        return r.Length == 14 && r[0] == 0xAA && r[1] == 0x57
            ? (BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(4)), BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(6)), BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(8)))
            : null;
    }

    public void RebootToBootloader() => Uart((byte)'B', 0xEE, 0x55);

    // ---- STK500v1 flashing. The app region starts at 0x0800; the nRF firmware independently refuses anything lower. ----

    public const int AppBase = 0x0800, PageSize = 64;

    public sealed class BusyStreamingException() : Exception("The finger-sensor chip is stuck streaming. Remove the battery for 2 seconds, then try again.");

    public bool EnterBootloader()
    {
        if (StreamEdges() is > 10) throw new BusyStreamingException();
        bool Synced(int tries, bool nudge)
        {
            for (int i = 0; i < tries; i++)
            {
                if (Uart(0x50, 0x20).AsSpan().SequenceEqual(SyncOk) && Uart(0x75, 0x20).AsSpan().SequenceEqual(SigOk)) return true;
                if (nudge) Uart(0x20);
            }
            return false;
        }
        if (Synced(2, false)) return true;
        Xfer(5, 8, 200, 240);
        Delay(80);
        Xfer(13, 0, 0, 30);
        return Synced(4, true);
    }

    public void ExitBootloader() { Uart(0x51, 0x20); Delay(150); }

    bool Load(int idx, byte val)
    {
        for (int i = 0; i < 4; i++) if (Xfer(20, idx, val) is { } b && b[4] == val && b[5] == 0xAA) return true;
        return false;
    }

    bool LoadAddress(int byteAddr) { int w = byteAddr / 2; return Load(0xFE, (byte)w) && Load(0xFF, (byte)(w >> 8)); }

    public byte[]? ReadPage(int addr)
    {
        var page = new byte[PageSize];
        for (int half = 0; half < PageSize; half += 32)
        {
            bool ok = false;
            for (int t = 0; t < 3 && !ok; t++)
            {
                if (!LoadAddress(addr + half)) return null;
                if (Xfer(20, 0x81, 0, 50) is { } b && b[4] == 0 && b[5] == 32) { b.AsSpan(8, 32).CopyTo(page.AsSpan(half)); ok = true; }
                else Resync();
            }
            if (!ok) return null;
        }
        return page;
    }

    void Resync()
    {
        for (int i = 0; i < 3; i++) { Uart(0x20); if (Uart(0x50, 0x20).AsSpan().SequenceEqual(SyncOk)) return; }
    }

    /// <summary>Programs one page and reads all 64 bytes back; on mismatch only the differing bytes are re-sent.</summary>
    public bool ProgramPage(int addr, ReadOnlySpan<byte> page, Action<string>? log = null)
    {
        if (addr < AppBase || addr >= 0x4000 || addr % PageSize != 0 || page.Length != PageSize)
            throw new ArgumentOutOfRangeException(nameof(addr), "Refusing to program outside the application region.");
        var dirty = Enumerable.Range(0, PageSize).ToList();
        for (int attempt = 1; attempt <= 8; attempt++)
        {
            foreach (int i in dirty) if (!Load(i, page[i])) return false;
            if (!LoadAddress(addr)) return false;
            if (Xfer(20, 0x80, 0, 110) is { } b && b[4] == 0 && b[5] == 64)
            {
                byte[]? back = ReadPage(addr);
                if (back is not null)
                {
                    dirty.Clear();
                    for (int i = 0; i < PageSize; i++) if (back[i] != page[i]) dirty.Add(i);
                    if (dirty.Count == 0) return true;
                    log?.Invoke($"Page 0x{addr:x4}: {dirty.Count} bytes differ, patching (attempt {attempt}).");
                }
                else { dirty = Enumerable.Range(0, PageSize).ToList(); log?.Invoke($"Page 0x{addr:x4}: readback failed (attempt {attempt})."); }
            }
            else { dirty.Clear(); log?.Invoke($"Page 0x{addr:x4}: write not confirmed (attempt {attempt})."); Resync(); }
            Delay(80);
        }
        return false;
    }

    public sealed record Progress(int Page, int Total, bool Skipped, TimeSpan Elapsed);

    /// <summary>
    /// Programs pages in reverse order (N-1 down to 0, writing Page 0 @ 0x0800 last) so an interrupted flash on a blank
    /// chip never leaves a half-flashed entry vector at 0x0800. Pages that already match are skipped so resume picks up cleanly.
    /// </summary>
    public void Flash(byte[] image, IProgress<Progress>? progress, Action<string>? log, CancellationToken ct)
    {
        if (image.Length == 0 || image.Length % PageSize != 0) throw new ArgumentException("Firmware image is not page aligned.");
        if (!EnterBootloader()) throw new IOException("The finger-sensor chip did not enter its factory bootloader. Remove the battery for 2 seconds and try again.");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int total = image.Length / PageSize;
        for (int done = 0; done < total; done++)
        {
            ct.ThrowIfCancellationRequested();
            int pg = total - 1 - done;
            int addr = AppBase + pg * PageSize;
            var want = image.AsSpan(pg * PageSize, PageSize);
            bool same = ReadPage(addr) is { } have && want.SequenceEqual(have);
            if (!same && !ProgramPage(addr, want, log)) throw new IOException($"Page {pg + 1} of {total} (0x{addr:x4}) failed verification. Run this step again to resume; finished pages are kept.");
            progress?.Report(new(done + 1, total, same, sw.Elapsed));
        }
        ExitBootloader();
        for (int i = 0; i < 4; i++) { if (Identify().Contains("CAP1617v1")) return; Delay(80); }
        throw new IOException("All pages verified, but the new firmware did not answer. Remove the battery for 2 seconds and check again.");
    }

    [GeneratedRegex(@"mbox=(\d+)->(\d+)")] private static partial Regex Mbox();
    [GeneratedRegex(@"rx\[\d+\.\.\d+\]:(?: ([0-9a-f]{2})){32}")] private static partial Regex RxLine();
    [GeneratedRegex(@"(?:^|[\r\n])G ([0-9a-f]{2}) ([0-9a-f]{64}) ([0-9a-f]{2})(?=[ \t]*(?:[\r\n]|$))", RegexOptions.IgnoreCase)] private static partial Regex CompactGLine();
    [GeneratedRegex(@"(?:^|[\r\n])F ([0-9a-f]{2}) ([0-9a-f]{64}) ([0-9a-f]{128}) ([0-9a-f]{2})(?=[ \t]*(?:[\r\n]|$))", RegexOptions.IgnoreCase)] private static partial Regex CompactFLine();
    [GeneratedRegex(@"(?:^|[\r\n])P ([0-9a-f]{128}) ([0-9a-f]{2})(?=[ \t]*(?:[\r\n]|$))", RegexOptions.IgnoreCase)] private static partial Regex CompactPLine();
    [GeneratedRegex(@"(?:^|[\r\n])Unknown capscan cmd:[ \t]*([a-z])(?=[ \t]*(?:[\r\n]|$))", RegexOptions.IgnoreCase)] private static partial Regex UnsupportedCompactLine();
}
