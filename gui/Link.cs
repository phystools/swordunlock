using System.Text.Json.Nodes;
using SwordUnlock.Core;

namespace SwordUnlock.Gui;

/// <summary>Live data for the window: from the installed service when it runs, otherwise from an engine inside this process.</summary>
sealed class Link : IDisposable
{
    TelemetryEngine? _engine; ServiceClient? _svc; ShmFile? _shm; readonly object _l = new(); int _hold;
    public bool ViaService { get { lock (_l) return _svc is not null; } }
    public bool Ready { get { lock (_l) return _svc is not null || _engine is not null; } }

    public void Ensure()
    {
        lock (_l)
        {
            if (_hold > 0 || _svc is not null || _engine is not null) return;
            _svc = ServiceClient.Connect(150);
            if (_svc is null) _engine = TelemetryEngine.TryStart();
        }
    }
    public JsonObject? Ask(JsonObject q)
    {
        lock (_l)
        {
            if (_engine is not null) return _engine.Handle(q);
            if (_svc is null) return null;
            try { return _svc.Ask(q); } catch (IOException) { Drop(); return null; }
        }
    }
    void Drop() { _svc?.Dispose(); _svc = null; _shm?.Dispose(); _shm = null; }
    public bool Read(out SwordShm s)
    {
        s = default;
        if (!Monitor.TryEnter(_l)) return false;
        try { _shm ??= ShmFile.Open(ShmFile.TelemetryName); return _shm is not null && _shm.TryRead(out s); } finally { Monitor.Exit(_l); }
    }

    /// <summary>Releases the controllers while something else needs them. Disposing the result gives them back.</summary>
    public IDisposable Pause()
    {
        ServiceClient? c = null;
        lock (_l)
        {
            if (_engine is { } e) { e.Pause(); return new Done(e.Resume); }
            c = ServiceClient.Connect();
        }
        c?.Ask(new() { ["cmd"] = "pause" });
        return new Done(() => c?.Dispose());
    }
    sealed class Done(Action a) : IDisposable { Action? _a = a; public void Dispose() => Interlocked.Exchange(ref _a, null)?.Invoke(); }

    /// <summary>Stops all tracking, including the service, until <see cref="Release"/>. Used around installing and uninstalling.</summary>
    public void Hold()
    {
        lock (_l)
        {
            _hold++;
            if (_svc is not null) { try { _svc.Ask(new() { ["cmd"] = "shutdown" }); } catch (IOException) { } }
            Drop(); _engine?.Dispose(); _engine = null;
        }
        for (long end = Environment.TickCount64 + 8000; Environment.TickCount64 < end; Thread.Sleep(100))
            using (var l = DeviceLock.TryAcquire("engine")) if (l is not null) return;
        throw new IOException("The tracking service did not stop. Quit it from its tray icon, then try again.");
    }
    public void Release() { lock (_l) _hold--; }
    public void Dispose() { lock (_l) { _hold++; Drop(); _engine?.Dispose(); _engine = null; } }
}
