namespace SwordUnlock.Core;

public enum ThumbAt { Away, Near, Pad, Button }

/// <summary>Works out where the thumb is and how far down, from the buttons, the pad and the two sensors under Menu and System.</summary>
public sealed class ThumbTracker
{
    /// <summary>A sensor reading that counts as touching Menu or System, and the smallest one that counts as hovering.</summary>
    public const double Contact = .35, Hint = .1;
    /// <summary>Unified with <see cref="FingerModel.HoverFloor"/> so floating XY and height engage together with zero dead-zone mismatch.</summary>
    public const double NearPad = FingerModel.HoverFloor;
    const double RestX = -.4, RestY = .5;

    /// <summary>Spot under the thumb in pad radii, mirrored for the left hand; see <see cref="HandSkeleton"/>.</summary>
    public double X { get; private set; } = RestX;
    public double Y { get; private set; } = RestY;

    public static ThumbAt Where(ButtonState? b, double? hoverZ, double menu, double sys)
    {
        uint m = b?.Mask ?? 0;
        if ((m & (ButtonState.PadTouch | ButtonState.PadClick)) != 0) return ThumbAt.Pad;
        if ((m & (ButtonState.Menu | ButtonState.System)) != 0 || Math.Max(menu, sys) >= Contact) return ThumbAt.Button;
        return hoverZ > NearPad ? ThumbAt.Near : ThumbAt.Away;
    }

    /// <returns>How far down the thumb is: 0 raised, 0.01..0.78 floating above pad/buttons, 0.85 touching, 1 pressing.</returns>
    public double Step(ButtonState? b, bool hover, double? hoverZ, (double X, double Y) over, double menu, double sys, bool left, double dt)
    {
        double side = left ? -1 : 1, down = FingerModel.Thumb(b, hover, hoverZ), x = RestX, y = RestY, tau = .18;
        uint m = b?.Mask ?? 0;
        // Between the two buttons the stronger sensor wins smoothly.
        double wm = menu * menu, ws = sys * sys, wb = wm + ws + 1e-9;
        double bx = (HandSkeleton.MenuX * wm + HandSkeleton.SystemX * ws) / wb;
        double by = (HandSkeleton.MenuY * wm + HandSkeleton.SystemY * ws) / wb;
        double near = Math.Max(menu, sys);
        if ((m & ButtonState.Menu) != 0) (x, y, tau) = (HandSkeleton.MenuX, HandSkeleton.MenuY, .04);
        else if ((m & ButtonState.System) != 0) (x, y, tau) = (HandSkeleton.SystemX, HandSkeleton.SystemY, .04);
        else if ((m & (ButtonState.PadTouch | ButtonState.PadClick)) != 0) (x, y, tau) = (b!.PadX * side, b.PadY, .015);   // full speed, no matrix needed
        else if (near >= Contact) { (x, y, tau) = (bx, by, .04); down = Math.Max(down, .85); }
        else
        {
            bool overPad = hover && hoverZ is { } z && z > NearPad;
            double pad = overPad || down >= .85 ? down : 0;
            double bt = Math.Clamp((near - Hint) / (Contact - Hint), 0, 1);
            double button = hover && bt > 0 ? .78 * bt * (1.4 - .4 * bt) : 0;
            double wp = pad * pad, wq = button * button;
            if (wp + wq > 0)
            {
                (x, y) = ((over.X * side * wp + bx * wq) / (wp + wq), (over.Y * wp + by * wq) / (wp + wq));
                // Confidence-weighted EMA: smoother during light high-hover to suppress jitter, crisper as thumb nears surface.
                double padConf = overPad ? Math.Clamp((hoverZ!.Value - NearPad) / 400.0, 0, 1) : 1;
                double conf = (padConf * wp + bt * wq) / (wp + wq);
                tau = .14 - .105 * conf;
            }
            down = Math.Max(down, button);
        }
        double k = 1 - Math.Exp(-dt / tau);
        X += (x - X) * k; Y += (y - Y) * k;
        return down;
    }
}

/// <summary>Output of one <see cref="PadNoiseGuard.Process"/> step.</summary>
public readonly record struct PadSample(short[] Grid, double HoverZ, (double X, double Y) Center, bool Rejected, bool HoverActive);

/// <summary>
/// Stateful per-hand Cirque 8x8 trackpad noise guard:
/// 1) Adapts a per-cell resting baseline while idle so static negative/positive DC cell offsets and slow drift never leak into hover or the heatmap.
/// 2) Rejects negative-stripe EMI, alternating-row/column stripe EMI, and diffuse common-mode floor shifts — NEVER force-accepting interference frames.
/// 3) Debounces spikes with 2-frame onset confirmation, median-of-3 hover Z, and enter/exit hysteresis.
/// </summary>
public sealed class PadNoiseGuard
{
    public const double CellFloor = 18, EnterPeak = 24, ExitPeak = 16, EnterZ = FingerModel.HoverFloor, ExitZ = 25;

    readonly double[] _base = new double[64];
    readonly double[] _zHist = new double[3];
    short[] _clean = new short[64];
    double _z, _cx, _cy;
    bool _hasBase, _active, _wasEnabled = true;
    int _baseFrames, _onset, _badRun, _zIdx;

    public bool HoverActive => _active;
    public bool BaselineReady => _hasBase;
    public int RejectedFrames { get; private set; }

    public void Reset()
    {
        Array.Clear(_base);
        Array.Clear(_zHist);
        _clean = new short[64];
        _z = _cx = _cy = 0;
        _hasBase = _active = false;
        _baseFrames = _onset = _badRun = _zIdx = 0;
    }

    public PadSample Process(ReadOnlySpan<short> raw, bool touching = false, bool enabled = true)
    {
        if (raw.Length != 64) return new(new short[64], 0, (0, 0), false, false);

        if (!enabled)
        {
            _wasEnabled = false;
            var copy = raw.ToArray();
            var c = PadView.Center(raw);
            _clean = copy; _z = c.Sum; _cx = c.X; _cy = c.Y;
            _active = c.Sum > FingerModel.HoverFloor;
            return new(copy, c.Sum, (c.X, c.Y), false, _active);
        }

        if (!_wasEnabled)
        {
            _wasEnabled = true;
            _active = false; _onset = _badRun = 0; _z = _cx = _cy = 0;
            _clean = new short[64];
        }

        Span<double> rawD = stackalloc double[64], rawSm = stackalloc double[64];
        for (int i = 0; i < 64; i++) rawD[i] = raw[i];
        PadView.Smooth3x3(rawD, rawSm);

        // Cold-start baseline acquisition: accept resting DC offsets (including static negative cells) while rejecting EMI or an already-present thumb.
        if (!_hasBase)
        {
            double rawUp = 0, rawDown = 0, rawPeak = double.MinValue;
            for (int i = 0; i < 64; i++)
            {
                if (raw[i] > 35) rawUp += raw[i];
                else if (raw[i] < -35) rawDown -= raw[i];
                if (rawSm[i] > rawPeak) rawPeak = rawSm[i];
            }
            bool badInit = touching
                || PadView.AlternatingStripe(rawD)
                || PadView.DiffuseShift(rawD, rawSm)
                || rawPeak >= 35
                || rawDown > 1400
                || (rawDown > 250 && rawUp > 35 && rawDown > rawUp * .65);
            if (!badInit)
            {
                for (int i = 0; i < 64; i++) _base[i] = raw[i];
                _hasBase = true;
                _baseFrames = 1;
            }
        }

        Span<double> delta = stackalloc double[64], sm = stackalloc double[64];
        for (int i = 0; i < 64; i++) delta[i] = raw[i] - _base[i];
        PadView.Smooth3x3(delta, sm);

        bool interference = PadView.NegativeStripe(delta)
            || PadView.AlternatingStripe(delta)
            || PadView.AlternatingStripe(rawD)
            || PadView.DiffuseShift(delta, sm);

        if (interference)
        {
            RejectedFrames++;
            _badRun++;
            if (!_active)
            {
                _onset = 0; _z = _cx = _cy = 0;
                _clean = new short[64];
            }
            else if (_badRun > 2)
            {
                // Hold briefly for 1-2 transient EMI frames, then decay cleanly — NEVER force-accept interference!
                _z *= .72;
                var decayed = new short[64];
                for (int i = 0; i < 64; i++) decayed[i] = (short)Math.Round(_clean[i] * .72);
                _clean = decayed;
                if (_z < ExitZ)
                {
                    _active = false; _onset = 0; _z = _cx = _cy = 0;
                    _clean = new short[64];
                }
            }
            return new(_clean, _z, (_cx, _cy), true, _active);
        }

        _badRun = 0;
        double peak = double.MinValue, zRaw = 0, sx = 0, sy = 0;
        for (int r = 0; r < 8; r++)
        {
            for (int c = 0; c < 8; c++)
            {
                double v = sm[r * 8 + c];
                if (v > peak) peak = v;
                double e = v - CellFloor;
                if (e > 0)
                {
                    zRaw += e;
                    sx += e * (c - 3.5) / 3.5;
                    sy += e * (3.5 - r) / 3.5;
                }
            }
        }
        double cx = zRaw > 0 ? sx / zRaw : 0, cy = zRaw > 0 ? sy / zRaw : 0;
        // Without a resting baseline (a cold start onto a pad with diffuse offsets or EMI), raw counts are not a thumb: only a real touch counts.
        bool hasBlob = touching || (_hasBase && peak >= EnterPeak && zRaw >= EnterZ);
        bool keepBlob = touching || (_hasBase && peak >= ExitPeak && zRaw >= ExitZ);

        if (!_active)
        {
            if (hasBlob)
            {
                _onset++;
                if (touching || _onset >= 2)
                {
                    _active = true;
                    _zHist[0] = _zHist[1] = _zHist[2] = zRaw;
                    _zIdx = 0;
                    _z = zRaw; _cx = cx; _cy = cy;
                    _clean = PositiveGrid(delta);
                }
                else
                {
                    // Single-frame onset candidate: hold idle output and do not adapt baseline.
                    _z = _cx = _cy = 0;
                    _clean = new short[64];
                }
            }
            else
            {
                _onset = 0;
                AdaptBaseline(raw, touching);
                _z = _cx = _cy = 0;
                _clean = new short[64];
            }
        }
        else if (keepBlob)
        {
            _zHist[_zIdx] = zRaw;
            _zIdx = (_zIdx + 1) % 3;
            _z = Median3(_zHist[0], _zHist[1], _zHist[2]);
            _cx = cx; _cy = cy;
            _clean = PositiveGrid(delta);
        }
        else
        {
            _active = false; _onset = 0; _z = _cx = _cy = 0;
            _clean = new short[64];
            AdaptBaseline(raw, touching);
        }

        return new(_clean, _z, (_cx, _cy), false, _active);
    }

    void AdaptBaseline(ReadOnlySpan<short> raw, bool touching)
    {
        if (touching) return;
        // The first baseline is only ever taken by the cold-start check above (no EMI, no thumb-shaped peak).
        if (!_hasBase) return;
        _baseFrames++;
        double alpha = _baseFrames <= 6 ? .25 : .04;
        for (int i = 0; i < 64; i++) _base[i] += (raw[i] - _base[i]) * alpha;
    }

    static short[] PositiveGrid(ReadOnlySpan<double> delta)
    {
        var g = new short[64];
        for (int i = 0; i < 64; i++)
        {
            double v = delta[i];
            g[i] = v > 0 ? (short)Math.Clamp(Math.Round(v), 0, short.MaxValue) : (short)0;
        }
        return g;
    }

    static double Median3(double a, double b, double c) =>
        a > b ? (b > c ? b : a > c ? c : a) : (a > c ? a : b > c ? c : b);
}

/// <summary>The 8x8 pad picture arrives a few times a second, but the touch position arrives at once. This puts the latest picture under the live touch.</summary>
public static class PadView
{
    /// <summary>Centre of whatever is above the pad, -1..1 with +y at the top, and its strength.</summary>
    public static (double X, double Y, double Sum) Center(ReadOnlySpan<short> g)
    {
        double s = 0, x = 0, y = 0;
        for (int r = 0; r < 8; r++) for (int c = 0; c < 8; c++)
        {
            // A thumb covers several cells and noise does not, so each cell is averaged with its neighbours first.
            double v = 0; for (int i = Math.Max(0, r - 1); i <= Math.Min(7, r + 1); i++) for (int j = Math.Max(0, c - 1); j <= Math.Min(7, c + 1); j++) v += g[i * 8 + j];
            if ((v /= 9) > 30) { s += v; x += v * (c - 3.5) / 3.5; y += v * (3.5 - r) / 3.5; }
        }
        return s > 0 ? (x / s, y / s, s) : (0, 0, 0);
    }

    /// <summary>3x3 box average normalized by actual neighborhood size (4 on corners, 6 on edges, 9 interior) so edge hover is not attenuated.</summary>
    public static void Smooth3x3(ReadOnlySpan<double> g, Span<double> o)
    {
        for (int r = 0; r < 8; r++)
        {
            int r0 = Math.Max(0, r - 1), r1 = Math.Min(7, r + 1);
            for (int c = 0; c < 8; c++)
            {
                int c0 = Math.Max(0, c - 1), c1 = Math.Min(7, c + 1), n = 0;
                double s = 0;
                for (int i = r0; i <= r1; i++) for (int j = c0; j <= c1; j++) { s += g[i * 8 + j]; n++; }
                o[r * 8 + c] = s / n;
            }
        }
    }

    /// <summary>Pattern 1: negative-dominant EMI stripes.</summary>
    public static bool NegativeStripe(ReadOnlySpan<double> g)
    {
        double up = 0, down = 0;
        foreach (double v in g) if (v > 35) up += v; else if (v < -35) down -= v;
        return down > 250 && down > up * .65;
    }

    /// <summary>Pattern 2: alternating-row (or column) Cirque mux interference (+90/-60 stripe signature).</summary>
    public static bool AlternatingStripe(ReadOnlySpan<double> g)
    {
        Span<double> rf = stackalloc double[8], rl = stackalloc double[8], rr = stackalloc double[8], cf = stackalloc double[8];
        for (int r = 0; r < 8; r++)
        {
            double sAll = 0, sL = 0, sR = 0;
            for (int c = 0; c < 8; c++)
            {
                double v = g[r * 8 + c];
                sAll += v;
                if (c < 4) sL += v; else sR += v;
                cf[c] += v;
            }
            rf[r] = sAll / 8; rl[r] = sL / 4; rr[r] = sR / 4;
        }
        for (int c = 0; c < 8; c++) cf[c] /= 8;
        return SignFlips(rf, 22) >= 2 || SignFlips(rl, 35) >= 2 || SignFlips(rr, 35) >= 2 || SignFlips(cf, 25) >= 2;

        static int SignFlips(ReadOnlySpan<double> m, double thr)
        {
            int flips = 0;
            double prev = m[1] - m[0];
            for (int i = 1; i < 7; i++)
            {
                double cur = m[i + 1] - m[i];
                if (Math.Abs(prev) >= thr && Math.Abs(cur) >= thr && prev * cur < 0) flips++;
                prev = cur;
            }
            return flips;
        }
    }

    /// <summary>Pattern 3: diffuse common-mode positive floor shift across most cells without a localized thumb peak.</summary>
    public static bool DiffuseShift(ReadOnlySpan<double> g, ReadOnlySpan<double> sm)
    {
        Span<double> tmp = stackalloc double[64];
        int pos = 0;
        double peak = double.MinValue;
        for (int i = 0; i < 64; i++)
        {
            double v = g[i];
            tmp[i] = v;
            if (v > 20) pos++;
            if (sm[i] > peak) peak = sm[i];
        }
        if (pos < 40) return false;
        tmp.Sort();
        double med = (tmp[31] + tmp[32]) * .5;
        return med >= 25 && (peak - med) < Math.Max(35, med * .75);
    }

    /// <summary>
    /// Detects Cirque trackpad electrical interference: negative-dominant stripes, alternating-row stripes, or diffuse common-mode shifts.
    /// </summary>
    public static bool Interference(ReadOnlySpan<short> g)
    {
        if (g.Length != 64) return false;
        Span<double> d = stackalloc double[64], sm = stackalloc double[64];
        for (int i = 0; i < 64; i++) d[i] = g[i];
        if (NegativeStripe(d) || AlternatingStripe(d)) return true;
        Smooth3x3(d, sm);
        return DiffuseShift(d, sm);
    }

    public static void Live(ReadOnlySpan<short> g, double x, double y, Span<double> o)
    {
        var (cx, cy, s) = Center(g); double dc = (x - cx) * 3.5, dr = (cy - y) * 3.5;
        for (int i = 0; i < 64; i++)
        {
            double r = i / 8, c = i % 8;
            if (s <= 200) { double u = c - 3.5 - x * 3.5, v = r - 3.5 + y * 3.5; o[i] = 260 * Math.Exp(-(u * u + v * v) / 2.5); continue; }   // touched before any picture arrived
            r -= dr; c -= dc; int r0 = (int)Math.Floor(r), c0 = (int)Math.Floor(c); double fr = r - r0, fc = c - c0;
            o[i] = (At(g, r0, c0) * (1 - fc) + At(g, r0, c0 + 1) * fc) * (1 - fr) + (At(g, r0 + 1, c0) * (1 - fc) + At(g, r0 + 1, c0 + 1) * fc) * fr;
        }
        static double At(ReadOnlySpan<short> g, int r, int c) => r is < 0 or > 7 || c is < 0 or > 7 ? 0 : g[r * 8 + c];
    }
}
