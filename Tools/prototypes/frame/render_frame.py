"""Prototype: HOI4's map frame, the metal strips past the map's north and south edges (and the logo on the top one).

HOI4 draws them as 3D meshes placed by map/ambient_object.txt (frame_border_entity, frame_border_bottom_entity,
frame_border_logo_entity: position in HOI4 world units = map px, scale), their pdxmeshes in
gfx/entities/mapitems.gfx, shaded by pdxmesh.shader's PdxMeshBorder: alpha-tested diffuse, the normal map
unpacked RRxG (x = g, y = -a), the specular map's a = glossiness, g = specular, b = metalness, one fixed sun
(BORDER_SUN_DIRECTION, BORDER_SUN_INTENSITY) and the map's ambient (the AMBIENT_LIGHT_* defines, HSV).

    python Tools/prototypes/frame/render_frame.py [--hoi4 PATH] [--pitch 62]

Writes frame_profile.png (each strip's cross-section: height against distance from the map edge, the map's
edge and sea level marked) and frame_view.png (the map's top and bottom strips, from a map camera's angle,
over a flat grey map, to set against an HOI4 screenshot).
"""
import argparse
import colorsys
import sys
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parents[1]))
import pdx_asset as PA  # noqa: E402
from hoi4_convert import parse_pdx, read_text, get, DEFAULT_HOI4  # noqa: E402

MAP_W, MAP_H = 5632, 2048
SUN_DIR = np.array([-0.2, 0.9, 0.1]); SUN_DIR /= np.linalg.norm(SUN_DIR)
SUN = np.array([1.5, 1.5, 1.6])
WATER_HEIGHT = 9.5


def ambient_colors(hoi4: Path):
    text = read_text(hoi4 / "common" / "defines" / "00_graphics.lua")
    out = []
    for key in ("POS_X", "NEG_X", "POS_Y", "NEG_Y", "POS_Z", "NEG_Z"):
        line = next(l for l in text.splitlines() if f"AMBIENT_LIGHT_{key}" in l)
        h, s, v = [float(x) for x in line.split("{")[1].split("}")[0].split(",")]
        out.append(np.array(colorsys.hsv_to_rgb(h, s, v)))
    return out


def frame_objects(hoi4: Path):
    """[(type, name, mesh path, position, scale)] of the ambient objects whose type is a frame_border entity."""
    meshes, entities = {}, {}
    for k, _, v in parse_pdx(read_text(hoi4 / "gfx" / "entities" / "mapitems.gfx")):
        for k2, _, v2 in v if isinstance(v, list) else []:
            if k2 == "pdxmesh": meshes[get(v2, "name")] = hoi4 / get(v2, "file")
    for k, _, v in parse_pdx(read_text(hoi4 / "gfx" / "entities" / "mapitems.asset")):
        if k == "entity": entities[get(v, "name")] = get(v, "pdxmesh")
    out = []
    for k, _, v in parse_pdx(read_text(hoi4 / "map" / "ambient_object.txt")):
        if k != "type" or not str(get(v, "type", "")).startswith("frame_border"): continue
        etype = get(v, "type"); scale = float(get(v, "scale", 1.0))
        for k2, _, o in v:
            if k2 != "object": continue
            pos = np.array([float(x[2]) for x in get(o, "position")])
            out.append((etype, get(o, "name"), meshes[entities[etype]], pos, scale))
    return out


def tex(path):
    return np.asarray(Image.open(path).convert("RGBA"), np.float32) / 255.0


def shade(shape, folder: Path, ambient, cam_pos):
    """Per-vertex inputs the rasteriser interpolates, and a per-pixel shader closure."""
    d, n, s = (tex(folder / shape.material[k]) for k in ("diff", "n", "spec"))

    def sample(t, u, v):
        h, w = t.shape[:2]
        return t[(np.mod(v, 1) * h).astype(int).clip(0, h - 1), (np.mod(u, 1) * w).astype(int).clip(0, w - 1)]

    def pixel(u, v, pos, nrm, tan, bit):
        diff = sample(d, u, v)
        props = sample(s, u, v)
        nm = sample(n, u, v)
        x = nm[:, 1] * 2 - 1; y = -(nm[:, 3] * 2 - 1); z = np.sqrt(np.clip(1 - x * x - y * y, 0, 1))
        N = x[:, None] * tan + y[:, None] * bit + z[:, None] * nrm
        N /= np.linalg.norm(N, axis=1, keepdims=True) + 1e-9
        gloss = props[:, 3]; spec = props[:, 1] ** 2 * 0.4; metal = 1 - (1 - props[:, 2]) ** 2
        col = diff[:, :3]
        dcol = col * (1 - metal[:, None])
        scol = spec[:, None] * (1 - metal[:, None]) + col * metal[:, None]
        V = cam_pos - pos; V /= np.linalg.norm(V, axis=1, keepdims=True)
        Hh = V + SUN_DIR; Hh /= np.linalg.norm(Hh, axis=1, keepdims=True)
        ndl = np.clip(N @ SUN_DIR, 0, 1); ndh = np.clip((N * Hh).sum(1), 0, 1)
        p = np.exp2(11 * gloss)
        fres = scol + (1 - scol) * ((1 - np.clip((SUN_DIR * Hh).sum(1), 0, 1)) ** 5)[:, None]
        specl = ((p + 2) / 8 * ndh ** p)[:, None] * fres * SUN * ndl[:, None]
        sq = N * N
        amb = sum(sq[:, i:i + 1] * np.where(N[:, i:i + 1] < 0, ambient[2 * i + 1], ambient[2 * i]) for i in range(3))
        rgb = (amb + SUN * ndl[:, None]) * dcol + specl
        return rgb, diff[:, 3]
    return pixel


def tangents(p, uv, tri, nrm):
    t = np.zeros_like(p); b = np.zeros_like(p)
    for a, bb, c in tri:
        e1, e2 = p[bb] - p[a], p[c] - p[a]
        du1, dv1 = uv[bb] - uv[a]; du2, dv2 = uv[c] - uv[a]
        r = du1 * dv2 - du2 * dv1
        if abs(r) < 1e-12: continue
        T = (e1 * dv2 - e2 * dv1) / r; B = (e2 * du1 - e1 * du2) / r
        t[[a, bb, c]] += T; b[[a, bb, c]] += B
    t -= nrm * (t * nrm).sum(1, keepdims=True)
    t /= np.linalg.norm(t, axis=1, keepdims=True) + 1e-9
    # HOI4's UVs run down from the top (v down) as DirectX's: the bitangent as the texture's v grows is "down"
    sign = np.sign((np.cross(nrm, t) * b).sum(1, keepdims=True)); sign[sign == 0] = 1
    return t, np.cross(nrm, t) * sign * -1


def render(parts, view, proj, size, cam_pos, ss=2):
    W, H = size[0] * ss, size[1] * ss
    color = np.zeros((H, W, 3), np.float32) + 0.35
    depth = np.full((H, W), np.inf, np.float32)
    for pos, nrm, tan, bit, uv, tri, pixel in parts:
        hp = np.c_[pos, np.ones(len(pos))] @ (proj @ view).T
        w = hp[:, 3]
        sx = (hp[:, 0] / w * 0.5 + 0.5) * W; sy = (0.5 - hp[:, 1] / w * 0.5) * H; sz = w
        for a, b, c in tri:
            if min(w[a], w[b], w[c]) <= 0: continue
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
            # perspective-correct weights
            q0, q1, q2 = w0[inside] / w[a], w1[inside] / w[b], w2[inside] / w[c]
            qs = q0 + q1 + q2; q0, q1, q2 = q0 / qs, q1 / qs, q2 / qs
            z = q0 * sz[a] + q1 * sz[b] + q2 * sz[c]
            region = depth[y0:y1, x0:x1]
            keep = z < region[inside]
            if not keep.any(): continue
            lerp = lambda arr: (q0[:, None] * arr[a] + q1[:, None] * arr[b] + q2[:, None] * arr[c])[keep]
            uvp = lerp(uv)
            rgb, alpha = pixel(uvp[:, 0], uvp[:, 1], lerp(pos), lerp(nrm), lerp(tan), lerp(bit))
            ok = alpha >= 0.999   # clip(a - 1)
            idx = np.argwhere(inside)[keep][ok]
            region[idx[:, 0], idx[:, 1]] = z[keep][ok]
            color[y0:y1, x0:x1][idx[:, 0], idx[:, 1]] = rgb[ok]
    img = Image.fromarray((np.clip(color, 0, 1) ** (1 / 1.0) * 255).astype(np.uint8), "RGB")
    return img.resize(size, Image.LANCZOS)


def look_at(eye, target):
    f = target - eye; f /= np.linalg.norm(f)
    r = np.cross([0, 1, 0], f); r /= np.linalg.norm(r)
    u = np.cross(f, r)
    m = np.eye(4); m[0, :3], m[1, :3], m[2, :3] = r, u, f
    m[:3, 3] = -m[:3, :3] @ eye
    return m


def perspective(fov_deg, aspect, near=1.0, far=1e5):
    t = 1 / np.tan(np.radians(fov_deg) / 2)
    return np.array([[t / aspect, 0, 0, 0], [0, t, 0, 0], [0, 0, (far + near) / (far - near), -2 * far * near / (far - near)], [0, 0, 1, 0]])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--hoi4", default=DEFAULT_HOI4)
    ap.add_argument("--pitch", type=float, default=62.0)
    a = ap.parse_args()
    hoi4 = Path(a.hoi4)
    objs = frame_objects(hoi4)
    for o in objs: print(o[0], o[1], o[2].name, o[3], o[4])
    ambient = ambient_colors(hoi4)

    # cross-sections
    prof = Image.new("RGB", (900, 420), (30, 30, 30)); d = ImageDraw.Draw(prof)
    for row, (etype, name, mesh_path, pos, scale) in enumerate(o for o in objs if "logo" not in o[0]):
        m = PA.load_mesh(mesh_path)
        p = np.concatenate([s.p for s in m.shapes]) * scale + pos
        sel = p[:, 0] < 300
        z0 = 0 if p[:, 2].max() <= 10 else MAP_H
        oy = 100 + row * 200
        X = lambda z: 450 + (z - z0) * 1.8
        Y = lambda y: oy - y * 3
        d.line([(0, Y(0)), (900, Y(0))], fill=(70, 70, 70)); d.line([(0, Y(WATER_HEIGHT)), (900, Y(WATER_HEIGHT))], fill=(40, 70, 120))
        d.line([(X(z0), oy - 80), (X(z0), oy + 80)], fill=(200, 60, 60))
        for x, y, z in p[sel]:
            d.point((X(z), Y(y)), fill=(220, 220, 220))
        d.text((8, oy - 90), f"{name}: z {p[:, 2].min():.0f}..{p[:, 2].max():.0f}, y {p[:, 1].min():.1f}..{p[:, 1].max():.1f} (map edge red, sea blue)", fill=(255, 255, 255))
    prof.save(HERE / "frame_profile.png")

    # views: the top strip and the bottom strip, from a map camera at a typical zoomed-out height
    size = (1280, 360)
    sheet = Image.new("RGB", (size[0], size[1] * 2))
    for i, (edge_z, look_z) in enumerate(((MAP_H, MAP_H - 150), (0, 150))):
        height = 900.0
        pitch = np.radians(a.pitch)
        target = np.array([2800.0, 0.0, look_z if i == 0 else look_z])
        eye = target + np.array([0, np.sin(pitch), -np.cos(pitch)]) * height / np.sin(pitch)
        view = look_at(eye, target); proj = perspective(40, size[0] / size[1])
        parts = []
        for etype, name, mesh_path, pos, scale in objs:
            m = PA.load_mesh(mesh_path)
            for s in m.shapes:
                p = s.p * scale + pos
                if abs(p[:, 2].mean() - edge_z) > 400: continue
                nrm = s.n / np.linalg.norm(s.n, axis=1, keepdims=True)
                t, b = tangents(p, s.uv, s.tri, nrm)
                parts.append((p, nrm, t, b, s.uv, s.tri, shade(s, mesh_path.parent, ambient, eye)))
        sheet.paste(render(parts, view, proj, size, eye), (0, i * size[1]))
    sheet.save(HERE / "frame_view.png")
    print("wrote frame_profile.png, frame_view.png")


if __name__ == "__main__":
    main()
