"""Names for the ids a recording holds: provinces, states, countries. Read from Hoi4Data (the static map and its
localisation), so they work on any recording, old ones included.

    import names
    n = names.Names(rec_path)        # rec_path: the dynamic tags' originals come from its civil_war notes
    n.prov(9843)      -> "9843 Beiping"
    n.state(142)      -> "142 Vestlandet"
    n.tag("SPR")      -> "SPR Spain";  n.tag("D01") -> "D01 (SPR's civil war)"
    n.text("vs ITA @12714 ...") -> "vs ITA @12714 Mogadishu ..."   (every @province in a note's text)

Missing data (no Hoi4Data, an unknown id) gives the bare id back: names never stop a report.
"""
import os
import re

HERE = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.join(os.path.dirname(os.path.dirname(HERE)), "Hoi4Data")
LOC = os.path.join(DATA, "localisation", "english")

_LINE = re.compile(r'^\s*([A-Za-z0-9_]+):\d*\s*"(.*)"\s*$')


def _yml(name):
    out = {}
    path = os.path.join(LOC, name)
    if not os.path.exists(path):
        return out
    with open(path, encoding="utf-8-sig", errors="replace") as f:
        for ln in f:
            m = _LINE.match(ln)
            if m:
                out[m.group(1)] = m.group(2)
    return out


def _province_states():
    """province id -> state id, from map/hoi4_regions.json5's states block."""
    path = os.path.join(DATA, "map", "hoi4_regions.json5")
    out = {}
    if not os.path.exists(path):
        return out
    text = open(path, encoding="utf-8").read()
    start = text.find("states:")
    end = text.find("strategic_regions:", start)
    for sid, provs in re.findall(r'"(\d+)":\s*\[([^\]]*)\]', text[start:end]):
        for p in provs.split(","):
            p = p.strip()
            if p:
                out[int(p)] = int(sid)
    return out


class Names:
    _cache = {}

    def __init__(self, rec_path=None):
        if not Names._cache:
            provs = _yml("provinces_l_english.yml")
            states = _yml("states_l_english.yml")
            countries = _yml("countries_l_english.yml")
            Names._cache = {
                "prov": {int(k[4:]): v for k, v in provs.items() if k[4:].isdigit() and not v.startswith("Province ")},
                "state": {int(k[6:]): v for k, v in states.items() if k[6:].isdigit()},
                "country": {k: v for k, v in countries.items() if len(k) == 3},
                "prov_state": _province_states(),
            }
        c = Names._cache
        self.provinces, self.states, self.countries, self.prov_state = c["prov"], c["state"], c["country"], c["prov_state"]
        self.dynamic = {}  # D01 -> SPR
        if rec_path:
            path = os.path.join(rec_path, "notes.tsv")
            if os.path.exists(path):
                with open(path, encoding="utf-8", errors="replace") as f:
                    for ln in f:
                        if "\tcivil_war\tdynamic\t" in ln:
                            m = re.search(r"(\w+) made with original tag (\w+)", ln)
                            if m:
                                self.dynamic[m.group(1)] = m.group(2)

    def prov_name(self, pid):
        try:
            return self.provinces.get(int(pid), "")
        except (TypeError, ValueError):
            return ""

    def prov(self, pid):
        """'9843 Beiping', or the bare id."""
        name = self.prov_name(pid)
        return f"{pid} {name}" if name else str(pid)

    def state_of(self, pid):
        try:
            return self.prov_state.get(int(pid))
        except (TypeError, ValueError):
            return None

    def state(self, sid):
        try:
            name = self.states.get(int(sid), "")
        except (TypeError, ValueError):
            name = ""
        return f"{sid} {name}" if name else str(sid)

    def country(self, tag):
        """The country's name, '' when none (a dynamic tag gives its original's)."""
        if tag in self.dynamic:
            return f"{self.dynamic[tag]}'s civil war"
        return self.countries.get(tag, "")

    def tag(self, tag):
        """'SPR Spain', 'D01 (SPR's civil war)', or the bare tag."""
        if tag in self.dynamic:
            return f"{tag} ({self.dynamic[tag]}'s civil war)"
        name = self.countries.get(tag)
        return f"{tag} {name}" if name else tag

    _AT = re.compile(r"@(\d+)")

    def text(self, s):
        """A note's text with a name after every @province."""
        return self._AT.sub(lambda m: f"@{self.prov(m.group(1))}", s) if s else s
