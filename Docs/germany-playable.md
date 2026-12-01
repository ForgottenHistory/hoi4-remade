# Germany fully playable

Objective: play Germany from 1936 with its national focus tree working as in HOI4: focuses unlock, lock and complete
for the right reasons, and their rewards do what HOI4's do. Events and decisions the tree leads into (Rhineland,
Anschluss, Sudetenland, MEFO bills) come after, with the same tools.

## How progress is measured

```
python Tools/focus_audit.py                  # germany: focuses that run, and the missing calls by focuses affected
python Tools/focus_audit.py --focus GER_rhineland
python Tools/focus_audit.py --list           # every focus that doesn't run, with its trigger and effect gaps
python Tools/content_audit.py                # GER: the events and decisions Germany uses, the same way
python Tools/content_audit.py --list         # every event and decision that doesn't run
python Tools/content_audit.py --item germany.28
```

`content_audit.py` takes what Germany uses as its decisions (`GER.lua`, and any decision whose allowed or visible
names GER), its event files (`*Germany*.lua`), and everything reached from those and the focus tree: the events they
fire and the missions and decisions they activate, followed to the end (news events reach other countries' files).

A call the game lacks returns false and is noted once (`script` / `missing` in the recording). In a trigger that can
lock (or unlock) a focus wrongly; in a reward it silently skips part of the effect. A focus "runs" when it has
neither. In play, the newest GER recording's `script` / `missing` notes are the check that the audit misses nothing.

| Date | Focuses that run | Trigger gaps | Effect gaps |
|---|---|---|---|
| 2026-11-30 (start) | 137 / 439 (31%) | 147 | 252 |
| 2026-11-30 (phase 1: variables, scripted effects and triggers, tooltip-only calls; the audit now also counts the gaps inside scripted effects) | 162 / 439 (37%) | 89 | 243 |
| 2026-12-01 (claims, cores, transfer_state, the cheap triggers, quiet add_ai_strategy; translator: else_if chains, ELSE_IF) | 252 / 439 (57%) | 39 | 165 |
| 2026-12-01 (characters: the engine's CharacterSystem, leaders, advisors, traits, roles, character flags) | 275 / 439 (63%) | 26 | 148 |
| 2026-12-01 (promote_leader, templates and units, tank designs from script, command power) | 286 / 439 (65%) | 26 | 136 |
| 2026-12-01 (manpower, stockpile, technologies, party names, railways, resources, buildings, strength ratio) | 320 / 439 (73%) | 21 | 104 |
| 2026-12-01 (doctrines) | 333 / 439 (76%) | 21 | 90 |
| 2026-12-01 (triggers: resources, factories, ratios, subjects, chiefs, the rest of the iterators) | 352 / 439 (80%) | 0 | 87 |
| 2026-12-01 (state and province names, research sharing groups, character iterators) | 366 / 439 (83%) | 0 | 73 |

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
- [x] **on_actions, the periodic ones** (`Tools/hoi4_on_actions.py`, `common/on_actions.lua`, `Hoi4OnActions`):
      `on_startup` once on the first day (for no country, as HOI4 says), `on_daily` / `on_weekly` / `on_monthly` and
      their `_TAG` forms for every existing country (weekly and monthly on each country's own day, to spread the
      Lua). Effects, `events` and weighted `random_events`. MEFO bills grow monthly through `on_monthly_GER`.
      Perf column `on_actions`.
- [x] **on_actions, the event hooks**: the game's systems queue them where they happen
      (`Hoi4OnActions.Queue(hook, root, from, fromFrom)`), and they run at the next hour. Wired: `on_declare_war`,
      `on_war_relation_added`, `on_war`, `on_peace`, `on_call_allies`, `on_capitulation(_immediate)`, `on_annex`,
      `on_state_control_changed` (FROM.FROM the state: `sender(2)` in Lua), `on_before_peace_conference_start`,
      `on_peaceconference_started`, `on_peaceconference_ended`, `on_create_faction`, `on_join_faction`,
      `on_offer_join_faction`, `on_leave_faction`, `on_subject_free`, `on_ruling_party_change`,
      `on_government_change`. Not yet: `on_puppet` and the release hooks (the peace conference doesn't puppet or
      release yet), the civil war, leader, volunteer and exile hooks; an event's FROM.FROM (its sender's sender).
- [ ] **Move the variable store into Archon** (`Scripting`): scoped named numbers and temp variables are a generic
      mechanism; the HOI4 naming (`GER.x`, `global.x`), tooltips and the dynamic modifier link stay in the game.
- [x] `add_ai_strategy` (37 focuses): the AI's weights for countries; quiet until the AI reads strategies.

### 1b. Tooltips like HOI4's (from comparing the MEFO Bills decisions with HOI4)
- [x] Decision tooltips under HOI4's headings (`DECISION_SELECT_HEADER`, a mission's `TIMED_DECISION_*` by kind),
      running missions under a category's decisions.
- [x] Modifiers as HOI4 shows them (`Hoi4ModifierText`, `common/hoi4_modifier_text.json5`): "which grants" for
      ideas, timed ideas with their days, advisors (as ideas, with their traits' modifiers), national spirit tooltips.
      `$X|-=%%1$` number formats.
- [x] **National spirits like HOI4's** (from comparing the political screen after Prioritize Economic Growth): the
      bookmark's stand-in ideas (`available = { always = no }`: `GER_mefo_bills_1936_fake_ns`...) are dropped at the
      start as HOI4 does; the dynamic modifiers with an icon (Deutsches Heer, Kriegsmarine, Luftwaffe, Recovering
      Economy) are listed after the ideas, their values read from their variables. Tooltips: modifiers in the file's
      order, rules (√ Can Create Factions), the description, a timed idea's end (`TIMED_IDEA_DATE`). Timed ideas
      run out (`Hoi4Script.SimulateIdeasDay`), and ideas' `on_add` / `on_remove` run (`common/ideas.lua`: MEFO
      Bills Payments ending crashes consumer goods). Not yet: a dynamic modifier's own days.
- [x] **Trigger text** (`Hoi4TriggerText`): a decision's and mission's requirements ("Will fail if: √ More
      Political Power than 0"), when it is cancelled ("Instantly cancelled if: × Does not have Modifier: MEFO Bills")
      or removed, a focus's requirements in its detail window. The converter writes each shown trigger as data
      beside its Lua (`available_tt`, `cancel_trigger_tt`, `remove_trigger_tt`: `tree_field` in Tools/hoi4_focus.py),
      each line with its own check; C# words them with HOI4's `TRIGGER_*` texts. Germany's trees use 85 trigger
      names; ~30 still fall back to their own name (block-valued ones like `has_navy_size = { size > 5 }`, the
      `*_root_or_subject` scripted triggers, resources). Ticks are √ / × until the UI can draw HOI4's pictures.

### 2. Territory, diplomacy, manpower
- [x] Claims and cores (`Hoi4Territory`): `add_state_claim`, `add_claim_by`, `add_state_core`, `add_core_of`, and the
      remove forms; `is_claimed_by`, `is_core_of` read them. Claims change nothing else yet (war goals would read them).
- [x] `transfer_state`, `transfer_state_to` (`Hoi4Territory.TransferState`: owned and controlled, divisions without
      access sent home, the same code as the peace conference).
- [x] Triggers: `has_civil_war` (never: no civil wars yet), `is_on_continent` (each state's continent from
      `map/definition.csv`), `has_army_manpower` (the men in its divisions), `any_country_with_original_tag` (no
      country changes tag yet: the country itself).
- [x] Triggers: `strength_ratio` (the divisions' summed strength), the original-tag iterators
      (`any_country_with_original_tag`, `any_country_with_original_tag_of`: no country changes tag yet).
- [x] Triggers: `ic_ratio` (factories against factories), `state_is_fully_controlled_by_root_or_subject` (a scripted
      trigger, runs through `common/scripted.lua`), `fighting_army_strength_ratio` (as `strength_ratio`; its ratio
      may name a variable), `any_subject_country`, `all_country_with_original_tag`,
      `any_other_country_with_original_tag_of`, `any_state_of`, `count_at_least` (prelude), `is_air_chief` /
      `is_army_chief` / `is_navy_chief` (hired in that slot), `has_volunteers_amount_from` (no volunteers yet: none).
- [x] Resource and factory triggers (`Hoi4Script.Resources.cs`): a state's resources (`s:steel(">", 24)`, coal
      too), `has_resources_in_collection` (country and its subjects' controlled states, `extracted` after each
      controller's `local_resources_factor`), a country's building counts (`industrial_complex > 49`). No trade
      yet. The audit reads method families made in a loop from `string[] XMethods` lists.
- [x] Command power (`Hoi4CommandPower`: HOI4's daily gain and cap with their modifiers; promotions cost 40):
      `add_command_power`, the `command_power` trigger.
- [x] Effects on systems the game has (`Hoi4Script.Economy.cs`): `add_manpower`, `add_equipment_to_stockpile`
      (land equipment; planes, ships, convoys and trains wait for their systems), `set_technology`, `set_party_name`,
      `build_railway`, `add_resource`, `remove_building` (state buildings; a province's landmark isn't yet),
      `add_to_array` (kept, read by nothing yet).
- [x] Renames (`Hoi4Names`, `Hoi4Script.Names.cs`): `set_state_name`, `reset_state_name`, `set_province_name`,
      `reset_province_name`, with HOI4's effect texts. Every screen asks `Hoi4Names` for a state's or province's
      name; a renamed state's map label is placed again (Archon `MapLabelText.InvalidateRegion`). The localisation
      keys scripts rename to go to `localisation/english/names_l_english.yml`. Not saved yet, like the flags.
- [x] Research sharing groups (`Hoi4TechSharing`, data `common/hoi4_tech_sharing.json5` and `common/tech_sharing.lua`):
      `add_to_tech_sharing_group`, `remove_from_tech_sharing_group`, `is_in_tech_sharing_group`, the Commonwealth
      from history. A tech in a slot gets the group's bonus for every other member knowing it (groups covering its
      categories, their available trigger holding), at most `MAX_TECH_SHARING_BONUS` 0.5; rebooked when a member
      learns it, a country joins or leaves, and monthly.
- [ ] Effects: `add_faction_goal` (faction goals need a DLC the user doesn't own).

### 3. Characters
- [x] A character system: the engine's `CharacterSystem` (Archon `Docs/Engine/character-system.md`) with HOI4's
      roles on it (`Assets/Game/Scripts/Characters/Hoi4Characters.cs`, data from `Tools/hoi4_characters.py`): the
      country leader (their traits are modifiers), advisors hired as their idea, generals' roles; retired, dead and
      moved characters leave the commander lists.
- [x] Character scopes and triggers: `has_character`, `is_character`, `has_country_leader`, `is_country_leader`,
      `has_trait`, `has_country_leader_with_trait`, `has_country_leader_ideology`, `is_hired_as_advisor`,
      character flags.
- [x] Effects: `add_country_leader_trait`, `retire_character`, `promote_character`, `kill_country_leader`,
      `create_country_leader`, `add_country_leader_role`, `add_advisor_role`, `activate_advisor`, `add_trait`,
      `swap_country_leader_traits`, `set_nationality`, with HOI4's effect texts.
- [x] `promote_leader` (a general to field marshal: the commander picker's promotion), `is_field_marshal` seeing
      promotions.
- [x] `random_character`, `any_character`, `all_character`, `every_character`: the country's characters.
- [ ] Scientists (`random_scientist`, `has_scientist_level`).
- [ ] The political screen: hiring and firing advisors (cost, `allowed`, `visible`, `available`), the leader's
      portrait and traits from the character.

### 4. Military content
- [x] `division_template` (a template from script), `has_template`, `create_unit` (ready divisions, equipment and
      experience shares), `delete_unit_template_and_units`, `create_equipment_variant` (tank designs:
      `Hoi4TankDesigns.CreateNamed`; planes and ships wait for the air and navy). Not yet: a template's lock,
      division cap, names group.
- [x] Doctrines (`Hoi4Doctrines`, data from `Tools/hoi4_doctrines.py`): grand doctrines and subdoctrines bought with
      experience (cost factors, `add_doctrine_cost_reduction`), mastery from battles and exercises with rewards and
      milestones, what they give as modifiers and unit bonuses, the AI's purchases; `set_grand_doctrine`,
      `set_sub_doctrine`, `add_mastery`, `add_daily_mastery`, `add_mastery_bonus` and the doctrine triggers.
- [ ] The doctrine screen (prototype first); tactics and equipment bonuses from doctrines (no tactics in combat yet).
- [x] Experience earned in play (`Hoi4Experience`): army experience from exercises and combat, the daily
      `experience_gain_*` modifiers (army chiefs and other advisors, ideas, traits) and their factors, measured
      against real games (`Tools/reference/hoi4_experience.py`); top bar boxes with HOI4's tooltips. Navy and air
      only from modifiers until there is a navy and an air force.
- [ ] `add_equipment_production`.
- [x] `is_special_project_completed`: false (no special projects yet), its tooltip naming the project.
- [ ] Special projects themselves (`add_breakthrough_progress`, 12 focuses).

### 5. Checking it plays
- [ ] The historical path: the AI's Germany takes its focuses for three game years with no `script` / `missing`
      notes for GER.
- [x] The audit over the events and decisions Germany uses (`Tools/content_audit.py`).
- [ ] Events and decisions that run: progress in the table at the end.

### Events and decisions Germany uses

| Date | Events that run | Decisions that run | Trigger gaps (events / decisions) | Effect gaps (events / decisions) |
|---|---|---|---|---|
| 2026-12-01 (first audit) | 452 / 606 (75%) | 121 / 205 (59%) | 19 / 28 | 141 / 66 |
| 2026-12-01 (trigger gaps, random_list, event targets, arrays, collections) | 489 / 608 (80%) | 141 / 205 (69%) | 0 / 1 | 119 / 64 |
