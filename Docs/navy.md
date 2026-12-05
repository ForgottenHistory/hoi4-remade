# Navy

Objective: HOI4's navy as a working system: ships with Man the Guns designs, fleets and task forces at sea, naval
missions, spotting and naval battles, convoys carrying trade, supply and troops, naval supremacy and invasions,
dockyards building ships, and an AI that uses all of it. Functionality first: every phase is checked through the
bridge and the recordings, and the screens (fleet view, ship designer, naval map mode) come after the mechanics work.

We have the Man the Guns DLC (`common/hoi4_dlc.json5`), so ships are MTG designs (hull + modules), from the
`*_naval_mtg.txt` / `*_naval.txt` OOB files, not the legacy ones. We lack Warships of the Pacific (ignored).

## Sources

- Wiki pages saved in `D:\Stuff\Coding\hoi4etched wiki pages` (`python Tools/reference/wiki_text.py PAGE.html`):
  *Naval warfare* (overview, strike force and escort composition), *Navy* (task forces, fleets, theatres, repair,
  engagement rules, pride of the fleet, modifiers), *Ship* (hulls, ship types, stats, convoys), *Ship designer*
  (hull and module tables), *Naval missions* (exercises, patrol, spotting, strike force, raiding, escort and its
  efficiency, mines, invasion support, shore bombardment), *Naval battle* (layout, screening, cooldowns, targeting,
  hit chance, armour and piercing, damage, criticals, naval strike, carriers), *Naval doctrine*, *Naval technology*,
  *Naval support technology*, *London Naval Treaty*, *Logistics* (naval supply), *Trade* (convoys for trade).
  The wiki is marked outdated in places (its destroyer hull ranges are 500 km under the game files'): the game
  files win, and approximately right is the goal where neither gives a formula.
- Game files: `common/units/equipment/ship_hull_*.txt` (hulls, slots, defaults), `modules/00_ship_modules.txt`,
  `upgrades/`, `common/units/*.txt` (sub-units: destroyer, battleship...), `history/units/*_naval*.txt` (1936 fleets),
  `history/countries/*` (`create_equipment_variant` with `modules`), `common/technologies/naval*.txt`.
- Real games: the reference workspace's recordings have `naval.tsv` and `admirals.tsv` (read its `CLAUDE.md`), for
  checking ship stats, mission behaviour, battle outcomes and convoy losses against HOI4.

## What exists already

- Ports (`Hoi4Ports`): naval base spots, levels, the sea province each opens on, which ports share a body of water.
- Naval transfer of divisions (`Hoi4MovementRules`, `Hoi4Movement`): port to port, open sea, no convoys, no
  interception, no invasions. Stranded divisions sail to the nearest port (`HaltUnitsCommand.RescueStranded`).
- Sea supply (`Hoi4Supply`, `Hoi4SeaRoutes`): ports the capital doesn't reach by rail are supplied by sea, drawn as
  convoy arrows; needs no convoys and can't be cut.
- Navy experience, `num_of_naval_factories`, naval doctrines (bought, their modifiers summed; nothing reads the naval
  ones yet), dockyards counted in production but building nothing.
- No air system yet: naval strike, carrier air wings and naval bombers wait for it.

## Plan

Each phase ends usable by the next and is checked in play. Python prototypes go under `Tools/prototypes/navy/`.

### 1. Ships as data
- [x] **Ship designs** (2026-12-05, `Tools/hoi4_ships.py`, prototype `Tools/prototypes/navy/ship_designs.py`):
      hulls (slots with `inherit`, default modules down the parent chain, base stats, resources, naval dominance),
      modules, ship sub-units. A design's modules are the hull's defaults overridden by the variant's
      (create_equipment_variant inherits unnamed slots from version 0, the default design). Stats: (hull + sum of
      add_stats) x (1 + sum of multiply_stats); add_average_stats adds the mean of the modules giving it (piercing;
      armour's HP). Not documented by HOI4: an approximation, to check against an in-game designer screenshot when
      one is at hand. Ship type: the highest-priority ship sub-unit needing the hull's archetype (battleship and
      battlecruiser: their armour modules) whose type is among the hull's type and the modules' add_equipment_type
      (a heavy battery makes a cruiser a heavy cruiser). Checks: destroyer hulls' HP, reliability and speed match the
      wiki; the computed type matches the OOB's `definition` for 1338 of 1356 ships (the rest: 10 "destroyers" on a
      submarine hull, coastal defence ship and Panzerschiff hulls the OOB calls battleship or light cruiser; the OOB
      wins for 1936 ships).
- [x] **1936 fleets** (2026-12-05): `common/hoi4_navy.json5`, from the naval OOB the history runs with our DLC
      (`set_naval_oob`, `active_oob_names(keys=...)`): 31 countries, 1356 ships. Fleets (name, home base), task
      forces (name, location), ships (name, `ordered_name` through the design's name group, ship type, design,
      experience factor, pride of the fleet). Germany: Hochseeflotte (2 CA, 6 CL, 4 DD), Ostseeflotte (2 BB, 8 DD),
      Marineschule Kiel (2 CL), two U-boat flotillas (14 SS), as in the reference recordings' `naval.tsv`.
      `common/hoi4_ship_designs.json5`: hulls, modules, ship types, 264 designs (stats, modules, ship type), the
      techs' hulls and modules. Not yet: carriers' air wings (no air), ship officers, starting convoys
      (`set_convoys`, phase 6), ships under construction (`add_equipment_production` in the naval OOB, phase 8).
- [x] `Docs/data-formats.md` row.
- Ship hulls in `Hoi4EquipmentCatalog` moved to phase 8 (production is what needs them).

### 2. The navy in the game
- [ ] **`Hoi4Navy`** (`Assets/Game/Scripts/Navy/`): fleets, task forces, ships (design, HP, organisation,
      experience, damaged / repairing), loaded at start from `hoi4_navy.json5`. Ship stats from the design plus
      modifiers (naval doctrines, techs, spirits, admiral) — the same summing as `Hoi4UnitBonuses` for land.
- [x] **Decided (2026-12-05): task forces are engine units in a unit layer of their own.** Archon now has unit
      layers (`GameState.CreateUnitLayer`, engine log `Docs/Log/2026/12/05/1-unit-layers.md`): a separate
      `UnitSystem` with its own IDs, mappings, movement queue and save section, whose events carry `Layer`. The
      navy's layer ("fleets") holds one engine unit per task force; the ships are game data inside it. Land code
      over `GameState.Units` never sees a ship, and every existing unit-event handler (engine and game) now follows
      layer 0 only. Ships path with their own `IMovementCostCalculator` (water) through `PathOptions`.
- [ ] Bridge `navy [@TAG]` (fleets, task forces, ships, stats); recording: weekly task force snapshot
      (`navy.tsv`), ship sunk / damaged notes. Save and load section; civil war split (`SplitCountry`).
- [ ] Script methods: `navy_size_ratio`, `has_navy_size`, `num_of_naval_factories` (exists), `create_ship`,
      `add_equipment_to_stockpile` for ships, `has_built`… whatever the Germany audit lists.

### 3. At sea
- [ ] Movement over sea provinces at the task force's speed (slowest ship), home base, range from the nearest
      friendly naval base (out of range: penalties), fuel use on missions.
- [ ] Repair at naval bases (level, dockyards' share), organisation recovery in port, the base's capacity.
- [ ] Strategic sea regions as mission areas (`map/strategicregions`, already read for weather).

### 4. Missions
- [ ] Patrol, strike force, convoy raiding, convoy escort, naval invasion support, training (navy experience),
      mine laying / sweeping later. Mission over a set of sea regions, the task force moving between them;
      engagement rules (do not engage / engage at low risk...).
- [ ] Spotting: each side's detection in a region (ships' surface and sub detection, numbers, later planes and
      radar) against visibility; a spotted enemy starts a battle with strike forces and patrols nearby.

### 5. Naval battles
- [ ] Prototype first (`Tools/prototypes/navy/naval_battle.py`): positioning, screening efficiency, battle lines
      (screens, capitals, carriers, submarines), weapon cooldowns, target selection, hit chance (speed,
      visibility, positioning, organisation), armour and piercing, damage, critical hits, submarines hiding and
      revealing, retreat and disengagement. Checked against the wiki's formulas and the reference recordings'
      `naval.tsv`.
- [ ] Port to C# (`Hoi4NavalCombat`), hourly like land battles; sunk ships, damage to port, experience;
      recording `naval_battles.tsv`, notes; `Tools/recorder/` report section.

### 6. Convoys
- [ ] Convoy equipment (built at dockyards), the country's pool, how many each use takes: trade (resources
      imported), sea supply (`Hoi4Supply`'s sea routes), naval transfers, later lend-lease.
- [ ] Convoy routes through sea regions; raiding efficiency in a region against escort efficiency; convoys sunk;
      what a missing or sunk convoy costs (resources not arriving, supply cut, a transfer lost at sea).
- [ ] Naval transfers carried by convoys and intercepted by enemy ships in the regions they cross.

### 7. Naval supremacy and invasions
- [ ] Naval supremacy per strategic region (ships' `naval_dominance_factor`, missions, later planes).
- [ ] Naval invasions: planning (days to prepare, divisions per naval base limit, convoys), supremacy needed,
      landing combat with the amphibious penalty (`Hoi4Combat` already reads `amphibious` terrain modifiers),
      the AI's use. Ties into the war AI's offensive layer (`Docs/ai-layers.md`).

### 8. Building ships
- [ ] Naval production lines in `Hoi4Production`: dockyards (15 per line), ship cost, a ship produced is one whole
      ship placed in a fleet at a naval base; convoys produced into the pool.
- [ ] Naval techs unlock hulls and modules; the AI's designs (`common/ai_equipment/*naval*`); refit later.
- [ ] Production AI for dockyards (`Hoi4ProductionAI`).

### 9. Naval AI
- [ ] Per country: which task forces go on which missions where (escort its convoys, raid the enemy's, strike
      forces where the enemy fleet is, support invasions), keep damaged ships home. After HOI4's naval AI defines
      (`NAI.*NAVAL*`).

### Later
- Naval air (naval strike, port strike, carrier air wings) once there is an air system.
- Admirals' traits and skills on battles (`admirals.tsv` to check).
- UI: fleet view, ship designer (`ship_designer_view.gui`), naval map mode, battle view.

## Progress log

| Date | What landed |
|---|---|
| 2026-12-05 | Plan written. |
| 2026-12-05 | Phase 1: ship designs and 1936 fleets in the converter. |
