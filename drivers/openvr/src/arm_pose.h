// Hand pose for setups without base stations: rotation from the controller's own motion sensor, position from a
// simple arm hung off the headset. Heading drifts slowly, so it can be re-aligned to where the user is facing.
#pragma once
#include <cmath>
#include "hand_bones.h"

namespace arm {
using bones::Q; using bones::V;
constexpr double kPi = 3.14159265358979;
inline double Wrap(double a) { while (a > kPi) a -= 2 * kPi; while (a < -kPi) a += 2 * kPi; return a; }
inline Q Yaw(double a) { return {std::cos(a / 2), 0, std::sin(a / 2), 0}; }
inline V Turn(const Q& q, double x, double y, double z) { return bones::Rot(q, V{x, y, z}); }
// Heading of -Z. When it points almost straight up or down, the top (+Y) of the device says where it faces instead.
inline double Heading(const Q& q) {
    V f = Turn(q, 0, 0, -1);
    if (std::fabs(f.y) > .94) { V u = Turn(q, 0, 1, 0); double s = f.y > 0 ? -1 : 1; f = {u.x * s, 0, u.z * s}; }
    return std::atan2(-f.x, -f.z);
}

struct Result { Q q; V p, vel, ang; };

class Model {
public:
    explicit Model(bool left) : side_(left ? -1 : 1) {}
    void Recenter() { aligned_ = false; }
    void Reset() { aligned_ = started_ = false; }

    // imu: controller rotation with an arbitrary heading. follow: a position from another tracked device, or null.
    Result Step(const Q& imu, bool headOk, const Q& headQ, const V& headP, const V* follow, double t) {
        const double hy = headOk ? Heading(headQ) : 0;
        const V head = headOk ? headP : V{0, 1.6f, 0};
        if (!aligned_ && (headOk || !started_)) { yaw_ = Wrap(hy - Heading(imu)); body_ = hy; aligned_ = headOk; }
        double dt = started_ ? t - t_ : 0;
        Result r{}; r.q = Yaw(yaw_) * imu;
        // The shoulders turn with the head only once it has turned well past them, so looking around does not drag the hands.
        double d = Wrap(hy - body_); if (std::fabs(d) > .6) body_ = Wrap(body_ + d - std::copysign(.6, d)); else if (dt > 0) body_ = Wrap(body_ + d * std::fmin(1, dt * .5));
        if (follow) r.p = *follow;
        else {
            V f = Turn(r.q, 0, 0, -1); double up = std::fmin(1, std::fmax(0, double(f.y)));   // raising the hand also lifts the elbow
            V e = Turn(Yaw(body_), side_ * .19, -.50 + .16 * up, -.02 - .10 * up);
            r.p = {head.x + e.x + f.x * .30f, head.y + e.y + f.y * .30f, head.z + e.z + f.z * .30f};
        }
        if (started_ && dt > 1e-4 && dt < .1) {
            double k = 1 - std::exp(-dt / .02); auto mix = [&](double& o, double n) { o = o + (n - o) * k; };
            mix(v_.x, (r.p.x - p_.x) / dt); mix(v_.y, (r.p.y - p_.y) / dt); mix(v_.z, (r.p.z - p_.z) / dt);
            Q c{q_.w, -q_.x, -q_.y, -q_.z}, dq = r.q * c; double s = dq.w < 0 ? -2 : 2;
            mix(w_.x, s * dq.x / dt); mix(w_.y, s * dq.y / dt); mix(w_.z, s * dq.z / dt);
        } else if (!started_ || dt >= .1) v_ = w_ = V{};
        if (dt > 1e-4 || !started_) { p_ = r.p; q_ = r.q; t_ = t; }
        started_ = true; r.vel = v_; r.ang = w_;
        return r;
    }
private:
    double side_, yaw_ = 0, body_ = 0, t_ = 0; bool aligned_ = false, started_ = false; V p_{}, v_{}, w_{}; Q q_{1, 0, 0, 0};
};

// The Sword has five buttons and a pad, an Index controller also has A, B and a stick. The pad is the stick; clicking its
// centre is A, clicking it while pushed to a side is the stick click. The choice is held until release.
struct PadMap {
    bool a = false, stick = false; double x = 0, y = 0;
    void Step(bool touch, bool click, double px, double py) {
        double r = std::sqrt(px * px + py * py), k = touch && r > .15 ? std::fmin(1, (r - .15) / .8) / r : 0;
        x = px * k; y = py * k;
        if (!click) a = stick = false; else if (!a && !stick) (r < .5 ? a : stick) = true;
    }
};

struct HoldTimer { double since = -1; bool fired = false; bool Step(bool down, double t, double hold) { if (!down) { since = -1; fired = false; return false; } if (since < 0) since = t; if (fired || t - since < hold) return false; return fired = true; } };
} // namespace arm
