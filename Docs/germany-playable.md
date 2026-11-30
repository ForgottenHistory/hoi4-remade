# Germany fully playable

Objective: play Germany from 1936 with its national focus tree working as in HOI4: focuses unlock, lock and complete
for the right reasons, and their rewards do what HOI4's do. Events and decisions the tree leads into (Rhineland,
Anschluss, Sudetenland, MEFO bills) come after, with the same tools.

## How progress is measured

```
python Tools/focus_audit.py                  # germany: focuses that run, and the missing calls by focuses affected
python Tools/focus_audit.py --focus GER_rhineland
python Tools/focus_audit.py --list           # every focus that doesn't run, with its trigger and effect gaps
```

A call the game lacks returns false and is noted once (`script` / `missing` in the recording). In a trigger that can
lock (or unlock) a focus wrongly; in a reward it silently skips part of the effect. A focus "runs" when it has
neither. In play, the newest GER recording's `script` / `missing` notes are the check that the audit misses nothing.

| Date | Focuses that run | Trigger gaps | Effect gaps |
|---|---|---|---|
| 2026-11-30 (start) | 137 / 439 (31%) | 147 | 252 |
| 2026-11-30 (phase 1: variables, scripted effects and triggers, tooltip-only calls; the audit now also counts the gaps inside scripted effects) | 162 / 439 (37%) | 89 | 243 |

## Plan

The order follows what unblocks the most focuses: the shared machinery first, then the families of effects.

### 1. Script foundation
- [x] **Translator fixes**: `add_popularity = { ideology = ROOT }` passes the country (its ruling ideology); an
      iterator's own parameters (`target`, `original_tag_to_check`, `tooltip`, `array`, `display_individual_scopes`)
      go to it as an options table; character ids (`common/characters`) scope to `character("GER_x")`;
      `custom_override_tooltip` shows its text and does its contents hidden; `custom_effect_tooltip = { ... }`.
- [x] **Variables** (`Hoi4Script.Variables.cs`): country, state and global variables (`GER.x`, `123.x`, `global.x`),
      temp variables for one script run, set / add / subtract / multiply / divide / modulo / clamp / round / clear,
      `check_variable` (`=` is equals: Germany's inner circle window picks portraits with `= 0` .. `= 7`),
      `has_variable`, math tables. A `tooltip` key lists the change with HOI4's text. In fixed point, not saved
      (like the flags). The countries' history variables (`start_variable`, 57 countries: Germany's MEFO values).
      Not yet: arrays (`x^num`), script constants (`@x`), the game's own variables (`num_of_factories`...): they
      read 0 and are reported as unsupported.
- [x] **Dynamic modifiers read their variables** (`common/hoi4_dynamic_modifiers.json5`): applied through
      Hoi4Modifiers when a country gains or loses one and when its variables change. Not yet: `enable`,
      `remove_trigger`, timed days, relation modifiers.
- [x] **Scripted effects and triggers** (`Tools/hoi4_scripted.py`, `common/scripted.lua`): methods of every scope
      type without a built-in of that name; only the ones converted content calls (1266 effects, 566 triggers).
- [x] **Tooltip-only calls**: `unlock_decision_tooltip`, `unlock_decision_category_tooltip`, `activate_mission_tooltip`
      list HOI4's text; `show_unit_leaders_tooltip`, `event_option_tooltip`, `mark_focus_tree_layout_dirty` are quiet.
- [ ] **on_actions** (`common/on_actions`: on_monthly, on_daily, on_startup...): the hooks that drive a lot of
      content. MEFO bills grow monthly through one (`GER_industrial_consumer_goods_factor` += the monthly increase).
- [ ] **Move the variable store into Archon** (`Scripting`): scoped named numbers and temp variables are a generic
      mechanism; the HOI4 naming (`GER.x`, `global.x`), tooltips and the dynamic modifier link stay in the game.
- [ ] `add_ai_strategy` (37 focuses): the AI's weights for countries; quiet until the AI reads strategies.

### 2. Territory, diplomacy, manpower
- [ ] Claims and cores: `add_state_claim`, `add_claim_by`, `add_state_core`, `add_core_of`, `remove_state_claim`.
- [ ] `transfer_state`, `transfer_state_to` (through the engine's ownership change, as peace deals do).
- [ ] Triggers: `has_civil_war`, `is_on_continent`, `has_army_manpower`, `strength_ratio`, `ic_ratio`,
      `state_is_fully_controlled_by_root_or_subject` (and the faction member one), the original-tag iterators
      (`any_country_with_original_tag`, `original_tag_to_check`, `any_country_with_original_tag_of`).
- [ ] Effects: `add_manpower`, `add_command_power`, `add_to_tech_sharing_group`, `add_faction_goal`.

### 3. Characters
- [ ] Character scopes and triggers: `has_character`, `is_character`, `has_country_leader`, `is_country_leader`,
      `has_trait`, `has_country_leader_with_trait`.
- [ ] Effects: `add_country_leader_trait`, `random_character`, `retire_character`, `promote_leader`, scientists
      (`random_scientist`, `has_scientist_level`).

### 4. Military content
- [ ] `create_unit`, `division_template`, `create_equipment_variant`, `add_equipment_production`.
- [ ] Special projects (`is_special_project_completed`): false until the system exists, but say so in the tooltip.

### 5. Checking it plays
- [ ] The historical path: the AI's Germany takes its focuses for three game years with no `script` / `missing`
      notes for GER.
- [ ] Events and decisions the tree leads into: the same audit over `common/events` and `common/decisions` files
      Germany uses.
