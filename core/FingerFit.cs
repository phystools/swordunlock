namespace SwordUnlock.Core;

/// <summary>
/// Personal finger calibration. The user holds a few hand poses; from those we learn how much each of the 16 sensors
/// says about each finger, so hand size, grip and neighbouring fingers are measured instead of assumed.
/// </summary>
public static class FingerFit
{
    // Sensors under the thumb (menu, system) and the unused ones say nothing about the four fingers.
    static readonly int[] Use = [1, 5, 6, 8, 9, 10, 11, 12, 13, 14];
    public static readonly string[] Names = ["index", "middle", "ring", "pinky"];

    /// <summary>The poses in order. Lift = the finger that is raised while the others keep holding, or -1.</summary>
    public static readonly (string Say, int Lift)[] Poses =
    [
        ("Rest the controller on your palm with all fingers open", -1), ("Grip with all fingers and pull the trigger fully", -1),
        ("Keep gripping, and lift only your index finger", 0), ("Keep gripping, and lift only your middle finger", 1),
        ("Keep gripping, and lift your ring finger as far as is comfortable", 2), ("Keep gripping, and lift only your pinky", 3),
        ("Keep gripping, and rest your thumb on Menu without pressing it", -1), ("Keep gripping, and rest your thumb on System without pressing it", -1),
    ];

    /// <param name="p">Average raw reading of each pose, in the order of <see cref="Poses"/>. The two thumb poses may be missing.</param>
    public static (FingerCal Cal, List<string> Weak) Fit(IReadOnlyList<double[]> p)
    {
        var (basic, _) = FingerCal.FromCapture(p[0], p[1]);
        var d = p.Select(x => x.Select((v, i) => v - p[0][i]).ToArray()).ToArray();
        var w = new double[4][]; var weak = new List<string>();
        for (int f = 0; f < 4; f++)
        {
            // A lifted finger is open. The fingers beside it get dragged along, so what they do in that pose counts for little.
            var rows = new List<(double[] X, double Y, double W)> { (d[1], 1, 2) };
            for (int k = 0; k < 4; k++) rows.Add((d[2 + k], k == f ? 0 : 1, k == f ? 1.5 : Math.Abs(k - f) == 1 ? 0.15 : 1));
            var c = Ridge(rows);
            double Learned(double[] x) => Out(Dot(c, x));
            double Basic(double[] x) => Math.Clamp((FingerCal.Signals(x)[f] - FingerCal.Dead[f]) / basic.Span[f], 0, 1);
            // Keep the learned weights only if they separate "lifted" from "holding" better than the plain range does.
            double learned = Learned(d[1]) - Learned(d[2 + f]), plain = Basic(d[1]) - Basic(d[2 + f]);
            double size = Use.Max(i => Math.Abs(d[1][i] - d[2 + f][i]));
            if (size >= 10 && learned > .5 && learned >= plain) w[f] = c;
            else if (plain < .35) weak.Add(Names[f]);
        }
        weak.AddRange(FingerCal.Buttons(p).Weak);
        return (basic with { Weights = w, Poses = [.. p] }, weak);
    }

    public static double Out(double v) => Math.Clamp((v - .06) / .88, 0, 1);
    public static double Dot(double[] w, double[] delta) { double s = 0; for (int i = 0; i < Use.Length; i++) s += w[i] * delta[Use[i]]; return s; }
    public static int Inputs => Use.Length;

    static double[] Ridge(List<(double[] X, double Y, double W)> rows)
    {
        // Sensors differ tenfold in size, so scale each by its own largest change. The floor keeps pure noise from being amplified.
        int n = Use.Length; var scale = Use.Select(i => 1 / Math.Max(25, rows.Max(r => Math.Abs(r.X[i])))).ToArray();
        var a = new double[n, n + 1]; for (int i = 0; i < n; i++) a[i, i] = 0.03;
        foreach (var (x, y, w) in rows)
            for (int i = 0; i < n; i++) { double xi = x[Use[i]] * scale[i]; for (int j = 0; j < n; j++) a[i, j] += w * xi * x[Use[j]] * scale[j]; a[i, n] += w * xi * y; }
        for (int i = 0; i < n; i++)   // Gaussian elimination; the ridge term keeps every pivot positive
            for (int r = 0; r < n; r++) { if (r == i) continue; double k = a[r, i] / a[i, i]; for (int j = i; j <= n; j++) a[r, j] -= k * a[i, j]; }
        return [.. Enumerable.Range(0, n).Select(i => a[i, n] / a[i, i] * scale[i])];
    }
}
