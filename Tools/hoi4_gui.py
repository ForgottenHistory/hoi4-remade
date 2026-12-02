"""HOI4 (Clausewitz) interface helpers: sprite definitions (interface/*.gfx), .gui layout and sprite
images. Used by hoi4_convert.py (top bar export) and Tools/prototypes/topbar.

Layout rules:
- An element's `position` is an offset from the anchor point picked by its `Orientation`
  (UPPER_LEFT default, UPPER_RIGHT, LOWER_LEFT, LOWER_RIGHT, CENTER, CENTER_UP, CENTER_DOWN) on
  its parent container's rectangle. The element's own top-left corner goes there.
- Container `size` may be a percentage ("100%%") of the parent.
- Sprites with noOfFrames are horizontal strips; frame 0 is the normal state.
- Elements far off-screen (position -5000 or less) are hidden.
"""
import re
from pathlib import Path

from PIL import Image

from hoi4_convert import parse_pdx, read_text


def kv(items, key):
    """Case-insensitive get on a parsed block."""
    for k, _, v in items:
        if k is not None and k.lower() == key.lower():
            return v
    return None


_sprites_cache = {}


def load_sprites(hoi4: Path):
    """Every sprite (read_sprites), parsed once per run: the same dict each call, so don't change it."""
    key = Path(hoi4)
    if key not in _sprites_cache:
        _sprites_cache[key] = read_sprites(key)
    return _sprites_cache[key]


def read_sprites(hoi4: Path):
    """name -> dict(texture, frames, mask, overlay, kind, root) from every interface/*.gfx (subfolders after), then the DLCs'
    (integrated_dlc/*/interface/*.gfx, then dlc/*/interface/*.gfx: hoi4_dlc.content_dirs), which replace the base
    game's: an expansion's pictures (La Resistance's armoured cars) are placeholders in the base game. `root` is the
    DLC directory its textures are looked up in first (None: the base game)."""
    sprites = {}
    files = [(f, None) for f in sorted((hoi4 / "interface").glob("*.gfx"))]
    files += [(f, None) for f in sorted((hoi4 / "interface").glob("*/**/*.gfx"))]  # subfolders (MIO icons)
    import hoi4_dlc
    for d in hoi4_dlc.content_dirs(hoi4):  # integrated, then owned DLC
        files += [(f, d) for f in sorted((d / "interface").glob("*.gfx"))]
    for f, dlc in files:
        root = parse_pdx(read_text(f))
        for _, _, block in root:
            if not isinstance(block, list):
                continue
            for k, _, s in block:
                if not isinstance(s, list) or k is None:
                    continue
                name = kv(s, "name")
                if not name:
                    continue
                tex = kv(s, "texturefile")
                border = kv(s, "borderSize")
                sprites[name] = {
                    "border": (int(float(kv(border, "x") or 0)), int(float(kv(border, "y") or 0)))
                    if isinstance(border, list) else None,
                    "texture": tex.replace("//", "/") if tex else None,
                    "frames": int(kv(s, "noOfFrames") or 1),
                    "mask": kv(s, "textureFile2"),
                    "overlay": kv(s, "textureFile1"),
                    "kind": k,
                    "root": dlc,
                }
    return sprites


_image_cache = {}


_dlc_cache = {}


def _dlc_dirs(hoi4: Path):
    """The integrated and owned DLC directories that carry a gfx/ folder of their own (hoi4_dlc.content_dirs)."""
    if hoi4 not in _dlc_cache:
        import hoi4_dlc
        _dlc_cache[hoi4] = [d for d in hoi4_dlc.content_dirs(hoi4) if (d / "gfx").is_dir()]
    return _dlc_cache[hoi4]


_found_cache = {}
_listing = {}


def _exists(base: Path, rel: str):
    """Whether base/rel is a file, from one listing of base/<rel's first folder> (case-insensitive, like Windows and
    HOI4): one directory walk instead of a stat call per question."""
    top, _, _ = rel.partition("/")
    key = (base, top.lower())
    if key not in _listing:
        import os
        files = set()
        root = base / top
        if root.is_dir():
            n = len(str(base)) + 1
            for d, _, names in os.walk(root):
                prefix = d[n:].replace("\\", "/").lower()
                files.update(f"{prefix}/{f.lower()}" for f in names)
        elif root.is_file():
            files.add(top.lower())
        _listing[key] = files
    return rel.lower() in _listing[key]


def find_image(hoi4: Path, rel, root=None):
    """find_texture, remembered per run (the same textures are asked for many times)."""
    key = (hoi4, rel, root)
    if key not in _found_cache:
        _found_cache[key] = find_texture(hoi4, rel, root)
    return _found_cache[key]


def find_texture(hoi4: Path, rel, root=None):
    """The file of a texture: under `root` (a sprite's DLC directory) first, then an owned DLC that replaces the
    file (HOI4 lays the DLC directories over the base game: the base game's leader portrait of Germany is a
    silhouette, dlc001 has the picture), then the HOI4 install; tries .dds/.tga/.png when the named one is missing.
    None when there is none."""
    if rel is None:
        return None
    rel = rel.replace("//", "/").replace("\\", "/")
    rel = re.sub(r"/+", "/", rel)   # some .gfx files double their separators
    stem, dot, ext = rel.rpartition(".")
    stem = stem if dot and "/" not in ext else rel
    for base in ([root] if root else []) + _dlc_dirs(hoi4) + [hoi4]:
        if _exists(base, rel):
            return base / rel
        for e in (".dds", ".tga", ".png"):
            if _exists(base, stem + e):
                return base / (stem + e)
    return None


def load_image(hoi4: Path, rel, root=None):
    """RGBA image of a texture (find_image), None when it is missing."""
    p = find_image(hoi4, rel, root)
    if p is None:
        return None
    if p not in _image_cache:
        try:
            _image_cache[p] = Image.open(p).convert("RGBA")
        except Exception:
            _image_cache[p] = _open_masked_dds(p)
    return _image_cache[p]


def _open_masked_dds(path):
    """An uncompressed DDS Pillow can't read: 16 or 32 bits a pixel with channel bit masks (many leader portraits
    are X1R5G5B5). None when it is something else."""
    import struct
    import numpy as np
    data = Path(path).read_bytes()
    if data[:4] != b"DDS " or len(data) < 128:
        return None
    height, width = struct.unpack_from("<2I", data, 12)
    flags, _, bits, rm, gm, bm, am = struct.unpack_from("<7I", data, 80)
    if not flags & 0x40 or bits not in (16, 32) or len(data) < 128 + width * height * bits // 8:
        return None
    px = np.frombuffer(data, dtype="<u2" if bits == 16 else "<u4", count=width * height, offset=128).astype(np.uint32)

    def channel(mask, default):
        if not mask:
            return np.full(width * height, default, np.uint8)
        shift = (mask & -mask).bit_length() - 1
        top = mask >> shift
        return ((px & mask) >> shift).astype(np.float32).__mul__(255.0 / top).round().astype(np.uint8)

    rgba = np.stack([channel(rm, 0), channel(gm, 0), channel(bm, 0), channel(am if flags & 1 else 0, 255)], axis=1)
    return Image.fromarray(rgba.reshape(height, width, 4), "RGBA")


def sprite_frames(hoi4: Path, sprites, name):
    """All frames of a sprite (list of RGBA images), or [] when it can't be found."""
    s = sprites.get(name)
    if s is None:
        return []
    img = load_image(hoi4, s["texture"], s.get("root"))
    if img is None:
        return []
    n = max(1, s["frames"])
    fw = img.width // n
    return [bleed(img.crop((i * fw, 0, (i + 1) * fw, img.height))) for i in range(n)]


def bleed(img):
    """img with the colour of its fully transparent pixels taken from the nearest visible one (alpha unchanged).
    HOI4's textures often hide white there (the category icons): a bilinear-filtered, scaled draw blends it into the
    edges as a white fringe. Per frame, so a strip's frames don't bleed into each other."""
    import numpy as np
    from scipy import ndimage
    if img.mode != "RGBA":
        return img
    a = np.array(img)
    clear = a[..., 3] == 0
    if not clear.any() or clear.all():
        return img
    _, (iy, ix) = ndimage.distance_transform_edt(clear, return_indices=True)
    a[..., :3] = a[iy, ix, :3]
    return Image.fromarray(a, "RGBA")


def flag_file(hoi4: Path, tag, ideology, size_dir=""):
    """gfx/flags[/size_dir]/TAG_ideology.tga, falling back to TAG.tga (TAG may be a cosmetic tag: RAJ_UK)."""
    base = hoi4 / "gfx" / "flags"
    if size_dir:
        base = base / size_dir
    for cand in (f"{tag}_{ideology}.tga", f"{tag}.tga"):
        if (base / cand).exists():
            return base / cand
    return None


def masked_flag(hoi4: Path, sprites, name, tag, ideology):
    """A masked-flag sprite (e.g. GFX_shield_medium): the country flag cut by textureFile2, with
    textureFile1 drawn on top. None when the sprite or flag is missing."""
    s = sprites.get(name)
    if s is None or not s["mask"]:
        return None
    mask = load_image(hoi4, s["mask"], s.get("root"))
    overlay = load_image(hoi4, s["overlay"], s.get("root"))
    fpath = flag_file(hoi4, tag, ideology)
    if mask is None or fpath is None:
        return None
    w, h = mask.size
    # an overlay larger than the mask frames it, at its own size, centred on the flag (GFX_flag_small: a 20x17 flag
    # in a 26x21 black frame); one of the same size or smaller covers it
    ow, oh = overlay.size if overlay is not None and overlay.width >= w and overlay.height >= h else (w, h)
    img = Image.new("RGBA", (ow, oh))
    f = Image.open(fpath).convert("RGBA").resize((w, h), Image.LANCZOS)
    f.putalpha(mask.getchannel("A"))
    img.alpha_composite(f, ((ow - w) // 2, (oh - h) // 2))
    if overlay is not None:
        img.alpha_composite(overlay if overlay.size == (ow, oh) else overlay.resize((ow, oh), Image.LANCZOS))
    return img


def num(v, default=0.0):
    """A gui number, forgiving the files' typos (countrytechtreeview.gui has "x = 275k"): its leading number."""
    if v is None:
        return default
    m = re.match(r"\s*-?\d+(\.\d+)?", str(v))
    return float(m.group(0)) if m else default


def _anchor(rect, orientation):
    x, y, w, h = rect
    o = (orientation or "UPPER_LEFT").upper().strip('"')
    ax = {"UPPER_LEFT": x, "LOWER_LEFT": x, "UPPER_RIGHT": x + w, "LOWER_RIGHT": x + w,
          "CENTER": x + w / 2, "CENTER_UP": x + w / 2, "CENTER_DOWN": x + w / 2}.get(o, x)
    ay = {"UPPER_LEFT": y, "UPPER_RIGHT": y, "CENTER_UP": y, "LOWER_LEFT": y + h, "LOWER_RIGHT": y + h,
          "CENTER_DOWN": y + h, "CENTER": y + h / 2}.get(o, y)
    return ax, ay


def _size(items, parent):
    sz = kv(items, "size")
    if not isinstance(sz, list):
        return 0.0, 0.0

    def dim(key, full):
        v = kv(sz, key)
        if v is None:
            return 0.0
        v = str(v)
        return full * num(v.rstrip("%")) / 100 if v.endswith("%") else num(v)

    return dim("width", parent[2]), dim("height", parent[3])


def layout(items, parent, out, depth=0, listing=False):
    """Lay out a container's children on the parent rect (x, y, w, h); appends
    (kind, name, x, y, block) for every visible element, containers included."""
    for k, _, v in items:
        if not isinstance(v, list) or k is None or not k.lower().endswith("type"):
            continue
        name = kv(v, "name")
        pos = kv(v, "position")
        px = num(kv(pos, "x")) if isinstance(pos, list) else 0.0
        py = num(kv(pos, "y")) if isinstance(pos, list) else 0.0
        ax, ay = _anchor(parent, kv(v, "Orientation"))
        x, y = ax + px, ay + py
        if listing:
            print("  " * depth + f"{k[:-4]:<20} {name:<32} ({px:g},{py:g}) {kv(v, 'Orientation') or ''} "
                  f"{kv(v, 'spriteType') or kv(v, 'quadTextureSprite') or ''}")
        if px <= -5000 or py <= -5000:
            continue
        out.append((k, name, x, y, v))
        if k == "containerWindowType":
            w, h = _size(v, parent)
            layout(v, (x, y, w, h), out, depth + 1, listing)


def resolve_constants(items, consts=None):
    """Replace @name values with the file's `@name = value` constants (in place, nested blocks too)."""
    if consts is None:
        consts = {k: v for k, _, v in items if isinstance(k, str) and k.startswith("@")}
    for i, (k, op, v) in enumerate(items):
        if isinstance(v, list):
            resolve_constants(v, consts)
        elif isinstance(v, str) and v.startswith("@") and v in consts:
            items[i] = (k, op, consts[v])
    return items


def load_gui(hoi4: Path, gui_file):
    """interface/<gui_file> parsed, with its @constants resolved."""
    return resolve_constants(parse_pdx(read_text(hoi4 / "interface" / gui_file)))


def window(hoi4: Path, gui_file, window_name):
    """The named top-level containerWindowType block of interface/<gui_file>."""
    gui = load_gui(hoi4, gui_file)
    for k, _, v in kv(gui, "guiTypes") or []:
        if k == "containerWindowType" and kv(v, "name") == window_name:
            return v
    raise KeyError(f"{window_name} not in {gui_file}")


def layout_window(win, screen_w, screen_h, listing=False):
    """Lay out a top-level window on a screen; returns {name: (kind, x, y, block)}."""
    pos = kv(win, "position")
    tx = float(kv(pos, "x") or 0) if isinstance(pos, list) else 0.0
    ty = float(kv(pos, "y") or 0) if isinstance(pos, list) else 0.0
    out = []
    layout(win, (tx, ty, screen_w, screen_h), out, listing=listing)
    return {name: (k, x, y, v) for k, name, x, y, v in out}
