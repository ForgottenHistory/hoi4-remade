"""Which HOI4 DLC the remake counts as owned.

The remake follows HOI4 up to Expansion Pass 1 (Gotterdammerung, Graveyard of Empires, Prototype Vehicles). What
came after is treated as not owned even when its files are in the install: its tech branches, history branches,
focus tree variants and sprites are left out. The converter uses this for `has_dlc` in the files it reads and writes
the list to common/hoi4_dlc.json5 for the game's own `has_dlc` (scripts, AI weights).

A parsed block is the converter's parse_pdx form: a list of (key, operator, value).
"""
import re
from pathlib import Path

# the `name` of each DLC's .dlc file, which is what has_dlc compares
MISSING_DLC = {
    "Expansion Pass 2: Seaplane Tenders",
    "No Compromise, No Surrender",
    "Warships of the Pacific",
    "Peace For Our Time",
    "Thunder at Our Gates",
}


def owned(name):
    return str(name).strip('"') not in MISSING_DLC


def content_dirs(hoi4: Path):
    """The DLC directories whose files count, in the order they are laid over the base game: integrated_dlc/*
    first (older DLC HOI4 folded into the base game: Together for Victory, Death or Dishonor, Waking the Tiger, Man
    the Guns; always there, with their own gfx and interface), then the owned ones of dlc/*."""
    skip = missing_dirs(hoi4)
    return ([d for d in sorted((hoi4 / "integrated_dlc").glob("*")) if d.is_dir()]
            + [d for d in sorted((hoi4 / "dlc").glob("*")) if d.is_dir() and d not in skip])


def missing_dirs(hoi4: Path):
    """The dlc/ directories of the DLC not owned (by the name in their .dlc file)."""
    out = set()
    for f in sorted((hoi4 / "dlc").glob("*/*.dlc")):
        m = re.search(r'^\s*name\s*=\s*"([^"]*)"', f.read_text(encoding="utf-8", errors="replace"), re.M)
        if m and m.group(1) in MISSING_DLC:
            out.add(f.parent)
    return out


def evaluate(items, any_of=False):
    """What a trigger block says about DLC alone: True, False, or None when it does not depend on DLC only.
    The block is an AND of its lines (an OR with `any_of`); NOT = { ... } is true when none of its lines is; other
    triggers are unknown, other blocks (limit, scopes) are read as an AND."""
    values = []
    for k, _, v in items if isinstance(items, list) else []:
        key = k.lower() if isinstance(k, str) else ""
        if key == "has_dlc" and not isinstance(v, list):
            values.append(owned(v))
        elif key == "not" and isinstance(v, list):
            inner = evaluate(v, any_of=True)
            values.append(None if inner is None else not inner)
        elif isinstance(v, list):
            values.append(evaluate(v, any_of=key == "or"))
        else:
            values.append(None)
    if any_of:
        if any(x is True for x in values):
            return True
        return False if values and all(x is False for x in values) else None
    if any(x is False for x in values):
        return False
    return True if values and all(x is True for x in values) else None


def excluded(block):
    """The block cannot be true with the DLC we count as owned: it asks for an owned DLC to be missing, or for
    one we lack."""
    return evaluate(block) is False
