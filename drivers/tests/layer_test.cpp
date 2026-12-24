// Drives the OpenXR layer through its real negotiation path on top of a mock runtime. Do not run while the service runs:
// the test publishes its own telemetry under the real shared-memory name.
#define XR_NO_PROTOTYPES
#include <windows.h>
#include <openxr/openxr.h>
#include <openxr/openxr_loader_negotiation.h>
#include <cmath>
#include <cstdio>
#include <map>
#include <string>
#include <vector>
#include "hand_joints.h"
#include "swordunlock_shm.h"
static int bad = 0;
#define CHECK(c) do { if (!(c)) { printf("FAIL line %d: %s\n", __LINE__, #c); bad++; } } while (0)
static const char* const LAYER = "XR_API_LAYER_PHYSTOOLS_swordunlock_hand_tracking";

static float m_wrist = 9; static bool m_native, m_gripValid = true, m_rejectExtra; static std::vector<std::string> m_paths{""}; static std::vector<uint32_t> m_suggested; static uint32_t m_attached, m_synced, m_created; static uint64_t m_h = 100;
template <class T> static T H() { return reinterpret_cast<T>(++m_h); }
static XrResult XRAPI_CALL mCreate(const XrInstanceCreateInfo* i, const XrApiLayerCreateInfo*, XrInstance* o) {
    if (!m_native) for (uint32_t k = 0; k < i->enabledExtensionCount; k++) if (!strcmp(i->enabledExtensionNames[k], XR_EXT_HAND_TRACKING_EXTENSION_NAME)) return XR_ERROR_EXTENSION_NOT_PRESENT;
    m_created++; *o = H<XrInstance>(); return XR_SUCCESS;
}
static XrResult XRAPI_CALL mDestroyInstance(XrInstance) { return XR_SUCCESS; }
static XrResult XRAPI_CALL mSys(XrInstance, XrSystemId, XrSystemProperties*) { return XR_SUCCESS; }
static XrResult XRAPI_CALL mCreateSession(XrInstance, const XrSessionCreateInfo*, XrSession* s) { *s = H<XrSession>(); return XR_SUCCESS; }
static XrResult XRAPI_CALL mDestroySession(XrSession) { return XR_SUCCESS; }
static XrResult XRAPI_CALL mSuggest(XrInstance, const XrInteractionProfileSuggestedBinding* b) { if (m_rejectExtra && b->countSuggestedBindings > 1) return XR_ERROR_PATH_UNSUPPORTED; m_suggested.push_back(b->countSuggestedBindings); return XR_SUCCESS; }
static XrResult XRAPI_CALL mAttach(XrSession, const XrSessionActionSetsAttachInfo* a) { m_attached = a->countActionSets; return XR_SUCCESS; }
static XrResult XRAPI_CALL mSync(XrSession, const XrActionsSyncInfo* a) { m_synced = a->countActiveActionSets; return XR_SUCCESS; }
static XrResult XRAPI_CALL mLocate(XrSpace, XrSpace, XrTime, XrSpaceLocation* l) {
    l->locationFlags = m_gripValid ? 0xF : 0; l->pose = {{0, 0.70710678f, 0, 0.70710678f}, {1, 2, 3}}; return XR_SUCCESS;
}
static XrResult XRAPI_CALL mDestroySpace(XrSpace) { return XR_SUCCESS; }
static XrResult XRAPI_CALL mSet(XrInstance, const XrActionSetCreateInfo*, XrActionSet* s) { *s = H<XrActionSet>(); return XR_SUCCESS; }
static XrResult XRAPI_CALL mDSet(XrActionSet) { return XR_SUCCESS; }
static XrResult XRAPI_CALL mAct(XrActionSet, const XrActionCreateInfo*, XrAction* s) { *s = H<XrAction>(); return XR_SUCCESS; }
static XrResult XRAPI_CALL mASpace(XrSession, const XrActionSpaceCreateInfo*, XrSpace* s) { *s = H<XrSpace>(); return XR_SUCCESS; }
static XrResult XRAPI_CALL mPath(XrInstance, const char* s, XrPath* p) { m_paths.push_back(s); *p = m_paths.size() - 1; return XR_SUCCESS; }
static XrResult XRAPI_CALL mPathStr(XrInstance, XrPath p, uint32_t cap, uint32_t* n, char* o) { *n = uint32_t(m_paths[size_t(p)].size() + 1); if (cap >= *n) strcpy_s(o, cap, m_paths[size_t(p)].c_str()); return XR_SUCCESS; }
static XrResult XRAPI_CALL mExt(const char*, uint32_t cap, uint32_t* n, XrExtensionProperties* p) { *n = 1; if (cap) strcpy_s(p->extensionName, "XR_KHR_D3D11_enable"); return XR_SUCCESS; }
static XrResult XRAPI_CALL mHT(XrSession, const XrHandTrackerCreateInfoEXT*, XrHandTrackerEXT* t) { *t = H<XrHandTrackerEXT>(); return XR_SUCCESS; }
static XrResult XRAPI_CALL mDHT(XrHandTrackerEXT) { return XR_SUCCESS; }
static XrResult XRAPI_CALL mLHJ(XrHandTrackerEXT, const XrHandJointsLocateInfoEXT*, XrHandJointLocationsEXT* o) {
    o->isActive = XR_TRUE; for (uint32_t i = 0; i < 26; i++) { o->jointLocations[i].locationFlags = 0xF; o->jointLocations[i].pose = {{0, 0, 0, 1}, {m_wrist, 9, 9}}; o->jointLocations[i].radius = .5f; } return XR_SUCCESS;
}
static XrResult XRAPI_CALL mGipa(XrInstance, const char* n, PFN_xrVoidFunction* f) {
    static const std::map<std::string, PFN_xrVoidFunction> t = {
#define M(a, b) {#a, reinterpret_cast<PFN_xrVoidFunction>(b)}
        M(xrDestroyInstance, mDestroyInstance), M(xrGetSystemProperties, mSys), M(xrCreateSession, mCreateSession), M(xrDestroySession, mDestroySession), M(xrSuggestInteractionProfileBindings, mSuggest),
        M(xrAttachSessionActionSets, mAttach), M(xrSyncActions, mSync), M(xrLocateSpace, mLocate), M(xrDestroySpace, mDestroySpace), M(xrCreateActionSet, mSet), M(xrDestroyActionSet, mDSet), M(xrCreateAction, mAct),
        M(xrCreateActionSpace, mASpace), M(xrStringToPath, mPath), M(xrPathToString, mPathStr), M(xrEnumerateInstanceExtensionProperties, mExt)};
    static const std::map<std::string, PFN_xrVoidFunction> h = {M(xrCreateHandTrackerEXT, mHT), M(xrDestroyHandTrackerEXT, mDHT), M(xrLocateHandJointsEXT, mLHJ)};
    if (auto i = t.find(n); i != t.end()) { *f = i->second; return XR_SUCCESS; }
    if (m_native) if (auto i = h.find(n); i != h.end()) { *f = i->second; return XR_SUCCESS; }
    *f = nullptr; return XR_ERROR_FUNCTION_UNSUPPORTED;
}

int main() {
    if (HANDLE e = OpenFileMappingW(FILE_MAP_READ, FALSE, L"Local\\SwordUnlockTelemetryV1")) { CloseHandle(e); printf("SKIP: the tracking service is running\n"); return 3; }
    HANDLE map = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(SwordUnlockShmV1), L"Local\\SwordUnlockTelemetryV1");
    auto* shm = static_cast<SwordUnlockShmV1*>(MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, sizeof(SwordUnlockShmV1)));
    shm->magic = sword::kMagic; shm->version = 1; shm->left.role = 1; shm->right.role = 2;
    auto live = [&](bool l, bool r) { shm->left.connected = l; shm->right.connected = r; shm->left.timestamp_us = shm->right.timestamp_us = sword::NowUs(); };

    auto neg = reinterpret_cast<PFN_xrNegotiateLoaderApiLayerInterface>(GetProcAddress(LoadLibraryW(L"swordunlock_openxr_layer.dll"), "xrNegotiateLoaderApiLayerInterface"));
    XrNegotiateLoaderInfo li{XR_LOADER_INTERFACE_STRUCT_LOADER_INFO, XR_LOADER_INFO_STRUCT_VERSION, sizeof li, 1, 1, XR_MAKE_VERSION(1, 0, 0), XR_MAKE_VERSION(1, 0x3ff, 0xfff)};
    XrNegotiateApiLayerRequest rq{XR_LOADER_INTERFACE_STRUCT_API_LAYER_REQUEST, XR_API_LAYER_INFO_STRUCT_VERSION, sizeof rq};
    if (!neg || neg(&li, LAYER, &rq) != XR_SUCCESS) { printf("negotiation failed\n"); return 1; }
    XrApiLayerNextInfo nx{XR_LOADER_INTERFACE_STRUCT_API_LAYER_NEXT_INFO, XR_API_LAYER_NEXT_INFO_STRUCT_VERSION, sizeof nx, {}, mGipa, mCreate, nullptr}; strcpy_s(nx.layerName, LAYER);
    XrApiLayerCreateInfo lc{XR_LOADER_INTERFACE_STRUCT_API_LAYER_CREATE_INFO, XR_API_LAYER_CREATE_INFO_STRUCT_VERSION, sizeof lc, nullptr, {}, &nx};
    const char* ext[] = {"XR_KHR_D3D11_enable", XR_EXT_HAND_TRACKING_EXTENSION_NAME};

    for (int mode = 0; mode < 5; mode++) {
        // 0 runtime without hand tracking, 1 runtime with its own, 2 app does not use the extension, 3 app binds nothing, 4 runtime refuses the added binding
        m_native = mode == 1; m_rejectExtra = mode == 4; m_suggested.clear(); m_attached = m_synced = 0; m_gripValid = true;
        const bool wanted = mode != 2;
        XrInstanceCreateInfo ci{XR_TYPE_INSTANCE_CREATE_INFO}; ci.enabledExtensionNames = ext; ci.enabledExtensionCount = wanted ? 2 : 1;
        XrInstance inst; CHECK(rq.createApiLayerInstance(&ci, &lc, &inst) == XR_SUCCESS);
#define GET(n) PFN_##n n = nullptr; rq.getInstanceProcAddr(inst, #n, reinterpret_cast<PFN_xrVoidFunction*>(&n))
        GET(xrCreateSession); GET(xrDestroySession); GET(xrDestroyInstance); GET(xrSuggestInteractionProfileBindings); GET(xrAttachSessionActionSets); GET(xrSyncActions); GET(xrStringToPath);
        GET(xrCreateHandTrackerEXT); GET(xrDestroyHandTrackerEXT); GET(xrLocateHandJointsEXT); GET(xrGetSystemProperties); GET(xrEnumerateInstanceExtensionProperties);
        XrSession s; XrSessionCreateInfo sc{XR_TYPE_SESSION_CREATE_INFO}; CHECK(xrCreateSession(inst, &sc, &s) == XR_SUCCESS);
        XrPath trig, prof; xrStringToPath(inst, "/user/hand/left/input/trigger/value", &trig); xrStringToPath(inst, "/interaction_profiles/valve/index_controller", &prof);
        XrActionSuggestedBinding one{H<XrAction>(), trig}; XrInteractionProfileSuggestedBinding sb{XR_TYPE_INTERACTION_PROFILE_SUGGESTED_BINDING}; sb.interactionProfile = prof; sb.countSuggestedBindings = 1; sb.suggestedBindings = &one;
        if (mode != 3) { CHECK(xrSuggestInteractionProfileBindings(inst, &sb) == XR_SUCCESS); CHECK(m_suggested.back() == (wanted && mode != 4 ? 3u : 1u)); }
        XrActionSet mine = H<XrActionSet>(); XrSessionActionSetsAttachInfo at{XR_TYPE_SESSION_ACTION_SETS_ATTACH_INFO}; at.countActionSets = 1; at.actionSets = &mine;
        CHECK(xrAttachSessionActionSets(s, &at) == XR_SUCCESS && m_attached == (wanted ? 2u : 1u));
        if (mode == 3) CHECK(m_suggested.size() == 3 && m_suggested[0] == 2);
        XrActiveActionSet aa{mine, XR_NULL_PATH}; XrActionsSyncInfo sy{XR_TYPE_ACTIONS_SYNC_INFO}; sy.countActiveActionSets = 1; sy.activeActionSets = &aa;
        CHECK(xrSyncActions(s, &sy) == XR_SUCCESS && m_synced == (wanted ? 2u : 1u));
        uint32_t n = 0; CHECK(xrEnumerateInstanceExtensionProperties(nullptr, 0, &n, nullptr) == XR_SUCCESS && n == 2);
        if (!wanted) { CHECK(!xrCreateHandTrackerEXT && !xrLocateHandJointsEXT); xrDestroySession(s); xrDestroyInstance(inst); continue; }

        live(false, true);
        XrSystemHandTrackingPropertiesEXT hp{XR_TYPE_SYSTEM_HAND_TRACKING_PROPERTIES_EXT}; XrSystemProperties sp{XR_TYPE_SYSTEM_PROPERTIES, &hp}; CHECK(xrGetSystemProperties(inst, 1, &sp) == XR_SUCCESS && hp.supportsHandTracking);
        XrHandTrackerCreateInfoEXT hc{XR_TYPE_HAND_TRACKER_CREATE_INFO_EXT}; hc.hand = XR_HAND_RIGHT_EXT; hc.handJointSet = XR_HAND_JOINT_SET_DEFAULT_EXT; XrHandTrackerEXT R, L;
        CHECK(xrCreateHandTrackerEXT(s, &hc, &R) == XR_SUCCESS); hc.hand = XR_HAND_LEFT_EXT; CHECK(xrCreateHandTrackerEXT(s, &hc, &L) == XR_SUCCESS); hc.hand = static_cast<XrHandEXT>(7); XrHandTrackerEXT X; CHECK(xrCreateHandTrackerEXT(s, &hc, &X) == XR_ERROR_VALIDATION_FAILURE);
        XrHandJointLocationEXT j[26]; XrHandJointLocationsEXT o{XR_TYPE_HAND_JOINT_LOCATIONS_EXT}; o.jointCount = 26; o.jointLocations = j; XrHandJointsLocateInfoEXT lo{XR_TYPE_HAND_JOINTS_LOCATE_INFO_EXT}; lo.time = 1;
        float curl[5] = {.2f, .9f, .4f, 0, 1}; memcpy(shm->right.curl, curl, sizeof curl);
        shm->right.reserved[1] = uint8_t(int8_t(24)); shm->right.reserved[2] = uint8_t(int8_t(-16)); // floating thumb (+0.6, -0.4)
        live(false, true);
        CHECK(xrLocateHandJointsEXT(R, &lo, &o) == XR_SUCCESS && o.isActive);
        // Expected: the shared hand model rotated 90 degrees about Y, then moved to (1,2,3).
        sword::Joint e[26]; sword::HandJoints(false, curl, 0.6, -0.4, e); float worst = 0;
        for (int i = 0; i < 26; i++) { worst = std::fmax(worst, std::fabs(j[i].pose.position.x - (1 + e[i].p.z))); worst = std::fmax(worst, std::fabs(j[i].pose.position.y - (2 + e[i].p.y))); worst = std::fmax(worst, std::fabs(j[i].pose.position.z - (3 - e[i].p.x))); }
        CHECK(worst < 1e-5f && j[5].radius > 0 && j[5].radius < .03f);
        // The other hand has no controller: the runtime's own hand passes through, or it is inactive.
        CHECK(xrLocateHandJointsEXT(L, &lo, &o) == XR_SUCCESS && (o.isActive != 0) == m_native); if (m_native) CHECK(j[0].pose.position.x == 9); else CHECK(j[0].locationFlags == 0);
        m_gripValid = false; CHECK(xrLocateHandJointsEXT(R, &lo, &o) == XR_SUCCESS && (o.isActive != 0) == m_native);
        if (m_native) { m_wrist = -1.8e28f; CHECK(xrLocateHandJointsEXT(R, &lo, &o) == XR_SUCCESS && !o.isActive && j[0].locationFlags == 0); m_wrist = 9; } // garbage marked valid
        m_gripValid = true;
        shm->right.timestamp_us -= 5000000; CHECK(xrLocateHandJointsEXT(R, &lo, &o) == XR_SUCCESS && (o.isActive != 0) == m_native); // stale telemetry
        o.jointCount = 5; live(false, true); CHECK(m_native || xrLocateHandJointsEXT(R, &lo, &o) == XR_ERROR_VALIDATION_FAILURE);
        CHECK(xrDestroyHandTrackerEXT(R) == XR_SUCCESS && xrDestroyHandTrackerEXT(R) == XR_ERROR_HANDLE_INVALID);
        CHECK(xrDestroySession(s) == XR_SUCCESS && xrLocateHandJointsEXT(L, &lo, &o) == (XR_ERROR_HANDLE_INVALID)); CHECK(xrDestroyInstance(inst) == XR_SUCCESS);
    }
    printf("%s\n", bad ? "layer tests FAILED" : "layer tests passed");
    return bad;
}
