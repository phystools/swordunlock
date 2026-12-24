using System.Text.Json.Nodes;

namespace SwordUnlock.Core;

/// <summary>1000 Hz 6-axis Mahony filter in the OpenVR controller frame (+Y up, -Z forward).</summary>
public sealed class Mahony(double kp = 1.8, double ki = 0.02)
{
    double _w = 1, _x, _y, _z, _ex, _ey, _ez;
    public (double W, double X, double Y, double Z) Q => (_w, _x, _y, _z);

    public void Update(double gx, double gy, double gz, double ax, double ay, double az, double dt)
    {
        if (dt <= 0 || dt > 0.1) dt = 0.001;
        double n = Math.Sqrt(ax * ax + ay * ay + az * az);
        if (n is > 0.25 and < 4)
        {
            ax /= n; ay /= n; az /= n;
            double vx = 2 * (_x * _y + _w * _z), vy = 1 - 2 * (_x * _x + _z * _z), vz = 2 * (_y * _z - _w * _x);
            double ex = ay * vz - az * vy, ey = az * vx - ax * vz, ez = ax * vy - ay * vx;
            _ex += ex * ki * dt; _ey += ey * ki * dt; _ez += ez * ki * dt;
            gx += _ex + kp * ex; gy += _ey + kp * ey; gz += _ez + kp * ez;
        }
        double h = dt / 2;
        double w = _w + (-_x * gx - _y * gy - _z * gz) * h, x = _x + (_w * gx + _y * gz - _z * gy) * h;
        double y = _y + (_w * gy - _x * gz + _z * gx) * h, z = _z + (_w * gz + _x * gy - _y * gx) * h;
        double m = Math.Sqrt(w * w + x * x + y * y + z * z);
        (_w, _x, _y, _z) = (w / m, x / m, y / m, z / m);
    }
}

/// <summary>Decodes MI_00 report 0x20 (three overlapping 17-byte samples) into the Mahony filter.</summary>
public sealed class ImuDecoder(ImuCal cal, bool learnBias = true)
{
    public Mahony Filter { get; } = new();
    int _seq = -1; uint _ts;
    readonly List<(int d, int off)> _new = new(3);

    public bool Feed(ReadOnlySpan<byte> p)
    {
        if (p.Length < 52 || p[0] != 0x20) return false;
        _new.Clear();
        if (_seq < 0)
        {
            int best = 1;
            for (int s = 1; s < 3; s++) if (unchecked((int)(Ts(p, 1 + s * 17) - Ts(p, best))) > 0) best = 1 + s * 17;
            _new.Add((1, best));
        }
        else
        {
            for (int s = 0; s < 3; s++) { int off = 1 + s * 17, d = (p[off + 16] - _seq) & 0xFF; if (d is >= 1 and <= 8) _new.Add((d, off)); }
            _new.Sort((a, b) => a.d - b.d);
        }
        foreach (var (_, o) in _new)
        {
            uint ts = Ts(p, o), dts = ts - _ts;
            double dt = _seq >= 0 && dts is > 1000 and < 4_800_000 ? dts / 48e6 : 0.001;
            _seq = p[o + 16]; _ts = ts;
            const double A = 1 / 2048.0, G = 2000.0 / 32768.0 * Math.PI / 180;
            double[] a = cal.Rotate(S(p, o) * A * cal.AccScale[0] - cal.AccBias[0] / 9.80665, S(p, o + 2) * A * cal.AccScale[1] - cal.AccBias[1] / 9.80665, S(p, o + 4) * A * cal.AccScale[2] - cal.AccBias[2] / 9.80665);
            double[] g = cal.Rotate(S(p, o + 6) * G - cal.GyroBias[0], S(p, o + 8) * G - cal.GyroBias[1], S(p, o + 10) * G - cal.GyroBias[2]);
            if (learnBias) Still(g);
            Filter.Update(g[0] - _bias[0], g[1] - _bias[1], g[2] - _bias[2], a[0], a[1], a[2], dt);
        }
        return _new.Count > 0;
    }

    // Gravity cannot correct heading, so a small leftover gyro bias turns the hand slowly. Whenever the controller is
    // truly still for a second, whatever the gyro still reads is that bias.
    /// <summary>The learned offset in rad/s, kept between sessions so a controller picked up at once does not drift.</summary>
    public double[] Bias { get => [.. _bias]; init { value.CopyTo(_bias, 0); _learned = true; } }
    public int Learned { get; private set; }
    readonly double[] _bias = new double[3], _lo = new double[3], _hi = new double[3], _sum = new double[3]; int _n;
    void Still(double[] g)
    {
        for (int i = 0; i < 3; i++)
        {
            if (_n == 0) { _lo[i] = _hi[i] = g[i]; _sum[i] = 0; }
            _lo[i] = Math.Min(_lo[i], g[i]); _hi[i] = Math.Max(_hi[i], g[i]); _sum[i] += g[i];
        }
        if (++_n < 1000) return;
        bool still = true; for (int i = 0; i < 3; i++) still &= _hi[i] - _lo[i] < 0.03 && Math.Abs(_sum[i] / _n) < 0.05;
        if (still) for (int i = 0; i < 3; i++) _bias[i] += (_sum[i] / _n - _bias[i]) * (_learned ? 0.3 : 1);
        if (still) { _learned = true; Learned++; } _n = 0;
    }
    bool _learned;
    static uint Ts(ReadOnlySpan<byte> p, int o) => BitConverter.ToUInt32(p[(o + 12)..]);
    static short S(ReadOnlySpan<byte> p, int o) => BitConverter.ToInt16(p[o..]);
}

public sealed record ButtonState(uint Mask, float PadX, float PadY)
{
    public const uint Trigger = 1 << 0, Grip = 1 << 2, Menu = 1 << 12, System = 1 << 13, PadClick = 1 << 18, PadTouch = 1 << 20;

    /// <summary>MI_02 type 0x01. The pad is mounted 90 degrees clockwise: X = +raw_y, Y = -raw_x.</summary>
    public static ButtonState? Parse(ReadOnlySpan<byte> r)
    {
        if (r.Length < 25 || r[3] != 0x01) return null;
        var p = r[1..];
        short rx = BitConverter.ToInt16(p[20..]), ry = BitConverter.ToInt16(p[22..]);
        return new(BitConverter.ToUInt32(p[8..]), Math.Clamp(ry / 32767f, -1, 1), Math.Clamp(-rx / 32767f, -1, 1));
    }
}

public sealed record FingerCal(double[] Open, double[] Span)
{
    /// <summary>Learned per-finger sensor weights from <see cref="FingerFit"/>; null for a finger that uses the plain range.</summary>
    public double[]?[]? Weights { get; init; }
    /// <summary>The recorded poses, kept so a better fit can be computed later without repeating them.</summary>
    public double[][]? Poses { get; init; }
    // index, middle, ring, pinky, menu, system
    public static readonly double[] DefaultSpan = [310, 520, 62, 65, 30, 22];
    public static readonly double[] Dead = [12, 15, 5, 5, 8, 10];

    /// <summary>
    /// Dead zone and range of the Menu and System sensors. Gripping hard leaks a little into both, so the recorded grips set the dead
    /// zone, and the two poses with the thumb resting there (when recorded) set the range.
    /// </summary>
    public static (double[] Dead, double[] Span, List<string> Weak) Buttons(IReadOnlyList<double[]>? p)
    {
        double[] dead = [Dead[4], Dead[5]], span = [DefaultSpan[4], DefaultSpan[5]]; var weak = new List<string>();
        if (p is not { Count: >= 6 } || p.Any(x => x.Length != 16)) return (dead, span, weak);
        var leak = GripLeak(p);
        for (int b = 0; b < 2; b++)
        {
            int ch = b == 0 ? 4 : 7; double full = dead[b] + span[b];
            // Measured on the same grip-leak-cancelled signal the live CapButtonGuard sees.
            double At(double[] x) => x[ch] - p[0][ch] - (leak is { } l ? (b == 0 ? l.Menu : l.System) * Math.Clamp((x[6] - p[0][6]) / l.GripSpan, 0, 1) : 0);
            dead[b] = Math.Clamp(p.Take(6).Max(At) + 3, dead[b], 16); span[b] = Math.Max(10, full - dead[b]);
            if (p.Count < 8) continue;
            double touch = At(p[6 + b]) - dead[b]; if (touch >= 5) span[b] = touch * .85; else weak.Add(b == 0 ? "Menu" : "System");
        }
        return (dead, span, weak);
    }

    /// <summary>
    /// Grip crosstalk into Menu (CH4) and System (CH7) learned from the recorded open hand and full grip (poses 0 and 1):
    /// counts at full grip and the middle-finger (CH6) grip span they scale with. Null without a usable grip pose.
    /// </summary>
    public static (double Menu, double System, double GripSpan)? GripLeak(IReadOnlyList<double[]>? p)
    {
        if (p is not { Count: >= 2 } || p[0].Length != 16 || p[1].Length != 16) return null;
        double grip = p[1][6] - p[0][6];
        return grip >= 50 ? (Math.Clamp(p[1][4] - p[0][4], 0, 16), Math.Clamp(p[1][7] - p[0][7], 0, 16), grip) : null;
    }

    /// <summary>Built-in grip leak per count of middle-finger (CH6) grip when no grip pose was recorded, and its cap.</summary>
    public const double MenuLeakPerGrip = .004, MenuLeakMax = 4, SystemLeakPerGrip = .012, SystemLeakMax = 10;

    public static double[] Signals(ReadOnlySpan<double> d) =>
        [d[1], d[6], (d[9] + d[10] + d[11] + d[12] + d[13]) / 5, Math.Max(d[5], Math.Max(d[8], d[14])), d[4], d[7]];

    /// <summary>Builds a calibration from averaged open-hand and full-fist captures; returns the fingers that barely moved.</summary>
    public static (FingerCal cal, List<string> weak) FromCapture(double[] open, double[] fist)
    {
        var d = new double[16]; for (int i = 0; i < 16; i++) d[i] = fist[i] - open[i];
        double[] s = Signals(d), span = [.. DefaultSpan]; var weak = new List<string>();
        string[] names = ["Index", "Middle", "Ring", "Pinky"];
        for (int i = 0; i < 4; i++)
            if (s[i] - Dead[i] < DefaultSpan[i] * 0.15) weak.Add(names[i]); else span[i] = (s[i] - Dead[i]) * 0.92;
        return (new(open, span), weak);
    }

    public static FingerCal? Load(string serial)
    {
        try
        {
            var o = WatchmanConfig.Parse(File.ReadAllText(Paths.Calibration(serial)));
            double[] A(string k) => [.. o[k]!.AsArray().Select(x => x!.GetValue<double>())];
            double[][]? Rows(string k) => o[k] is JsonArray a ? [.. a.Select(r => r is JsonArray x ? x.Select(v => v!.GetValue<double>()).ToArray() : [])] : null;
            double[]?[]? w = Rows("weights")?.Select(r => r.Length == FingerFit.Inputs && r.All(double.IsFinite) ? r : null).ToArray();
            var c = new FingerCal(A("open"), A("span")) { Weights = w is { Length: 4 } ? w : null, Poses = Rows("poses") };
            return c.Open.Length == 16 && c.Span.Length == 6 && c.Span.All(v => v > 0) ? c : null;
        }
        catch { return null; }
    }

    public void Save(string serial)
    {
        JsonArray A(double[] v) => new([.. v.Select(x => (JsonNode)JsonValue.Create(Math.Round(x, 2)))]);
        Directory.CreateDirectory(Paths.Data);
        File.WriteAllText(Paths.Calibration(serial), WatchmanConfig.ToText(new JsonObject
        {
            ["version"] = 2, ["open"] = A(Open), ["span"] = A(Span),
            ["weights"] = Weights is null ? null : new JsonArray([.. Weights.Select(r => r is null ? null : (JsonNode)new JsonArray([.. r.Select(x => (JsonNode)JsonValue.Create(Math.Round(x, 7)))]))]),
            ["poses"] = Poses is null ? null : new JsonArray([.. Poses.Select(r => (JsonNode)A(r))]),
        }));
    }
}

/// <summary>Turns raw 16-channel counts into curls. The baseline follows the open hand down quickly and drifts up only while idle.</summary>
public sealed class FingerModel
{
    readonly double[] _base = new double[16];
    bool _have;
    FingerCal? _cal; double[] _dead = [.. FingerCal.Dead], _span = [.. FingerCal.DefaultSpan];
    readonly object _lock = new();
    (double Menu, double System, double GripSpan)? _leak;
    public double[] Delta { get; } = new double[16];
    /// <summary>Index-style noise guards on Menu (CH4) and System (CH7).</summary>
    public CapButtonGuard MenuGuard { get; } = new();
    public CapButtonGuard SystemGuard { get; } = new();

    public FingerModel(FingerCal? cal) => SetCal(cal);
    public void SetCal(FingerCal? cal) { lock (_lock) { _cal = cal; var b = FingerCal.Buttons(cal?.Poses); _leak = FingerCal.GripLeak(cal?.Poses); _dead = [.. FingerCal.Dead[..4], .. b.Dead]; _span = [.. (cal?.Span ?? FingerCal.DefaultSpan)[..4], .. b.Span]; if (cal is not null) { cal.Open.CopyTo(_base, 0); _have = true; } MenuGuard.Reset(); SystemGuard.Reset(); } }
    public void Zero() { lock (_lock) { _have = false; MenuGuard.Reset(); SystemGuard.Reset(); } }
    /// <summary>Guard mode shifts every channel, so an uncalibrated baseline must be retaken after it changes.</summary>
    public void GuardApplied(bool guardApplied) { lock (_lock) if (guardApplied && _cal is null) { _have = false; MenuGuard.Reset(); SystemGuard.Reset(); } }

    /// <summary>Predicted grip crosstalk (counts) into Menu and System for the current middle-finger (CH6) grip delta.</summary>
    public (double Menu, double System) GripLeak(double gripDelta)
    {
        double g = Math.Max(0, gripDelta);
        return _leak is { } l
            ? (l.Menu * Math.Clamp(g / l.GripSpan, 0, 1), l.System * Math.Clamp(g / l.GripSpan, 0, 1))
            : (Math.Min(FingerCal.MenuLeakMax, FingerCal.MenuLeakPerGrip * g), Math.Min(FingerCal.SystemLeakMax, FingerCal.SystemLeakPerGrip * g));
    }

    /// <param name="padTouch">The thumb is on the trackpad (MI_02 PadTouch or PadClick): Menu and System hover hints are suppressed.</param>
    /// <returns>index, middle, ring, pinky, menu, system in 0..1</returns>
    public double[] Update(ushort[] raw, bool padTouch = false)
    {
        lock (_lock)
        {
            if (!_have) { for (int i = 0; i < 16; i++) _base[i] = raw[i]; _have = true; }
            bool idle = true;
            for (int i = 0; i < 16; i++)
            {
                double d = raw[i] - _base[i];
                if (d < 0) { _base[i] += d * 0.25; d = raw[i] - _base[i]; }
                Delta[i] = d;
            }
            double[] s = FingerCal.Signals(Delta), o = new double[6];
            for (int i = 0; i < 4; i++) o[i] = _cal?.Weights?[i] is { } w ? FingerFit.Out(FingerFit.Dot(w, Delta)) : Math.Clamp((s[i] - _dead[i]) / _span[i], 0, 1);
            var leak = GripLeak(Delta[6]);
            o[4] = MenuGuard.Step(Delta[4], leak.Menu, _dead[4], _span[4], padTouch);
            o[5] = SystemGuard.Step(Delta[7], leak.System, _dead[5], _span[5], padTouch);
            for (int i = 0; i < 6; i++) if (o[i] > 0) idle = false;
            // Menu and System baselines follow only quiet idle noise: never an approaching thumb, nor a thumb on the trackpad beside them.
            if (idle) for (int i = 0; i < 16; i++) if ((i != 4 || MenuGuard.Quiet) && (i != 7 || SystemGuard.Quiet)) _base[i] += (raw[i] - _base[i]) * 0.02;
            return o;
        }
    }

    /// <summary>Unified hover-start threshold shared with <see cref="ThumbTracker.NearPad"/> (no dead-zone gap).</summary>
    public const double HoverFloor = 45, HoverSpan = 855;

    public static double HoverZ(short[] grid) => PadView.Interference(grid) ? 0 : PadView.Center(grid).Sum;

    public static double Thumb(ButtonState? b, bool hoverOn, double? hoverZ)
    {
        if (b is not null && (b.Mask & (ButtonState.PadClick | ButtonState.Menu | ButtonState.System)) != 0) return 1;
        if (b is not null && (b.Mask & ButtonState.PadTouch) != 0) return hoverOn ? 0.85 : 1;
        if (hoverZ is not { } z) return 0;
        // Without MI_02 (SteamVR owns it) a saturated matrix is the only evidence of contact.
        if (b is null && z >= 960) return hoverOn ? 0.85 : 1;
        if (!hoverOn || z <= HoverFloor) return 0;
        // Smooth C1 concave taper matching inverse-distance capacitance: responsive high-float (5-20 mm) into 0.78 near-contact.
        double u = Math.Clamp((z - HoverFloor) / HoverSpan, 0, 1);
        return 0.78 * u * (1.35 - 0.35 * u);
    }
}

/// <summary>Fills in between the ~7 Hz sensor scans so skeletons move at frame rate: short velocity prediction, then a critically damped follow.</summary>
public sealed class CurlFilter
{
    double _target, _vel, _pos, _posVel; long _at;
    public void Push(double v, long nowUs)
    {
        double dt = (nowUs - _at) / 1e6;
        _vel = _at != 0 && dt is > 0.01 and < 0.5 && Math.Abs(v - _target) > 0.05 ? Math.Clamp((v - _target) / dt, -6, 6) : 0;
        _target = v; _at = nowUs;
    }
    public double Step(double dt, long nowUs)
    {
        double ahead = Math.Clamp(_target + _vel * Math.Min((nowUs - _at) / 1e6, 0.05), 0, 1);
        const double w = 26;
        double a = w * w * (ahead - _pos) - 2 * w * _posVel;
        _posVel += a * dt; _pos += _posVel * dt;
        if (_pos is < 0 or > 1) { _pos = Math.Clamp(_pos, 0, 1); _posVel = 0; }
        return _pos;
    }
}
