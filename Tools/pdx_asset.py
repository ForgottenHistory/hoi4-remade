"""Paradox binary assets (.mesh, .anim): the "@@b@" tree format.

The file is "@@b@" and then a flat stream of records:
  '!' len:u8 name type:char count:u32 data   a property (type i = int32, f = float32, s = strings,
                                             each u32 length + bytes with a trailing NUL)
  '['*depth name NUL                         an object, nested by the number of brackets
Properties belong to the last object opened.

A .mesh holds object > <shape> > mesh {p n ta u0 tri, aabb, material, skin {bones ix w}} and
<shape> > skeleton > <joint> {ix pa tx}; locator > <name> {p q pa}. tx is the joint's inverse bind
matrix, 3x4 column-major (three rotation columns, then the translation).
An .anim holds info {fps sa j} > <joint> {sa t q s} (sa: which channels are sampled) and
samples {t q s}, frame-major: for each frame, the sampled channels of each joint in order.
Quaternions are x, y, z, w.
"""
import struct
from dataclasses import dataclass, field

import numpy as np


@dataclass
class Node:
    name: str
    props: dict = field(default_factory=dict)
    kids: list = field(default_factory=list)

    def kid(self, name):
        return next((k for k in self.kids if k.name == name), None)


def parse(path):
    b = open(path, "rb").read()
    if b[:4] != b"@@b@":
        raise ValueError(f"{path}: not a binary Paradox asset")
    i = 4
    root = Node("root")
    stack = [root]
    while i < len(b):
        c = b[i]
        if c == 0x21:  # '!'
            n = b[i + 1]
            name = b[i + 2:i + 2 + n].decode()
            i += 2 + n
            t = b[i:i + 1]
            cnt = struct.unpack_from("<I", b, i + 1)[0]
            i += 5
            if t == b"i":
                v = np.frombuffer(b, "<i4", cnt, i).copy(); i += 4 * cnt
            elif t == b"f":
                v = np.frombuffer(b, "<f4", cnt, i).copy(); i += 4 * cnt
            elif t == b"s":
                v = []
                for _ in range(cnt):
                    ln = struct.unpack_from("<I", b, i)[0]
                    v.append(b[i + 4:i + 4 + ln].rstrip(b"\0").decode(errors="replace"))
                    i += 4 + ln
            else:
                raise ValueError(f"{path}: property type {t!r} at {i}")
            stack[-1].props[name] = v
        elif c == 0x5B:  # '['
            d = 0
            while b[i] == 0x5B:
                d += 1; i += 1
            e = b.index(b"\0", i)
            node = Node(b[i:e].decode(errors="replace"))
            i = e + 1
            del stack[d:]
            stack[-1].kids.append(node)
            stack.append(node)
        else:
            raise ValueError(f"{path}: unexpected byte {c:#x} at {i}")
    return root


@dataclass
class Shape:
    name: str
    p: np.ndarray            # (V,3)
    n: np.ndarray            # (V,3)
    uv: np.ndarray           # (V,2)
    tri: np.ndarray          # (T,3)
    material: dict
    bone_ix: np.ndarray = None   # (V,k) joint index, -1 unused
    bone_w: np.ndarray = None    # (V,k)


@dataclass
class Skeleton:
    names: list              # joint names by index
    parent: list             # parent index or -1
    inv_bind: np.ndarray     # (J,4,4)


@dataclass
class Mesh:
    shapes: list
    skeleton: Skeleton = None
    locators: dict = field(default_factory=dict)  # name -> (parent joint, p, q)


def _mat34(tx):
    m = np.eye(4, dtype=np.float64)
    m[:3, 0], m[:3, 1], m[:3, 2], m[:3, 3] = tx[0:3], tx[3:6], tx[6:9], tx[9:12]
    return m


def load_mesh(path):
    root = parse(path)
    shapes, skeleton = [], None
    obj = root.kid("object")
    for shape in obj.kids:
        for m in [k for k in shape.kids if k.name == "mesh"]:
            mat = m.kid("material")
            material = {k: v[0] for k, v in mat.props.items()} if mat else {}
            if material.get("shader") == "Collision":
                continue
            s = Shape(shape.name, m.props["p"].reshape(-1, 3), m.props["n"].reshape(-1, 3) if "n" in m.props else None,
                      m.props["u0"].reshape(-1, 2) if "u0" in m.props else None, m.props["tri"].reshape(-1, 3), material)
            skin = m.kid("skin")
            if skin is not None:
                k = len(skin.props["ix"]) // len(s.p)  # stored 4 a vertex; "bones" is how many are used
                s.bone_ix = skin.props["ix"].reshape(-1, k)
                s.bone_w = skin.props["w"].reshape(-1, k)
            shapes.append(s)
        sk = shape.kid("skeleton")
        if sk is not None and skeleton is None and sk.kids:
            joints = sorted(sk.kids, key=lambda j: int(j.props["ix"][0]))
            parent = [int(j.props["pa"][0]) if "pa" in j.props else -1 for j in joints]
            inv_bind = np.stack([_mat34(j.props["tx"]) if "tx" in j.props else np.zeros((4, 4)) for j in joints])
            # A joint no vertex is weighted to (wheels, attachment nodes, an artillery frame's root) can come
            # without a bind matrix (all zeros): its pose comes from the animations only. It rests where its
            # parent is.
            for j in range(len(joints)):
                if abs(np.linalg.det(inv_bind[j][:3, :3])) < 1e-12:
                    inv_bind[j] = np.eye(4) if parent[j] < 0 else inv_bind[parent[j]]
            skeleton = Skeleton([j.name for j in joints], parent, inv_bind)
    locators = {}
    loc = root.kid("locator")
    if loc is not None:
        for l in loc.kids:
            locators[l.name] = (l.props["pa"][0] if "pa" in l.props else None, l.props["p"], l.props["q"])
    return Mesh(shapes, skeleton, locators)


@dataclass
class Anim:
    fps: float
    frames: int
    joints: list              # names
    t: np.ndarray             # (F,J,3)
    q: np.ndarray             # (F,J,4) x y z w
    s: np.ndarray             # (F,J)
    sampled: list             # per joint, the channels sampled each frame ('tqs', 'ts', '')


def load_anim(path):
    root = parse(path)
    info = root.kid("info")
    fps, frames = float(info.props["fps"][0]), int(info.props["sa"][0])
    joints = info.kids
    J = len(joints)
    t = np.zeros((frames, J, 3)); q = np.zeros((frames, J, 4)); s = np.ones((frames, J))
    for j, jn in enumerate(joints):
        t[:, j] = jn.props["t"]; q[:, j] = jn.props["q"]; s[:, j] = jn.props["s"][0]
    smp = root.kid("samples").props
    st, sq, ss = (smp.get(k, np.zeros(0)) for k in ("t", "q", "s"))
    it = iq = is_ = 0
    for f in range(frames):
        for j, jn in enumerate(joints):
            sa = jn.props["sa"][0]
            if "t" in sa:
                t[f, j] = st[it:it + 3]; it += 3
            if "q" in sa:
                q[f, j] = sq[iq:iq + 4]; iq += 4
            if "s" in sa:
                s[f, j] = ss[is_]; is_ += 1
    assert it == len(st) and iq == len(sq) and is_ == len(ss), "sample layout mismatch"
    return Anim(fps, frames, [j.name for j in joints], t, q, s, [j.props["sa"][0] for j in joints])


def quat_to_mat(q):
    x, y, z, w = q
    return np.array([
        [1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
        [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
        [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]])


def trs(t, q, s):
    m = np.eye(4)
    m[:3, :3] = quat_to_mat(q) * s
    m[:3, 3] = t
    return m


def pose(skeleton, anim=None, frame=0.0):
    """World matrices of the skeleton's joints at a frame (bind pose without an animation)."""
    J = len(skeleton.names)
    bind_world = np.linalg.inv(skeleton.inv_bind)
    world = np.zeros((J, 4, 4))
    index = {n: i for i, n in enumerate(anim.joints)} if anim else {}
    for j in range(J):  # parents come before children
        pa = skeleton.parent[j]
        a = index.get(skeleton.names[j])
        if a is None:
            # not animated: keep its bind offset from the parent
            local = bind_world[j] if pa < 0 else np.linalg.inv(bind_world[pa]) @ bind_world[j]
        else:
            f0 = int(np.floor(frame)) % anim.frames
            f1 = (f0 + 1) % anim.frames
            u = frame - np.floor(frame)
            q0, q1 = anim.q[f0, a], anim.q[f1, a]
            if np.dot(q0, q1) < 0: q1 = -q1
            qq = q0 * (1 - u) + q1 * u
            qq /= np.linalg.norm(qq)
            local = trs(anim.t[f0, a] * (1 - u) + anim.t[f1, a] * u, qq, anim.s[f0, a] * (1 - u) + anim.s[f1, a] * u)
        world[j] = local if pa < 0 else world[pa] @ local
    return world


def skin(shape, skeleton, world):
    """Skinned positions and normals of a shape for joint world matrices."""
    if shape.bone_ix is None or skeleton is None:
        return shape.p.astype(np.float64), shape.n
    m = world @ skeleton.inv_bind  # (J,4,4)
    ix = np.where(shape.bone_ix < 0, 0, shape.bone_ix)
    w = np.where(shape.bone_ix < 0, 0.0, shape.bone_w)
    p = np.c_[shape.p, np.ones(len(shape.p))]
    mv = np.einsum("vk,vkij->vij", w, m[ix])
    pos = np.einsum("vij,vj->vi", mv, p)[:, :3]
    nrm = np.einsum("vij,vj->vi", mv[:, :3, :3], shape.n) if shape.n is not None else None
    if nrm is not None:
        nrm /= np.maximum(np.linalg.norm(nrm, axis=1, keepdims=True), 1e-9)
    return pos, nrm
