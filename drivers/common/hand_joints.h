// 26 OpenXR hand joints from five curls, in the OpenXR grip-pose frame.
#pragma once
#include <cmath>
#include "thumb_pose.h"

namespace sword {
struct Vec3 { float x, y, z; };
struct Quat { float x, y, z, w; };
struct Joint { Vec3 p; Quat q; float r; };

inline Vec3 operator+(Vec3 a, Vec3 b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
inline Vec3 operator-(Vec3 a, Vec3 b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
inline Vec3 operator*(Vec3 a, float s) { return {a.x * s, a.y * s, a.z * s}; }
inline Vec3 Cross(Vec3 a, Vec3 b) { return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x}; }
inline Vec3 Norm(Vec3 a) { float m = std::sqrt(a.x * a.x + a.y * a.y + a.z * a.z); return m > 1e-9f ? a * (1 / m) : a; }
inline Quat operator*(Quat a, Quat b) {
    return {a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y, a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w, a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z};
}
inline Vec3 Rotate(Quat q, Vec3 v) { Vec3 u{q.x, q.y, q.z}; Vec3 t = Cross(u, v) * 2; return v + t * q.w + Cross(u, t); }
inline Quat RotX(float a) { return {std::sin(a / 2), 0, 0, std::cos(a / 2)}; }
inline Quat RotY(float a) { return {0, std::sin(a / 2), 0, std::cos(a / 2)}; }
inline Quat Conj(Quat q) { return {-q.x, -q.y, -q.z, q.w}; }

// Orientation whose -Z is `fwd` and whose +Y is as close to `up` as possible.
inline Quat Look(Vec3 fwd, Vec3 up) {
    Vec3 z = Norm(fwd) * -1, x = Norm(Cross(up, z)), y = Cross(z, x);
    float t = x.x + y.y + z.z;
    if (t > 0) { float s = std::sqrt(t + 1) * 2; return {(y.z - z.y) / s, (z.x - x.z) / s, (x.y - y.x) / s, s / 4}; }
    if (x.x > y.y && x.x > z.z) { float s = std::sqrt(1 + x.x - y.y - z.z) * 2; return {s / 4, (y.x + x.y) / s, (z.x + x.z) / s, (y.z - z.y) / s}; }
    if (y.y > z.z) { float s = std::sqrt(1 + y.y - x.x - z.z) * 2; return {(y.x + x.y) / s, s / 4, (z.y + y.z) / s, (z.x - x.z) / s}; }
    float s = std::sqrt(1 + z.z - x.x - y.y) * 2; return {(z.x + x.z) / s, (z.y + y.z) / s, s / 4, (x.y - y.x) / s};
}

inline void HandJoints(bool left, const float curl[5], double tx, double ty, Joint out[26]) {
    constexpr float D = 3.14159265f / 180;
    // Right hand in the wrist frame: +X right, +Y back of the hand, -Z toward the fingertips.
    struct Finger { Vec3 base, knuckle; float len[3], yaw, r; };
    static const Finger F[4] = {
        {{-.020f, .002f, -.028f}, {-.027f, .004f, -.092f}, {.040f, .024f, .021f}, 4, 1.00f},
        {{-.005f, .004f, -.026f}, {-.005f, .006f, -.094f}, {.045f, .028f, .022f}, 0, 1.00f},
        {{.008f, .002f, -.026f}, {.015f, .004f, -.088f}, {.041f, .026f, .022f}, -4, .95f},
        {{.019f, -.002f, -.028f}, {.032f, -.002f, -.079f}, {.032f, .019f, .019f}, -9, .85f}};
    const Vec3 up{0, 1, 0}, fwd{0, 0, -1};
    Quat id{0, 0, 0, 1};
    out[1] = {{0, 0, 0}, id, .024f};
    out[0] = {(F[1].base + F[1].knuckle) * .5f, id, .022f};

    float c = curl[0];
    float t[4]; const double down = thumb::Down(c);
    for (int i = 0; i < 4; i++) t[i] = float(thumb::Eval(thumb::kXr[1][i], tx, ty) * (1 - down) + thumb::Eval(thumb::kXr[0][i], tx, ty) * down) * D;
    Vec3 p{-.026f, -.012f, -.018f}; Quat q = Look({-.55f, -.25f, -.80f}, {-.6f, .8f, 0}) * RotY(t[0]) * RotX(-t[1]);
    out[2] = {p, q, .013f};
    p = p + Rotate(q, fwd) * .045f; q = q * RotX(-t[2]); out[3] = {p, q, .012f};
    p = p + Rotate(q, fwd) * .033f; q = q * RotX(-t[3]); out[4] = {p, q, .0105f};
    p = p + Rotate(q, fwd) * .025f; out[5] = {p, q, .009f};

    for (int f = 0; f < 4; f++) {
        const Finger& g = F[f];
        Joint* j = out + 6 + f * 5;
        c = curl[f + 1];
        j[0] = {g.base, Look(g.knuckle - g.base, up), .012f * g.r};
        p = g.knuckle;
        q = RotY(g.yaw * (1 - c) * D) * RotX(-(6 + 64 * c) * D); j[1] = {p, q, .0105f * g.r};
        p = p + Rotate(q, fwd) * g.len[0]; q = q * RotX(-(7 + 76 * c) * D); j[2] = {p, q, .0092f * g.r};
        p = p + Rotate(q, fwd) * g.len[1]; q = q * RotX(-(5 + 45 * c) * D); j[3] = {p, q, .0083f * g.r};
        p = p + Rotate(q, fwd) * g.len[2]; j[4] = {p, q, .0072f * g.r};
    }

    // Wrist to grip frame: palm normal along X, fingers wrapping the handle (Z), forearm 25 degrees behind it.
    Quat w = RotX(25 * D) * Quat{-.5f, -.5f, -.5f, .5f};
    Vec3 o{.032f, .077f, .036f};
    for (int i = 0; i < 26; i++) {
        out[i].p = o + Rotate(w, out[i].p);
        out[i].q = w * out[i].q;
        if (left) { out[i].p.x = -out[i].p.x; out[i].q.y = -out[i].q.y; out[i].q.z = -out[i].q.z; }
    }
}
} // namespace sword
