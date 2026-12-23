using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SwordUnlock.Core;

/// <summary>Byte-level report pipe. Implemented by real HID handles and by the test simulator.</summary>
public interface IReportPipe : IDisposable
{
    void Write(ReadOnlySpan<byte> report);
    /// <summary>Returns the next input report, or null when nothing arrived within the timeout.</summary>
    byte[]? Read(int timeoutMs);
}

public sealed record SwordUsbDevice(string Instance, string Serial, bool Bootloader, IReadOnlyDictionary<int, string> Interfaces)
{
    public bool HasDebug => Interfaces.ContainsKey(3);
    public string Mode => Bootloader ? "Bootloader 2301" : HasDebug ? "4-HID" : "3-HID";
}

public static unsafe partial class HidBus
{
    public const int Vid = 0x28DE, PidApp = 0x2300, PidBoot = 0x2301;

    /// <summary>
    /// Groups HID interfaces by the parent USB device instance, so two attached controllers can never
    /// have their interfaces mixed up the way a flat SetupAPI ordering allows.
    /// </summary>
    public static List<SwordUsbDevice> Enumerate()
    {
        var groups = new Dictionary<string, (bool boot, SortedDictionary<int, string> ifs)>(StringComparer.OrdinalIgnoreCase);
        HidD_GetHidGuid(out var guid);
        nint set = SetupDiGetClassDevsW(&guid, null, 0, 0x12);
        if (set == -1) return [];
        try
        {
            for (uint i = 0; ; i++)
            {
                var did = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)sizeof(SP_DEVICE_INTERFACE_DATA) };
                if (SetupDiEnumDeviceInterfaces(set, 0, &guid, i, &did) == 0) break;
                uint need = 0;
                var dev = new SP_DEVINFO_DATA { cbSize = (uint)sizeof(SP_DEVINFO_DATA) };
                SetupDiGetDeviceInterfaceDetailW(set, &did, null, 0, &need, null);
                if (need == 0) continue;
                byte[] buf = new byte[need];
                fixed (byte* p = buf)
                {
                    *(uint*)p = 8;
                    if (SetupDiGetDeviceInterfaceDetailW(set, &did, p, need, &need, &dev) == 0) continue;
                    string path = new((char*)(p + 4));
                    var m = PathRegex().Match(path);
                    if (!m.Success) continue;
                    bool boot = m.Groups[1].Value.EndsWith('1');
                    int mi = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;
                    string inst = UsbParent(dev.DevInst);
                    if (!groups.TryGetValue(inst, out var g)) groups[inst] = g = (boot, new());
                    g.ifs[mi] = path;
                }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }

        return groups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SwordUsbDevice(g.Key, SerialOf(g.Key), g.Value.boot, g.Value.ifs)).ToList();
    }

    static string SerialOf(string instance)
    {
        string tail = instance[(instance.LastIndexOf('\\') + 1)..];
        return tail.StartsWith("LHR-", StringComparison.OrdinalIgnoreCase) ? tail.ToUpperInvariant() : "";
    }

    static string UsbParent(uint devInst)
    {
        string last = $"devinst:{devInst}";
        uint cur = devInst;
        char* id = stackalloc char[512];
        for (int hop = 0; hop < 4; hop++)
        {
            if (CM_Get_Parent(out uint parent, cur, 0) != 0) break;
            cur = parent;
            if (CM_Get_Device_IDW(cur, id, 512, 0) != 0) break;
            string s = new(id);
            if (!s.StartsWith("USB\\VID_28DE", StringComparison.OrdinalIgnoreCase)) break;
            last = s;
            if (!s.Contains("&MI_", StringComparison.OrdinalIgnoreCase)) break;
        }
        return last;
    }

    [GeneratedRegex(@"vid_28de&pid_(230[01])(?:&mi_(\d\d))?", RegexOptions.IgnoreCase)]
    private static partial Regex PathRegex();

    [StructLayout(LayoutKind.Sequential)] struct SP_DEVICE_INTERFACE_DATA { public uint cbSize; public Guid g; public uint Flags; public nint r; }
    [StructLayout(LayoutKind.Sequential)] struct SP_DEVINFO_DATA { public uint cbSize; public Guid g; public uint DevInst; public nint r; }

    [LibraryImport("hid.dll")] private static partial void HidD_GetHidGuid(out Guid g);
    [LibraryImport("setupapi.dll")] private static partial nint SetupDiGetClassDevsW(Guid* g, char* e, nint hwnd, uint flags);
    [LibraryImport("setupapi.dll")] private static partial int SetupDiEnumDeviceInterfaces(nint set, nint d, Guid* g, uint idx, SP_DEVICE_INTERFACE_DATA* o);
    [LibraryImport("setupapi.dll")] private static partial int SetupDiGetDeviceInterfaceDetailW(nint set, SP_DEVICE_INTERFACE_DATA* d, byte* o, uint n, uint* need, SP_DEVINFO_DATA* dev);
    [LibraryImport("setupapi.dll")] private static partial int SetupDiDestroyDeviceInfoList(nint set);
    [LibraryImport("cfgmgr32.dll")] private static partial int CM_Get_Parent(out uint parent, uint inst, uint flags);
    [LibraryImport("cfgmgr32.dll")] private static partial int CM_Get_Device_IDW(uint inst, char* buf, uint len, uint flags);
}

/// <summary>Overlapped HID handle. A timed-out read stays pending, so no report is ever dropped by cancelling it.</summary>
public sealed unsafe partial class HidDevice : IReportPipe
{
    readonly object _ioLock = new();
    nint _h;
    readonly nint _evR, _evW;
    readonly byte* _rbuf;
    readonly NativeOverlapped* _ovR;
    readonly NativeOverlapped* _ovW;
    readonly int _inLen, _outLen, _featLen;
    bool _pending;

    public int FeatureLength => _featLen;

    /// <param name="readOnly">Requests GENERIC_READ only: used for passive listening next to another owner.</param>
    public HidDevice(string path, bool readOnly = false)
    {
        _h = CreateFileW(path, readOnly ? 0x80000000u : 0xC0000000u, 3, 0, 3, 0x40000000, 0);
        if (_h == -1) throw new IOException($"Could not open the controller interface (Windows error {Marshal.GetLastPInvokeError()}). Another program may be using it.");
        _inLen = _outLen = _featLen = 64;
        if (HidD_GetPreparsedData(_h, out nint pp) != 0)
        {
            ushort* caps = stackalloc ushort[32];
            if (HidP_GetCaps(pp, caps) >= 0) { _inLen = Math.Max((int)caps[2], 1); _outLen = caps[3]; _featLen = caps[4]; }
            HidD_FreePreparsedData(pp);
        }
        _evR = CreateEventW(0, 1, 0, 0);
        _evW = CreateEventW(0, 1, 0, 0);
        _rbuf = (byte*)NativeMemory.AllocZeroed((nuint)Math.Max(_inLen, 65));
        _ovR = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
        _ovW = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped));
        HidD_SetNumInputBuffers(_h, 256);
    }

    public byte[]? Read(int timeoutMs)
    {
        if (_h == -1) throw new ObjectDisposedException(nameof(HidDevice));
        uint got = 0;
        if (!_pending)
        {
            *_ovR = default; _ovR->EventHandle = _evR;
            ResetEvent(_evR);
            if (ReadFile(_h, _rbuf, (uint)_inLen, &got, _ovR) != 0) return Copy(got);
            int err = Marshal.GetLastPInvokeError();
            if (err != 997) throw new IOException($"Controller disconnected (read error {err}).");
            _pending = true;
        }
        if (WaitForSingleObject(_evR, (uint)Math.Max(timeoutMs, 0)) != 0) return null;
        _pending = false;
        if (GetOverlappedResult(_h, _ovR, &got, 0) == 0)
            throw new IOException($"Controller disconnected (read error {Marshal.GetLastPInvokeError()}).");
        return Copy(got);
    }

    byte[] Copy(uint n) => new ReadOnlySpan<byte>(_rbuf, (int)n).ToArray();

    public void Write(ReadOnlySpan<byte> report)
    {
        byte* buf = stackalloc byte[_outLen];
        new Span<byte>(buf, _outLen).Clear();
        report[..Math.Min(report.Length, _outLen)].CopyTo(new Span<byte>(buf, _outLen));
        lock (_ioLock)
        {
            uint put = 0;
            *_ovW = default; _ovW->EventHandle = _evW;
            ResetEvent(_evW);
            if (WriteFile(_h, buf, (uint)_outLen, &put, _ovW) != 0) return;
            int err = Marshal.GetLastPInvokeError();
            if (err != 997) throw new IOException($"Controller write failed (error {err}).");
            if (WaitForSingleObject(_evW, 1000) != 0) { CancelIoEx(_h, _ovW); GetOverlappedResult(_h, _ovW, &put, 1); throw new IOException("Controller write timed out."); }
            if (GetOverlappedResult(_h, _ovW, &put, 0) == 0) throw new IOException($"Controller write failed (error {Marshal.GetLastPInvokeError()}).");
        }
    }

    public byte[]? GetFeature(byte id, int size = 64)
    {
        byte[] b = new byte[size]; b[0] = id;
        fixed (byte* p = b) return HidD_GetFeature(_h, p, (uint)size) != 0 ? b : null;
    }

    public bool SetFeature(ReadOnlySpan<byte> data, int size = 64)
    {
        byte[] b = new byte[size]; data.CopyTo(b);
        fixed (byte* p = b) return HidD_SetFeature(_h, p, (uint)size) != 0;
    }

    public void Dispose()
    {
        nint h = _h; if (h == -1) return;
        _h = -1;
        if (_pending) { uint got; CancelIoEx(h, _ovR); GetOverlappedResult(h, _ovR, &got, 1); }
        CloseHandle(h); CloseHandle(_evR); CloseHandle(_evW);
        NativeMemory.Free(_rbuf); NativeMemory.Free(_ovR); NativeMemory.Free(_ovW);
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateFileW(string p, uint acc, uint share, nint sa, uint disp, uint flags, nint t);
    [LibraryImport("kernel32.dll", SetLastError = true)] private static partial int ReadFile(nint h, byte* b, uint n, uint* got, NativeOverlapped* o);
    [LibraryImport("kernel32.dll", SetLastError = true)] private static partial int WriteFile(nint h, byte* b, uint n, uint* put, NativeOverlapped* o);
    [LibraryImport("kernel32.dll", SetLastError = true)] private static partial int GetOverlappedResult(nint h, NativeOverlapped* o, uint* n, int wait);
    [LibraryImport("kernel32.dll")] private static partial int CancelIoEx(nint h, NativeOverlapped* o);
    [LibraryImport("kernel32.dll")] private static partial nint CreateEventW(nint sa, int manual, int init, nint name);
    [LibraryImport("kernel32.dll")] private static partial int ResetEvent(nint e);
    [LibraryImport("kernel32.dll")] private static partial uint WaitForSingleObject(nint h, uint ms);
    [LibraryImport("kernel32.dll")] private static partial int CloseHandle(nint h);
    [LibraryImport("hid.dll")] private static partial byte HidD_GetFeature(nint h, byte* b, uint n);
    [LibraryImport("hid.dll")] private static partial byte HidD_SetFeature(nint h, byte* b, uint n);
    [LibraryImport("hid.dll")] private static partial byte HidD_SetNumInputBuffers(nint h, uint n);
    [LibraryImport("hid.dll")] private static partial byte HidD_GetPreparsedData(nint h, out nint pp);
    [LibraryImport("hid.dll")] private static partial byte HidD_FreePreparsedData(nint pp);
    [LibraryImport("hid.dll")] private static partial int HidP_GetCaps(nint pp, ushort* caps);
}
