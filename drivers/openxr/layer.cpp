// XR_API_LAYER_PHYSTOOLS_swordunlock_hand_tracking
// Supplies XR_EXT_hand_tracking from the Sword's finger sensors, placed at the controller's own grip pose.
// Applications that do not enable the extension are passed straight through.
#define XR_NO_PROTOTYPES
#include <windows.h>
#include <openxr/openxr.h>
#include <openxr/openxr_loader_negotiation.h>
#include <cmath>
#include <cstring>
#include <map>
#include <mutex>
#include <set>
#include <string>
#include <vector>
#include "hand_joints.h"
#include "swordunlock_shm.h"

namespace {
const char* const kLayer = "XR_API_LAYER_PHYSTOOLS_swordunlock_hand_tracking";

struct Session { XrSpace grip[2]{}; bool attached = false; };
struct Tracker { XrSession session; int hand; bool real; };

struct State {
    PFN_xrGetInstanceProcAddr gipa = nullptr;
    XrInstance instance = XR_NULL_HANDLE;
    bool wanted = false, runtimeHas = false, suggested = false;
    XrActionSet set = XR_NULL_HANDLE; XrAction action = XR_NULL_HANDLE; XrPath side[2]{};
    std::map<XrSession, Session> sessions;
    std::map<XrHandTrackerEXT, Tracker> trackers;
    uint64_t nextHandle = 0x5357520000000001ull;
#define FN(n) PFN_##n n = nullptr;
#define FNS(X) X(xrDestroyInstance) X(xrGetSystemProperties) X(xrCreateSession) X(xrDestroySession) X(xrSuggestInteractionProfileBindings) X(xrAttachSessionActionSets) \
    X(xrSyncActions) X(xrLocateSpace) X(xrDestroySpace) X(xrCreateActionSet) X(xrDestroyActionSet) X(xrCreateAction) X(xrCreateActionSpace) X(xrStringToPath) X(xrPathToString) \
    X(xrEnumerateInstanceExtensionProperties) X(xrCreateHandTrackerEXT) X(xrDestroyHandTrackerEXT) X(xrLocateHandJointsEXT)
    FNS(FN)
#undef FN
} g;
std::recursive_mutex g_lock;
sword::Telemetry g_tel;
using Lock = std::lock_guard<std::recursive_mutex>;

bool Live(int hand, SwordHandStateV1& s) { return g_tel.Read(hand == 0, s); }
bool AnyLive() {
    char v[4]; if (GetEnvironmentVariableA("SWORDUNLOCK_OPENXR_ALWAYS", v, sizeof v) == 1 && v[0] == '1') return true;
    SwordHandStateV1 s; return Live(0, s) || Live(1, s);
}

// ---- Our own grip-pose action, added alongside whatever the application binds ----

bool EnsureAction() {
    if (g.action) return true;
    XrActionSetCreateInfo si{XR_TYPE_ACTION_SET_CREATE_INFO};
    strcpy_s(si.actionSetName, "swordunlock_hands"); strcpy_s(si.localizedActionSetName, "SwordUnlock hands");
    if (XR_FAILED(g.xrCreateActionSet(g.instance, &si, &g.set))) return false;
    g.xrStringToPath(g.instance, "/user/hand/left", &g.side[0]); g.xrStringToPath(g.instance, "/user/hand/right", &g.side[1]);
    XrActionCreateInfo ai{XR_TYPE_ACTION_CREATE_INFO};
    strcpy_s(ai.actionName, "swordunlock_grip"); strcpy_s(ai.localizedActionName, "SwordUnlock hand position");
    ai.actionType = XR_ACTION_TYPE_POSE_INPUT; ai.countSubactionPaths = 2; ai.subactionPaths = g.side;
    if (XR_FAILED(g.xrCreateAction(g.set, &ai, &g.action))) { g.xrDestroyActionSet(g.set); g.set = XR_NULL_HANDLE; g.action = XR_NULL_HANDLE; return false; }
    return true;
}

std::vector<XrActionSuggestedBinding> GripBindings() {
    std::vector<XrActionSuggestedBinding> b(2);
    for (int i = 0; i < 2; i++) { b[i].action = g.action; g.xrStringToPath(g.instance, i ? "/user/hand/right/input/grip/pose" : "/user/hand/left/input/grip/pose", &b[i].binding); }
    return b;
}

XRAPI_ATTR XrResult XRAPI_CALL SuggestBindings(XrInstance inst, const XrInteractionProfileSuggestedBinding* in) {
    Lock l(g_lock);
    if (!g.wanted || !in) return g.xrSuggestInteractionProfileBindings(inst, in);
    bool hands = false;
    for (uint32_t i = 0; i < in->countSuggestedBindings && !hands; i++) {
        char s[XR_MAX_PATH_LENGTH]; uint32_t n = 0;
        if (XR_SUCCEEDED(g.xrPathToString(inst, in->suggestedBindings[i].binding, sizeof s, &n, s))) hands = strncmp(s, "/user/hand/", 11) == 0;
    }
    if (hands && EnsureAction()) {
        std::vector<XrActionSuggestedBinding> all(in->suggestedBindings, in->suggestedBindings + in->countSuggestedBindings);
        for (auto& b : GripBindings()) all.push_back(b);
        XrInteractionProfileSuggestedBinding mine = *in; mine.suggestedBindings = all.data(); mine.countSuggestedBindings = uint32_t(all.size());
        XrResult r = g.xrSuggestInteractionProfileBindings(inst, &mine);
        if (XR_SUCCEEDED(r)) { g.suggested = true; return r; }
    }
    return g.xrSuggestInteractionProfileBindings(inst, in);
}

XRAPI_ATTR XrResult XRAPI_CALL AttachActionSets(XrSession s, const XrSessionActionSetsAttachInfo* in) {
    Lock l(g_lock);
    if (g.wanted && in && EnsureAction()) {
        if (!g.suggested) {
            // The app binds no controllers of its own, so suggesting profiles here cannot change which one it gets.
            for (const char* p : {"/interaction_profiles/khr/simple_controller", "/interaction_profiles/valve/index_controller", "/interaction_profiles/htc/vive_controller"}) {
                auto b = GripBindings(); XrInteractionProfileSuggestedBinding i{XR_TYPE_INTERACTION_PROFILE_SUGGESTED_BINDING};
                g.xrStringToPath(g.instance, p, &i.interactionProfile); i.countSuggestedBindings = 2; i.suggestedBindings = b.data();
                if (XR_SUCCEEDED(g.xrSuggestInteractionProfileBindings(g.instance, &i))) g.suggested = true;
            }
        }
        std::vector<XrActionSet> sets(in->actionSets, in->actionSets + in->countActionSets); sets.push_back(g.set);
        XrSessionActionSetsAttachInfo mine = *in; mine.actionSets = sets.data(); mine.countActionSets = uint32_t(sets.size());
        XrResult r = g.xrAttachSessionActionSets(s, &mine);
        if (XR_SUCCEEDED(r)) {
            auto& st = g.sessions[s]; st.attached = true;
            for (int i = 0; i < 2; i++) {
                XrActionSpaceCreateInfo ci{XR_TYPE_ACTION_SPACE_CREATE_INFO}; ci.action = g.action; ci.subactionPath = g.side[i]; ci.poseInActionSpace.orientation.w = 1;
                if (XR_FAILED(g.xrCreateActionSpace(s, &ci, &st.grip[i]))) st.grip[i] = XR_NULL_HANDLE;
            }
            return r;
        }
    }
    return g.xrAttachSessionActionSets(s, in);
}

XRAPI_ATTR XrResult XRAPI_CALL SyncActions(XrSession s, const XrActionsSyncInfo* in) {
    XrActionSet set = XR_NULL_HANDLE;
    { Lock l(g_lock); auto it = g.sessions.find(s); if (it != g.sessions.end() && it->second.attached) set = g.set; }
    if (!set || !in) return g.xrSyncActions(s, in);
    std::vector<XrActiveActionSet> a(in->activeActionSets, in->activeActionSets + in->countActiveActionSets); a.push_back({set, XR_NULL_PATH});
    XrActionsSyncInfo mine = *in; mine.activeActionSets = a.data(); mine.countActiveActionSets = uint32_t(a.size());
    XrResult r = g.xrSyncActions(s, &mine);
    return XR_SUCCEEDED(r) ? r : g.xrSyncActions(s, in);
}

XRAPI_ATTR XrResult XRAPI_CALL CreateSession(XrInstance i, const XrSessionCreateInfo* ci, XrSession* s) {
    XrResult r = g.xrCreateSession(i, ci, s);
    if (XR_SUCCEEDED(r)) { Lock l(g_lock); g.sessions[*s] = {}; }
    return r;
}
XRAPI_ATTR XrResult XRAPI_CALL DestroySession(XrSession s) {
    { Lock l(g_lock); g.sessions.erase(s); for (auto it = g.trackers.begin(); it != g.trackers.end();) it = it->second.session == s ? g.trackers.erase(it) : std::next(it); }
    return g.xrDestroySession(s); // child spaces go with it
}

// ---- XR_EXT_hand_tracking ----

XRAPI_ATTR XrResult XRAPI_CALL GetSystemProperties(XrInstance i, XrSystemId id, XrSystemProperties* p) {
    XrResult r = g.xrGetSystemProperties(i, id, p);
    if (XR_SUCCEEDED(r) && g.wanted)
        for (auto* n = static_cast<XrBaseOutStructure*>(p->next); n; n = n->next)
            if (n->type == XR_TYPE_SYSTEM_HAND_TRACKING_PROPERTIES_EXT) { auto* h = reinterpret_cast<XrSystemHandTrackingPropertiesEXT*>(n); if (AnyLive()) h->supportsHandTracking = XR_TRUE; else if (!g.runtimeHas) h->supportsHandTracking = XR_FALSE; }
    return r;
}

XRAPI_ATTR XrResult XRAPI_CALL CreateHandTracker(XrSession s, const XrHandTrackerCreateInfoEXT* ci, XrHandTrackerEXT* out) {
    if (!ci || !out || ci->type != XR_TYPE_HAND_TRACKER_CREATE_INFO_EXT) return XR_ERROR_VALIDATION_FAILURE;
    if (ci->hand != XR_HAND_LEFT_EXT && ci->hand != XR_HAND_RIGHT_EXT) return XR_ERROR_VALIDATION_FAILURE;
    Lock l(g_lock);
    if (!g.sessions.count(s)) return XR_ERROR_HANDLE_INVALID;
    const int hand = ci->hand == XR_HAND_LEFT_EXT ? 0 : 1;
    if (g.runtimeHas && XR_SUCCEEDED(g.xrCreateHandTrackerEXT(s, ci, out))) { g.trackers[*out] = {s, hand, true}; return XR_SUCCESS; }
    if (ci->handJointSet != XR_HAND_JOINT_SET_DEFAULT_EXT) return XR_ERROR_FEATURE_UNSUPPORTED;
    *out = reinterpret_cast<XrHandTrackerEXT>(g.nextHandle++);
    g.trackers[*out] = {s, hand, false};
    return XR_SUCCESS;
}
XRAPI_ATTR XrResult XRAPI_CALL DestroyHandTracker(XrHandTrackerEXT t) {
    Lock l(g_lock); auto it = g.trackers.find(t);
    if (it == g.trackers.end()) return XR_ERROR_HANDLE_INVALID;
    const bool real = it->second.real; g.trackers.erase(it);
    return real ? g.xrDestroyHandTrackerEXT(t) : XR_SUCCESS;
}

// Runtimes have been seen returning absurd coordinates with "valid" flags while an app has no input focus.
bool Sane(const XrPosef& p) {
    const auto& q = p.orientation; const float n = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
    return std::fabs(p.position.x) < 1e4f && std::fabs(p.position.y) < 1e4f && std::fabs(p.position.z) < 1e4f && n > .5f && n < 2.f; // false for NaN
}
sword::Quat Q(const XrQuaternionf& q) { return {q.x, q.y, q.z, q.w}; }
sword::Vec3 V(const XrVector3f& v) { return {v.x, v.y, v.z}; }

XRAPI_ATTR XrResult XRAPI_CALL LocateHandJoints(XrHandTrackerEXT t, const XrHandJointsLocateInfoEXT* in, XrHandJointLocationsEXT* out) {
    if (!in || !out || in->type != XR_TYPE_HAND_JOINTS_LOCATE_INFO_EXT || out->type != XR_TYPE_HAND_JOINT_LOCATIONS_EXT) return XR_ERROR_VALIDATION_FAILURE;
    Tracker tr; XrSpace grip = XR_NULL_HANDLE;
    {
        Lock l(g_lock); auto it = g.trackers.find(t);
        if (it == g.trackers.end()) return XR_ERROR_HANDLE_INVALID;
        tr = it->second; auto s = g.sessions.find(tr.session); if (s != g.sessions.end()) grip = s->second.grip[tr.hand];
    }
    XrResult rr = XR_SUCCESS;
    if (tr.real) { rr = g.xrLocateHandJointsEXT(t, in, out); if (XR_FAILED(rr)) return rr; }
    SwordHandStateV1 st;
    const bool sized = out->jointCount == XR_HAND_JOINT_COUNT_EXT && out->jointLocations;
    if (!tr.real && !sized) return XR_ERROR_VALIDATION_FAILURE;
    bool live; { Lock l(g_lock); live = Live(tr.hand, st); }
    if (tr.real && (!live || !sized)) return rr;

    sword::Joint j[26]; sword::Vec3 bp{}; sword::Quat bq{0, 0, 0, 1}; XrSpaceLocationFlags flags = 0;
    constexpr XrSpaceLocationFlags need = XR_SPACE_LOCATION_ORIENTATION_VALID_BIT | XR_SPACE_LOCATION_POSITION_VALID_BIT;
    if (live) {
        for (float& c : st.curl) c = c < 0 ? 0 : c > 1 ? 1 : c;
        sword::HandJoints(tr.hand == 0, st.curl, thumb::Unpack(st.reserved[1]), thumb::Unpack(st.reserved[2]), j);
        XrSpaceLocation loc{XR_TYPE_SPACE_LOCATION};
        if (grip) {
            XrResult r = g.xrLocateSpace(grip, in->baseSpace, in->time, &loc);
            if (!tr.real && XR_FAILED(r)) return r;
            if (XR_SUCCEEDED(r) && (loc.locationFlags & need) == need && Sane(loc.pose)) { bp = V(loc.pose.position); bq = Q(loc.pose.orientation); flags = loc.locationFlags; }
        }
        if (!flags && tr.real && out->isActive) {
            // No grip pose: keep the runtime's wrist and replace only the fingers.
            const auto& w = out->jointLocations[XR_HAND_JOINT_WRIST_EXT];
            if ((w.locationFlags & need) == need && Sane(w.pose)) { bq = Q(w.pose.orientation) * sword::Conj(j[1].q); bp = V(w.pose.position) - sword::Rotate(bq, j[1].p); flags = w.locationFlags; }
        }
    }
    if (!flags) {
        if (tr.real && !(out->isActive && !Sane(out->jointLocations[XR_HAND_JOINT_WRIST_EXT].pose))) return rr;
        out->isActive = XR_FALSE;
        for (uint32_t i = 0; i < 26; i++) { out->jointLocations[i] = {}; out->jointLocations[i].pose.orientation.w = 1; }
    } else {
        out->isActive = XR_TRUE;
        for (uint32_t i = 0; i < 26; i++) {
            sword::Vec3 p = bp + sword::Rotate(bq, j[i].p); sword::Quat q = bq * j[i].q; auto& o = out->jointLocations[i];
            o.locationFlags = flags; o.pose = {{q.x, q.y, q.z, q.w}, {p.x, p.y, p.z}}; o.radius = j[i].r;
        }
    }
    for (auto* n = static_cast<XrBaseOutStructure*>(out->next); n; n = n->next)
        if (n->type == XR_TYPE_HAND_JOINT_VELOCITIES_EXT) { auto* v = reinterpret_cast<XrHandJointVelocitiesEXT*>(n); for (uint32_t i = 0; v->jointVelocities && i < v->jointCount; i++) v->jointVelocities[i] = {}; }
    return XR_SUCCESS;
}

// ---- Instance plumbing ----

XRAPI_ATTR XrResult XRAPI_CALL EnumerateExtensions(const char* layer, uint32_t cap, uint32_t* count, XrExtensionProperties* props) {
    if (!count) return XR_ERROR_VALIDATION_FAILURE;
    std::vector<XrExtensionProperties> all;
    if ((!layer || strcmp(layer, kLayer) != 0) && g.xrEnumerateInstanceExtensionProperties) {
        uint32_t n = 0; XrResult r = g.xrEnumerateInstanceExtensionProperties(layer, 0, &n, nullptr); if (XR_FAILED(r)) return r;
        all.resize(n, {XR_TYPE_EXTENSION_PROPERTIES}); r = g.xrEnumerateInstanceExtensionProperties(layer, n, &n, all.data()); if (XR_FAILED(r)) return r;
    }
    bool have = false; for (auto& e : all) have |= strcmp(e.extensionName, XR_EXT_HAND_TRACKING_EXTENSION_NAME) == 0;
    if (!have && (!layer || strcmp(layer, kLayer) == 0)) { XrExtensionProperties e{XR_TYPE_EXTENSION_PROPERTIES}; strcpy_s(e.extensionName, XR_EXT_HAND_TRACKING_EXTENSION_NAME); e.extensionVersion = 4; all.push_back(e); }
    *count = uint32_t(all.size());
    if (cap == 0) return XR_SUCCESS;
    if (cap < all.size()) return XR_ERROR_SIZE_INSUFFICIENT;
    if (!props) return XR_ERROR_VALIDATION_FAILURE;
    for (size_t i = 0; i < all.size(); i++) props[i] = all[i];
    return XR_SUCCESS;
}

XRAPI_ATTR XrResult XRAPI_CALL DestroyInstance(XrInstance i) {
    auto next = g.xrDestroyInstance;
    { Lock l(g_lock); g = State{}; }
    return next(i);
}

XRAPI_ATTR XrResult XRAPI_CALL GetProc(XrInstance inst, const char* name, PFN_xrVoidFunction* fn) {
    if (!name || !fn) return XR_ERROR_VALIDATION_FAILURE;
    struct Hook { const char* n; PFN_xrVoidFunction f; bool handOnly; };
#define H(n, f, h) {n, reinterpret_cast<PFN_xrVoidFunction>(f), h}
    static const Hook hooks[] = {
        H("xrGetInstanceProcAddr", GetProc, false), H("xrDestroyInstance", DestroyInstance, false), H("xrEnumerateInstanceExtensionProperties", EnumerateExtensions, false),
        H("xrGetSystemProperties", GetSystemProperties, true), H("xrCreateSession", CreateSession, true), H("xrDestroySession", DestroySession, true),
        H("xrSuggestInteractionProfileBindings", SuggestBindings, true), H("xrAttachSessionActionSets", AttachActionSets, true), H("xrSyncActions", SyncActions, true),
        H("xrCreateHandTrackerEXT", CreateHandTracker, true), H("xrDestroyHandTrackerEXT", DestroyHandTracker, true), H("xrLocateHandJointsEXT", LocateHandJoints, true)};
#undef H
    for (auto& h : hooks) if ((!h.handOnly || g.wanted) && strcmp(name, h.n) == 0) { *fn = h.f; return XR_SUCCESS; }
    return g.gipa ? g.gipa(inst, name, fn) : XR_ERROR_HANDLE_INVALID;
}

XRAPI_ATTR XrResult XRAPI_CALL CreateInstance(const XrInstanceCreateInfo* info, const XrApiLayerCreateInfo* layer, XrInstance* out) {
    if (!info || !layer || !layer->nextInfo || strcmp(layer->nextInfo->layerName, kLayer) != 0) return XR_ERROR_INITIALIZATION_FAILED;
    Lock l(g_lock);
    XrApiLayerCreateInfo next = *layer; next.nextInfo = layer->nextInfo->next;
    auto create = layer->nextInfo->nextCreateApiLayerInstance;
    State n; n.gipa = layer->nextInfo->nextGetInstanceProcAddr;
    std::vector<const char*> ext;
    for (uint32_t i = 0; i < info->enabledExtensionCount; i++) { if (strcmp(info->enabledExtensionNames[i], XR_EXT_HAND_TRACKING_EXTENSION_NAME) == 0) n.wanted = true; else ext.push_back(info->enabledExtensionNames[i]); }
    XrResult r = create(info, &next, out);
    if (r == XR_ERROR_EXTENSION_NOT_PRESENT && n.wanted) {
        XrInstanceCreateInfo without = *info; without.enabledExtensionCount = uint32_t(ext.size()); without.enabledExtensionNames = ext.data();
        r = create(&without, &next, out);
    }
    if (XR_FAILED(r)) return r;
    n.instance = *out;
#define GET(f) if (XR_FAILED(n.gipa(*out, #f, reinterpret_cast<PFN_xrVoidFunction*>(&n.f)))) n.f = nullptr;
    FNS(GET)
#undef GET
    n.runtimeHas = n.wanted && n.xrCreateHandTrackerEXT && n.xrDestroyHandTrackerEXT && n.xrLocateHandJointsEXT;
    g = std::move(n);
    return r;
}
} // namespace

extern "C" __declspec(dllexport) XrResult XRAPI_CALL xrNegotiateLoaderApiLayerInterface(const XrNegotiateLoaderInfo* li, const char* name, XrNegotiateApiLayerRequest* rq) {
    if (!li || !rq || li->structType != XR_LOADER_INTERFACE_STRUCT_LOADER_INFO || li->structVersion != XR_LOADER_INFO_STRUCT_VERSION || li->structSize != sizeof(*li) ||
        rq->structType != XR_LOADER_INTERFACE_STRUCT_API_LAYER_REQUEST || rq->structVersion != XR_API_LAYER_INFO_STRUCT_VERSION || rq->structSize != sizeof(*rq) ||
        li->minInterfaceVersion > XR_CURRENT_LOADER_API_LAYER_VERSION || li->maxInterfaceVersion < XR_CURRENT_LOADER_API_LAYER_VERSION || (name && strcmp(name, kLayer) != 0))
        return XR_ERROR_INITIALIZATION_FAILED;
    rq->layerInterfaceVersion = XR_CURRENT_LOADER_API_LAYER_VERSION;
    rq->layerApiVersion = XR_MAKE_VERSION(1, 0, 0);
    rq->getInstanceProcAddr = GetProc;
    rq->createApiLayerInstance = CreateInstance;
    return XR_SUCCESS;
}
