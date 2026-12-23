// Local\SwordUnlockTelemetryV1: written by swordunlock_service, read by both drivers. Mirrors core/SharedMemory.cs.
#pragma once
#include <windows.h>
#include <atomic>
#include <cstdint>
#include <cstring>

#pragma pack(push, 1)
struct SwordHandStateV1 {
    uint8_t connected, role, guard_floating, thumb_hover_on;
    char serial[24];
    uint64_t timestamp_us; // QPC microseconds
    float curl[5];         // thumb, index, middle, ring, pinky
    float splay[5];
    float cap_menu, cap_sys, thumb_hover_z;
    uint16_t attiny_raw[16];
    int16_t attiny_delta[16];
    int16_t cirque_8x8[64];
    float imu_quat[4]; // w x y z
    uint32_t btn_mask;
    float pad_x, pad_y;
    uint16_t batt_mv;
    uint8_t batt_pct;
    uint8_t live;        // bit 0: imu_quat is live, bit 1: buttons and pad are live
    uint8_t reserved[4]; // [0] counts requests to re-align the heading, [1] [2]: int8 thumb x, y in 1/40 pad radii (see thumb_pose.h)
};
struct SwordUnlockShmV1 { uint32_t magic, version; volatile uint32_t seq; uint32_t flags; SwordHandStateV1 left, right; };
struct SwordHapticsV1 { uint32_t magic; volatile uint32_t left_count; float left[3]; volatile uint32_t right_count; float right[3]; }; // seconds, Hz, amplitude
#pragma pack(pop)
static_assert(sizeof(SwordHandStateV1) == 316 && sizeof(SwordUnlockShmV1) == 648 && sizeof(SwordHapticsV1) == 36, "shared memory layout");

namespace sword {
constexpr uint32_t kMagic = 0x53575244;
enum Button : uint32_t { kTrigger = 1u << 0, kGrip = 1u << 2, kMenu = 1u << 12, kSystem = 1u << 13, kPadClick = 1u << 18, kPadTouch = 1u << 20 };

inline uint64_t NowUs() {
    static const LONGLONG f = [] { LARGE_INTEGER x; QueryPerformanceFrequency(&x); return x.QuadPart; }();
    LARGE_INTEGER c; QueryPerformanceCounter(&c);
    return uint64_t(c.QuadPart / f) * 1000000u + uint64_t(c.QuadPart % f) * 1000000u / f;
}

template <class T> class Mapping {
public:
    explicit Mapping(const wchar_t* name, DWORD access) : name_(name), access_(access) {}
    ~Mapping() { if (p_) UnmapViewOfFile(p_); if (h_) CloseHandle(h_); }
    Mapping(const Mapping&) = delete; Mapping& operator=(const Mapping&) = delete;
    T* get() {
        if (p_) return p_;
        ULONGLONG t = GetTickCount64();
        if (t < next_) return nullptr;
        next_ = t + 500;
        h_ = OpenFileMappingW(access_, FALSE, name_);
        if (!h_) return nullptr;
        p_ = static_cast<T*>(MapViewOfFile(h_, access_, 0, 0, sizeof(T)));
        if (!p_) { CloseHandle(h_); h_ = nullptr; }
        return p_;
    }
private:
    const wchar_t* name_; DWORD access_; HANDLE h_ = nullptr; T* p_ = nullptr; ULONGLONG next_ = 0;
};

class Telemetry {
public:
    // Copies one hand; false when the service is stopped, stale, or that controller is not connected.
    bool Read(bool left, SwordHandStateV1& out) {
        auto* m = map_.get();
        if (!m) return false;
        for (int i = 0; i < 64; i++) {
            uint32_t a = m->seq;
            std::atomic_thread_fence(std::memory_order_acquire);
            if (!(a & 1)) {
                bool ok = m->magic == kMagic && m->version == 1;
                memcpy(&out, left ? &m->left : &m->right, sizeof(out));
                std::atomic_thread_fence(std::memory_order_acquire);
                if (m->seq == a) return ok && out.connected && out.role == (left ? 1 : 2) && NowUs() - out.timestamp_us < 1000000u;
            }
            YieldProcessor();
        }
        return false;
    }
private:
    Mapping<SwordUnlockShmV1> map_{L"Local\\SwordUnlockTelemetryV1", FILE_MAP_READ};
};
} // namespace sword
