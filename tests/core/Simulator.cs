using System.Text;
using SwordUnlock.Core;

/// <summary>Simulated MI_03 -> capscan -> nrfscan -> ATtiny1617, including the faults seen on real hardware.</summary>
sealed class SimController : IReportPipe
{
    readonly StringBuilder _cmd = new(); readonly Queue<byte[]> _out = new(); readonly byte[] _sram = new byte[130], _tx = new byte[64]; byte[] _last = new byte[48];
    uint _mbox = uint.MaxValue - 20; // wraps during the test, as uninitialised SRAM counters can
    public byte[] Flash = Enumerable.Repeat((byte)0xFF, 0x4000).ToArray();
    public short[] Pad = new short[64];
    public bool Boot, Streaming, App, Compact, InjectCompactCrcError;
    public Queue<string> ScriptedReplies = new();
    public uint? RstcSr;
    public int CorruptEvery, Programs, MaxChunk, WriteCount; public double MinGapMs = 1e9; long _lastWrite; byte _seq;
    public List<string> Commands = [];
    public List<int> ProgrammedAddrs = [];

    public void Write(ReadOnlySpan<byte> r)
    {
        WriteCount++;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_cmd.Length > 0) MinGapMs = Math.Min(MinGapMs, (now - _lastWrite) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        _lastWrite = now; MaxChunk = Math.Max(MaxChunk, r[1]);
        _cmd.Append(Encoding.ASCII.GetString(r.Slice(2, r[1])));
        if (_cmd[^1] != '\r') return;
        string c = _cmd.ToString().TrimEnd('\r'); _cmd.Clear(); Commands.Add(c);
        string text = ScriptedReplies.TryDequeue(out string? raw) ? raw : c + "\r\n" + Reply(c.Split(' ')) + "\r\n# ";
        foreach (var ch in text.Chunk(62)) { var p = new byte[64]; p[0] = 0x76; p[1] = (byte)ch.Length; Encoding.ASCII.GetBytes(ch, 0, ch.Length, p, 2); _out.Enqueue(p); }
    }
    public byte[]? Read(int ms) => _out.TryDequeue(out var p) ? p : null;
    public void Dispose() { }

    string Reply(string[] a)
    {
        if (a.Length == 1 && a[0] == "audio")
            return Compact
                ? "CAPSCAN v1 (120MHz): audio <info|edges [ms]|extpu|i2c|updi|uart|adc [n]|mpu|flash|cirque|rf <op> [arg]|peek <addr> [n]|f|g|p>"
                : "CAPSCAN v1 (120MHz): audio <info|edges [ms]|extpu|i2c|updi|uart|adc [n]|mpu|flash|cirque|rf <op> [arg]|peek <addr> [n]>";
        if (a.Length >= 2 && a[0] == "audio" && a[1] == "info")
            return "CAPSCAN v1 | MCLK=120 MHz" + (RstcSr is { } rs ? $"\r\nRSTC_SR=0x{rs:x8} (rsttyp={(rs >> 8) & 7})" : "");
        if (a.Length >= 2 && a[0] == "audio" && a[1] == "p")
        {
            if (!Compact) return "Unknown capscan cmd: p";
            byte[] pad = new byte[64];
            for (int i = 0; i < 64; i++) pad[i] = unchecked((byte)(sbyte)Math.Clamp(Pad[i] / 4, -128, 127));
            byte[] pbuf = [0x50, .. pad];
            byte pcrc = (byte)(CapLink.Crc8(pbuf) ^ (InjectCompactCrcError ? 1 : 0));
            return $"P {Convert.ToHexString(pad).ToLowerInvariant()} {pcrc:x2}";
        }
        if (a.Length >= 2 && a[0] == "audio" && a[1] is "g" or "f")
        {
            if (!Compact) return $"Unknown capscan cmd: {a[1]}";
            bool withPad = a[1] == "f";
            byte[] scan = Uart([(byte)'S']);
            if (scan.Length != 37 || scan[0] != 0xAA || scan[1] != 0x55) return withPad ? "F ERR" : "G ERR";
            byte seq = scan[2];
            byte[] fingers = scan[4..36];
            if (!withPad)
            {
                byte[] buf = [0x47, seq, .. fingers];
                byte crc = (byte)(CapLink.Crc8(buf) ^ (InjectCompactCrcError ? 1 : 0));
                return $"G {seq:x2} {Convert.ToHexString(fingers).ToLowerInvariant()} {crc:x2}";
            }
            byte[] pad = new byte[64];
            for (int i = 0; i < 64; i++) pad[i] = unchecked((byte)(sbyte)Math.Clamp(Pad[i] / 4, -128, 127));
            byte[] fbuf = [0x46, seq, .. fingers, .. pad];
            byte fcrc = (byte)(CapLink.Crc8(fbuf) ^ (InjectCompactCrcError ? 1 : 0));
            return $"F {seq:x2} {Convert.ToHexString(fingers).ToLowerInvariant()} {Convert.ToHexString(pad).ToLowerInvariant()} {fcrc:x2}";
        }
        if (a.Length >= 4 && a[0] == "audio" && a[1] == "peek" && a[2].Equals("0x2001aef4", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new StringBuilder();
            for (int row = 0; row < 8; row++)
            {
                sb.Append($"{0x2001aef4 + row * 16:x8}:");
                for (int w = 0; w < 4; w++)
                {
                    ushort lo = unchecked((ushort)Pad[row * 8 + w * 2]);
                    ushort hi = unchecked((ushort)Pad[row * 8 + w * 2 + 1]);
                    uint word = (uint)lo | ((uint)hi << 16);
                    sb.Append($" {word:x8}");
                }
                if (row < 7) sb.Append("\r\n");
            }
            return sb.ToString();
        }
        if (a.Length < 5 || a[1] != "rf") return "";
        int sub = int.Parse(a[2]), a1 = int.Parse(a[3]), a2 = int.Parse(a[4]);
        if (sub != 15) _last = Rf(sub, (byte)a1, (byte)a2);
        uint before = _mbox++; var rx = new byte[64]; _last.CopyTo(rx, 0);
        string H(int o) => string.Concat(rx.Skip(o).Take(32).Select(b => $" {b:x2}"));
        return $"RF_SEND sub={sub:x2} mbox={before}->{_mbox} len=48\r\nRF rx[0..31]:{H(0)}\r\nRF rx[32..63]:{H(32)}";
    }

    byte[] Rf(int sub, byte a1, byte a2)
    {
        var o = new byte[48]; o[0] = 0xCA; o[1] = 0xFE; o[2] = (byte)sub; o[3] = a1; o[4] = a2;
        switch (sub)
        {
            case 2: o[12 + 24] = Streaming ? (byte)99 : (byte)0; break;
            case 5: if (a1 == 8) { Boot = true; App = false; } break;
            case 12: _tx[a1] = a2; o[5] = 0xAA; break;
            case 13: var r = Uart(_tx[..a1]); o[5] = (byte)r.Length; r.CopyTo(o, 8); break;
            case 20:
                if (a1 < 64) { _sram[a1] = a2; o[5] = 0xAA; }
                else if (a1 >= 0xFE) { _sram[128 + a1 - 0xFE] = a2; o[5] = 0xAA; }
                else
                {
                    int addr = (_sram[128] | _sram[129] << 8) * 2;
                    if (!Boot) { o[4] = 2; break; }
                    if (a1 == 0x81) { o[4] = 0; o[5] = 32; Array.Copy(Flash, addr, o, 8, 32); }
                    else if (addr < 0x800) o[4] = 1;
                    else
                    {
                        Array.Copy(_sram, 0, Flash, addr, 64); o[4] = 0; o[5] = 64; Programs++; ProgrammedAddrs.Add(addr);
                        if (CorruptEvery > 0 && Programs % CorruptEvery == 0) Flash[addr + 17] ^= 0x40;
                    }
                }
                break;
        }
        return o;
    }

    byte[] Uart(byte[] t)
    {
        if (Boot)
        {
            if (t.AsSpan().SequenceEqual((byte[])[0x50, 0x20])) return [0x14, 0x10, 0xA5];
            if (t.AsSpan().SequenceEqual((byte[])[0x75, 0x20])) return [0x14, 0x1E, 0x94, 0x20, 0x10, 0xA5];
            if (t.AsSpan().SequenceEqual((byte[])[0x51, 0x20])) { Boot = false; App = Flash[0x800] != 0xFF; return [0x14, 0x10, 0xA5]; }
            return [];
        }
        if (!App) return [];
        if (t is [(byte)'?']) return "CAP1617v1\n"u8.ToArray();
        if (t is [(byte)'C', ..]) return [0xAA, 0x58, t[1], t[2], t[3], t[4]];
        if (t is [(byte)'S'])
        {
            var f = new byte[37]; f[0] = 0xAA; f[1] = 0x55; f[2] = ++_seq; f[3] = 16;
            for (int i = 0; i < 16; i++) BitConverter.TryWriteBytes(f.AsSpan(4 + 2 * i), (ushort)(9000 + i));
            for (int i = 0; i < 36; i++) f[36] ^= f[i];
            return f;
        }
        return [];
    }
}

/// <summary>A shell that echoes like the real one and, on chosen pieces, replays two stale characters over the line.</summary>
sealed class EchoShell(Func<int, bool> garble) : IReportPipe
{
    readonly StringBuilder _line = new(); readonly Queue<byte[]> _out = new(); int _piece; public List<string> Ran = [];
    public void Write(ReadOnlySpan<byte> r)
    {
        string t = Encoding.ASCII.GetString(r.Slice(2, r[1])); if (t[0] != 8 && garble(_piece++)) t = t.Length > 4 && t[^1] != '\r' ? t[..^2] + "au" : "ek" + t;
        foreach (char c in t)
            if (c == 8) { if (_line.Length == 0) throw new InvalidOperationException("backspace on an empty line resets the controller"); _line.Length--; Out("\b \b"); }
            else if (c == '\r') { string s = _line.ToString(); _line.Clear(); Ran.Add(s); Out("\r\n" + (DebugShell.IsAllowed(s) ? "ok " + s : "Unknown Command") + "\r\n# "); }
            else { _line.Append(c); Out(c.ToString()); }
    }
    void Out(string s) { foreach (var ch in s.Chunk(62)) { var p = new byte[64]; p[0] = 0x76; p[1] = (byte)ch.Length; Encoding.ASCII.GetBytes(ch, 0, ch.Length, p, 2); _out.Enqueue(p); } }
    public byte[]? Read(int ms) => _out.TryDequeue(out var p) ? p : null;
    public void Dispose() { }
}
