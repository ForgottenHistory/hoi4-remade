"""HOI4's 3D unit models (the figures standing on the map) as glTF, for the converter's `models` stage.

HOI4 picks a division's model by entity name: <TAG>_<sprite>_entity, else <graphical_culture>_<sprite>_entity
(the culture keeps its _gfx: asian_gfx_infantry_entity), else <sprite>_entity, the sprite being the sub-unit's
(common/units `sprite`). This writes every entity named so for a land sprite, and the entities they attach
(weapons, cigarettes, an artillery piece's crew), with gfx/entities/*.asset's clone chains resolved:

- gfx/models/<folder>/<pdxmesh>.glb: one per pdxmesh. Its meshes (skinned when the .mesh has a skeleton), the
  skeleton as nodes in their bind pose, and as animations the clips the entities' states use, named by HOI4's
  animation id (idle, move, long_idle02...), sampled every frame (LINEAR). Materials reference the textures,
  converted to PNG beside it: baseColor (diff), normal (n), extras.specular (spec), extras.shader.
- gfx/models/entities.json5: {"sprites": {land sub-unit: its sprite}, "entities": {name: {model, scale, default_state,
  states: {state: [{clip, chance, loop, blend, speed, next, propagate}]}, attach: [{name, joint, entity}]}}};
  model is the .glb's path under gfx/models.

Axes: HOI4's data is left-handed with Y up and its figures face -Z; glTF is right-handed, so Z is mirrored
(positions, normals and tangents z -> -z, tangent w and triangle winding flipped, quaternions (-x, -y, z, w),
matrices S M S). The pdxmesh's own `scale` is baked in (scale_mesh).
A glTF reader for Unity mirrors X back (the usual mapping), so in Unity the figure faces +Z.
UVs are DirectX's (v down from the top), as glTF's.

Also HOI4's map frame (write_frame): gfx/models/frame/.

    python Tools/hoi4_models.py [--hoi4 PATH] [--out Hoi4Data] [--check ENTITY] [--frame]
"""
import json
import re
import struct
import sys
from pathlib import Path

import numpy as np
from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parent))
import pdx_asset as PA  # noqa: E402
from hoi4_convert import parse_pdx, read_text, get  # noqa: E402

LAND_ICON_CATEGORIES = {"infantry", "armored", "other"}   # common/units map_icon_category; ships say ship, planes none


# --- HOI4's entity definitions -----------------------------------------------------------------

class Library:
    """gfx/**/*.asset entities and animations, gfx/**/*.gfx pdxmeshes."""

    def __init__(self, hoi4: Path):
        self.hoi4 = hoi4
        self.entities, self.meshes, self.anims = {}, {}, {}
        for f in sorted((hoi4 / "gfx").rglob("*.asset")):
            for k, _, v in parse_pdx(read_text(f)):
                if k == "entity" and isinstance(v, list):
                    name = get(v, "name")
                    if name: self.entities[name] = v
                elif k == "animation" and isinstance(v, list):
                    name, file = get(v, "name"), get(v, "file")
                    if name and file: self.anims[name] = f.parent / file
        for f in sorted((hoi4 / "gfx").rglob("*.gfx")):
            self._find_meshes(parse_pdx(read_text(f)))
        self._resolved = {}

    def _find_meshes(self, items):
        for k, _, v in items:
            if not isinstance(v, list): continue
            if k == "pdxmesh":
                name = get(v, "name")
                if name: self.meshes[name] = v
            else:
                self._find_meshes(v)

    def entity(self, name, _depth=0):
        """The entity with its clone chain applied (None when unknown): pdxmesh, scale, default_state,
        states by name (a state named again replaces the clone's), attachments by slot name."""
        if name in self._resolved: return self._resolved[name]
        items = self.entities.get(name)
        if items is None or _depth > 16: return None
        clone = get(items, "clone")
        base = self.entity(clone, _depth + 1) if clone else None
        e = {"pdxmesh": None, "scale": 1.0, "default_state": "idle", "states": {}, "attach": {}} if base is None else \
            {"pdxmesh": base["pdxmesh"], "scale": base["scale"], "default_state": base["default_state"],
             "states": dict(base["states"]), "attach": dict(base["attach"])}
        own_states = {}
        for k, _, v in items:
            if k == "pdxmesh": e["pdxmesh"] = v
            elif k == "scale": e["scale"] = float(v)
            elif k == "default_state": e["default_state"] = v
            elif k == "state" and isinstance(v, list) and get(v, "animation"):
                prop = get(v, "propagate_state")
                own_states.setdefault(get(v, "name"), []).append({
                    "clip": get(v, "animation"),
                    "chance": float(get(v, "chance", 1)),
                    "loop": get(v, "looping", "yes") != "no",
                    "blend": float(get(v, "animation_blend_time", 0)),
                    "speed": float(get(v, "animation_speed", 1)),
                    "next": get(v, "next_state"),
                    "propagate": {kk: vv for kk, _, vv in prop} if isinstance(prop, list) else {}})
            elif k == "attach" and isinstance(v, list):
                slot = get(v, "name")
                node, ent = next(((kk, vv) for kk, _, vv in v if kk not in ("name", "alwaysVisible")), (None, None))
                if slot and node and isinstance(ent, str): e["attach"][slot] = (node, ent)
        e["states"].update(own_states)
        self._resolved[name] = e
        return e

    def mesh(self, pdxmesh):
        """(mesh file, {animation id: anim file or None}, scale) of a pdxmesh, or None. The pdxmesh's own scale
        (the horse's 0.45, tanks' 0.5-0.65) comes on top of the entity's."""
        m = self.meshes.get(pdxmesh)
        if m is None or not get(m, "file"): return None
        anims = {}
        for k, _, a in m:
            if k == "animation" and isinstance(a, list):
                p = self.anims.get(get(a, "type"))
                anims[get(a, "id")] = p if p is not None and p.exists() else None
        return self.hoi4 / get(m, "file"), anims, float(get(m, "scale", 1.0))


def land_sprites(hoi4: Path):
    """{land sub-unit: its sprite}."""
    sprites = {}
    for f in sorted((hoi4 / "common" / "units").glob("*.txt")):
        for _, _, block in parse_pdx(read_text(f)):
            for name, _, u in (block if isinstance(block, list) else []):
                if isinstance(u, list) and get(u, "map_icon_category") in LAND_ICON_CATEGORIES:
                    sprites[name] = get(u, "sprite", name)
    return dict(sorted(sprites.items()))


_PREFIX = re.compile(r"^(?:[A-Z][A-Z0-9]{2}|[a-z_]+_gfx)_$")


def root_entities(lib: Library, sprites):
    """Entities HOI4 can pick for a division: <prefix>_<sprite>_entity (a tag or a graphical culture) or <sprite>_entity."""
    roots = []
    for name in lib.entities:
        for s in sprites:
            suffix = f"{s}_entity"
            if name == suffix or (name.endswith("_" + suffix) and _PREFIX.match(name[:-len(suffix)])):
                roots.append(name)
                break
    return sorted(roots)


def scale_mesh(mesh: PA.Mesh, k: float) -> PA.Mesh:
    """A pdxmesh's own scale, baked in: the whole skeleton scaled uniformly about the origin (S W S^-1), so vertices
    and joint positions move and joint rotations stay. What hangs on a joint keeps its own size, only its place
    scales (a rider on the scaled horse's saddle is not shrunk with it)."""
    if k == 1.0: return mesh
    shapes = [PA.Shape(s.name, s.p * k, s.n, s.uv, s.tri, s.material, s.bone_ix, s.bone_w) for s in mesh.shapes]
    sk = mesh.skeleton
    if sk is not None:
        ib = sk.inv_bind.copy()
        ib[:, :3, 3] *= k
        sk = PA.Skeleton(sk.names, sk.parent, ib)
    locators = {n: (pa, np.asarray(p) * k, q) for n, (pa, p, q) in mesh.locators.items()}
    return PA.Mesh(shapes, sk, locators)


def scale_anim(a: PA.Anim, k: float) -> PA.Anim:
    if k == 1.0: return a
    return PA.Anim(a.fps, a.frames, a.joints, a.t * k, a.q, a.s, a.sampled)


# --- glTF ---------------------------------------------------------------------------------------

S = np.diag([1.0, 1.0, -1.0, 1.0])  # the Z mirror, HOI4 <-> glTF


def mat_to_quat(r):
    t = np.trace(r)
    if t > 0:
        s = np.sqrt(t + 1.0) * 2
        q = [(r[2, 1] - r[1, 2]) / s, (r[0, 2] - r[2, 0]) / s, (r[1, 0] - r[0, 1]) / s, 0.25 * s]
    elif r[0, 0] > r[1, 1] and r[0, 0] > r[2, 2]:
        s = np.sqrt(1.0 + r[0, 0] - r[1, 1] - r[2, 2]) * 2
        q = [0.25 * s, (r[0, 1] + r[1, 0]) / s, (r[0, 2] + r[2, 0]) / s, (r[2, 1] - r[1, 2]) / s]
    elif r[1, 1] > r[2, 2]:
        s = np.sqrt(1.0 + r[1, 1] - r[0, 0] - r[2, 2]) * 2
        q = [(r[0, 1] + r[1, 0]) / s, 0.25 * s, (r[1, 2] + r[2, 1]) / s, (r[0, 2] - r[2, 0]) / s]
    else:
        s = np.sqrt(1.0 + r[2, 2] - r[0, 0] - r[1, 1]) * 2
        q = [(r[0, 2] + r[2, 0]) / s, (r[1, 2] + r[2, 1]) / s, 0.25 * s, (r[1, 0] - r[0, 1]) / s]
    q = np.array(q)
    return q / np.linalg.norm(q)


def decompose(m):
    t = m[:3, 3].copy()
    sc = np.linalg.norm(m[:3, :3], axis=0)
    return t, mat_to_quat(m[:3, :3] / sc), sc


def mirror_q(q):
    q = np.asarray(q, dtype=np.float64)
    return np.stack([-q[..., 0], -q[..., 1], q[..., 2], q[..., 3]], axis=-1)


def mirror_v(v):
    v = np.array(v, dtype=np.float64)
    v[..., 2] = -v[..., 2]
    return v


class GlbWriter:
    def __init__(self):
        self.doc = {"asset": {"version": "2.0", "generator": "hoi4-remade Tools/hoi4_models.py"},
                    "buffers": [{"byteLength": 0}], "bufferViews": [], "accessors": [], "nodes": [], "meshes": [],
                    "materials": [], "textures": [], "images": [], "samplers": [{"magFilter": 9729, "minFilter": 9987}],
                    "skins": [], "animations": [], "scenes": [{"nodes": []}], "scene": 0}
        self.bin = bytearray()
        self.images = {}

    def accessor(self, arr, gltype, ctype, target=None, minmax=False):
        dt = {5126: "<f4", 5125: "<u4", 5123: "<u2", 5121: "u1"}[ctype]
        a = np.ascontiguousarray(arr, dtype=dt)
        while len(self.bin) % 4: self.bin.append(0)
        view = {"buffer": 0, "byteOffset": len(self.bin), "byteLength": a.nbytes}
        if target: view["target"] = target
        self.bin += a.tobytes()
        self.doc["bufferViews"].append(view)
        acc = {"bufferView": len(self.doc["bufferViews"]) - 1, "componentType": ctype, "count": len(a), "type": gltype}
        if minmax:
            acc["min"] = a.reshape(len(a), -1).min(0).tolist(); acc["max"] = a.reshape(len(a), -1).max(0).tolist()
        self.doc["accessors"].append(acc)
        return len(self.doc["accessors"]) - 1

    def image(self, uri):
        if uri not in self.images:
            self.doc["images"].append({"uri": uri})
            self.doc["textures"].append({"source": len(self.doc["images"]) - 1, "sampler": 0})
            self.images[uri] = len(self.doc["textures"]) - 1
        return self.images[uri]

    def node(self, **kw):
        self.doc["nodes"].append(kw)
        return len(self.doc["nodes"]) - 1

    def save(self, path: Path):
        d = {k: v for k, v in self.doc.items() if v != []}
        d["buffers"][0]["byteLength"] = len(self.bin)
        while len(self.bin) % 4: self.bin.append(0)
        js = json.dumps(d, separators=(",", ":")).encode()
        js += b" " * (-len(js) % 4)
        out = struct.pack("<III", 0x46546C67, 2, 12 + 8 + len(js) + 8 + len(self.bin))
        out += struct.pack("<II", len(js), 0x4E4F534A) + js + struct.pack("<II", len(self.bin), 0x004E4942) + bytes(self.bin)
        path.write_bytes(out)


def write_glb(mesh: PA.Mesh, clips: dict, texture_uri, path: Path):
    """One .glb: the mesh's shapes, its skeleton and the clips {id: Anim}. texture_uri(name) -> uri or None."""
    w = GlbWriter()
    scene = w.doc["scenes"][0]["nodes"]
    sk = mesh.skeleton
    skin_ix = None
    if sk is not None:
        J = len(sk.names)
        bind_world = np.linalg.inv(sk.inv_bind)
        joint_nodes = []
        for j in range(J):
            pa = sk.parent[j]
            local = bind_world[j] if pa < 0 else np.linalg.inv(bind_world[pa]) @ bind_world[j]
            t, q, sc = decompose(S @ local @ S)
            joint_nodes.append(w.node(name=sk.names[j], translation=t.tolist(), rotation=q.tolist(), scale=sc.tolist()))
        for j in range(J):
            kids = [joint_nodes[c] for c in range(J) if sk.parent[c] == j]
            if kids: w.doc["nodes"][joint_nodes[j]]["children"] = kids
        roots = [joint_nodes[j] for j in range(J) if sk.parent[j] < 0]
        scene.extend(roots)
        ibm = np.stack([(S @ m @ S).T for m in sk.inv_bind])  # column-major
        w.doc["skins"].append({"joints": joint_nodes, "skeleton": roots[0],
                               "inverseBindMatrices": w.accessor(ibm, "MAT4", 5126)})
        skin_ix = 0

    for s in mesh.shapes:
        attrs = {"POSITION": w.accessor(mirror_v(s.p), "VEC3", 5126, 34962, minmax=True)}
        if s.n is not None: attrs["NORMAL"] = w.accessor(mirror_v(s.n), "VEC3", 5126, 34962)
        if s.uv is not None: attrs["TEXCOORD_0"] = w.accessor(s.uv, "VEC2", 5126, 34962)
        skinned = s.bone_ix is not None and skin_ix is not None
        if skinned:
            ix = np.where(s.bone_ix < 0, 0, s.bone_ix)
            wt = np.where(s.bone_ix < 0, 0.0, s.bone_w)
            if ix.shape[1] < 4:
                ix = np.pad(ix, ((0, 0), (0, 4 - ix.shape[1]))); wt = np.pad(wt, ((0, 0), (0, 4 - wt.shape[1])))
            ix, wt = ix[:, :4], wt[:, :4]
            wt = wt / np.maximum(wt.sum(1, keepdims=True), 1e-9)
            attrs["JOINTS_0"] = w.accessor(ix, "VEC4", 5121 if len(sk.names) < 256 else 5123, 34962)
            attrs["WEIGHTS_0"] = w.accessor(wt, "VEC4", 5126, 34962)
        tri = s.tri[:, [0, 2, 1]]  # the mirror flips the winding
        prim = {"attributes": attrs,
                "indices": w.accessor(tri.reshape(-1), "SCALAR", 5123 if len(s.p) < 65536 else 5125, 34963)}
        mat = {"name": s.name, "pbrMetallicRoughness": {"metallicFactor": 0.0, "roughnessFactor": 1.0},
               "extras": {"shader": s.material.get("shader", "")}}
        for key, slot in (("diff", "base"), ("n", "normal"), ("spec", "specular")):
            uri = texture_uri(s.material.get(key))
            if uri is None: continue
            if slot == "base": mat["pbrMetallicRoughness"]["baseColorTexture"] = {"index": w.image(uri)}
            elif slot == "normal": mat["normalTexture"] = {"index": w.image(uri)}
            else: mat["extras"]["specular"] = uri
        w.doc["materials"].append(mat)
        prim["material"] = len(w.doc["materials"]) - 1
        w.doc["meshes"].append({"name": s.name, "primitives": [prim]})
        node = {"name": s.name, "mesh": len(w.doc["meshes"]) - 1}
        if skinned: node["skin"] = skin_ix
        scene.append(w.node(**node))

    if sk is not None:
        index = {n: i for i, n in enumerate(sk.names)}
        joint_nodes = w.doc["skins"][0]["joints"]
        for clip_id, a in sorted(clips.items()):
            anim = {"name": clip_id, "samplers": [], "channels": []}
            times = w.accessor(np.arange(a.frames) / a.fps, "SCALAR", 5126, minmax=True)
            t0 = w.accessor(np.zeros(1), "SCALAR", 5126, minmax=True)
            for aj, jname in enumerate(a.joints):
                j = index.get(jname)
                if j is None: continue
                for path_, ch, data in (("translation", "t", mirror_v(a.t[:, aj])), ("rotation", "q", mirror_q(a.q[:, aj])),
                                        ("scale", "s", np.repeat(a.s[:, aj, None], 3, axis=1))):
                    animated = ch in a.sampled[aj]
                    out_ = w.accessor(data if animated else data[:1], "VEC4" if ch == "q" else "VEC3", 5126)
                    anim["samplers"].append({"input": times if animated else t0, "output": out_, "interpolation": "LINEAR"})
                    anim["channels"].append({"sampler": len(anim["samplers"]) - 1, "target": {"node": joint_nodes[j], "path": path_}})
            w.doc["animations"].append(anim)
    path.parent.mkdir(parents=True, exist_ok=True)
    w.save(path)


def read_glb(path: Path):
    """(json, binary chunk, accessor reader) of a .glb: for the check."""
    b = path.read_bytes()
    jl = struct.unpack_from("<I", b, 12)[0]
    doc = json.loads(b[20:20 + jl])
    binc = b[20 + jl + 8:]
    comps = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4, "MAT4": 16}

    def acc(i):
        a = doc["accessors"][i]
        v = doc["bufferViews"][a["bufferView"]]
        dt = {5126: "<f4", 5125: "<u4", 5123: "<u2", 5121: "u1"}[a["componentType"]]
        n = comps[a["type"]]
        return np.frombuffer(binc, dt, a["count"] * n, v.get("byteOffset", 0)).reshape(a["count"], n) if n > 1 else \
            np.frombuffer(binc, dt, a["count"], v.get("byteOffset", 0))
    return doc, acc


# --- The stage ----------------------------------------------------------------------------------

def write(hoi4: Path, out: Path):
    import time
    t_start = time.time()
    lib = Library(hoi4)
    sprite_of = land_sprites(hoi4)
    sprites = sorted(set(sprite_of.values()))
    roots = root_entities(lib, sprites)
    models_src = hoi4 / "gfx" / "models"
    dst_root = out / "gfx" / "models"

    # entities reachable from the roots through attachments; per pdxmesh the clips their states use
    entities, clips_of, missing = {}, {}, set()
    todo = list(roots)
    while todo:
        name = todo.pop()
        if name in entities or name in missing: continue
        e = lib.entity(name)
        m = lib.mesh(e["pdxmesh"]) if e and e["pdxmesh"] else None
        if m is None or not m[0].exists():
            missing.add(name); continue
        mesh_file, anim_files, mesh_scale = m
        used = clips_of.setdefault(e["pdxmesh"], (mesh_file, anim_files, mesh_scale, set()))[3]
        states = {}
        for st, opts in e["states"].items():
            ok = [o for o in opts if anim_files.get(o["clip"]) is not None]
            if ok: states[st] = ok; used.update(o["clip"] for o in ok)
        rel = mesh_file.parent.relative_to(models_src) if mesh_file.is_relative_to(models_src) else Path("other")
        entities[name] = {"model": (rel / f"{e['pdxmesh']}.glb").as_posix(), "scale": e["scale"],
                          "default_state": e["default_state"], "states": states,
                          "attach": [{"name": slot, "joint": node, "entity": ent} for slot, (node, ent) in e["attach"].items()]}
        todo.extend(ent for _, ent in e["attach"].values())
    for e in entities.values():  # attachments that point at nothing drawable are left out
        e["attach"] = [a for a in e["attach"] if a["entity"] in entities]

    textures, bad_textures = {}, []

    def texture_uri_for(folder: Path, dst_folder: Path):
        def uri(name):
            if not name: return None
            src = folder / name
            if src not in textures:
                textures[src] = None
                if src.exists():
                    dst = dst_folder / (Path(name).stem + ".png")
                    try:
                        dst.parent.mkdir(parents=True, exist_ok=True)
                        Image.open(src).save(dst)
                        textures[src] = dst
                    except Exception as ex:  # noqa: BLE001 - a texture Pillow can't read is reported, not fatal
                        bad_textures.append(f"{src.name}: {ex}")
            dst = textures[src]
            return None if dst is None else dst.relative_to(dst_folder).as_posix() if dst.is_relative_to(dst_folder) else None
        return uri

    glbs = clip_count = 0
    for pdxmesh, (mesh_file, anim_files, mesh_scale, used) in sorted(clips_of.items()):
        mesh = scale_mesh(PA.load_mesh(mesh_file), mesh_scale)
        clips = {}
        for cid in sorted(used):
            try:
                clips[cid] = scale_anim(PA.load_anim(anim_files[cid]), mesh_scale)
            except Exception as ex:  # noqa: BLE001
                print(f"  {pdxmesh}: animation {cid} unreadable: {ex}")
        rel = mesh_file.parent.relative_to(models_src) if mesh_file.is_relative_to(models_src) else Path("other")
        dst_folder = dst_root / rel
        write_glb(mesh, clips, texture_uri_for(mesh_file.parent, dst_folder), dst_folder / f"{pdxmesh}.glb")
        glbs += 1
        clip_count += len(clips)

    # states whose clip didn't load are dropped
    dst_root.mkdir(parents=True, exist_ok=True)
    (dst_root / "entities.json5").write_text(
        "// Generated by Tools/hoi4_models.py: HOI4's unit entities (model, states, attachments) for the land sprites\n"
        + json.dumps({"sprites": sprite_of, "entities": dict(sorted(entities.items()))}, indent=1) + "\n", encoding="utf-8")
    size = sum(f.stat().st_size for f in dst_root.rglob("*") if f.is_file())
    print(f"Models: {len(roots)} unit entities for {len(sprites)} land sprites, {len(entities)} with attachments, "
          f"{glbs} models, {clip_count} clips, {sum(1 for v in textures.values() if v)} textures, "
          f"{size / 1e6:.0f} MB, {time.time() - t_start:.0f} s")
    if missing: print(f"  {len(missing)} entities without a model: {', '.join(sorted(missing)[:8])}{'...' if len(missing) > 8 else ''}")
    if bad_textures: print(f"  {len(bad_textures)} textures unreadable: {'; '.join(bad_textures[:4])}")
    write_frame(hoi4, out)


def write_frame(hoi4: Path, out: Path):
    """HOI4's map frame: the metal strips past the map's north and south edges and the logo on the top one, which
    HOI4 draws as meshes placed by map/ambient_object.txt (the types frame_border*). Writes gfx/models/frame/: a
    .glb per pdxmesh (static; textures diff, n, spec as PNG beside it) and frame.json5:
    {pieces: [{name, model, position: [x, y, z], scale}]}, model relative to the folder, position and scale in HOI4
    world units: x east and z north from the map's south-west corner in map px, y up in HOI4's height units (the
    heightmap's 255 is 25.5). Prototype: Tools/prototypes/frame/render_frame.py."""
    lib = Library(hoi4)
    dst = out / "gfx" / "models" / "frame"
    pieces, written = [], {}
    for k, _, v in parse_pdx(read_text(hoi4 / "map" / "ambient_object.txt")):
        etype = get(v, "type") if k == "type" and isinstance(v, list) else None
        if not etype or not str(etype).startswith("frame_border"): continue
        e = lib.entity(etype)
        m = lib.mesh(e["pdxmesh"]) if e and e["pdxmesh"] else None
        if m is None or not m[0].exists():
            print(f"  map frame: {etype} has no mesh"); continue
        mesh_file, _, mesh_scale = m
        if e["pdxmesh"] not in written:
            mesh = scale_mesh(PA.load_mesh(mesh_file), mesh_scale * e["scale"])

            def uri(name, folder=mesh_file.parent):
                if not name or not (folder / name).exists(): return None
                png = Path(name).stem + ".png"
                if not (dst / png).exists():
                    dst.mkdir(parents=True, exist_ok=True)
                    Image.open(folder / name).save(dst / png)
                return png
            write_glb(mesh, {}, uri, dst / f"{e['pdxmesh']}.glb")
            written[e["pdxmesh"]] = True
        scale = float(get(v, "scale", 1.0))
        for k2, _, o in v:
            if k2 != "object" or not isinstance(o, list): continue
            pos = [float(x[2]) for x in get(o, "position")]
            rot = [float(x[2]) for x in (get(o, "rotation") or [])]
            if any(abs(r) > 1e-6 for r in rot): print(f"  map frame: {get(o, 'name')} is rotated, not supported")
            pieces.append({"name": get(o, "name"), "model": f"{e['pdxmesh']}.glb", "position": pos, "scale": scale})
    if not pieces: return
    (dst / "frame.json5").write_text(
        "// Generated by Tools/hoi4_models.py (write_frame): HOI4's map frame from map/ambient_object.txt. Position and\n"
        "// scale in HOI4 world units: x east, z north from the map's south-west corner (map px), y up (heightmap 255 = 25.5)\n"
        + json.dumps({"pieces": pieces}, indent=1) + "\n", encoding="utf-8")
    print(f"Map frame: {len(pieces)} pieces, {len(written)} models")


def check(hoi4: Path, out: Path, entity: str, frame=10.0):
    """The .glb against the HOI4 files: skinned positions at a frame of each clip, posed from the glTF nodes and
    channels, must equal the HOI4 mesh posed from its .anim (mirrored)."""
    lib = Library(hoi4)
    e = lib.entity(entity)
    mesh_file, anim_files, mesh_scale = lib.mesh(e["pdxmesh"])
    ents = json.loads((out / "gfx" / "models" / "entities.json5").read_text(encoding="utf-8").split("\n", 1)[1])
    glb = out / "gfx" / "models" / ents["entities"][entity]["model"]
    doc, acc = read_glb(glb)
    mesh = PA.load_mesh(mesh_file)
    nodes = doc["nodes"]
    parent = {c: i for i, n in enumerate(nodes) for c in n.get("children", [])}
    joints = doc["skins"][0]["joints"]
    ibm = acc(doc["skins"][0]["inverseBindMatrices"]).reshape(-1, 4, 4).transpose(0, 2, 1)
    prim = doc["meshes"][0]["primitives"][0]
    pos, jix, jw = acc(prim["attributes"]["POSITION"]), acc(prim["attributes"]["JOINTS_0"]), acc(prim["attributes"]["WEIGHTS_0"])
    worst = 0.0
    for anim in [None] + doc.get("animations", []):
        trs = {i: (np.array(n.get("translation", [0, 0, 0])), np.array(n.get("rotation", [0, 0, 0, 1])), np.array(n.get("scale", [1, 1, 1])))
               for i, n in enumerate(nodes)}
        if anim:
            for ch in anim["channels"]:
                smp = anim["samplers"][ch["sampler"]]
                tt, vals = acc(smp["input"]), acc(smp["output"])
                f = min(int(frame), len(tt) - 1)
                t, q, s = trs[ch["target"]["node"]]
                v = vals[f] if vals.ndim > 1 else vals[f:f + 1]
                trs[ch["target"]["node"]] = {"translation": (v, q, s), "rotation": (t, v, s), "scale": (t, q, v)}[ch["target"]["path"]]
        world = {}

        def wm(i):
            if i not in world:
                t, q, s = trs[i]
                local = PA.trs(t, q, 1.0); local[:3, :3] *= s
                world[i] = wm(parent[i]) @ local if i in parent else local
            return world[i]
        skin_m = np.stack([wm(n) for n in joints]) @ ibm
        mv = np.einsum("vk,vkij->vij", jw, skin_m[jix])
        got = np.einsum("vij,vj->vi", mv, np.c_[pos, np.ones(len(pos))])[:, :3]
        a = PA.load_anim(anim_files[anim["name"]]) if anim else None
        want, _ = PA.skin(mesh.shapes[0], mesh.skeleton, PA.pose(mesh.skeleton, a, float(int(frame)) if a else 0.0))
        err = np.abs(got - mirror_v(want * mesh_scale)).max()
        worst = max(worst, err)
        print(f"  {anim['name'] if anim else 'bind pose'}: max error {err:.2e}")
    print(f"{entity}: {glb.name}, worst {worst:.2e} ({'OK' if worst < 1e-3 else 'MISMATCH'})")
    return worst < 1e-3


if __name__ == "__main__":
    import argparse
    from hoi4_convert import DEFAULT_HOI4
    ap = argparse.ArgumentParser()
    ap.add_argument("--hoi4", default=DEFAULT_HOI4)
    ap.add_argument("--out", default=str(Path(__file__).resolve().parents[1] / "Hoi4Data"))
    ap.add_argument("--check", help="compare an entity's .glb against the HOI4 files instead of writing")
    ap.add_argument("--frame", action="store_true", help="write only the map frame (gfx/models/frame)")
    args = ap.parse_args()
    if args.frame:
        write_frame(Path(args.hoi4), Path(args.out)); sys.exit(0)
    if args.check:
        sys.exit(0 if check(Path(args.hoi4), Path(args.out), args.check) else 1)
    write(Path(args.hoi4), Path(args.out))
