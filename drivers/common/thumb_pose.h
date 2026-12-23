// Where the thumb is on the Sword's top face, turned into joint angles.
// (x, y) is the spot under the thumb: pad radii from the pad centre, +y forward, +x to the right of a right hand (mirrored for the left).
// Menu and System lie in the same plane as the pad. The tables are quadratics {1, x, y, x^2, xy, y^2} fitted by inverse kinematics
// against the Sword's render model: [0] thumb touching, [1] thumb 24 mm above. Mirrored in core/HandSkeleton.cs.
#pragma once
#include <cstdint>

namespace thumb {
constexpr double kMenuX = -1.53, kMenuY = -.32, kSystemX = -.29, kSystemY = -1.35;
// SteamVR hand: metacarpal curl, splay; knuckle bend; tip bend; metacarpal roll; knuckle sideways. Degrees.
constexpr double kHand[2][6][6] =
    {{{-11.15, -13.37, 13.36, 1.48, 2.56, 4.56}, {37.67, 0.74, -4.40, 2.62, -4.45, 0.16}, {36.60, 6.57, -43.09, -8.30, 4.32, -5.57}, {31.51, 10.72, -38.32, 2.31, -7.13, -13.34}, {-13.73, -11.99, 13.33, 0.95, -3.46, 4.89}, {0.23, -2.96, 7.65, -2.13, 3.97, 0.72}},
     {{-4.97, -10.11, 2.65, 3.87, -1.44, 5.25}, {54.29, 1.28, -6.03, 0.26, -1.90, -0.08}, {27.47, 7.57, -40.93, -4.54, -1.92, -9.27}, {30.52, 8.84, -33.35, -3.68, -0.39, -0.83}, {-17.18, -12.11, 23.01, -1.10, 3.54, 5.72}, {2.21, -2.01, 6.94, 0.22, -1.21, 0.90}}};
// OpenXR hand: base yaw, base pitch, knuckle bend, tip bend. Degrees.
constexpr double kXr[2][4][6] =
    {{{-3.71, -5.88, -0.27, -0.30, 1.16, 0.05}, {-20.74, -13.40, 23.18, 4.54, -1.38, 5.53}, {20.11, 4.24, -30.54, -6.45, 3.71, -3.65}, {26.04, 6.93, -36.38, -5.91, 2.22, -8.79}},
     {{8.43, -5.29, -2.39, -0.36, 0.73, 0.74}, {-26.75, -13.35, 23.37, 5.47, -1.42, 4.64}, {18.56, 3.81, -28.72, -7.39, 3.91, -3.06}, {25.19, 6.60, -36.16, -7.46, 2.52, -7.84}}};
inline double Clamp(double v, double lo, double hi) { return v < lo ? lo : v > hi ? hi : v; }
inline double Eval(const double (&k)[6], double x, double y) {
    x = Clamp(x, -1.7, 1); y = Clamp(y, -1.5, 1);
    return k[0] + k[1] * x + k[2] * y + k[3] * x * x + k[4] * x * y + k[5] * y * y;
}
inline double Unpack(uint8_t b) { return int8_t(b) / 40.0; }
// A curl of .85 is contact without a click.
inline double Down(double curl) { return Clamp(curl / .85, 0, 1); }
} // namespace thumb
