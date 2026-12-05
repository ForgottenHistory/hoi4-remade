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
files section by section (a section that differs lost or changed something on the way). The longer test: save, play
30 days and note the state, load, play the same 30 days, and compare the recordings.

## Progress

### 1. Framework and windows
- [ ] Engine: named sections with versions, the player's tag in the header, the extension set by the game
- [ ] Engine: an hour-boundary load (paused), `GameLoadedEvent` for the UI
- [ ] Save Game window: the list, the file name (HOI4's default `TAG_YYYY_MM_DD_HH`), Save, Back; Local tab, Cloud greyed
- [ ] Load Game window: the list, Load, Back
- [ ] Rows: the player's flag, name, game date; Delete opens Delete file (the confirmation popup)
- [ ] The escape menu's Load Game and Save Game open them
- [ ] Bridge: `save`, `load`, `savecheck`

### 2. Game state, a section each (S/M/L: size of the save code)
- [ ] Engine coverage check: everything the game keeps in the engine (unit system, resources incl. manpower and
      stockpiles, characters, modifiers, diplomacy pairs, dynamic countries, control-change ticks, player country)
- [ ] Equipment catalog: designs registered in play (first: divisions, stockpiles and lines point at them) (M)
- [ ] Modifiers: ideas and laws with expiry; political power, command power, stability, war support (M)
- [ ] Politics: parties, shares, leaders, names, elections; cosmetic tags and colours (M)
- [ ] Characters: leaders created in play, party leaders; commanders' skills, experience, traits (M)
- [ ] Research: slots, progress, known, bonuses, sharing groups (M)
- [ ] Focus: tree, done, current, progress (S)
- [ ] Doctrines (M)
- [ ] Production: lines (naval lines too), known equipment, obsolete; variants and tank designs made; frozen equipment bonuses (M). Ship designs made in play are already in the navy's section.
- [ ] Construction: queues; building levels and slots added; naval bases; railways and hubs (M)
- [ ] Deployment: orders and lines; army AI plans (M)
- [ ] Divisions: each division's state, templates, priorities, numbering, sub-units (L)
- [ ] Units around them: supply ratio, training, redeployment, retreats, experience, commander battle XP (M)
- [ ] Equipment: stockpile version mixes (S)
- [ ] Armies and army groups, promotions (M)
- [ ] Battle plans and offensives; their AI states (L)
- [ ] Diplomacy: wars, factions, subjects, pacts, war goals, opinion, requests, rules; civil wars; diplomacy AI (L)
- [ ] War: war score points, war starts, pending conferences; world tension; claims; state cores, resources, victory
      points; moved capitals (M)
- [ ] Events: queue, open events, fired once; on_actions queue and startup (S)
- [ ] Decisions: categories, allowed, running, re-enable (M)
- [ ] Script: variables, arrays, event targets, flags, state flags, demilitarised, dynamic modifiers, state dynamic
      modifiers (M)
- [ ] Weather (M)
- [x] AI profiles: the AI settings layer and countries' overrides (`ai_profiles`, Docs/ai-settings.md; a save without it loads with none) (S)
- [x] Game rules: the options chosen (`game_rules`; a save without it loads with every default) (S)
- [x] AI strategy plans: the plans on per country (`strategy_plans`; a save without it checks them again) (S)
- [ ] Rebuild after load: modifiers re-pushed, caches dropped, map and screens refreshed
