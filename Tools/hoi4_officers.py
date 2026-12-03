"""The Officer Corps screen's data and sprites (interface/countryofficercorpview.gui) for Hoi4OfficerCorpsPanel.
The converter's gfx stage calls write(); `python Tools/hoi4_officers.py` runs it alone on Hoi4Data.

- gfx/interface/officers/*.png: the window's sprites (SPRITES), spirit_icon_<n>.png (the plaques' emblems, the
  frames of GFX_officer_corp_spirit_icon_strip from 1), mod_<modifier>.png (a cell's icon) and
  doctrine_<grand doctrine>.png (a grand doctrine's picture on the doctrine button).
- common/hoi4_officer_corps.json5: {"sections": {army | navy | air | special_forces: [cell]}}, a cell being
  {"key" (the modifier), "name", "desc", "base", "kind", "good"}.

Which cells a section shows is HOI4's own (hardcoded, read off the screen). A cell shows base + the country's
modifier: the base is a define (BASE_NIGHT_ATTACK_PENALTY -0.5, PLANNING_MAX 0.3, REINFORCE_CHANCE 0.02,
SUPPLY_GRACE 72, BASE_NAVAL_INVASION_DIVISION_CAP 4, NAVAL_INVASION_PLAN_CAP 1, NAVAL_INVASION_PREPARE_DAYS 60),
else what HOI4 shows in yellow (no modifier on it): 1 for most factors (100%), 0 for a few, 1.25 for ground
support, -0.2 for the organisation loss when moving. kind: "%" a share
(x100), "n" a number, "h" hours; good: +1 when more is better, -1 when less is (the value's colour).
Prototype: Tools/prototypes/officers/render_officer_corps.py
"""
import json
import sys
from pathlib import Path

# (modifier, sprite without GFX_, localisation key of the name (its _DESC the description), base, kind, good)
CELLS = {
    "army": [
        ("land_night_attack", "MODIFIER_LAND_NIGHT_ATTACK", "MODIFIER_LAND_NIGHT_ATTACK", -0.5, "%", 1),
        ("army_speed_factor", "MODIFIER_ARMY_SPEED_FACTOR", "MODIFIER_ARMY_SPEED_FACTOR", 0, "%", 1),
        ("planning_speed", "MODIFIER_PLANNING_SPEED", "MODIFIER_PLANNING_SPEED", 1, "%", 1),
        ("max_planning", "MODIFIER_MAX_PLANNING", "MODIFIER_MAX_PLANNING", 0.3, "%", 1),
        ("dig_in_speed_factor", "MODIFIER_DIG_IN_SPEED", "MODIFIER_DIG_IN_SPEED", 1, "%", 1),
        ("max_dig_in", "MODIFIER_MAX_DIG_IN", "MODIFIER_MAX_DIG_IN", 5, "n", 1),
        ("experience_loss_factor", "MODIFIER_EXPERIENCE_LOSS_FACTOR", "MODIFIER_EXPERIENCE_LOSS_FACTOR", 1, "%", -1),
        ("army_bonus_air_superiority_factor", "MODIFIER_ARMY_BONUS_AIR_SUPERIORITY_FACTOR",
         "MODIFIER_ARMY_BONUS_AIR_SUPERIORITY_FACTOR", 1, "%", 1),
        ("land_reinforce_rate", "MODIFIER_LAND_REINFORCE_RATE", "MODIFIER_LAND_REINFORCE_RATE", 0.02, "%", 1),
        ("supply_consumption_factor", "MODIFIER_SUPPLY_CONSUMPTION_FACTOR", "MODIFIER_SUPPLY_CONSUMPTION_FACTOR", 1, "%", -1),
        ("attrition", "MODIFIER_ATTRITION", "MODIFIER_ATTRITION", 1, "%", -1),
        ("out_of_supply_factor", "MODIFIER_OUT_OF_SUPPLY_FACTOR", "MODIFIER_OUT_OF_SUPPLY_FACTOR", 1, "%", -1),
        ("no_supply_grace", "MODIFIER_NO_SUPPLY_GRACE", "MODIFIER_NO_SUPPLY_GRACE", 72, "h", 1),
        ("org_loss_when_moving", "MODIFIER_ORG_LOSS_WHEN_MOVING", "MODIFIER_ORG_LOSS_WHEN_MOVING", -0.2, "%", -1),
    ],
    "navy": [
        ("convoy_escort_efficiency", "MODIFIER_MISSION_CONVOY_ESCORT_EFFICIENCY", "MODIFIER_MISSION_CONVOY_ESCORT_EFFICIENCY", 0, "%", 1),
        ("sortie_efficiency", "CARRIER_SORTIE_EFFICIENCY_FACTOR", "CARRIER_SORTIE_EFFICIENCY_FACTOR", 0.5, "%", 1),
        ("naval_strike_targetting_factor", "MODIFIER_NAVAL_STRIKE_TARGETTING_FACTOR", "MODIFIER_NAVAL_STRIKE_TARGETTING_FACTOR", 0, "%", 1),
        ("port_strike", "MODIFIER_PORT_STRIKE_ATTACK_FACTOR", "MODIFIER_PORT_STRIKE_ATTACK_FACTOR", 1, "%", 1),
        ("carrier_capacity_penalty_reduction", "MODIFIER_CARRIER_CAPACITY_PENALTY_REDUCTION",
         "MODIFIER_CARRIER_CAPACITY_PENALTY_REDUCTION", 1, "%", 1),
        ("convoy_raiding_efficiency_factor", "MODIFIER_CONVOY_RAIDING_EFFICIENCY_FACTOR",
         "MODIFIER_CONVOY_RAIDING_EFFICIENCY_FACTOR", 1, "%", 1),
        ("naval_invasion_division_cap", "MODIFIER_NAVAL_INVASION_DIVISION_CAP", "MODIFIER_NAVAL_INVASION_DIVISION_CAP", 4, "n", 1),
        ("naval_invasion_plan_cap", "MODIFIER_NAVAL_INVASION_PLAN_CAP", "MODIFIER_NAVAL_INVASION_PLAN_CAP", 1, "n", 1),
        ("naval_invasion_prep_days", "MODIFIER_NAVAL_INVASION_PREPARATION_DAYS", "MODIFIER_NAVAL_INVASION_PREPARATION_DAYS", 60, "n", -1),
        ("naval_supply_consumption_factor", "MODIFIER_NAVAL_SUPPLY_CONSUMPTION_FACTOR",
         "MODIFIER_NAVAL_SUPPLY_CONSUMPTION_FACTOR", 1, "%", -1),
    ],
    "air": [
        ("air_superiority_efficiency", "MODIFIER_AIR_SUPERIORITY_EFFICIENCY", "MODIFIER_AIR_SUPERIORITY_EFFICIENCY", 1, "%", 1),
        ("air_escort_efficiency", "MODIFIER_AIR_ESCORT_EFFICIENCY", "MODIFIER_AIR_ESCORT_EFFICIENCY", 1, "%", 1),
        ("air_intercept_efficiency", "MODIFIER_AIR_INTERCEPT_EFFICIENCY", "MODIFIER_AIR_INTERCEPT_EFFICIENCY", 1, "%", 1),
        ("air_cas_efficiency", "MODIFIER_AIR_CAS_EFFICIENCY", "MODIFIER_AIR_CAS_EFFICIENCY", 1, "%", 1),
        ("air_nav_efficiency", "MODIFIER_AIR_NAV_EFFICIENCY", "MODIFIER_AIR_NAV_EFFICIENCY", 1, "%", 1),
        ("air_strategic_bomber_defence_factor", "MODIFIER_STRATEGIC_BOMBER_DEFENCE_FACTOR",
         "MODIFIER_STRATEGIC_BOMBER_DEFENCE_FACTOR", 1, "%", 1),
        ("air_strategic_bomber_bombing_factor", "MODIFIER_STRATEGIC_BOMBER_BOMBING_FACTOR",
         "MODIFIER_STRATEGIC_BOMBER_BOMBING_FACTOR", 1, "%", 1),
        ("air_ace_generation_chance_factor", "MODIFIER_AIR_ACE_GENERATION_CHANCE_FACTOR",
         "MODIFIER_AIR_ACE_GENERATION_CHANCE_FACTOR", 1, "%", 1),
        ("air_strategic_bomber_night_penalty", "MODIFIER_AIR_STRAT_BOMBER_NIGHT_PENALTY",
         "MODIFIER_AIR_STRAT_BOMBER_NIGHT_PENALTY", 1, "%", -1),
        ("strategic_bomb_visibility", "MODIFIER_STRAT_BOMBING_VISIBILITY", "MODIFIER_STRAT_BOMBING_VISIBILITY", 1, "%", -1),
        ("air_superiority_detect_factor", "MODIFIER_AIR_SUPERIORITY_DETECT_FACTOR", "MODIFIER_AIR_SUPERIORITY_DETECT_FACTOR", 1, "%", 1),
        ("air_interception_detect_factor", "MODIFIER_AIR_INTERCEPTION_DETECT_FACTOR", "MODIFIER_AIR_INTERCEPTION_DETECT_FACTOR", 1, "%", 1),
        ("air_cas_present_factor", "MODIFIER_AIR_CAS_PRESENT_FACTOR", "MODIFIER_AIR_CAS_PRESENT_FACTOR", 1.25, "%", 1),
        ("enemy_army_bonus_air_superiority_factor", "MODIFIER_ENEMY_ARMY_BONUS_AIR_SUPERIORITY_FACTOR",
         "MODIFIER_ENEMY_ARMY_BONUS_AIR_SUPERIORITY_FACTOR", 1, "%", -1),
    ],
    "special_forces": [
        ("special_forces_cap", "MODIFIER_SPECIAL_FORCES_CAP", "MODIFIER_SPECIAL_FORCES_CAP", 1, "%", 1),
        ("special_forces_attack_factor", "MODIFIER_SPECIAL_FORCES_ATTACK_FACTOR", "MODIFIER_SPECIAL_FORCES_ATTACK_FACTOR", 1, "%", 1),
        ("special_forces_training_time_factor", "MODIFIER_SPECIAL_FORCES_TRAINING_TIME_FACTOR",
         "MODIFIER_SPECIAL_FORCES_TRAINING_TIME_FACTOR", 1, "%", -1),
        ("special_forces_out_of_supply_factor", "MODIFIER_SPECIAL_FORCES_OUT_OF_SUPPLY_FACTOR",
         "MODIFIER_SPECIAL_FORCES_OUT_OF_SUPPLY_FACTOR", 1, "%", -1),
        ("special_forces_defence_factor", "MODIFIER_SPECIAL_FORCES_DEFENCE_FACTOR", "MODIFIER_SPECIAL_FORCES_DEFENCE_FACTOR", 1, "%", 1),
        ("mountaineers_special_forces_contribution_factor", "MODIFIER_MOUNTAINEERS_SPECIAL_FORCES_CONTRIBUTION_FACTOR",
         "MODIFIER_MOUNTAINEERS_SPECIAL_FORCES_CONTRIBUTION_FACTOR", 1, "%", -1),
        ("marines_special_forces_contribution_factor", "MODIFIER_MARINES_SPECIAL_FORCES_CONTRIBUTION_FACTOR",
         "MODIFIER_MARINES_SPECIAL_FORCES_CONTRIBUTION_FACTOR", 1, "%", -1),
        ("paratroopers_special_forces_contribution_factor", "MODIFIER_PARATROOPERS_SPECIAL_FORCES_CONTRIBUTION_FACTOR",
         "MODIFIER_PARATROOPERS_SPECIAL_FORCES_CONTRIBUTION_FACTOR", 1, "%", -1),
        ("rangers_special_forces_contribution_factor", "MODIFIER_RANGERS_SPECIAL_FORCES_CONTRIBUTION_FACTOR",
         "MODIFIER_RANGERS_SPECIAL_FORCES_CONTRIBUTION_FACTOR", 1, "%", -1),
    ],
}

# file name -> sprite; one with several frames is written as <name>_<frame from 0>.png
SPRITES = {
    "bg": "GFX_tiled_bg", "header_bg": "GFX_header_bg", "close": "GFX_closebutton", "bottom": "GFX_trade_header",
    "strip": "GFX_advisor_theorist_entry", "slot": "GFX_select_advisor",
    "tactic_button": "GFX_preferred_tactic_button", "tactic_icon": "GFX_attacker_damage_icon",
    "view_bg": "GFX_tiled_window2_1b_border",
    "marble_army": "GFX_army_tiled_marble_bg", "marble_navy": "GFX_navy_tiled_marble_bg", "marble_air": "GFX_air_tiled_marble_bg",
    "banner_army": "GFX_officer_corp_bg_banner_army", "banner_navy": "GFX_officer_corp_bg_banner_navy",
    "banner_air": "GFX_officer_corp_bg_banner_air",
    "emblem_army": "GFX_officer_corp_chief_army_icon", "emblem_navy": "GFX_officer_corp_chief_naval_icon",
    "emblem_air": "GFX_officer_corp_chief_air_icon", "emblem_special_forces": "GFX_officer_corp_special_forces_icon",
    "doctrine_button_land": "GFX_doctrines_officer_corps_button_land",
    "doctrine_button_naval": "GFX_doctrines_officer_corps_button_naval",
    "doctrine_button_air": "GFX_doctrines_officer_corps_button_air",
    "doctrine_button_special_forces": "GFX_doctrines_officer_corps_button_special_forces",
    "doctrine_none_land": "GFX_land_doctrine_medium", "doctrine_none_naval": "GFX_naval_doctrine_medium",
    "doctrine_none_air": "GFX_air_doctrine_medium", "doctrine_none_special_forces": "GFX_special_forces_doctrine_medium",
    "numbers": "GFX_bronze_number_container", "numbers_short": "GFX_bronze_number_container_short",
    "mastery": "GFX_neutral_experience",
    "roster": "GFX_diplo_filter_entry",
    "plaque": "GFX_officer_corp_spirit_bg_enabled", "plaque_empty": "GFX_officer_corp_spirit_bg_disabled",
    "plaque_clicked": "GFX_officer_corp_spirit_bg_clicked", "plaque_empty_clicked": "GFX_officer_corp_spirit_bg_disabled_clicked",
    "spirit_glow": "GFX_spirit_glow", "spirit_entry": "GFX_spirit_entry_bg_strip",
    "spirit_banner_army": "GFX_spirit_banner_decoration_army", "spirit_banner_navy": "GFX_spirit_banner_decoration_navy",
    "spirit_banner_air": "GFX_spirit_banner_decoration_air",
    "xp_army": "GFX_army_experience", "xp_navy": "GFX_navy_experience", "xp_air": "GFX_air_experience",
    "mod_bg": "GFX_modifier_bg",
}


def write(hoi4: Path, out: Path, loc):
    import hoi4_gui as gui
    from hoi4_convert import get, parse_pdx, read_text
    dst = out / "gfx" / "interface" / "officers"
    dst.mkdir(parents=True, exist_ok=True)
    sprites = gui.load_sprites(hoi4)

    def save(name, sprite, numbered_from=None):
        frames = gui.sprite_frames(hoi4, sprites, sprite)
        if not frames:
            print(f"  officers: no sprite {sprite}")
            return
        for i, fr in enumerate(frames):
            if numbered_from is not None:
                fr.save(dst / f"{name}_{i + numbered_from}.png")
            else:
                fr.save(dst / (f"{name}.png" if len(frames) == 1 else f"{name}_{i}.png"))

    for name, sprite in SPRITES.items():
        save(name, sprite)
    save("spirit_icon", "GFX_officer_corp_spirit_icon_strip", numbered_from=1)

    sections = {}
    for section, cells in CELLS.items():
        rows = []
        for key, sprite, name_key, base, kind, good in cells:
            save(f"mod_{key}", "GFX_" + sprite)
            name = loc.get(name_key) or loc.get("MODIFIER_" + key.upper())
            if name is None:
                print(f"  officers: no text {name_key} for {key}")
            rows.append({"key": key, "name": (name or key).strip(), "desc": loc.get(name_key + "_DESC", ""),
                         "base": base, "kind": kind, "good": good})
        sections[section] = rows

    # a grand doctrine's picture (common/doctrines/grand_doctrines: icon = GFX_..._medium)
    grands = 0
    for f in sorted((hoi4 / "common" / "doctrines" / "grand_doctrines").glob("*.txt")):
        for gid, _, body in parse_pdx(read_text(f)):
            icon = get(body, "icon") if isinstance(body, list) else None
            frames = gui.sprite_frames(hoi4, sprites, icon) if icon else None
            if frames:
                frames[0].save(dst / f"doctrine_{gid}.png")
                grands += 1

    (out / "common").mkdir(parents=True, exist_ok=True)
    (out / "common" / "hoi4_officer_corps.json5").write_text(
        "// Generated by Tools/hoi4_officers.py: the Officer Corps screen's modifier cells\n"
        + json.dumps({"sections": sections}, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Officer corps: {sum(len(c) for c in sections.values())} modifier cells, {grands} grand doctrine pictures")


if __name__ == "__main__":
    ROOT = Path(__file__).resolve().parents[1]
    sys.path.insert(0, str(ROOT / "Tools"))
    from hoi4_convert import load_localisation
    HOI4 = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Hearts of Iron IV")
    write(HOI4, ROOT / "Hoi4Data", load_localisation(HOI4 / "localisation" / "english"))
