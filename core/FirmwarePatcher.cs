using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace SwordUnlock.Core;

/// <summary>Open-source payloads only. Stock images always come from the user's own SteamVR folder.</summary>
public sealed record Payloads(byte[] Capscan, byte[] Hook, byte[] RfTapHook, byte[] RfPaceHook, byte[] BmVrcHook, byte[] NrfScan, byte[] NrfHook, byte[] AttinyPages);

/// <summary>In-memory equivalent of build_capscan.py and build_nrfscan.py. Needs no WSL, compiler or Python.</summary>
public static class FirmwarePatcher
{
    public const string AppFile = "watchmanv3_app_20181109_v1541806442.fw", RadioFile = "watchmanv3_module_20180216_v1518811657.fw", StockAppFile = "watchmanv3_app_20180518_v1526689969.fw";
    const uint AppCrc = 0x9DAB0665, RadioCrc = 0xDCFA3E4A, StockAppCrc = 0xF47CE9EE, Magic = 0xC0DEA1DE;

    public static uint Crc32(ReadOnlySpan<byte> d)
    {
        uint c = ~0u;
        foreach (byte b in d) { c ^= b; for (int i = 0; i < 8; i++) c = (c >> 1) ^ (0xEDB88320u & (0u - (c & 1))); }
        return ~c;
    }

    static byte[] Payload(byte[] fw, uint type, uint crc, string name)
    {
        if (fw.Length > 56)
        {
            var f = fw.AsSpan(fw.Length - 56);
            uint U(ReadOnlySpan<byte> s, int o) => BinaryPrimitives.ReadUInt32LittleEndian(s[o..]);
            uint len = U(f, 8);
            if (U(f, 0) == Magic && U(f, 4) == type && len == fw.Length - 56 && U(f, 12) == crc)
            {
                byte[] p = fw[..(int)len];
                if (Crc32(p) == crc) return p;
            }
        }
        throw new InvalidDataException($"{name} is not the exact version SwordUnlock was verified with. Verify the integrity of SteamVR's files in Steam, then try again.");
    }

    public static byte[] Inflate(byte[] z)
    {
        using var s = new ZLibStream(new MemoryStream(z), CompressionMode.Decompress);
        using var o = new MemoryStream(); s.CopyTo(o); return o.ToArray();
    }

    /// <summary>Confirms the signed stock image used for rollback is intact.</summary>
    public static void VerifyStockApp(byte[] fw) => Payload(fw, 2, StockAppCrc, StockAppFile);

    public static byte[] BuildAppRaw(byte[] stockFw, Payloads p)
    {
        const int Base = 0x00412000, Code = 0x00440680;
        byte[] stock = Inflate(Payload(stockFw, 2, AppCrc, AppFile));
        int len = (Code - Base + p.Capscan.Length + 3) & ~3;
        if (stock.Length > Code - Base || len > 201672) throw new InvalidDataException("Main controller image does not fit.");
        var raw = new byte[len]; raw.AsSpan().Fill(0xFF);
        stock.CopyTo(raw, 0);
        void Hook(int addr, byte[] patch, string expect)
        {
            var at = raw.AsSpan(addr - Base, 4);
            if (patch.Length != 4 || Convert.ToHexString(at) != expect) throw new InvalidDataException($"Unexpected code at 0x{addr:x8}.");
            patch.CopyTo(at);
        }
        Hook(0x004323B8, p.Hook, "022801DA");
        Hook(0x0041530A, p.RfTapHook, "28780026");
        Hook(0x0041FD94, p.RfPaceHook, "F5F760FD");
        Hook(0x00417D06, p.BmVrcHook, "20F004FF");
        p.Capscan.CopyTo(raw, Code - Base);
        return raw;
    }

    public static byte[] BuildAppFw(byte[] stockFw, Payloads p)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, true)) z.Write(BuildAppRaw(stockFw, p));
        int len = (int)ms.Length;
        uint crc = Crc32(ms.ToArray());
        Span<byte> f = stackalloc byte[56]; f.Clear();
        uint[] h = [Magic, 2, (uint)len, crc, 0];
        for (int i = 0; i < 5; i++) BinaryPrimitives.WriteUInt32LittleEndian(f[(4 * i)..], h[i]);
        Encoding.ASCII.GetBytes("2018-11-09 15:34:02", f[20..]);
        ms.Write(f);
        return ms.ToArray();
    }

    /// <summary>Raw .bin: lighthouse_watchman_update appends its own footer for the nrf52 target.</summary>
    public static byte[] BuildRadio(byte[] stockFw, Payloads p)
    {
        const int Base = 0x1000, HookOff = 0x5B56 - Base, Code = 0x6850 - Base;
        byte[] stock = Payload(stockFw, 6, RadioCrc, RadioFile);
        if (stock.Length > Code || p.NrfHook.Length != 8 || p.NrfScan.Length > 0x3000) throw new InvalidDataException("Radio image does not fit.");
        var raw = new byte[(Code + p.NrfScan.Length + 15) & ~15]; raw.AsSpan().Fill(0xFF);
        stock.CopyTo(raw, 0);
        if (Convert.ToHexString(raw, HookOff, 8) != "1CBF10B0BDE8F087") throw new InvalidDataException("Unexpected radio code at the hook site.");
        p.NrfHook.CopyTo(raw, HookOff);
        p.NrfScan.CopyTo(raw, Code);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(0x1C), raw.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(0x24), 0x5A873A13);
        return raw;
    }
}
