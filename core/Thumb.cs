namespace SwordUnlock.Core;

public enum ThumbAt { Away, Near, Pad, Button }

/// <summary>Works out where the thumb is and how far down, from the buttons, the pad and the two sensors under Menu and System.</summary>
public sealed class ThumbTracker
{
    /// <summary>A sensor reading that counts as touching Menu or System, and the smallest one that counts as hovering.</summary>
    public const double Contact = .35, Hint = .1;
    /// <summary>Above the noise of an empty pad.</summary>
    public const double NearPad = 120;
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

    /// <returns>How far down the thumb is: 0 raised, 0.85 touching, 1 pressing.</returns>
    public double Step(ButtonState? b, bool hover, double? hoverZ, (double X, double Y) over, double menu, double sys, bool left, double dt)
    {
        double side = left ? -1 : 1, down = FingerModel.Thumb(b, hover, hoverZ), x = RestX, y = RestY, tau = .06; uint m = b?.Mask ?? 0;
        // Between the two buttons the stronger sensor wins smoothly.
        double wm = menu * menu, ws = sys * sys, wb = wm + ws + 1e-9, bx = (HandSkeleton.MenuX * wm + HandSkeleton.SystemX * ws) / wb, by = (HandSkeleton.MenuY * wm + HandSkeleton.SystemY * ws) / wb, near = Math.Max(menu, sys);
        if ((m & ButtonState.Menu) != 0) (x, y) = (HandSkeleton.MenuX, HandSkeleton.MenuY);
        else if ((m & ButtonState.System) != 0) (x, y) = (HandSkeleton.SystemX, HandSkeleton.SystemY);
        else if ((m & (ButtonState.PadTouch | ButtonState.PadClick)) != 0) (x, y, tau) = (b!.PadX * side, b.PadY, .015);   // full speed, no matrix needed
        else if (near >= Contact) { (x, y) = (bx, by); down = Math.Max(down, .85); }
        else
        {
            double pad = hoverZ > NearPad || down >= .85 ? down : 0, button = hover && near > Hint ? near / Contact * .78 : 0, wp = pad * pad, wq = button * button;
            if (wp + wq > 0) (x, y) = ((over.X * side * wp + bx * wq) / (wp + wq), (over.Y * wp + by * wq) / (wp + wq));
            down = Math.Max(down, button);
        }
        double k = 1 - Math.Exp(-dt / tau); X += (x - X) * k; Y += (y - Y) * k;
        return down;
    }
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

    /// <summary>
    /// About every 7 seconds the pad returns one picture of interference: stripes that are mostly below zero. A thumb is one blob above zero.
    /// </summary>
    public static bool Interference(ReadOnlySpan<short> g)
    {
        double up = 0, down = 0; foreach (short v in g) if (v > 35) up += v; else if (v < -35) down -= v;
        return down > 300 && down > up * .8;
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
