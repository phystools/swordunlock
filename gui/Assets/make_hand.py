"""Packs SteamVR's glove mesh (same geometry as the BSD-3-Clause vr_glove_right_model_slim.fbx in ValveSoftware/steamvr_unity_plugin) into hand.bin.

Usage: python make_hand.py <SteamVR>/resources/rendermodels/vr_glove/vr_glove_right_model_slim.glb
Layout, little endian: int32 vertices, int32 indices, then positions (3 float), bones (4 byte), weights (4 float), indices (uint16),
26 bone translations (3 float), 26 inverse bind matrices (16 float, row vectors).
"""
import json, pathlib, struct, sys

raw = pathlib.Path(sys.argv[1]).read_bytes()
size = struct.unpack_from("<I", raw, 12)[0]
doc, data = json.loads(raw[20:20 + size]), raw[28 + size:]

def read(i):
    a = doc["accessors"][i]; view = doc["bufferViews"][a["bufferView"]]
    n = {"SCALAR": 1, "VEC3": 3, "VEC4": 4, "MAT4": 16}[a["type"]]; c = {5123: "H", 5126: "f"}[a["componentType"]]
    v = struct.unpack_from(f"<{a['count'] * n}{c}", data, view.get("byteOffset", 0) + a.get("byteOffset", 0))
    return [v[k:k + n] for k in range(0, len(v), n)]

prim = doc["meshes"][0]["primitives"][0]; at = prim["attributes"]
pos, bone, weight, index = read(at["POSITION"]), read(at["JOINTS_0"]), read(at["WEIGHTS_0"]), [x[0] for x in read(prim["indices"])]
seen, remap, verts = {}, [], []
for p, b, w in zip(pos, bone, weight):          # texture seams split vertices; the viewer has no use for them
    key = tuple(round(x, 6) for x in p)
    if key not in seen:
        seen[key] = len(verts); total = sum(w); verts.append((p, b, [x / total for x in w]))
    remap.append(seen[key])
tri = [remap[i] for i in index]
tri = [t for k in range(0, len(tri), 3) for t in tri[k:k + 3] if len(set(tri[k:k + 3])) == 3]
joints = doc["skins"][0]["joints"][:26]; bind = read(doc["skins"][0]["inverseBindMatrices"])[:26]
assert max(max(b) for _, b, _ in verts) < 26
out = struct.pack("<2i", len(verts), len(tri))
out += b"".join(struct.pack("<3f", *p) for p, _, _ in verts) + b"".join(bytes(b) for _, b, _ in verts) + b"".join(struct.pack("<4f", *w) for _, _, w in verts)
out += struct.pack(f"<{len(tri)}H", *tri)
out += b"".join(struct.pack("<3f", *doc["nodes"][j].get("translation", (0, 0, 0))) for j in joints) + b"".join(struct.pack("<16f", *m) for m in bind)
pathlib.Path(__file__).with_name("hand.bin").write_bytes(out)
print(len(verts), "vertices", len(tri) // 3, "triangles", len(out), "bytes")
