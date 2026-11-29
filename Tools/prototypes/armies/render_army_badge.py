"""Prototype of HOI4's army header over the selected divisions (army_badge_view in interface/unitview.gui), shown when
the selection is one whole army or army group. Checked against HOI4 screenshots of Germany's Army 1 (no commander)
and Army Group 1 (field marshal Blomberg).

Layout (437 x 97, positions in gui pixels):
- GFX_army_bg (army) or GFX_army_group_bg (army group) at (0, 0).
- The shield (GFX_theatre_army_shield frame 0, grey: tinted in the army's colour; an army group's is
  GFX_theatre_army_group_shield at 0.9) at (15, 0) / (245, 6), the number in it at (25, 9) / (253, 13).
- The name at (66, 10), 135 wide (hoi_18); the close button GFX_NV_btn_close at (401, 3).
- The count box: GFX_div_count_bg at (311, 6) with the divisions (army), GFX_group_div_count_bg at (311, 3) with
  armies/5 (army group); its text at (312, 12), 90 wide.
- The leader: portrait at (9, 32) at 0.33 (GFX_leader_unknown with CLICK_TO_ASSIGN at (0, 48), 62 wide, when
  none) in GFX_unit_leader_portrait_frame_badge (army) / GFX_group_leader_portrait_frame_badge at (5, 27); the
  rank at (70, 38) and name at (70, 54), 133 wide (hoi_16mbs; "No Commander" in red when none); the skill in
  GFX_land_battle_leader_skill_bg (0.7, centred at (211, 55)), the attack, defense, planning and logistics
  icons at (219, 39), (237, 38), (255, 39), (272, 39) with their values under them at y 57.
- The organisation / strength bars (army_org_str_indicator at (62, 70)) and the division types under the leader:
  divisions_summary at (79, 75), one 31 x 27 item per type (icon at (1, 2), count at y 11).

    python Tools/prototypes/armies/render_army_badge.py
"""
import sys
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "Tools"))
import hoi4_gui as gui  # noqa: E402

HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")
DATA = ROOT / "Hoi4Data"
OUT = Path(__file__).resolve().parent
SANS = DATA / "gfx" / "fonts" / "Oswald.ttf"
WHITE, INK, RED = (235, 235, 225), (30, 26, 20), (214, 40, 30)
sprites = gui.load_sprites(HOI4)


def spr(name, frame=0):
    f = gui.sprite_frames(HOI4, sprites, name)
    return f[min(frame, len(f) - 1)]


def tinted(img, colour):
    """A grey sprite multiplied by the colour."""
    r, g, b, a = img.convert("RGBA").split()
    grey = img.convert("L")
    out = Image.merge("RGB", [grey.point(lambda v, c=c: v * c // 160) for c in colour])
    out.putalpha(a)
    return out


def scaled(img, k):
    return img.resize((round(img.width * k), round(img.height * k)), Image.LANCZOS)


def font(size):
    return ImageFont.truetype(str(SANS), size)


def badge(group, leader, colour, name, count, types):
    img = Image.new("RGBA", (437, 112), (0, 0, 0, 0))
    img.alpha_composite(spr("GFX_army_group_bg" if group else "GFX_army_bg"), (0, 0))
    d = ImageDraw.Draw(img)
    if group:
        img.alpha_composite(scaled(spr("GFX_theatre_army_group_shield"), 0.9), (15, 2))
        d.text((15 + 15, 2 + 15), "2", font=font(16), fill=WHITE, anchor="mm")
        img.alpha_composite(spr("GFX_group_div_count_bg"), (311, 3))
    else:
        img.alpha_composite(tinted(spr("GFX_theatre_army_shield"), colour), (15, 0))
        d.text((15 + 16, 0 + 16), "4", font=font(16), fill=WHITE, anchor="mm")
        img.alpha_composite(spr("GFX_div_count_bg"), (311, 6))
    d.text((66, 10), name, font=font(17), fill=WHITE)
    d.text((312 + 45, 12 + 9), count, font=font(17), fill=WHITE, anchor="mm")
    img.alpha_composite(spr("GFX_NV_btn_close"), (401, 3))

    if leader:
        img.alpha_composite(scaled(Image.open(DATA / f"gfx/leaders/army/{leader['id']}.png").convert("RGBA"), 0.33), (9, 32))
    else:
        img.alpha_composite(scaled(spr("GFX_leader_unknown"), 0.33), (9, 32))
        d.multiline_text((9 + 26, 48 + 12), "Click to\nassign", font=font(13), fill=WHITE, anchor="mm", align="center")
    img.alpha_composite(spr("GFX_group_leader_portrait_frame_badge" if group else "GFX_unit_leader_portrait_frame_badge"), (5, 27))
    if leader:
        d.text((70, 38), "Field Marshal", font=font(14), fill=INK)
        d.text((70, 54), leader["name"], font=font(14), fill=INK)
        skill = scaled(spr("GFX_land_battle_leader_skill_bg"), 0.7)
        img.alpha_composite(skill, (211 - skill.width // 2, 55 - skill.height // 2))
        d.text((211, 53), str(leader["skill"]), font=font(15), fill=WHITE, anchor="mm")
        for (stat, x, y), v in zip((("attack", 219, 39), ("defense", 237, 38), ("planning", 255, 39), ("logistics", 272, 39)),
                                   (leader["attack"], leader["defense"], leader["planning"], leader["logistics"])):
            img.alpha_composite(scaled(spr(f"GFX_trait_{stat}"), 0.7), (x, y))
            d.text((x + 9, 57 + 8), str(v), font=font(14), fill=INK, anchor="mm")
    else:
        d.text((70, 46), "No Commander", font=font(15), fill=RED)

    # organisation / strength, then the division types
    d.rectangle((71, 95, 73, 103), fill=(90, 160, 60))
    d.rectangle((78, 95, 80, 103), fill=(200, 140, 40))
    x = 84
    for t, n in types:
        icon = Image.open(DATA / f"gfx/counters/icons/{t}.png").convert("RGBA")
        icon = icon.resize((18, 12), Image.LANCZOS)
        img.alpha_composite(icon, (x + 6, 77))
        d.text((x + 15, 75 + 20), str(n), font=font(13), fill=WHITE, anchor="mm")
        x += 31
    return img


def main():
    leader = {"id": "GER_werner_von_blomberg", "name": "Werner von Blomberg", "skill": 3, "attack": 2, "defense": 3,
              "planning": 3, "logistics": 2}
    out = Image.new("RGBA", (460, 250), (52, 54, 60, 255))
    out.alpha_composite(badge(False, None, (150, 20, 24), "Army 1", "4", [("infantry", 4)]), (10, 8))
    out.alpha_composite(badge(True, leader, None, "Army Group 1", "2/5",
                              [("infantry", 6), ("light_armor", 3), ("motorized", 1)]), (10, 128))
    out.save(OUT / "army_badge.png")
    print(OUT / "army_badge.png")


if __name__ == "__main__":
    main()
