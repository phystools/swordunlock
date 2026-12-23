// 31-bone SteamVR skeleton. Bone conventions and default proportions are adapted from Valve's
// "handskeletonsimulation" OpenVR sample: Copyright (c) Valve Corporation, BSD-3-Clause
// (see drivers/third_party/openvr/LICENSE).
#pragma once
#include <openvr_driver.h>
#include <cmath>
#include <utility>
#include "thumb_pose.h"

namespace bones {
constexpr int kCount = 31, kAux = 26;
using B = vr::VRBoneTransform_t;
struct Q { double w, x, y, z; };
inline Q operator*(Q a, Q b) {
    return {a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z, a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
            a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x, a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w};
}
struct V { double x, y, z; };
inline V Rot(Q q, V v) { Q r = q * Q{0, v.x, v.y, v.z} * Q{q.w, -q.x, -q.y, -q.z}; return {r.x, r.y, r.z}; }

inline Q SwingTwist(double curl, double splay, double twist) {
    double th = std::sqrt(curl * curl + splay * splay), s = th > 0 ? std::sin(th / 2) / th : .5, c = std::cos(th / 2), ct = std::cos(twist / 2), st = std::sin(twist / 2);
    return {c * ct, c * st, splay * ct * s - curl * st * s, curl * ct * s + splay * st * s};
}
inline Q Curl(double a) { return {std::cos(a / 2), 0, 0, std::sin(a / 2)}; }
inline B Make(Q q, V p) { return {{float(p.x), float(p.y), float(p.z), 1.f}, {float(q.w), float(q.x), float(q.y), float(q.z)}}; }

// reach < 1 stops the fingers at the surface of a held controller.
constexpr double kLen[5][5] = {{.05, .05, .035, .025, 0}, {.03, .073, .045, .025, .02}, {.01, .091, .049, .03, .02}, {.02, .073, .045, .03, .03}, {.03, .067, .03, .025, .02}};
inline B Meta(bool left, Q q, double len) {
    // FBX convention: metacarpals carry a fixed 90 degree change of basis from the wrist.
    Q r = Q{.5, .5, -.5, .5} * q; V p = Rot(r, {len, 0, 0});
    if (!left) { std::swap(r.w, r.x); std::swap(r.y, r.z); r.x = -r.x; r.z = -r.z; p.x = -p.x; }
    return Make(r, p);
}
// Three thumb bones (2, 3, 4) from the six angles of thumb_pose.h.
inline void Thumb(bool left, const double a[6], B out[3]) {
    constexpr double D = 3.14159265358979 / 180; const double s = left ? 1 : -1;
    out[0] = Meta(left, SwingTwist(a[0] * D, a[1] * D, a[4] * D), kLen[0][0]);
    out[1] = Make(SwingTwist(a[2] * D, a[5] * D, 0), {s * kLen[0][1], 0, 0});
    out[2] = Make(Curl(a[3] * D), {s * kLen[0][2], 0, 0});
}
inline void Pose(bool left, double c, double reach, B out[kCount]) {
    constexpr double D = 3.14159265358979 / 180;
    const auto& L = kLen;
    static const double metaSplay[4] = {13, 0, -15, -27}, proxSplay[4] = {3, 0, -1, -2};
    double s = left ? 1 : -1;
    out[0] = {{0, 0, 0, 1}, {1, 0, 0, 0}};
    out[1] = left ? B{{-.034038f, .036503f, .164722f, 1}, {-.055147f, -.078608f, -.920279f, .379296f}} : B{{.034038f, .036503f, .164722f, 1}, {-.055147f, -.078608f, .920279f, -.379296f}};
    auto meta = [&](Q q, double len) { return Meta(left, q, len); };
    c *= reach;
    out[2] = meta(SwingTwist((10 + 5 * c) * D, 40 * D, 0), L[0][0]);
    out[3] = Make(SwingTwist(90 * c * D, 0, 0), {s * L[0][1], 0, 0});
    out[4] = Make(Curl(90 * c * D), {s * L[0][2], 0, 0});
    out[5] = Make({1, 0, 0, 0}, {s * L[0][3], 0, 0});
    for (int f = 0; f < 4; f++) {
        B* b = out + 6 + 5 * f; const double* l = L[f + 1];
        b[0] = meta(SwingTwist(5 * c * D, metaSplay[f] * D, 0), l[0]);
        b[1] = Make(SwingTwist(90 * c * D, proxSplay[f] * D, 0), {s * l[1], 0, 0});
        b[2] = Make(Curl((5 + 80 * c) * D), {s * l[2], 0, 0});
        b[3] = Make(Curl((5 + 80 * c) * D), {s * l[3], 0, 0});
        b[4] = Make({1, 0, 0, 0}, {s * l[4], 0, 0});
    }
}

inline B Blend(const B& a, const B& b, float t) {
    B r = a;
    for (int i = 0; i < 3; i++) r.position.v[i] = a.position.v[i] + (b.position.v[i] - a.position.v[i]) * t;
    const auto &p = a.orientation, &q = b.orientation;
    double d = double(p.w) * q.w + double(p.x) * q.x + double(p.y) * q.y + double(p.z) * q.z, sg = d < 0 ? -1 : 1, u = 1 - t, v = t;
    d *= sg;
    if (d < .9995) { double th = std::acos(d), sn = std::sin(th); u = std::sin((1 - t) * th) / sn; v = std::sin(t * th) / sn; }
    double w = u * p.w + sg * v * q.w, x = u * p.x + sg * v * q.x, y = u * p.y + sg * v * q.y, z = u * p.z + sg * v * q.z, n = std::sqrt(w * w + x * x + y * y + z * z);
    r.orientation = {float(w / n), float(x / n), float(y / n), float(z / n)};
    return r;
}

class Skeleton {
public:
    explicit Skeleton(bool left) : left_(left) {
        for (int r = 0; r < 2; r++) { Pose(left, 0, 1, open_[r]); Pose(left, 1, r == 0 ? .62 : 1, fist_[r]); }
    }
    // range 0: with controller, 1: without controller
    void Compute(int range, const float curl[5], double tx, double ty, B out[kCount]) const {
        for (int i = 0; i < kAux; i++) {
            int f = i < 2 ? -1 : i < 6 ? 0 : 1 + (i - 6) / 5;
            out[i] = f < 0 ? open_[range][i] : Blend(open_[range][i], fist_[range][i], curl[f]);
        }
        double touch[6], up[6]; B a[3], b[3];
        for (int i = 0; i < 6; i++) { touch[i] = thumb::Eval(thumb::kHand[0][i], tx, ty); up[i] = thumb::Eval(thumb::kHand[1][i], tx, ty); }
        if (range == 0) {   // the thumb lands on the pad, Menu or System
            Thumb(left_, up, a); Thumb(left_, touch, b);
            for (int i = 0; i < 3; i++) out[2 + i] = Blend(a[i], b[i], float(thumb::Down(curl[0])));
        } else {            // no controller to touch: the same open-to-fist motion, leaning towards the same spot
            const double lean[6] = {15 + touch[0] - thumb::kHand[0][0][0], 40 + touch[1] - thumb::kHand[0][1][0], 90, 90, touch[4] - thumb::kHand[0][4][0], 0};
            Thumb(left_, lean, b); for (int i = 0; i < 3; i++) out[2 + i] = Blend(open_[1][2 + i], b[i], curl[0]);
        }
        // Auxiliary bones repeat each finger's last knuckle, expressed directly in root space.
        static const int distal[5] = {4, 9, 14, 19, 24};
        for (int f = 0; f < 5; f++) {
            Q q{1, 0, 0, 0}; V p{0, 0, 0};
            auto step = [&](const B& b) { V d = Rot(q, {b.position.v[0], b.position.v[1], b.position.v[2]}); p = {p.x + d.x, p.y + d.y, p.z + d.z}; q = q * Q{b.orientation.w, b.orientation.x, b.orientation.y, b.orientation.z}; };
            step(out[1]);
            for (int i = f == 0 ? 2 : distal[f] - 3; i <= distal[f]; i++) step(out[i]);
            out[kAux + f] = Make(q, p);
        }
    }
private:
    bool left_; B open_[2][kCount], fist_[2][kCount];
};
} // namespace bones
