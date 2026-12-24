// Loads both DLLs, checks their exports and entry points, and checks the hand models. Prints joints for the C# parity test.
#include <windows.h>
#include <cstdio>
#include <string>
#include "../openvr/src/arm_pose.h"
#include "../openvr/src/hand_bones.h"
#include "hand_joints.h"
#include "swordunlock_shm.h"
#define XR_NO_PROTOTYPES
#include <openxr/openxr.h>
#include <openxr/openxr_loader_negotiation.h>
static int bad = 0;
#define CHECK(c) do { if (!(c)) { printf("FAIL %s\n", #c); bad++; } } while (0)

static bones::V Tip(const vr::VRBoneTransform_t* b, int finger, int upto) {
    bones::Q q{1, 0, 0, 0}; bones::V p{0, 0, 0};
    auto step = [&](const vr::VRBoneTransform_t& t) { auto d = bones::Rot(q, {t.position.v[0], t.position.v[1], t.position.v[2]}); p = {p.x + d.x, p.y + d.y, p.z + d.z}; q = q * bones::Q{t.orientation.w, t.orientation.x, t.orientation.y, t.orientation.z}; };
    step(b[1]); for (int i = finger; i <= upto; i++) step(b[i]);
    return p;
}

int main(int argc, char** argv) {
    if (argc == 2 && std::string(argv[1]) == "bones") {   // compared with core/HandSkeleton.cs
        const float c[3][5] = {{0, 0, 0, 0, 0}, {1, 1, 1, 1, 1}, {.8f, .1f, .5f, .9f, .3f}}; bones::Skeleton R(false); vr::VRBoneTransform_t b[31];
        const double at[3][2] = {{0, 0}, {thumb::kMenuX, thumb::kMenuY}, {.4, -.6}}; int n = 0;
        for (auto& k : c) { R.Compute(0, k, at[n][0], at[n][1], b); n++; for (int i = 0; i < 26; i++) { auto& q = b[i].orientation; printf("%.5f %.5f %.5f %.5f\n", q.x, q.y, q.z, q.w); } }
        return 0;
    }
    // Skeletons mirror left/right, every quaternion is unit length, and closing the hand brings tips toward the palm.
    const float open[5]{}, fist[5]{1, 1, 1, 1, 1};
    vr::VRBoneTransform_t lo[31], lf[31], ro[31], rf[31], rw[31]; bones::Skeleton L(true), R(false);
    L.Compute(1, open, 0, 0, lo); L.Compute(1, fist, 0, 0, lf); R.Compute(1, open, 0, 0, ro); R.Compute(1, fist, 0, 0, rf); R.Compute(0, fist, 0, 0, rw);
    for (auto* s : {lo, lf, ro, rf, rw}) for (int i = 0; i < 31; i++) { auto& q = s[i].orientation; CHECK(std::fabs(q.w * q.w + q.x * q.x + q.y * q.y + q.z * q.z - 1) < 1e-3); }
    for (int f = 0; f < 4; f++) {
        int m = 6 + 5 * f; auto a = Tip(lo, m, m + 4), b = Tip(ro, m, m + 4), c = Tip(rf, m, m + 4), k = Tip(rf, m, m);
        CHECK(std::fabs(a.x + b.x) < 1e-3 && std::fabs(a.y - b.y) < 1e-3 && std::fabs(a.z - b.z) < 1e-3);
        auto dist = [](bones::V u, bones::V v) { return std::sqrt((u.x - v.x) * (u.x - v.x) + (u.y - v.y) * (u.y - v.y) + (u.z - v.z) * (u.z - v.z)); };
        CHECK(dist(b, k) > .13 && dist(c, k) < .5 * dist(b, k));
        auto aux = rf[27 + f].position; auto d = Tip(rf, m, m + 3); CHECK(std::fabs(aux.v[0] - d.x) < 1e-4 && std::fabs(aux.v[2] - d.z) < 1e-4);
    }
    sword::Joint j[26]; sword::HandJoints(false, open, 0, 0, j); CHECK(j[10].p.y < j[1].p.y - .1f); // open fingers point along -Y of the grip frame
    sword::HandJoints(false, fist, 0, 0, j); CHECK(j[15].p.x < j[12].p.x); CHECK(std::sqrt(j[15].p.x * j[15].p.x + j[15].p.y * j[15].p.y) < .06f); // closed fingers wrap the handle axis

    {   // The thumb reaches the pad, Menu and System, rises when it lets go, and is mirrored between hands.
        const double at[4][2] = {{0, 0}, {.6, 0}, {thumb::kMenuX, thumb::kMenuY}, {thumb::kSystemX, thumb::kSystemY}}; const sword::Vec3 pad{.0032f, .0122f, -.0732f}, n{.024f, .886f, -.462f}, ex{1, -.02f, .01f}, ey{0, -.462f, -.886f};
        const float rest[5]{};
        for (auto& a : at) {
            sword::HandJoints(false, fist, a[0], a[1], j); auto want = pad + ex * float(a[0] * .0194) + ey * float(a[1] * .0194) + n * .009f, e = j[5].p - want; CHECK(std::sqrt(e.x * e.x + e.y * e.y + e.z * e.z) < .004f);
            sword::Joint m[26]; sword::HandJoints(true, fist, a[0], a[1], m); CHECK(std::fabs(m[5].p.x + j[5].p.x) < 1e-5 && std::fabs(m[5].p.z - j[5].p.z) < 1e-5);
            sword::HandJoints(false, rest, a[0], a[1], m); auto up = m[5].p - j[5].p; CHECK(up.x * n.x + up.y * n.y + up.z * n.z > .018f);
            R.Compute(0, fist, a[0], a[1], rw); L.Compute(0, fist, a[0], a[1], lf); auto r = Tip(rw, 2, 5), l = Tip(lf, 2, 5); CHECK(std::fabs(r.x + l.x) < 1e-3 && std::fabs(r.y - l.y) < 1e-3 && std::fabs(r.z - l.z) < 1e-3);
        }
        // Floating thumb height descends smoothly from 0.0 (away) -> 0.25 -> 0.55 -> 0.78 (near) -> 0.85 (touch) across all 4 quadrants without clipping.
        const double quads[4][2] = {{-0.6, 0.6}, {0.6, 0.6}, {-0.6, -0.6}, {0.6, -0.6}};
        const float heights[5] = {0.0f, 0.25f, 0.55f, 0.78f, 0.85f};
        for (auto& qxy : quads) {
            float prevH = 100.0f;
            for (float hCurl : heights) {
                float fc[5] = {hCurl, 0, 0, 0, 0};
                sword::HandJoints(false, fc, qxy[0], qxy[1], j);
                auto rel = j[5].p - pad;
                float hMm = (rel.x * n.x + rel.y * n.y + rel.z * n.z - .009f) * 1000.f;
                CHECK(hMm < prevH && hMm > -2.5f);
                prevH = hMm;
            }
            CHECK(prevH < 2.0f);
        }
        CHECK(thumb::Unpack(uint8_t(int8_t(-61))) == -1.525);
    }

    {   // Hands without base stations
        using namespace arm; auto near_ = [](double a, double b, double e = 1e-3) { return std::fabs(a - b) < e; };
        const V head{1, 1.7f, 2}; Model A(true), B(false);
        auto l = A.Step(Yaw(2.1), true, Yaw(.7), head, nullptr, 0), r = B.Step(Yaw(-1), true, Yaw(.7), head, nullptr, 0);
        CHECK(near_(Heading(l.q), .7) && near_(Heading(r.q), .7));                      // both face where the head faces
        V ll = Turn(Yaw(-.7), l.p.x - head.x, l.p.y - head.y, l.p.z - head.z), rr = Turn(Yaw(-.7), r.p.x - head.x, r.p.y - head.y, r.p.z - head.z);
        CHECK(near_(ll.x, -rr.x) && ll.x < -.1 && ll.y < -.3 && ll.z < -.2 && near_(ll.z, rr.z));   // left of, below and in front of the head
        for (int i = 1; i <= 200; i++) l = A.Step(Yaw(2.1 + i * .005), true, Yaw(.7), head, nullptr, i * .005);   // turning at 1 rad/s
        CHECK(near_(l.ang.y, 1, .02) && near_(l.ang.x, 0, .02) && near_(Heading(l.q), 1.7, .01));
        auto still = A.Step(Yaw(3.1), true, Yaw(1.1), head, nullptr, 1.005); CHECK(std::fabs(still.p.x - l.p.x) < .02);   // a glance to the side leaves the hand
        A.Recenter(); l = A.Step(Yaw(3.1), true, Yaw(-.4), head, nullptr, 1.01); CHECK(near_(Heading(l.q), -.4));
        const V cam{.3f, 1.2f, -.5f}; l = A.Step(Yaw(3.1), true, Yaw(-.4), head, &cam, 1.02); CHECK(near_(l.p.x, .3) && near_(l.p.z, -.5));
        Model C(true); C.Step(Yaw(1), false, Yaw(0), head, nullptr, 0); l = C.Step(Yaw(1), true, Yaw(.5), head, nullptr, .01); CHECK(near_(Heading(l.q), .5));   // aligns once a headset appears
        Q up{.70711f, .70711f, 0, 0}; CHECK(near_(Heading(Yaw(.6) * up), .6, .01));     // pointing at the ceiling still has a heading
        PadMap m; m.Step(true, true, .1, .1); CHECK(m.a && !m.stick && m.x == 0); m.Step(true, true, .9, 0); CHECK(m.a && !m.stick);
        m.Step(true, false, .9, 0); CHECK(!m.a && m.x > .9); m.Step(true, true, 0, .95); CHECK(m.stick && !m.a && near_(m.y, 1)); m.Step(false, false, .9, .9); CHECK(!m.stick && m.x == 0);
        HoldTimer h; CHECK(!h.Step(true, 0, 1) && !h.Step(true, .9, 1) && h.Step(true, 1.1, 1) && !h.Step(true, 2, 1) && !h.Step(false, 3, 1) && !h.Step(true, 3.1, 1));
    }

    HMODULE d = LoadLibraryW(L"driver_swordunlock.dll"); CHECK(d);
    if (d) { auto f = reinterpret_cast<void* (*)(const char*, int*)>(GetProcAddress(d, "HmdDriverFactory")); int rc = 0; CHECK(f && f(vr::IServerTrackedDeviceProvider_Version, &rc)); CHECK(f && !f("IVRNothing_001", &rc) && rc == vr::VRInitError_Init_InterfaceNotFound); }
    HMODULE x = LoadLibraryW(L"swordunlock_openxr_layer.dll"); CHECK(x);
    if (x) {
        auto f = reinterpret_cast<PFN_xrNegotiateLoaderApiLayerInterface>(GetProcAddress(x, "xrNegotiateLoaderApiLayerInterface"));
        XrNegotiateLoaderInfo li{XR_LOADER_INTERFACE_STRUCT_LOADER_INFO, XR_LOADER_INFO_STRUCT_VERSION, sizeof li, 1, 1, XR_MAKE_VERSION(1, 0, 0), XR_MAKE_VERSION(1, 0x3ff, 0xfff)};
        XrNegotiateApiLayerRequest rq{XR_LOADER_INTERFACE_STRUCT_API_LAYER_REQUEST, XR_API_LAYER_INFO_STRUCT_VERSION, sizeof rq};
        CHECK(f && f(&li, "XR_API_LAYER_PHYSTOOLS_swordunlock_hand_tracking", &rq) == XR_SUCCESS && rq.getInstanceProcAddr && rq.createApiLayerInstance);
        li.minInterfaceVersion = 2; CHECK(f && f(&li, "XR_API_LAYER_PHYSTOOLS_swordunlock_hand_tracking", &rq) == XR_ERROR_INITIALIZATION_FAILED);
    }
    printf("%s\n", bad ? "native tests FAILED" : "native tests passed");
    return bad;
}
