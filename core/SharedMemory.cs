using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace SwordUnlock.Core;

/// <summary>Mirror of drivers/common/swordunlock_shm.h. Layout is asserted on both sides.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public unsafe struct SwordHandState
{
    public byte Connected, Role, GuardFloating, ThumbHoverOn;
    public fixed byte Serial[24];
    public ulong TimestampUs;
    public fixed float Curl[5];
    public fixed float Splay[5];
    public float CapMenu, CapSys, ThumbHoverZ;
    public fixed ushort Raw[16];
    public fixed short Delta[16];
    public fixed short Cirque[64];
    public fixed float Quat[4];
    public uint BtnMask;
    public float PadX, PadY;
    public ushort BattMv;
    public byte BattPct;
    /// <summary>Reserved[0]: bit 0 = imu_quat is live, bit 1 = btn_mask / pad are live. Reserved[1] counts requests to re-align the heading. Reserved[2], [3]: thumb x, y as int8 in 1/40 pad radii (<see cref="HandSkeleton"/>).</summary>
    public fixed byte Reserved[5];

    public const byte ImuLive = 1, ButtonsLive = 2;
    public string SerialText { get { fixed (byte* p = Serial) { int n = 0; while (n < 24 && p[n] != 0) n++; return Encoding.ASCII.GetString(p, n); } } }
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct SwordShm
{
    public uint Magic, Version, Seq, Flags;
    public SwordHandState Left, Right;
    public const uint MagicValue = 0x53575244;
}

/// <summary>Written by the OpenVR driver, played by the service, and only while button mirroring is on.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct HapticShm { public uint Magic, LeftCount; public float LeftSeconds, LeftHz, LeftAmp; public uint RightCount; public float RightSeconds, RightHz, RightAmp; }

public sealed unsafe class ShmFile : IDisposable
{
    public const string TelemetryName = @"Local\SwordUnlockTelemetryV1", HapticName = @"Local\SwordUnlockHapticsV1";
    readonly MemoryMappedFile _f; readonly MemoryMappedViewAccessor _v; readonly byte* _p;

    ShmFile(MemoryMappedFile f)
    {
        _f = f; _v = f.CreateViewAccessor();
        byte* p = null; _v.SafeMemoryMappedViewHandle.AcquirePointer(ref p); _p = p + _v.PointerOffset;
    }

    static ShmFile() { if (sizeof(SwordHandState) != 316 || sizeof(SwordShm) != 648 || sizeof(HapticShm) != 36) throw new InvalidOperationException("Shared memory layout mismatch."); }

    public static ShmFile Create(string name, int size) => new(MemoryMappedFile.CreateOrOpen(name, size));
    public static ShmFile? Open(string name) { try { return new(MemoryMappedFile.OpenExisting(name)); } catch (FileNotFoundException) { return null; } }

    public void Publish(in SwordShm s)
    {
        var d = (SwordShm*)_p;
        uint seq = Volatile.Read(ref d->Seq) | 1;
        Volatile.Write(ref d->Seq, seq); Thread.MemoryBarrier();
        d->Magic = SwordShm.MagicValue; d->Version = 1; d->Flags = s.Flags; d->Left = s.Left; d->Right = s.Right;
        Thread.MemoryBarrier(); Volatile.Write(ref d->Seq, seq + 1);
    }

    public bool TryRead(out SwordShm s)
    {
        var d = (SwordShm*)_p;
        for (int i = 0; i < 16; i++)
        {
            uint a = Volatile.Read(ref d->Seq);
            if ((a & 1) == 0)
            {
                Thread.MemoryBarrier(); s = *d; Thread.MemoryBarrier();
                if (Volatile.Read(ref d->Seq) == a) return s.Magic == SwordShm.MagicValue && s.Version == 1;
            }
            Thread.SpinWait(50);
        }
        s = default; return false;
    }

    public HapticShm ReadHaptics() { var h = *(HapticShm*)_p; Thread.MemoryBarrier(); return h; }
    public void InitHaptics() { ((HapticShm*)_p)->Magic = SwordShm.MagicValue; }
    /// <summary>What the SteamVR driver does when a game vibrates the left hand; used by checks.</summary>
    public void RequestLeft(float seconds, float hz, float amp) { var h = (HapticShm*)_p; h->LeftSeconds = seconds; h->LeftHz = hz; h->LeftAmp = amp; Thread.MemoryBarrier(); h->LeftCount++; }

    public void Dispose() { _v.SafeMemoryMappedViewHandle.ReleasePointer(); _v.Dispose(); _f.Dispose(); }
}

public static class Clock
{
    /// <summary>QPC in microseconds: the same clock the native readers use.</summary>
    public static long Us => (long)((UInt128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000u / (ulong)System.Diagnostics.Stopwatch.Frequency);
}
