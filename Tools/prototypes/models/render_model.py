"""Prototype: HOI4's 3D unit models (the infantryman standing on a province) from the game's own files.

Resolves an entity the way HOI4's gfx/entities/*.asset describe it (clone, pdxmesh, states, attach),
reads the mesh and its animations (pdx_asset.py), skins the mesh on the CPU and draws it with a small
software rasteriser: diffuse texture, vertex normals, one sun. Attached entities (rifles, cigarettes)
ride their joint's world matrix; HOI4 shows and hides them by animating the joint's scale.

    python Tools/prototypes/models/render_model.py [--entity GER_infantry_entity] [--hoi4 PATH]

Writes models_<entity>.png: the bind pose from four sides, then frames of the idle, move and attack
states, from a map camera's angle.
"""
import argparse
import sys
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parents[1]))
import pdx_asset as PA  # noqa: E402
from hoi4_convert import parse_pdx, read_text, DEFAULT_HOI4  # noqa: E402


# --- HOI4's entity definitions -----------------------------------------------------------------

class Library:
    def __init__(self, hoi4: Path):
        self.hoi4 = hoi4
        self.entities, self.meshes, self.anims = {}, {}, {}
        for f in sorted((hoi4 / "gfx").rglob("*.asset")):
            for k, _, v in parse_pdx(read_text(f)):
                if k == "entity" and isinstance(v, list):
                    name = _get(v, "name")
                    if name: self.entities[name] = v
                elif k == "animation" and isinstance(v, list):
                    name, file = _get(v, "name"), _get(v, "file")
                    if name and file: self.anims[name] = f.parent / file
        for f in sorted((hoi4 / "gfx").rglob("*.gfx")):
            self._find_meshes(parse_pdx(read_text(f)))

    def _find_meshes(self, items):
        for k, _, v in items:
            if not isinstance(v, list): continue
            if k == "pdxmesh":
                name = _get(v, "name")
                if name: self.meshes[name] = v
            else:
                self._find_meshes(v)

    def entity(self, name):
        """The entity with its clone chain applied: pdxmesh, scale, states by name, attachments by name."""
        items = self.entities.get(name)
        if items is None: raise KeyError(f"entity {name} not found")
        base = self.entity(_get(items, "clone")) if _get(items, "clone") else {"pdxmesh": None, "scale": 1.0, "states": {}, "attach": {}, "default_state": "idle"}
        e = {"pdxmesh": base["pdxmesh"], "scale": base["scale"], "states": dict(base["states"]), "attach": dict(base["attach"]),
             "default_state": base["default_state"]}
        own_states = {}
        for k, _, v in items:
            if k == "pdxmesh": e["pdxmesh"] = v
            elif k == "scale": e["scale"] = float(v)
            elif k == "default_state": e["default_state"] = v
            elif k == "state" and isinstance(v, list):
                own_states.setdefault(_get(v, "name"), []).append({"animation": _get(v, "animation"), "chance": float(_get(v, "chance", 1))})
            elif k == "attach" and isinstance(v, list):
                slot = _get(v, "name")
                node, ent = next(((kk, vv) for kk, _, vv in v if kk not in ("name", "alwaysVisible")), (None, None))
                if slot and node: e["attach"][slot] = (node, ent)
        e["states"].update(own_states)  # a state named again replaces the clone's
        return e

    def mesh(self, pdxmesh):
        m = self.meshes[pdxmesh]
        return self.hoi4 / _get(m, "file"), {_get(a, "id"): _get(a, "type") for k, _, a in m if k == "animation"}

    def anim_file(self, anim_type):
        p = self.anims.get(anim_type)
        return p if p is not None and p.exists() else None


def _get(items, key, default=None):
    return next((v for k, _, v in items if k == key), default)


_tex_cache = {}


def texture(folder: Path, name):
    if not name: return None
    p = folder / name
    if p not in _tex_cache:
        _tex_cache[p] = np.asarray(Image.open(p).convert("RGB"), dtype=np.float32) / 255.0 if p.exists() else None
    return _tex_cache[p]


# --- Scene: the entity and its attachments, posed ----------------------------------------------

class Model:
    def __init__(self, lib: Library, entity_name: str):
        self.lib = lib
        self.e = lib.entity(entity_name)
        path, self.anim_ids = lib.mesh(self.e["pdxmesh"])
        self.mesh = PA.load_mesh(path)
        self.folder = path.parent
        self.attach = []
        for slot, (node, ent) in self.e["attach"].items():
            try:
                ae = lib.entity(ent)
                apath, _ = lib.mesh(ae["pdxmesh"])
                self.attach.append((slot, node, ae["scale"], PA.load_mesh(apath), apath.parent))
            except (KeyError, FileNotFoundError) as ex:
                print(f"  attach {slot} -> {ent}: {ex}")
        self._anims = {}

    def anim(self, anim_id):
        if anim_id not in self._anims:
            t = self.anim_ids.get(anim_id)
            f = self.lib.anim_file(t) if t else None
            self._anims[anim_id] = PA.load_anim(f) if f else None
        return self._anims[anim_id]

    def state_anim(self, state):
        """The state's most likely animation (HOI4 picks among them by chance)."""
        opts = self.e["states"].get(state) or []
        for o in sorted(opts, key=lambda o: -o["chance"]):
            a = self.anim(o["animation"])
            if a is not None: return o["animation"], a
        return None, None

    def triangles(self, anim=None, frame=0.0):
        """World-space triangles: list of (pos (V,3), nrm (V,3), uv (V,2), tri (T,3), texture)."""
        sk = self.mesh.skeleton
        world = PA.pose(sk, anim, frame) if sk else None
        out = []
        for s in self.mesh.shapes:
            p, n = PA.skin(s, sk, world)
            out.append((p, n, s.uv, s.tri, texture(self.folder, s.material.get("diff"))))
        if sk is not None:
            names = {n: i for i, n in enumerate(sk.names)}
            for slot, node, scale, am, folder in self.attach:
                j = names.get(node)
                if j is None: continue
                m = world[j].copy()
                m[:3, :3] *= scale
                if np.abs(np.linalg.det(m[:3, :3])) < 1e-6: continue  # hidden: the joint is scaled to nothing
                for s in am.shapes:
                    p = (np.c_[s.p, np.ones(len(s.p))] @ m.T)[:, :3]
                    n = s.n @ m[:3, :3].T if s.n is not None else None
                    if n is not None: n /= np.maximum(np.linalg.norm(n, axis=1, keepdims=True), 1e-9)
                    out.append((p, n, s.uv, s.tri, texture(folder, s.material.get("diff"))))
        scale = self.e["scale"]
        return [(p * scale, n, uv, tri, tex) for p, n, uv, tri, tex in out]


# --- Software rasteriser -----------------------------------------------------------------------

def camera(yaw_deg, pitch_deg):
    """Rows: screen right, screen up, depth (into the screen). Y is up in the model."""
    y, p = np.radians(yaw_deg), np.radians(pitch_deg)
    fwd = np.array([np.sin(y) * np.cos(p), -np.sin(p), np.cos(y) * np.cos(p)])  # looking down at the model
    right = np.cross([0, 1, 0], fwd); right /= np.linalg.norm(right)
    up = np.cross(fwd, right)
    return np.stack([right, up, fwd])


SUN = np.array([-0.4, 0.8, -0.45]); SUN /= np.linalg.norm(SUN)


def render(parts, cam, size, px_per_unit, center, ss=3):
    W, H = size[0] * ss, size[1] * ss
    color = np.zeros((H, W, 4), np.float32)
    depth = np.full((H, W), np.inf, np.float32)
    k = px_per_unit * ss
    for pos, nrm, uv, tri, tex in parts:
        v = (pos - center) @ cam.T
        sx = W * 0.5 + v[:, 0] * k
        sy = H * 0.5 - v[:, 1] * k
        sz = v[:, 2]
        light = 0.45 + 0.75 * np.clip(nrm @ SUN, 0, 1) if nrm is not None else np.ones(len(pos))
        for a, b, c in tri:
            x0, x1 = int(max(min(sx[a], sx[b], sx[c]), 0)), int(min(max(sx[a], sx[b], sx[c]) + 1, W))
            y0, y1 = int(max(min(sy[a], sy[b], sy[c]), 0)), int(min(max(sy[a], sy[b], sy[c]) + 1, H))
            if x0 >= x1 or y0 >= y1: continue
            area = (sx[b] - sx[a]) * (sy[c] - sy[a]) - (sx[c] - sx[a]) * (sy[b] - sy[a])
            if abs(area) < 1e-9: continue
            gx, gy = np.meshgrid(np.arange(x0, x1) + 0.5, np.arange(y0, y1) + 0.5)
            w0 = ((sx[b] - gx) * (sy[c] - gy) - (sx[c] - gx) * (sy[b] - gy)) / area
            w1 = ((sx[c] - gx) * (sy[a] - gy) - (sx[a] - gx) * (sy[c] - gy)) / area
            w2 = 1 - w0 - w1
            inside = (w0 >= 0) & (w1 >= 0) & (w2 >= 0)
            if not inside.any(): continue
            z = w0 * sz[a] + w1 * sz[b] + w2 * sz[c]
            region = depth[y0:y1, x0:x1]
            m = inside & (z < region)
            if not m.any(): continue
            region[m] = z[m]
            sh = (w0 * light[a] + w1 * light[b] + w2 * light[c])[m]
            if tex is not None and uv is not None:
                u = (w0 * uv[a, 0] + w1 * uv[b, 0] + w2 * uv[c, 0])[m]
                vv = (w0 * uv[a, 1] + w1 * uv[b, 1] + w2 * uv[c, 1])[m]
                th, tw = tex.shape[:2]
                rgb = tex[(np.mod(vv, 1) * th).astype(int).clip(0, th - 1), (np.mod(u, 1) * tw).astype(int).clip(0, tw - 1)]
            else:
                rgb = np.full((m.sum(), 3), 0.6, np.float32)
            color[y0:y1, x0:x1][m] = np.c_[rgb * sh[:, None], np.ones(m.sum())]
    img = Image.fromarray((color.clip(0, 1) * 255).astype(np.uint8), "RGBA")
    return img.resize(size, Image.LANCZOS)


# --- Sheet -------------------------------------------------------------------------------------

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--hoi4", default=DEFAULT_HOI4)
    ap.add_argument("--entity", default="GER_infantry_entity")
    ap.add_argument("--frames", type=int, default=6)
    ap.add_argument("--pitch", type=float, default=40.0, help="camera angle above the horizon")
    ap.add_argument("--yaw", type=float, default=20.0, help="0: facing the camera (the models face -Z, left-handed like Unity)")
    ap.add_argument("--reference", help="an HOI4 screenshot to set beside a large idle frame")
    args = ap.parse_args()

    lib = Library(Path(args.hoi4))
    model = Model(lib, args.entity)
    sk = model.mesh.skeleton
    print(f"{args.entity}: mesh {model.e['pdxmesh']}, {sum(len(s.tri) for s in model.mesh.shapes)} triangles, "
          f"{len(sk.names) if sk else 0} joints, scale {model.e['scale']}, attachments {[a[0] for a in model.attach]}")
    print(f"  states: { {k: [o['animation'] for o in v] for k, v in model.e['states'].items()} }")

    cell = (200, 260)
    bind = model.triangles()
    allp = np.concatenate([p for p, *_ in bind])
    center = (allp.min(0) + allp.max(0)) * 0.5
    ppu = cell[1] * 0.75 / (allp[:, 1].max() - allp[:, 1].min())

    rows = [("bind pose: front, right, back, left", [(None, 0.0, yaw) for yaw in (0, 90, 180, 270)])]
    for state in ("idle", "move", "attack"):
        anim_id, a = model.state_anim(state)
        if a is None:
            print(f"  {state}: no animation"); continue
        print(f"  {state}: {anim_id}, {a.frames} frames at {a.fps:.1f} fps")
        fs = np.linspace(0, a.frames - 1, args.frames)
        rows.append((f"{state} ({anim_id})", [(a, f, args.yaw) for f in fs]))

    cols = max(len(r[1]) for r in rows)
    sheet = Image.new("RGB", (cols * cell[0], len(rows) * (cell[1] + 18)), (52, 58, 50))
    d = ImageDraw.Draw(sheet)
    for r, (title, cells) in enumerate(rows):
        y = r * (cell[1] + 18)
        d.text((6, y + 3), title, fill=(230, 230, 220))
        for c, (a, f, yaw) in enumerate(cells):
            img = render(model.triangles(a, f), camera(yaw, args.pitch), cell, ppu, center)
            sheet.paste(img, (c * cell[0], y + 18), img)
            if a is not None: d.text((c * cell[0] + 6, y + cell[1]), f"frame {f:.0f}", fill=(170, 170, 160))
    out = HERE / f"models_{args.entity}.png"
    sheet.save(out)
    print(f"wrote {out}")

    if args.reference:
        ref = Image.open(args.reference).convert("RGB")
        anim_id, a = model.state_anim("idle")
        big = render(model.triangles(a, 0.0), camera(args.yaw, args.pitch), (ref.height * 2 // 3, ref.height), ppu * ref.height / cell[1], center)
        cmp_ = Image.new("RGB", (ref.width + big.width + 10, ref.height), (52, 58, 50))
        cmp_.paste(ref, (0, 0)); cmp_.paste(big, (ref.width + 10, 0), big)
        out = HERE / f"compare_{args.entity}.png"
        cmp_.save(out)
        print(f"wrote {out}")


if __name__ == "__main__":
    main()
