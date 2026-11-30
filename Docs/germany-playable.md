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

## Plan

The order follows what unblocks the most focuses: the shared machinery first, then the families of effects.

### 1. Script foundation
- [ ] **Translator fixes** found by the audit: `add_popularity = { ideology = ROOT }` reaches the game as the string
      "ROOT" (the ruling ideology in HOI4; three early economy focuses lower nothing); the `*_of` iterators'
      `target = { ... }` becomes a method call instead of the iterator's list; character scopes
      (`GER_gunther_von_kluge = { ... }`) become method calls.
- [ ] **Variables**: country, state and global variables in C# state (`set_variable`, `add_to_variable`,
      `subtract_from_variable`, `multiply_variable`, `divide_variable`, `clamp_variable`, `check_variable`), temp
      variables (`set_temp_variable`, `multiply_temp_variable`... used inside triggers), saved with the game.
- [ ] **Dynamic modifiers read their variables** (`Hoi4Script.Dynamic` applies the modifier without them today):
      MEFO bills, the economy of conquest, Germany's army / navy / air / industrial modifiers are variable-valued.
- [ ] **Scripted effects and triggers** (`common/scripted_effects`, `common/scripted_triggers`) as Lua functions the
      content calls like methods (`GER_modify_industrial_modifier`, `is_alone_or_in_faction_at_peace_with_ger`...).
      Only the ones converted content calls, like `scripted_loc.lua`.
- [ ] **Tooltip-only calls** as no-ops that describe themselves: `custom_override_tooltip`, `display_individual_scopes`,
      `show_unit_leaders_tooltip`, `unlock_decision_tooltip`, `event_option_tooltip`, `mark_focus_tree_layout_dirty`.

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
