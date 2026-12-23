// SwordUnlock SteamVR driver. Publishes one Index-compatible virtual controller per hand: fingers come from
// shared memory, the 6-DOF pose is mirrored from the real Lighthouse-tracked Sword. Never touches USB.
#include <openvr_driver.h>
#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <memory>
#include <string>
#include <thread>
#include "arm_pose.h"
#include "hand_bones.h"
#include "swordunlock_shm.h"

using namespace vr;
static const char* const kSection = "driver_swordunlock";

static void Log(const char* f, ...) { char b[512]; va_list a; va_start(a, f); vsnprintf(b, sizeof b, f, a); va_end(a); VRDriverLog()->Log(b); }
static float Setting(const std::string& k, float d) { EVRSettingsError e = VRSettingsError_None; float v = VRSettings()->GetFloat(kSection, k.c_str(), &e); return e == VRSettingsError_None ? v : d; }
static bool SettingB(const char* k, bool d) { EVRSettingsError e = VRSettingsError_None; bool v = VRSettings()->GetBool(kSection, k, &e); return e == VRSettingsError_None ? v : d; }

struct PhysicalPose { bool found = false, tracked = false; DriverPose_t pose{}; bool headOk = false; bones::Q headQ{1, 0, 0, 0}; bones::V headP{}; bool follow = false; bones::V followP{}; };

static HmdQuaternion_t FromMatrix(const HmdMatrix34_t& m) {
    HmdQuaternion_t q;
    q.w = std::sqrt(std::fmax(0, 1 + m.m[0][0] + m.m[1][1] + m.m[2][2])) / 2;
    q.x = std::copysign(std::sqrt(std::fmax(0, 1 + m.m[0][0] - m.m[1][1] - m.m[2][2])) / 2, m.m[2][1] - m.m[1][2]);
    q.y = std::copysign(std::sqrt(std::fmax(0, 1 - m.m[0][0] + m.m[1][1] - m.m[2][2])) / 2, m.m[0][2] - m.m[2][0]);
    q.z = std::copysign(std::sqrt(std::fmax(0, 1 - m.m[0][0] - m.m[1][1] + m.m[2][2])) / 2, m.m[1][0] - m.m[0][1]);
    return q;
}

class SwordHand final : public ITrackedDeviceServerDriver {
public:
    explicit SwordHand(bool left) : left_(left), skel_(left), arm_(left) {}
    const char* Serial() const { return left_ ? "swordunlock_left" : "swordunlock_right"; }

    EVRInitError Activate(uint32_t id) override {
        auto* p = VRProperties(); auto* in = VRDriverInput();
        prop_ = p->TrackedDeviceToPropertyContainer(id);
        const std::string side = left_ ? "left" : "right";
        p->SetStringProperty(prop_, Prop_TrackingSystemName_String, "swordunlock");
        p->SetStringProperty(prop_, Prop_ManufacturerName_String, "phystools");
        // Index identity: existing Index bindings and finger-tracking code paths then work unchanged.
        p->SetStringProperty(prop_, Prop_ModelNumber_String, left_ ? "Knuckles Left" : "Knuckles Right");
        p->SetStringProperty(prop_, Prop_SerialNumber_String, Serial());
        p->SetStringProperty(prop_, Prop_ControllerType_String, "knuckles");
        p->SetStringProperty(prop_, Prop_RenderModelName_String, ("{indexcontroller}valve_controller_knu_1_0_" + side).c_str());
        p->SetStringProperty(prop_, Prop_InputProfilePath_String, "{swordunlock}/input/swordunlock_profile.json");
        p->SetInt32Property(prop_, Prop_ControllerRoleHint_Int32, left_ ? TrackedControllerRole_LeftHand : TrackedControllerRole_RightHand);
        // The physical Sword is also a controller for this hand; prefer the one that has fingers.
        p->SetInt32Property(prop_, Prop_ControllerHandSelectionPriority_Int32, 1000);
        // Same room as the headset, because the hand is placed relative to it.
        ETrackedPropertyError ue; const uint64_t room = p->GetUint64Property(p->TrackedDeviceToPropertyContainer(k_unTrackedDeviceIndex_Hmd), Prop_CurrentUniverseId_Uint64, &ue);
        p->SetUint64Property(prop_, Prop_CurrentUniverseId_Uint64, ue == TrackedProp_Success && room ? room : 2);
        p->SetBoolProperty(prop_, Prop_WillDriftInYaw_Bool, false);
        p->SetBoolProperty(prop_, Prop_DeviceProvidesBatteryStatus_Bool, true);
        const std::string icon = "{indexcontroller}/icons/" + side + "_controller_status_";
        p->SetStringProperty(prop_, Prop_NamedIconPathDeviceOff_String, (icon + "off.png").c_str());
        p->SetStringProperty(prop_, Prop_NamedIconPathDeviceReady_String, (icon + "ready.png").c_str());
        p->SetStringProperty(prop_, Prop_NamedIconPathDeviceSearching_String, (icon + "searching.gif").c_str());

        auto boolean = [&](const char* n, VRInputComponentHandle_t& h) { in->CreateBooleanComponent(prop_, n, &h); };
        auto one = [&](const char* n, VRInputComponentHandle_t& h) { in->CreateScalarComponent(prop_, n, &h, VRScalarType_Absolute, VRScalarUnits_NormalizedOneSided); };
        auto two = [&](const char* n, VRInputComponentHandle_t& h) { in->CreateScalarComponent(prop_, n, &h, VRScalarType_Absolute, VRScalarUnits_NormalizedTwoSided); };
        boolean("/input/system/click", sysClick_); boolean("/input/system/touch", sysTouch_);
        boolean("/input/a/click", aClick_); boolean("/input/a/touch", aTouch_);
        boolean("/input/b/click", bClick_); boolean("/input/b/touch", bTouch_);
        boolean("/input/trigger/click", trgClick_); boolean("/input/trigger/touch", trgTouch_); one("/input/trigger/value", trgValue_);
        boolean("/input/grip/touch", gripTouch_); one("/input/grip/value", gripValue_); one("/input/grip/force", gripForce_);
        two("/input/thumbstick/x", stickX_); two("/input/thumbstick/y", stickY_); boolean("/input/thumbstick/click", stickClick_); boolean("/input/thumbstick/touch", stickTouch_);
        two("/input/trackpad/x", padX_); two("/input/trackpad/y", padY_); one("/input/trackpad/force", padForce_); boolean("/input/trackpad/touch", padTouch_);
        static const char* const names[4] = {"/input/finger/index", "/input/finger/middle", "/input/finger/ring", "/input/finger/pinky"};
        for (int i = 0; i < 4; i++) one(names[i], finger_[i]);
        in->CreateHapticComponent(prop_, "/output/haptic", &haptic_);
        EVRInputError e = in->CreateSkeletonComponent(prop_, ("/input/skeleton/" + side).c_str(), ("/skeleton/hand/" + side).c_str(), "/pose/raw", VRSkeletalTracking_Partial, nullptr, 0, &skeleton_);
        if (e != VRInputError_None) Log("skeleton component failed for %s: %d", side.c_str(), int(e));

        const char* ax[6] = {"_x", "_y", "_z", "_pitch", "_yaw", "_roll"};
        for (int i = 0; i < 6; i++) off_[i] = Setting(side + "_offset" + ax[i], 0);
        padAsStick_ = SettingB("pad_as_thumbstick", true);
        fallback_ = SettingB("fallback_pose", true);
        menuIsA_ = SettingB("menu_is_a", false); gripFromFingers_ = SettingB("grip_from_fingers", false);
        id_ = id; active_ = true;
        SwordHandStateV1 rest{}; PushSkeleton(rest);
        return VRInitError_None;
    }
    void Deactivate() override { active_ = false; id_ = k_unTrackedDeviceIndexInvalid; }
    void EnterStandby() override {}
    void* GetComponent(const char*) override { return nullptr; }
    void DebugRequest(const char*, char* r, uint32_t n) override { if (n) r[0] = 0; }
    DriverPose_t GetPose() override { return Empty(false); }

    bool added = false;
    bool Left() const { return left_; }
    PropertyContainerHandle_t Container() const { return prop_; }
    uint32_t Id() const { return id_; }

    void Update(bool live, const SwordHandStateV1& s, const PhysicalPose& phys) {
        if (!active_) return;
        if (!live) {
            if (wasLive_) { SwordHandStateV1 rest{}; PushInputs(rest); PushSkeleton(rest); Pose(Empty(false)); wasLive_ = false; arm_.Reset(); }
            return;
        }
        wasLive_ = true;
        PushSkeleton(s); PushInputs(s);
        if (s.batt_pct != batt_) { batt_ = s.batt_pct; VRProperties()->SetFloatProperty(prop_, Prop_DeviceBatteryPercentage_Float, batt_ / 100.f); }

        DriverPose_t pose = Empty(true);
        if (phys.found && phys.tracked) pose = phys.pose;
        else if (fallback_) {
            // No base stations. SteamVR then reports the Sword as untracked, without even a rotation, so use its motion sensor.
            const double t = s.timestamp_us * 1e-6;
            const bool held = hold_.Step((s.live & 2) && (s.btn_mask & sword::kSystem), t, 1.0);   // same gesture as SteamVR's own recenter
            if (held || s.reserved[0] != recenters_) { recenters_ = s.reserved[0]; arm_.Recenter(); }
            const bool imu = s.live & 1;
            bones::Q q{1, 0, 0, 0}; if (imu) q = {s.imu_quat[0], s.imu_quat[1], s.imu_quat[2], s.imu_quat[3]};
            if (imu != hadImu_) { hadImu_ = imu; arm_.Recenter(); }
            const auto r = arm_.Step(q, phys.headOk, phys.headQ, phys.headP, phys.follow ? &phys.followP : nullptr, t);
            pose.poseIsValid = true; pose.result = TrackingResult_Running_OK;   // games ignore hands reported as anything less
            pose.qRotation = {r.q.w, r.q.x, r.q.y, r.q.z};
            pose.vecPosition[0] = r.p.x; pose.vecPosition[1] = r.p.y; pose.vecPosition[2] = r.p.z;
            pose.vecVelocity[0] = r.vel.x; pose.vecVelocity[1] = r.vel.y; pose.vecVelocity[2] = r.vel.z;
            pose.vecAngularVelocity[0] = r.ang.x; pose.vecAngularVelocity[1] = r.ang.y; pose.vecAngularVelocity[2] = r.ang.z;
        }
        ApplyOffset(pose);
        Pose(pose);
    }

private:
    static DriverPose_t Empty(bool connected) {
        DriverPose_t p{}; p.qWorldFromDriverRotation.w = p.qDriverFromHeadRotation.w = p.qRotation.w = 1;
        p.deviceIsConnected = connected; p.result = connected ? TrackingResult_Running_OutOfRange : TrackingResult_Uninitialized;
        return p;
    }
    void Pose(const DriverPose_t& p) { VRServerDriverHost()->TrackedDevicePoseUpdated(id_, p, sizeof p); }

    void ApplyOffset(DriverPose_t& p) const {
        constexpr double D = 3.14159265358979 / 180;
        // Device-local offset, applied through the head transform so SteamVR keeps predicting the real motion.
        bones::Q y{std::cos(off_[4] * D / 2), 0, std::sin(off_[4] * D / 2), 0}, x{std::cos(off_[3] * D / 2), std::sin(off_[3] * D / 2), 0, 0}, z{std::cos(off_[5] * D / 2), 0, 0, std::sin(off_[5] * D / 2)}, q = y * x * z;
        p.qDriverFromHeadRotation = {q.w, q.x, q.y, q.z};
        for (int i = 0; i < 3; i++) p.vecDriverFromHeadTranslation[i] = off_[i];
    }

    void PushSkeleton(const SwordHandStateV1& s) {
        VRBoneTransform_t b[bones::kCount];
        const double tx = thumb::Unpack(s.reserved[1]), ty = thumb::Unpack(s.reserved[2]);
        skel_.Compute(0, s.curl, tx, ty, b); VRDriverInput()->UpdateSkeletonComponent(skeleton_, VRSkeletalMotionRange_WithController, b, bones::kCount);
        skel_.Compute(1, s.curl, tx, ty, b); VRDriverInput()->UpdateSkeletonComponent(skeleton_, VRSkeletalMotionRange_WithoutController, b, bones::kCount);
    }

    void PushInputs(const SwordHandStateV1& s) {
        auto* in = VRDriverInput();
        auto B = [&](VRInputComponentHandle_t h, bool v) { in->UpdateBooleanComponent(h, v, 0); };
        auto F = [&](VRInputComponentHandle_t h, float v) { in->UpdateScalarComponent(h, v, 0); };
        // Buttons exist only when the service may read them; touch and grip always work from the capacitive sensors.
        const uint32_t m = (s.live & 2) ? s.btn_mask : 0;
        const bool trigger = m & sword::kTrigger, grip = m & sword::kGrip, menu = m & sword::kMenu, sys = m & sword::kSystem, click = m & sword::kPadClick;
        const bool touch = (m & sword::kPadTouch) || (!(s.live & 2) && s.curl[0] >= .84f && s.cap_menu < .35f && s.cap_sys < .35f);
        B(sysClick_, sys); B(sysTouch_, sys || s.cap_sys >= .35f);
        // Menu is B, which most games (VRChat included) use to open their menu; the middle of the pad is A.
        pad_.Step(touch || click, click, s.pad_x, s.pad_y);
        const bool center = padAsStick_ && pad_.a, menuTouch = menu || s.cap_menu >= .35f, a = menuIsA_ ? menu : center, b = menuIsA_ ? center : menu;
        B(aClick_, a); B(aTouch_, a || (menuIsA_ && menuTouch));
        B(bClick_, b); B(bTouch_, b || (!menuIsA_ && menuTouch));
        B(trgClick_, trigger); F(trgValue_, trigger ? 1.f : 0.f); B(trgTouch_, trigger || s.curl[1] >= .35f);
        const float wrap = (s.curl[2] + s.curl[3] + s.curl[4]) / 3;
        B(gripTouch_, grip || s.curl[2] >= .35f); F(gripValue_, grip ? 1.f : gripFromFingers_ ? wrap : 0.f);   // the Sword is always held, so wrapped fingers alone must not mean "grab"
        F(gripForce_, grip ? 1.f : 0.f);
        const float x = touch ? s.pad_x : 0, y = touch ? s.pad_y : 0;
        F(stickX_, padAsStick_ ? float(pad_.x) : 0); F(stickY_, padAsStick_ ? float(pad_.y) : 0); B(stickClick_, padAsStick_ && pad_.stick); B(stickTouch_, padAsStick_ && touch);
        F(padX_, padAsStick_ ? 0 : x); F(padY_, padAsStick_ ? 0 : y); F(padForce_, !padAsStick_ && click ? 1.f : 0.f); B(padTouch_, !padAsStick_ && touch);
        for (int i = 0; i < 4; i++) F(finger_[i], s.curl[i + 1]);
    }

    const bool left_; bones::Skeleton skel_; arm::Model arm_; arm::PadMap pad_; arm::HoldTimer hold_; uint8_t recenters_ = 0; bool hadImu_ = false, menuIsA_ = false, gripFromFingers_ = false;
    std::atomic<bool> active_{false}; std::atomic<uint32_t> id_{k_unTrackedDeviceIndexInvalid};
    PropertyContainerHandle_t prop_ = k_ulInvalidPropertyContainer;
    VRInputComponentHandle_t sysClick_ = 0, sysTouch_ = 0, aClick_ = 0, aTouch_ = 0, bClick_ = 0, bTouch_ = 0, trgClick_ = 0, trgTouch_ = 0, trgValue_ = 0, gripTouch_ = 0, gripValue_ = 0, gripForce_ = 0,
        stickX_ = 0, stickY_ = 0, stickClick_ = 0, stickTouch_ = 0, padX_ = 0, padY_ = 0, padForce_ = 0, padTouch_ = 0, finger_[4]{}, haptic_ = 0, skeleton_ = 0;
    float off_[6]{}; bool padAsStick_ = true, fallback_ = true, wasLive_ = false; int batt_ = -1;
};

class Provider final : public IServerTrackedDeviceProvider {
public:
    EVRInitError Init(IVRDriverContext* c) override {
        VR_INIT_SERVER_DRIVER_CONTEXT(c);
        hand_[0] = std::make_unique<SwordHand>(true); hand_[1] = std::make_unique<SwordHand>(false);
        run_ = true; thread_ = std::thread([this] { Loop(); });
        return VRInitError_None;
    }
    void Cleanup() override { run_ = false; if (thread_.joinable()) thread_.join(); hand_[0].reset(); hand_[1].reset(); VR_CLEANUP_SERVER_DRIVER_CONTEXT(); }
    const char* const* GetInterfaceVersions() override { return k_InterfaceVersions; }
    bool ShouldBlockStandbyMode() override { return false; }
    void EnterStandby() override {}
    void LeaveStandby() override {}

    void RunFrame() override {
        // Devices are created on first sight of a controller, so SteamVR shows nothing for people without one attached.
        for (int i = 0; i < 2; i++)
            if (seen_[i] && !hand_[i]->added) { hand_[i]->added = true; VRServerDriverHost()->TrackedDeviceAdded(hand_[i]->Serial(), TrackedDeviceClass_Controller, hand_[i].get()); }
        VREvent_t e;
        while (VRServerDriverHost()->PollNextEvent(&e, sizeof e)) {
            if (e.eventType != VREvent_Input_HapticVibration) continue;
            const auto& h = e.data.hapticVibration;
            auto* m = haptics_.get();
            if (!m || m->magic != sword::kMagic) continue;
            const bool l = h.containerHandle == hand_[0]->Container(), r = h.containerHandle == hand_[1]->Container();
            if (!l && !r) continue;
            float* v = l ? m->left : m->right;
            v[0] = h.fDurationSeconds; v[1] = h.fFrequency; v[2] = h.fAmplitude;
            InterlockedIncrement(reinterpret_cast<volatile LONG*>(l ? &m->left_count : &m->right_count));
        }
    }

private:
    PhysicalPose Find(const SwordHandStateV1& s, bool left, const TrackedDevicePose_t* poses) {
        PhysicalPose r; auto* p = VRProperties(); uint32_t& cached = phys_[left ? 0 : 1];
        auto matches = [&](uint32_t i) {
            if (i >= k_unMaxTrackedDeviceCount || !poses[i].bDeviceIsConnected || i == hand_[0]->Id() || i == hand_[1]->Id()) return 0;
            auto c = p->TrackedDeviceToPropertyContainer(i); ETrackedPropertyError e;
            if (p->GetInt32Property(c, Prop_DeviceClass_Int32, &e) != TrackedDeviceClass_Controller) return 0;
            if (_stricmp(p->GetStringProperty(c, Prop_SerialNumber_String, &e).c_str(), s.serial) == 0) return 2;
            return p->GetStringProperty(c, Prop_ModelNumber_String, &e) == (left ? "Pimax Left" : "Pimax Right") ? 1 : 0;
        };
        if (cached == k_unTrackedDeviceIndexInvalid || !poses[cached].bDeviceIsConnected || tick_ % 240 == 0) {
            uint32_t best = k_unTrackedDeviceIndexInvalid; int score = 0;
            for (uint32_t i = 0; i < k_unMaxTrackedDeviceCount; i++) if (int m = matches(i); m > score) { score = m; best = i; }
            if (best != cached) { cached = best; Log("%s hand %s (device %d)", left ? "left" : "right", best == k_unTrackedDeviceIndexInvalid ? "has no Lighthouse device, using its motion sensor" : "matched its Sword, and follows it whenever base stations track it", int(best)); }
            FindFollow(left, poses);
        }
        if (poses[0].bPoseIsValid) { const auto& h = poses[0].mDeviceToAbsoluteTracking; auto q = FromMatrix(h); r.headOk = true; r.headQ = {q.w, q.x, q.y, q.z}; r.headP = {h.m[0][3], h.m[1][3], h.m[2][3]}; }
        if (uint32_t f = follow_[left ? 0 : 1]; f != k_unTrackedDeviceIndexInvalid && poses[f].bPoseIsValid) { const auto& h = poses[f].mDeviceToAbsoluteTracking; r.follow = true; r.followP = {h.m[0][3], h.m[1][3], h.m[2][3]}; }
        if (cached == k_unTrackedDeviceIndexInvalid) return r;
        const auto& t = poses[cached]; const auto& m = t.mDeviceToAbsoluteTracking;
        r.found = true; r.tracked = t.bPoseIsValid && (t.eTrackingResult == TrackingResult_Running_OK || t.eTrackingResult == TrackingResult_Running_OutOfRange);
        auto& d = r.pose;
        d.qWorldFromDriverRotation.w = d.qDriverFromHeadRotation.w = 1;
        d.qRotation = FromMatrix(m);
        for (int i = 0; i < 3; i++) { d.vecPosition[i] = m.m[i][3]; d.vecVelocity[i] = t.vVelocity.v[i]; }
        for (int i = 0; i < 3; i++) d.vecAngularVelocity[i] = t.vAngularVelocity.v[i];
        d.result = t.eTrackingResult; d.poseIsValid = t.bPoseIsValid; d.deviceIsConnected = true;
        return r;
    }

    // Optional: take the position from any other SteamVR device, such as a camera-based hand tracker, chosen by serial number.
    void FindFollow(bool left, const TrackedDevicePose_t* poses) {
        const int n = left ? 0 : 1; char want[128] = ""; EVRSettingsError se = VRSettingsError_None;
        VRSettings()->GetString(kSection, left ? "left_follow_serial" : "right_follow_serial", want, sizeof want, &se);
        uint32_t best = k_unTrackedDeviceIndexInvalid;
        if (se == VRSettingsError_None && want[0])
            for (uint32_t i = 1; i < k_unMaxTrackedDeviceCount; i++) {
                if (!poses[i].bDeviceIsConnected || i == hand_[0]->Id() || i == hand_[1]->Id()) continue;
                ETrackedPropertyError e; auto* p = VRProperties();
                if (_stricmp(p->GetStringProperty(p->TrackedDeviceToPropertyContainer(i), Prop_SerialNumber_String, &e).c_str(), want) == 0) { best = i; break; }
            }
        if (best != follow_[n]) { follow_[n] = best; Log("%s hand position source: device %d", left ? "left" : "right", int(best)); }
    }

    void Loop() {
        sword::Telemetry tel;
        auto next = std::chrono::steady_clock::now();
        while (run_) {
            next += std::chrono::microseconds(6944); // 144 Hz
            std::this_thread::sleep_until(next);
            if (auto now = std::chrono::steady_clock::now(); now > next + std::chrono::milliseconds(100)) next = now;
            tick_++;
            TrackedDevicePose_t poses[k_unMaxTrackedDeviceCount]; bool have = false;
            for (int i = 0; i < 2; i++) {
                SwordHandStateV1 s{}; const bool live = tel.Read(i == 0, s);
                if (live) seen_[i] = true;
                PhysicalPose ph;
                if (live && hand_[i]->added) {
                    if (!have) { VRServerDriverHost()->GetRawTrackedDevicePoses(0.f, poses, k_unMaxTrackedDeviceCount); have = true; }
                    ph = Find(s, i == 0, poses);
                }
                hand_[i]->Update(live, s, ph);
            }
        }
    }

    std::unique_ptr<SwordHand> hand_[2]; std::thread thread_; std::atomic<bool> run_{false}, seen_[2]{};
    uint32_t phys_[2] = {k_unTrackedDeviceIndexInvalid, k_unTrackedDeviceIndexInvalid}, follow_[2] = {k_unTrackedDeviceIndexInvalid, k_unTrackedDeviceIndexInvalid}; uint64_t tick_ = 0;
    sword::Mapping<SwordHapticsV1> haptics_{L"Local\\SwordUnlockHapticsV1", FILE_MAP_WRITE};
};

static Provider g_provider;
extern "C" __declspec(dllexport) void* HmdDriverFactory(const char* name, int* rc) {
    if (strcmp(name, IServerTrackedDeviceProvider_Version) == 0) return &g_provider;
    if (rc) *rc = VRInitError_Init_InterfaceNotFound;
    return nullptr;
}
