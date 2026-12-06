# Save and load

Objective: save a game from the escape menu and load it later, in the same session or a new one, and have it carry on
as if it had never stopped. HOI4's own windows: the Save Game and Load Game windows of `interface/ingamemenu.gui`
(`ingamemenu_save`, `ingamemenu_load`, `savegame_item`), Delete through the confirmation popup.

## Design

- **Engine (Archon):** `SaveManager` already saves its own systems (time, provinces, countries, units with their
  movement, characters, modifiers, resources, the GameSystems such as diplomacy) with atomic writes and a header
  read without the payload. The game adds to it through **named sections**: `SaveManager.RegisterSection(name,
  version, save, load)`, each a `BinaryWriter` / `BinaryReader` of its own, so a section that changes or is missing
  doesn't break the others. The header gets the player's country tag (the list's flag) and the game sets the file
  extension (`.hoi4`).
- **Game:** `Hoi4Save` registers one section a system. A system's `Save` writes only its authoritative state; its
  `Load` **replaces** everything it holds (clear, then read), and its derived caches are dropped and rebuilt after
  every section has loaded. Load happens in place, paused, at an hour boundary (not inside a tick). A save older than a
  section skips its load: `Hoi4Saves.Register`'s `missing` callback lets the system reset instead of keeping the last game's state.
- **Ids:** country, province, unit, character and HOI4 state ids are stable across a save. Indices into lists loaded
  from data (technologies, focuses, decisions, events, ideas, equipment archetypes) are written as their **string
  ids**, so a save survives a converter run that reorders them.
- **Counters:** every next-id counter is saved. Systems that count their own days (`Hoi4War.day`,
  `Hoi4Weather.dayCount`, `Hoi4AiWars.day`, the weekly report days) are saved too, or moved to the tick.
- **Not saved:** presentation (map meshes, plan drawings, arrows, sky), UI drafts, the AI's caches and per-day
  budgets, weekly report counters. **Saved:** the AI's memory (battle plan AI states, army AI plans, diplomacy AI
  strategies), so it doesn't re-plan from scratch after a load.
- **Not allowed:** saving while a peace conference is open (Save is greyed out, as the picks live in its window).

## Checking it

Bridge commands `save NAME` and `load NAME`, and `savecheck`: save, load at once, save again, and compare the two
files section by section (a section that differs lost or changed something on the way). It can't see state that is
never saved (it is the same on both sides), so the longer test: `save X`, play 30 days, `save P`; `load X`, play the
same 30 days, `save Q`; `savecompare P Q`. Run `load X` twice first and compare those two (a loaded game must play
out the same both times), so a difference is the save's and not the simulation's. To find what differs, shrink the
window (`advance 1 hours`) and decode the first differing section at the byte `savecompare` names.

Every keyed collection is written in key order (`Hoi4SaveIO`): a Dictionary's or HashSet's own order depends on its
insert and remove history, and the same state must write the same bytes before and after a load.

The clock is held (`TimeManager.AddHold`, `Hoi4Simulation.Loading`) until the content has loaded: loading the
decisions writes the start's variables, missions and effects, so time started early (a key, the bridge) used to
apply them on a later day, and a save made before then lacked them.

**State (2026-12-06):** 62 sections. `savecheck` is clean. In peace, 30 days played on and the same 30 days after a
load are byte for byte the same. In war they are not, and the difference is the war AI's: it walks hash sets and
dictionaries (a plan's `Section`, `Units`, `Slot`...) in their own iteration order, which in a running game follows the
history of removals and reused slots, while a loaded game's collections hold the same contents in another order.
Sorting the save doesn't help (the running game still walks its own order); every walk whose order decides something
has to be in a canonical order. That is the determinism item in Docs/to-look-at.md, and the last step here.

## Progress

### 1. Framework and windows
- [x] Engine: named sections with versions, the player's tag in the header, the extension set by the game
- [x] Engine: an hour-boundary load (paused), `GameLoadedEvent` for the UI
- [x] Save Game window: the list, the file name (HOI4's default `TAG_YYYY_MM_DD_HH`), Save, Back; Local tab, Cloud greyed
- [x] Load Game window: the list, Load, Back
- [x] Rows: the player's flag, name, game date; Delete opens Delete file (the confirmation popup)
- [x] The escape menu's Load Game and Save Game open them
- [x] Bridge: `save`, `load`, `savecheck`

### 2. Game state, a section each (S/M/L: size of the save code)
- [x] Engine coverage check (fixed: the engine's diplomacy was never saved, the movement queue's blocked units
      weren't, and countries, units and diplomacy were written in hash order): everything the game keeps in the engine (unit system, resources incl. manpower and
      stockpiles, characters, modifiers, diplomacy pairs, dynamic countries, control-change ticks, player country)
- [x] Equipment catalog: designs registered in play (first: divisions, stockpiles and lines point at them) (M)
- [x] Modifiers: ideas and laws with expiry; political power, command power, stability, war support (M)
- [x] Politics: parties, shares, leaders, names, elections; cosmetic tags and colours (M)
- [x] Characters: leaders created in play, party leaders; commanders' skills, experience, traits (M)
- [x] Research: slots, progress, known, bonuses, sharing groups (M)
- [x] Focus: tree, done, current, progress (S)
- [x] Doctrines (M)
- [x] Production: lines (naval lines too), known equipment, obsolete; variants and tank designs made; frozen equipment bonuses (M). Ship designs made in play are already in the navy's section.
- [x] Construction: queues; building levels and slots added; naval bases; railways and hubs (M)
- [x] Deployment: orders and lines; army AI plans (M)
- [x] Divisions: each division's state, templates, priorities, numbering, sub-units (L)
- [x] Units around them: supply ratio, training, redeployment, retreats, experience, commander battle XP (M)
- [x] Equipment: stockpile version mixes (S)
- [x] Armies and army groups, promotions (M)
- [x] Battle plans and offensives; their AI states (L)
- [ ] A loaded war plays out as the running one: the war AI's walks over hash collections in a canonical order (see State above)
- [x] Diplomacy: wars, factions, subjects, pacts, war goals, opinion, requests, rules; civil wars; diplomacy AI (L)
- [x] War: war score points, war starts, pending conferences; world tension; claims; state cores, resources, victory
      points; moved capitals (M)
- [x] Events: queue, open events, fired once; on_actions queue and startup (S)
- [x] Decisions: categories, allowed, running, re-enable (M)
- [x] Script: variables, arrays, event targets, flags, state flags, demilitarised, dynamic modifiers, state dynamic
      modifiers (M)
- [x] Weather (M)
- [x] AI profiles: the AI settings layer and countries' overrides (`ai_profiles`, Docs/ai-settings.md; a save without it loads with none) (S)
- [x] Game rules: the options chosen (`game_rules`; a save without it loads with every default) (S)
- [x] AI strategy plans: the plans on per country (`strategy_plans`; a save without it checks them again) (S)
- [x] Rebuild after load: modifiers re-pushed, caches dropped, map and screens refreshed
