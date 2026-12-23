using System.Diagnostics;
using System.Runtime.InteropServices;
using SwordUnlock.Core;

namespace SwordUnlock.Service;

/// <summary>Background tracking service with a tray icon. --no-tray runs headless; --seconds N stops by itself.</summary>
static unsafe partial class Program
{
    static TelemetryEngine? _engine; static uint _thread; static uint _taskbarCreated; static NOTIFYICONDATA _nid;

    static int Main(string[] args)
    {
        _engine = TelemetryEngine.TryStart();
        if (_engine is null) return 2; // already running
        using var done = new ManualResetEventSlim();
        _thread = GetCurrentThreadId();
        bool tray = !args.Contains("--no-tray");
        _engine.ShutdownRequested += () => { done.Set(); if (tray) PostThreadMessageW(_thread, 0x0012, 0, 0); };
        int i = Array.IndexOf(args, "--seconds");
        int limit = i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out int s) ? s * 1000 : -1;
        if (tray) Tray(); else done.Wait(limit);
        _engine.Dispose();
        return 0;
    }

    static void Tray()
    {
        nint inst = GetModuleHandleW(null);
        fixed (char* cls = "SwordUnlockTray")
        {
            var wc = new WNDCLASSEXW { cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = &WndProc, hInstance = inst, lpszClassName = cls };
            RegisterClassExW(&wc);
            nint hwnd = CreateWindowExW(0, cls, cls, 0, 0, 0, 0, 0, 0, 0, inst, 0);
            _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            _nid = new NOTIFYICONDATA { cbSize = (uint)sizeof(NOTIFYICONDATA), hWnd = hwnd, uID = 1, uFlags = 7, uCallbackMessage = 0x8001, hIcon = LoadIconW(inst, 32512) };
            var tip = "SwordUnlock finger tracking".AsSpan();
            fixed (NOTIFYICONDATA* n = &_nid) { for (int i = 0; i < tip.Length; i++) n->szTip[i] = tip[i]; Shell_NotifyIconW(0, n); }
            MSG m;
            while (GetMessageW(&m, 0, 0, 0) > 0) { TranslateMessage(&m); DispatchMessageW(&m); }
            fixed (NOTIFYICONDATA* n = &_nid) Shell_NotifyIconW(2, n);
        }
    }

    [UnmanagedCallersOnly]
    static nint WndProc(nint h, uint msg, nint w, nint l)
    {
        if (msg == _taskbarCreated && msg != 0) { fixed (NOTIFYICONDATA* n = &_nid) Shell_NotifyIconW(0, n); return 0; }
        if (msg == 0x8001 && (l & 0xFFFF) is 0x0205 or 0x0202) { Menu(h); return 0; }
        return DefWindowProcW(h, msg, w, l);
    }

    static void Menu(nint h)
    {
        var s = _engine!.Settings; nint m = CreatePopupMenu();
        AppendMenuW(m, 0, 1, "Open SwordUnlock");
        AppendMenuW(m, s.Hover ? 8u : 0u, 2, "Thumb hover");
        AppendMenuW(m, 0x800, 0, null);
        AppendMenuW(m, 0, 3, "Quit finger tracking");
        POINT p; GetCursorPos(&p); SetForegroundWindow(h);
        int c = TrackPopupMenu(m, 0x0100 | 0x0080, p.x, p.y, 0, h, 0);
        DestroyMenu(m);
        if (c == 2) _engine.Apply(s with { Hover = !s.Hover });
        else if (c == 3) PostQuitMessage(0);
        else if (c == 1)
            try { Process.Start(new ProcessStartInfo(File.ReadAllText(Path.Combine(Paths.Data, "app_path.txt")).Trim()) { UseShellExecute = true }); }
            catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public nint h; public uint m; public nint w, l; public uint t; public POINT p; }
    [StructLayout(LayoutKind.Sequential)] struct WNDCLASSEXW { public uint cbSize, style; public delegate* unmanaged<nint, uint, nint, nint, nint> lpfnWndProc; public int a, b; public nint hInstance, hIcon, hCursor, hbr; public char* menu; public char* lpszClassName; public nint sm; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct NOTIFYICONDATA { public uint cbSize; public nint hWnd; public uint uID, uFlags, uCallbackMessage; public nint hIcon; public fixed char szTip[128]; public uint st, sm; public fixed char info[256]; public uint ver; public fixed char title[64]; public uint inf; public Guid g; public nint bal; }

    [LibraryImport("kernel32.dll")] private static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial nint GetModuleHandleW(string? n);
    [LibraryImport("user32.dll")] private static partial int PostThreadMessageW(uint t, uint m, nint w, nint l);
    [LibraryImport("user32.dll")] private static partial ushort RegisterClassExW(WNDCLASSEXW* w);
    [LibraryImport("user32.dll")] private static partial nint CreateWindowExW(uint ex, char* c, char* n, uint st, int x, int y, int w, int h, nint p, nint m, nint i, nint l);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterWindowMessageW(string s);
    [LibraryImport("user32.dll")] private static partial nint LoadIconW(nint i, nint id);
    [LibraryImport("shell32.dll")] private static partial int Shell_NotifyIconW(uint m, NOTIFYICONDATA* n);
    [LibraryImport("user32.dll")] private static partial int GetMessageW(MSG* m, nint h, uint a, uint b);
    [LibraryImport("user32.dll")] private static partial int TranslateMessage(MSG* m);
    [LibraryImport("user32.dll")] private static partial nint DispatchMessageW(MSG* m);
    [LibraryImport("user32.dll")] private static partial nint DefWindowProcW(nint h, uint m, nint w, nint l);
    [LibraryImport("user32.dll")] private static partial nint CreatePopupMenu();
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial int AppendMenuW(nint m, uint f, nint id, string? s);
    [LibraryImport("user32.dll")] private static partial int GetCursorPos(POINT* p);
    [LibraryImport("user32.dll")] private static partial int SetForegroundWindow(nint h);
    [LibraryImport("user32.dll")] private static partial int TrackPopupMenu(nint m, uint f, int x, int y, int r, nint h, nint rc);
    [LibraryImport("user32.dll")] private static partial int DestroyMenu(nint m);
    [LibraryImport("user32.dll")] private static partial void PostQuitMessage(int c);
}
