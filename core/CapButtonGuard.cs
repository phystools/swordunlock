namespace SwordUnlock.Core;

/// <summary>
/// Index / Knuckles-style (CapSense) noise guard for one faceplate cap button: Menu (CH4) or System (CH7).
/// 1) grip-crosstalk cancellation (the caller passes the predicted grip leak in counts),
/// 2) median-of-3 on the delta (kills single-frame spikes and much of the aliased 50/60 Hz hum at ~30 Hz),
/// 3) slow adaptive idle baseline (frozen while hovering or touching) plus a live idle noise estimate that gates the
///    dead zone at max(dead, 3.2 * idle_rms),
/// 4) Schmitt-trigger hover / contact levels with 2-frame onset confirmation, so the output never chatters,
/// 5) mutual exclusion with a thumb that is physically on the trackpad (MI_02 PadTouch / PadClick).
/// Output is 0 when idle, Hint..Contact while hovering and Contact..1 while touching, so the downstream
/// <see cref="ThumbTracker.Hint"/> and <see cref="ThumbTracker.Contact"/> thresholds see exactly the guarded state.
/// </summary>
public sealed class CapButtonGuard
{
    public enum Level { Idle, Hover, Contact }

    /// <summary>Dead zone follows this many idle RMS counts once the channel is noisier than its calibrated dead zone.</summary>
    public const double NoiseGain = 3.2;
    const double MaxNoiseDead = 22, InitRms = 4, MinRange = 6, MinHyst = 3;
    const double DriftUp = .01, DriftDown = .03, DriftWarm = .1, DriftHover = .001, VarSlow = .03, VarWarm = .15;
    const int WarmFrames = 20;

    readonly double[] _hist = new double[3];
    int _count, _at, _frames, _hintRun, _contactRun;
    double _drift, _var = InitRms * InitRms;

    public Level State { get; private set; }
    /// <summary>Estimated idle noise of the unfiltered delta, in counts.</summary>
    public double IdleRms => Math.Sqrt(_var);
    /// <summary>Effective dead zone used on the last frame, in counts.</summary>
    public double DeadZone { get; private set; }
    /// <summary>Last filtered value (median-of-3, grip leak and idle drift removed), in counts.</summary>
    public double Filtered { get; private set; }
    /// <summary>The last frame was quiet idle noise; the finger model may let this channel's baseline follow it.</summary>
    public bool Quiet { get; private set; } = true;

    public void Reset()
    {
        Array.Clear(_hist);
        _count = _at = _frames = _hintRun = _contactRun = 0;
        _drift = 0; _var = InitRms * InitRms; State = Level.Idle; DeadZone = Filtered = 0; Quiet = true;
    }

    /// <param name="delta">Counts above the finger model baseline.</param>
    /// <param name="leak">Predicted grip crosstalk in counts (subtracted before any threshold).</param>
    /// <param name="dead">Calibrated dead zone in counts.</param>
    /// <param name="span">Calibrated range above the dead zone in counts.</param>
    /// <param name="padActive">The thumb is on the trackpad (MI_02 PadTouch or PadClick).</param>
    /// <returns>0 idle, Hint..Contact hovering, Contact..1 touching.</returns>
    public double Step(double delta, double leak, double dead, double span, bool padActive)
    {
        _hist[_at] = delta; _at = (_at + 1) % 3; if (_count < 3) _count++;
        // Until three samples exist, the smaller one wins so a first-frame spike cannot start anything.
        double med = _count == 3 ? Median3(_hist[0], _hist[1], _hist[2]) : _count == 2 ? Math.Min(_hist[0], _hist[1]) : delta;
        double sig = med - Math.Max(0, leak);
        double x = sig - _drift, rms = Math.Sqrt(_var);
        double deadEff = Math.Clamp(NoiseGain * rms, dead, Math.Max(dead, MaxNoiseDead));
        // The full-touch point stays where calibration put it, so a noisier channel loses hover depth, never the touch.
        double range = Math.Max(dead + span - deadEff, MinRange);
        double hintAt = deadEff + ThumbTracker.Hint * range, contactAt = deadEff + ThumbTracker.Contact * range;
        double hyst = Math.Max(MinHyst, 1.5 * rms);
        Filtered = x; DeadZone = deadEff;

        if (padActive)
        {
            // A thumb on the pad cannot also rest on Menu or System; its proximity is not a hover hint. Adaptation pauses.
            State = Level.Idle; _hintRun = _contactRun = 0; Quiet = false;
            return 0;
        }

        switch (State)
        {
            case Level.Idle:
                _hintRun = x >= hintAt ? _hintRun + 1 : 0;
                if (_hintRun >= 2) State = Level.Hover;
                break;
            case Level.Hover:
                if (x < hintAt - hyst) State = Level.Idle;
                break;
            case Level.Contact:
                if (x < contactAt - hyst) State = x < hintAt - hyst ? Level.Idle : Level.Hover;
                break;
        }
        if (State == Level.Contact) _contactRun = 0;
        else
        {
            _contactRun = x >= contactAt ? _contactRun + 1 : 0;
            if (State == Level.Hover && _contactRun >= 2) State = Level.Contact;
        }
        if (State != Level.Idle) _hintRun = 0;

        // Adapt only on quiet idle frames: a rising thumb (above max(3.5 rms, dead / 2)) must never be learned as drift or noise.
        double gate = Math.Max(3.5 * rms, .5 * deadEff);
        Quiet = State == Level.Idle && _hintRun == 0 && x < gate;
        if (Quiet)
        {
            bool warm = ++_frames <= WarmFrames;
            double e = sig - _drift;
            _drift += e * (warm ? DriftWarm : e < 0 ? DriftDown : DriftUp);
            // Noise floor from the unfiltered residual (winsorized at 2.5 rms): the median-filtered signal is gated at 3.2x the raw idle RMS.
            double r = Math.Clamp(delta - Math.Max(0, leak) - _drift, -2.5 * rms - .5, 2.5 * rms + .5);
            _var += (r * r - _var) * (warm ? VarWarm : VarSlow);
        }
        else if (State != Level.Contact) _drift += (sig - _drift) * DriftHover;   // a thumb parked near for many seconds fades out slowly

        double u = Math.Clamp((x - deadEff) / range, 0, 1);
        return State switch
        {
            Level.Contact => Math.Max(u, ThumbTracker.Contact),
            Level.Hover => Math.Clamp(u, ThumbTracker.Hint, ThumbTracker.Contact - 1e-3),
            _ => 0,
        };
    }

    static double Median3(double a, double b, double c) =>
        a > b ? (b > c ? b : a > c ? c : a) : (a > c ? a : b > c ? c : b);
}
