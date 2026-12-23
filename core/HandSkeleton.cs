using System.Numerics;

namespace SwordUnlock.Core;

/// <summary>
/// The right hand's bones from drivers/openvr/src/hand_bones.h in the "with controller" range, so the viewer bends the way SteamVR does.
/// The left hand is its mirror image. Conventions adapted from Valve's handskeletonsimulation sample (BSD-3-Clause).
/// </summary>
public static class HandSkeleton
{
    public const int Count = 26; public const float Reach = .62f;
    public static readonly int[] Parent = [-1, 0, 1, 2, 3, 4, 1, 6, 7, 8, 9, 1, 11, 12, 13, 14, 1, 16, 17, 18, 19, 1, 21, 22, 23, 24];
    public static readonly Vector3 Wrist = new(.034038f, .036503f, .164722f);
    const double D = Math.PI / 180;
    static readonly double[] MetaSplay = [13, 0, -15, -27], ProxSplay = [3, 0, -1, -2];
    static readonly Quaternion[] Open = Pose(0), Fist = Pose(1);

    // Same tables and meaning as drivers/common/thumb_pose.h; the parity test compares the two.
    public const double MenuX = -1.53, MenuY = -.32, SystemX = -.29, SystemY = -1.35;
    static readonly double[,,] Thumb =
        { { { -11.15, -13.37, 13.36, 1.48, 2.56, 4.56 }, { 37.67, 0.74, -4.40, 2.62, -4.45, 0.16 }, { 36.60, 6.57, -43.09, -8.30, 4.32, -5.57 }, { 31.51, 10.72, -38.32, 2.31, -7.13, -13.34 }, { -13.73, -11.99, 13.33, 0.95, -3.46, 4.89 }, { 0.23, -2.96, 7.65, -2.13, 3.97, 0.72 } },
        { { -4.97, -10.11, 2.65, 3.87, -1.44, 5.25 }, { 54.29, 1.28, -6.03, 0.26, -1.90, -0.08 }, { 27.47, 7.57, -40.93, -4.54, -1.92, -9.27 }, { 30.52, 8.84, -33.35, -3.68, -0.39, -0.83 }, { -17.18, -12.11, 23.01, -1.10, 3.54, 5.72 }, { 2.21, -2.01, 6.94, 0.22, -1.21, 0.90 } } };
    static double Angle(int height, int i, double x, double y)
    {
        x = Math.Clamp(x, -1.7, 1); y = Math.Clamp(y, -1.5, 1);
        return Thumb[height, i, 0] + Thumb[height, i, 1] * x + Thumb[height, i, 2] * y + Thumb[height, i, 3] * x * x + Thumb[height, i, 4] * x * y + Thumb[height, i, 5] * y * y;
    }
    static Quaternion Roll(double curl, double splay, double twist)
    {
        double th = Math.Sqrt(curl * curl + splay * splay), s = th > 0 ? Math.Sin(th / 2) / th : .5, c = Math.Cos(th / 2), ct = Math.Cos(twist / 2), st = Math.Sin(twist / 2);
        return new((float)(c * st), (float)(splay * ct * s - curl * st * s), (float)(curl * ct * s + splay * st * s), (float)(c * ct));
    }
    static Quaternion ThumbBone(int bone, int height, double x, double y)
    {
        double A(int i) => Angle(height, i, x, y) * D;
        return bone switch { 0 => Meta(Roll(A(0), A(1), A(4))), 1 => Swing(A(2), A(5)), _ => Swing(A(3), 0) };
    }
    public static double Unpack(byte b) => (sbyte)b / 40.0;
    public static byte Pack(double v) => (byte)(sbyte)Math.Clamp(Math.Round(v * 40), -127, 127);

    static Quaternion Swing(double curl, double splay)
    {
        double th = Math.Sqrt(curl * curl + splay * splay), s = th > 0 ? Math.Sin(th / 2) / th : .5;
        return new(0, (float)(splay * s), (float)(curl * s), (float)Math.Cos(th / 2));
    }
    static Quaternion Meta(Quaternion q) { var r = new Quaternion(.5f, -.5f, .5f, .5f) * q; return new(-r.W, r.Z, -r.Y, r.X); }
    static Quaternion[] Pose(double c)
    {
        var q = new Quaternion[Count]; Array.Fill(q, Quaternion.Identity); c *= Reach;
        q[1] = Quaternion.Normalize(new(-.078608f, .920279f, -.379296f, -.055147f));
        q[2] = Meta(Swing((10 + 5 * c) * D, 40 * D)); q[3] = q[4] = Swing(90 * c * D, 0);
        for (int f = 0; f < 4; f++)
        {
            int b = 6 + 5 * f; q[b] = Meta(Swing(5 * c * D, MetaSplay[f] * D)); q[b + 1] = Swing(90 * c * D, ProxSplay[f] * D); q[b + 2] = q[b + 3] = Swing((5 + 80 * c) * D, 0);
        }
        return q;
    }

    /// <summary>Rotations relative to each parent bone.</summary>
    /// <param name="curl">thumb, index, middle, ring, pinky in 0..1</param>
    /// <param name="tx">spot under the thumb, in pad radii from the pad centre; mirrored for the left hand</param>
    public static void Compute(ReadOnlySpan<float> curl, double tx, double ty, Span<Quaternion> o)
    {
        for (int i = 0; i < Count; i++) o[i] = i < 2 ? Open[i] : Quaternion.Slerp(Open[i], Fist[i], curl[i < 6 ? 0 : 1 + (i - 6) / 5]);
        float down = (float)Math.Clamp(curl[0] / .85, 0, 1);
        for (int i = 0; i < 3; i++) o[2 + i] = Quaternion.Slerp(ThumbBone(i, 1, tx, ty), ThumbBone(i, 0, tx, ty), down);
    }
}
