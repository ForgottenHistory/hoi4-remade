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
- [x] **`Hoi4Navy`** (2026-12-05, `Assets/Game/Scripts/Navy/`): fleets (country, name, home base), task forces
      (an engine unit of the "fleets" layer each, its unit count = its ships), ships (design, ship type, HP,
      organisation, experience, pride of the fleet), loaded at start from `hoi4_navy.json5`: 1356 ships in 151 task
      forces, 63 fleets. `Hoi4ShipDesigns` loads the designs and ship types. HP = the design's max_strength,
      organisation = the ship type's max_organisation, experience = start_experience_factor.
      Not yet: modifiers on ship stats (doctrines, techs, spirits, admirals), the summing `Hoi4UnitBonuses` does for land.
- [x] **Decided (2026-12-05): task forces are engine units in a unit layer of their own.** Archon now has unit
      layers (`GameState.CreateUnitLayer`, engine log `Docs/Log/2026/12/05/1-unit-layers.md`): a separate
      `UnitSystem` with its own IDs, mappings, movement queue and save section, whose events carry `Layer`. The
      navy's layer ("fleets") holds one engine unit per task force; the ships are game data inside it. Land code
      over `GameState.Units` never sees a ship, and every existing unit-event handler (engine and game) now follows
      layer 0 only. Ships path with their own `IMovementCostCalculator` (water) through `PathOptions`.
- [x] Bridge `navy [@TAG] [ships]` (fleets, task forces with ships by type, HP, organisation; each ship's design
      stats). Recording `navy.tsv` (snapshot weekly, a row when a task force's country, province, mission or ships
      change, "gone"). Save section "navy" (the engine saves the fleets layer as `UnitSystem:fleets`; checked: save,
      load, same fleets). Civil wars (checked: ENG at 0.4 gives 96 of 239 ships): `Hoi4Navy.SplitCountry` moves whole
      task forces, largest first; the winner takes the loser's ships; a revolter taking over its original loses the
      original's (`RemoveCountry`).
- [x] Script methods: `transfer_navy`, `transfer_units_fraction`'s `navy_ratio`. Germany's content also calls
      `create_ship` (the merchant raider decision, a design made by `create_equipment_variant`): it needs a design's
      stats worked out in C# from hulls and modules, so it is in phase 8. Ship count triggers (`navy_size_ratio`,
      `has_navy_size`) when content needs them.

### 3. At sea
- [x] **Movement** (2026-12-05, `Hoi4Navy.Sea.cs`, `Hoi4SeaRules.cs`, `MoveTaskForceCommand`): the fleets layer's
      queue steps hourly; a task force paths over water provinces and friendly naval bases (own, allies', military
      access; in and out of a base only through its sea province), shortest by distance. A leg takes the distance at
      the slowest ship's naval_speed x 2 km/h (NAVAL_SPEED_MODIFIER 0.1 against the land 0.05, divisions' speed being
      our km/h: a 26 kn cruiser makes 52 km/h; Wilhelmshaven to Scapa Flow, 7 legs, 34 h). Not measured: HOI4's
      recordings log a task force's place only with other changes. Range: the shortest-ranged ship's naval_range x
      NAVAL_RANGE_TO_INGAME_DISTANCE 0.12 map px, against the way by sea from the destination to the nearest
      friendly base; an order beyond it is refused (Germany's cruisers: 239 px, Scapa Flow 208 px in, Malta 1226 px
      out). The canals (Suez, Kiel, Panama) came in with phase 9 (map/adjacencies.csv "canal" links). Not yet: who
      may pass a canal (its controller's say), fuel (no fuel system), out-of-range penalties on missions (phase 4).
- [x] **Organisation** hourly: moving costs ORG_COST_WHILE_MOVING 0.3 a ship an hour down to 10%; a manual order
      cuts it to 66% (MAX_ORG_ON_MANUAL_MOVE); still, a ship regains SHIP_MORALE_TO_ORG_REGAIN_BASE 0.2 an hour.
- [x] **Repair** daily: in a friendly base, not moving, NAVALBASE_REPAIR_MULT 0.05 x level of the most HP a day
      (our reading of "repairs X strength"), as many ships at once as the base's level, each taking one of the
      country's repair dockyards (25%, rounded up: Germany 3); most damaged first. A task force at sea below 90% HP
      (REPAIR_AND_RETURN_PRIO_HIGH, the 1936 fleets' "high") sails to its home base, else the nearest friendly
      one. Checked: Hochseeflotte at 50% off Scapa Flow sailed home and was whole a week later. Not yet: repair
      dockyards taken from production (phase 8), supply's effect, per task force repair priority and splitting off
      damaged ships (phase 4), modifiers.
- [x] Strategic regions' names (`STRATEGICREGION_*` in `hoi4_texts.json5`), shown by the bridge. Regions as mission
      areas come with missions (phase 4).
- [x] Bridge: `navy` shows sea region, speed, range, distance to base, where it sails, ships repairing;
      `navymove [@TAG] TASKFORCE PROVINCE|stop`, `navydamage [@TAG] TASKFORCE SHARE` (test aid until battles).
      `navy.tsv` has a `dest` column; notes `naval`/`move`, `auto_move`; perf column `navy` (about 1 ms a game day).

### 4. Missions
- [x] **Missions** (2026-12-05, `Hoi4Navy.Missions.cs`, `NavalMissionCommand`, `SetFleetRegionsCommand`): a task
      force's mission, engagement rule (AGGRESSION_SETTINGS_VALUES: never, low 0.6, medium 1.25, high 2, always),
      repair priority (low 45%, medium 65%, high 90%) and exercise cap; a fleet's strategic sea regions. Hold stays;
      reserve fleet waits at home; patrol, convoy raiding and escort take one region each (the fleet's regions in
      range, dealt out in id order) and keep to its middle water province; strike force waits in port; training
      exercises off its home base: 0.3 x 0.7 experience points a ship a day up to Regular (30%) or the most,
      organisation held at 20%, accidents (0.02 x 0.04 a ship an hour), the country's navy experience by HOI4's
      formula (Germany training its Hochseeflotte: about 0.13 a day). Other missions' ships gain MISSION_EXP_RATIOS of
      that. Moving outside the mission's regions costs ORG_COST_WHILE_MOVING by mission; a manual move puts a task
      force on hold. Not yet: mines, invasion support (phase 7), convoy effects of raiding and escort (phase 6),
      roaming inside a region, the country experience of missions other than training, the AI giving missions (phase 9).
- [x] **Spotting** (`Hoi4Navy.Spotting.cs`), hourly at war: patrols, raiders and escorts spot one enemy task force
      each in their region; progress from the country's base spotting (1% + 10% x T(0.1 x detection at sea there))
      by the spotter's best detection x 0.1 x the target's best visibility x 0.1 an hour, plus catching up 0.2 a
      knot, less for a target that runs (x 0.8, 0.5 a knot); submarines only after an hourly roll (the wiki's
      5% formula). The scaling of the stats into percent is ours. At 100%, the spotter (by its engagement rule) and
      the country's strike forces covering the region sail on the target and follow it while it stays spotted;
      reaching it is contact. Engagement compares each side's strength against the other with HOI4's AGGRESSION_*
      weights (guns and torpedoes by the enemy's share of capital ships, armour against piercing, depth charges
      against submarines). Checked in a GER-ENG war: the Humber Force spots the training Hochseeflotte in 17 h but
      won't take it on (50 against 145); a U-boat flotilla spots the Humber Force and the Ostseeflotte, a strike
      force, sails out and meets it 12 h later; the same events at the same hours in two runs, and after a save and
      load. Not yet: radar, planes, decryption, battles (phase 5).
- [x] Bridge `navymission`, `navyregions`; `navy` shows mission rules, station, spotting and target. Notes `naval`:
      mission, regions, spotting, spotted, contact, lost, accident. Save section "navy" version 2 (mission fields,
      fleet regions, spotting). About 3 ms a game day at war.

### 5. Naval battles
- [x] Prototype (`Tools/prototypes/navy/naval_battle.py`, 2026-12-05): positioning, screening efficiency, battle
      lines, weapon cooldowns, target selection, hit chance (profiles, organisation, screening), armour and
      piercing, damage to HP and organisation, critical hits, submarines hiding and revealing, retreat and escape.
      Every rule and its source is in its docstring. Checked against the wiki's worked examples (hit profile 41.7 and
      87.9% for a 1936 light cruiser, the 30/0, 30/15, 30/30, 30/45 damage sequence, -2.5% to +47.5% randomness);
      the reference recordings have no naval battles (land combats only; naval.tsv's ship counts drop with the AI's
      reorganising), so nothing against a real game. Two readings were settled by the match-ups: the base hit chance
      is the defines' 10% (the wiki's example leaves it out; at 100% fleets die in a day) and escape speeds are daily
      (per hour, battles end in a day with little harm). Read so, a 1936 battle lasts 3 to 10 days: the Home Fleet
      sinks 3 of the Hochseeflotte's 12 and loses none; 8 British destroyers caught by the Ostseeflotte lose most.
- [x] Port to C# (`Hoi4Navy.Battles.cs`), hourly. A battle starts when a task force sailing on a spotted enemy
      reaches it; task forces at war with one side in the province join. Sunk ships are gone (an empty task force
      too); a task force that got away can't be caught for a day and sails home. Ships gain experience (0.4 points
      an hour, carriers 0.8); the country navy experience (FIELD_EXPERIENCE_SCALE 0.075 a ship-day, ours: per
      ship-hour gave 106 in a fortnight). Manual moves are refused in battle (set the engagement to never to
      retreat). Saved (section "navy" version 3: battles, ships' state in them, escapes). Recording
      `naval_battles.tsv` (every battle every hour, a row a side), notes `naval` battle, join, sunk, retreat,
      escaped, battle_end; `report.py` has a Naval battles section; bridge `navybattles`, and `navy` shows a task
      force's battle. Checked in Play: the same results in two runs advanced in different chunks and after a save and
      load in mid-battle; about 5 ms a game day with 50 ships fighting.
      Not yet: planes and carriers' air wings, admirals, doctrines, weather and night, damaged parts, manpower, war
      score for ships sunk, a positioning penalty for ships joining late.
- [x] Found on the way (engine): unit movement stepped from the per-frame event queue, so results depended on how
      many hours a frame ran; country ids changed every session (parallel loading). Both fixed in the engine
      (Log/2026/12/05/2-determinism-tick-order-and-load-order.md), and the land arrival handlers (`Hoi4Combat`,
      `Hoi4Occupation`) moved from the queued movement events to the queue's synchronous `Started` / `Arrived`.

### 6. Convoys
- [x] Prototype (`Tools/prototypes/navy/convoy_raid.py`, convoys added to `naval_battle.py`, 2026-12-05): convoys in
      battle (the carrier group, hit profile 85, 0.5 screens and 0.25 capitals each for full screening, submarines'
      target weight 600, running from the first hour), finding convoys (4.12% an hour x raiding efficiency, then a
      cooldown), catching 15% of a route's convoys, escorts by efficiency (at once, or late), damaged convoys sinking
      after the battle. Its 8 U-boats sink about a convoy a raid unescorted and none against 8 escorting destroyers
      (they retreat); surface raiders sink five. Nothing to check against a real game: the reference recordings have
      no convoy numbers (war_stats' convoy_attack is war score).
- [x] Port to C# (`Hoi4Navy.Convoys.cs`, the battle rules in `Hoi4Navy.Battles.cs`). The pool starts from
      `set_convoys` (the converter writes it into `hoi4_navy.json5`, and the convoy from `convoys.txt` as the design
      and ship type `convoy`); `add_equipment_to_stockpile` of convoys adds to it; civil wars split it. Daily the pool
      goes to divisions at sea first (weight rounded up each, the wiki), then to the sea supply routes
      (`Hoi4Railways`' ports supplied by sea): SUPPLY_CONVOY_FACTOR 0.25 a supply carried yesterday x (1 + 0.5 a sea
      region past the first; ours). A route short of convoys passes that share of its supply (`Hoi4Supply`'s
      throughput, x the convoy efficiency, which losses lower and 7 quiet days regain). A division can't go to sea
      without free convoys (`Hoi4Combat`'s arrival gate). Raids: hourly, a raiding task force at sea in a region the
      enemy's convoys cross; the caught convoys fight as a task force of their own in a naval battle; escorts of the
      convoys' side covering the region join at once or (1 - efficiency) x 100 hours late; a division at sea loses
      the share of its convoys sunk, all of them: it is gone. Saved (section "navy" version 4). Recording
      `convoys.tsv` (each country's convoys, at sea, routes, need, assigned, efficiency, lost), notes `convoy`
      (embark, land, no_convoys, raid, raid_end, escort, escort_joins, transfer_hit, lost_at_sea); bridge `convoys`.
      Checked in Play (Britain at war with Italy, 8 British submarines raiding): Italy's 1936 sea routes (Ethiopia
      through Suez: 4.5 supply, 6 convoys); unescorted, the submarines sank 36 Italian convoys in four months and hit
      four division transfers; with 9 Italian destroyers escorting at 100% they retreated every time and nothing was
      sunk; with no convoys the routes pass nothing and a division waits in port; a save and load in mid-raid gave
      the same convoys and ships. About 3 ms a game day for the navy at war.
      Not yet: trade and lend-lease (there is no trade yet), convoys built (phase 8), naval invasions (phase 7),
      annexation's 15% of convoys, war support and war score for convoys sunk, planes, naval supremacy lowering
      what a route needs (CONVOY_CONTROLLED_ROUTE_COST_REDUCTION_FACTOR).

### 7. Naval supremacy and invasions
- [x] Prototype (`Tools/prototypes/navy/supremacy.py`, 2026-12-05): naval dominance, HOI4's supremacy since the naval
      rework, from the defines and HOI4's own texts (NAVAL_DOMINANCE_*, NAVAL_MISSION_*_DOMINANCE_DESC; the wiki has
      no page): each ship's value (hull factor x speed, range, heavy attack and carrier size over their neutrals), a
      region's target from patrols (flat), strike forces (x 1 + 0.0006 x value), escorts (half, guaranteed) and enemy
      raiders (half, taken off), naval bases (+1% a level), the daily approach (+2% of target, -4%), control at 60% and
      100. 1936 navies: Britain 26.7k, the US 22.7k, Japan 20.3k, France 8.8k, Italy 8.6k, Germany 4.4k.
- [x] Naval dominance in C# (`Hoi4Navy.Dominance.cs`): per country and region, daily; control with the allies at war
      against the enemies; an enemy-controlled region blocks sea supply routes (`route_blocked`), naval transfers
      (`sea_blocked`) and invasions; a controlled region gives +5 points of spotting and +10% organisation recovery.
      Script triggers `has_naval_control`, `has_enemy_naval_control`. Saved (section "navy" version 5). Recording
      `dominance.tsv` (weekly), notes `naval` / `control`; bridge `dominance`.
- [x] Naval invasions (`Hoi4Navy.Invasions.cs`, `PlanInvasionCommand`, `LaunchInvasionCommand`): plans of up to 4 +
      `naval_invasion_division_cap` divisions (6 with mtg_transport), 1 + `naval_invasion_plan_cap` plans, 60 +
      `naval_invasion_prep_days` days of preparation in the departure port (x prep speed); launched at war, with
      convoys and no enemy-controlled region on the way; the divisions sail as transfers (raided as convoys, and
      caught by the enemy's patrols and strike forces at 8% an hour), escorted by task forces on the new mission
      `naval_invasion_support` (also dominance 1, and it sails to the landing); the step ashore takes 48 hours (24 /
      (0.5 x (1 + amphibious_invasion))), a battle from the sea with the -50% amphibious penalty plus the division's
      amphibious attack, attack x 0.2 to 1 and defence x 1.5 to 1 as the landing goes on. Beaten back, the division
      sails to the nearest friendly port. Notes `invasion` (plan, ready, launch, landed, returned, end, cancel);
      bridge `invasion` (`ready ID` prepares at once: test aid). The AI's armies and plans leave invasion divisions
      alone.
      Checked in Play: Britain's Mediterranean Fleet patrolling the Western Mediterranean took control in days and
      cut Italy's two sea routes through it; divisions bound for Ethiopia waited in port; Italy took undefended Malta
      (prepared 50 days, landed in 48 hours) and landed in England; a landing on an Albanian division in the hills was
      a 24-day battle the attacker lost (the AI broke it off), and the division sailed home; plans and dominance came
      back the same after a save and load. The navy's cost is unchanged (about 3 ms a game day).
- [ ] The AI's invasions (and its use of dominance: patrols to win a region, strike forces where it contests one):
      with the naval AI (phase 9) and the war AI's offensive layer (`Docs/ai-layers.md`).
      Not yet: planes, radars, mines, naval headquarters, shore bombardment, floating harbours, the planning bonus
      for invasions, the escorts' positioning from dominance, `naval_invasion_penalty` and the invasion defence
      modifiers.

### 8. Building ships
- [x] Prototype (`Tools/prototypes/navy/naval_production.py`, 2026-12-05): dockyards, the 1936 lines (the naval OOBs'
      add_equipment_production) and the AI's designs. Against a real game's daily country blocks (meme_ger): naval
      lines have no efficiency (100% in every slot on day one, the military lines lower), a dockyard gives
      POWERED_FACTORY_SPEED_NAV 2.5 x (1 + industrial_capacity_dockyard) (Germany 2.875 on day one, 2.935 after a
      modifier changed: the real 2.935), and Germany's 13 lines' progress after day one match to the IC. The AI
      designer (common/ai_equipment's naval groups) against 430 designs the real AI made in recorded 1936 games,
      with each country's research of that day: 55% the same module categories, 36% module for module; filling
      the slots a target leaves out from allowed_modules matched less (91 against 155), and a named module means
      exactly it (141 as "it or newer").
- [x] Designs in C# (`Hoi4ShipDesigns.Make.cs`): a hull and modules to stats and ship type with the rules of
      `Tools/hoi4_ships.py`; what a country may use from its technologies (special projects' modules not);
      `CreateShipDesignCommand`; scripts' `create_equipment_variant` of a ship hull (no research needed); designs
      made in play saved with the navy (section version 6).
- [x] Naval production (`Hoi4Production.Naval.cs`): dockyards counted like military factories; lines top-down, at
      most 10 dockyards (convoys 15, battleships, battlecruisers and carriers 5); a ship takes its manpower when done
      (the line waits while the pool can't crew it) and comes into service in the task force "Reserve" at the
      deployment base, the controlled naval base of the highest level (`Hoi4Navy.Building.cs`), named from its name
      group (`%d` / `%s` templates, the ordered names nobody has); convoys go to the pool. The 1936 lines start where
      the OOBs leave them; scripts add lines (`add_equipment_production`, with a name for the ship: Bismarck,
      Tirpitz) and ships (`create_ship`). Commands `AddNavalLineCommand`, `SetNavalLineCommand`; bridge `naval`,
      `shipdesign`; notes `navy` / `design`, `commissioned`, `production` / `ship_waits`, the weekly production note's
      naval part.
- [x] The AI (`Hoi4ShipDesigns.AI.cs`, `Hoi4ProductionAI.Naval.cs`): per role, the best design of its groups it can
      build (in the first week, when research unlocks a hull or module, every 30 days; countries with dockyards); its
      dockyards to convoys while short, then the role furthest under its share (screens 4, submarines 3, light
      cruisers 2, battleships and carriers 1 from 20 dockyards: ours); its lines follow their role's new designs.
      Checked in Play: the 1936 lines finish ships (Germany's U-27 on 7 February, as the prototype said), 29 ships in
      four months, Germany's Plan Z focus lays down Bismarck and Tirpitz, designs and roles come back after a load;
      production 0.4 ms a day, the designs 0.8 (12 in the first week).
      Not yet: refits, MIO bonuses (about 2% of Germany's dockyard output), resources, the line's deployment choice,
      saving naval lines (production isn't saved yet: Docs/save-load.md), a designer screen (UI).

### 9. Naval AI
- [x] Prototype (`Tools/prototypes/navy/naval_ai.py`, 2026-12-05) against HOI4's own AI in a recorded vanilla game
      (the reference workspace's naval.tsv: every task force's ships, mission and regions as they changed). The
      real AI: peace, training then hold, new ships in a reserve fleet; war, submarines raid (99% of the raiders),
      destroyers and light cruisers patrol (do not engage, about three regions), the heavy ships with many screens
      make a strike force (median 45 ships, engage always), destroyers escort, about eleven ships support
      invasions (high); regions belong to a fleet, one fleet a sea area with missions mixed in it; task forces
      regrouped by kind (submarines and screens in twelves). Our region scores (NAI's NAVAL_MISSION_* defines and
      weights of ours) cover, of the real choices: the UK against Germany and Italy patrol 64%, strike 44%; Italy
      against Ethiopia 100% and 100%; Japan against China 70% and 100%, raid and escort 100%. The UK's raids and
      escorts follow trade (not modelled): 14% and 11%.
- [x] Organising (`Hoi4Navy.Organise.cs`): split, merge, a task force into another or a new fleet
      (`SplitTaskForceCommand`, `MergeTaskForcesCommand`, `AssignTaskForceCommand`; notes naval / split, merge, assign).
- [x] The AI (`Hoi4NavalAI.cs`, each AI country weekly; perf column `ai_navy`): regrouping by port; at peace
      green task forces train (up to half the ships), the rest hold; at war the "Battle Fleet" over the fight area
      (strike force and patrols), the "Raider Fleet" where enemy convoys sail, the "Escort Fleet" over its own routes
      an enemy can reach, invasion support for its invasions' landings. The strike force engages always while the
      enemies' ships in reach are no stronger, high up to ENEMY_NAVY_STRENGTH_DONT_BOTHER 2.5 times; beyond, the
      heavy ships hold in port (Germany against Britain in 1936 first lost 34 ships in two months; with the rule, 4
      in three). Repairing and fighting task forces keep their orders. Bridge `navalai`. Notes naval_ai / regroup,
      missions.
      With it the canals came in (Suez, Kiel, Panama: map/adjacencies.csv "canal" links): without Suez, Italy's
      fleet sailed round Africa for the Red Sea. Distances are measured from where the country's main ships are
      (DISTANCE_BASE 3500 km halves a score), reach from the nearest friendly base.
      Checked in Play (UK and Germany at war from 1936, Italy against Ethiopia, Japan against China with an
      invasion): areas, fleets and missions as the prototype's; 28 reassignments and 29 mission orders for the UK
      and Germany in nine weeks (no churn); 1.6 ms a day (median 0.8; 24 ms on the first day: geography and the
      first sea searches).
      Not yet: the AI's own invasions (below, with the war AI), a pre-war home patrol
      (NAVAL_COAST_DEFENSE_TENSION_THRESHOLD), trade convoys to raid and escort, fuel, refits, who may pass a canal.

### Later
- Naval air (naval strike, port strike, carrier air wings) once there is an air system.
- Admirals' traits and skills on battles (`admirals.tsv` to check).
- UI: fleet view, ship designer (`ship_designer_view.gui`), naval map mode, battle view.

## Progress log

| Date | What landed |
|---|---|
| 2026-12-05 | Plan written. |
| 2026-12-05 | Phase 1: ship designs and 1936 fleets in the converter. |
| 2026-12-05 | Archon unit layers; phase 2: `Hoi4Navy` (fleets layer, 1936 fleets), bridge, recording, save, civil wars, transfer_navy. |
| 2026-12-05 | Phase 3: moving at sea, range, organisation, repair in port, return for repair, region names. |
| 2026-12-05 | Phase 4: missions (hold, patrol, strike force, raiding, escort, training, reserve), engagement rules, spotting, interception. |
| 2026-12-05 | Phase 5: naval battles (prototype, then C#); engine determinism fixes (movement order, country ids). |
| 2026-12-05 | Phase 6: convoys (pool, sea supply routes, transfers, raids, escorts; prototype, then C#). |
| 2026-12-05 | Phase 7: naval dominance and naval invasions (prototype, then C#); the AI's invasions wait for phase 9. |
| 2026-12-05 | Phase 8: building ships (designs, naval production, the AI's designs and dockyards; prototype, then C#). |
| 2026-12-05 | Phase 9: the naval AI (regrouping, peace and war missions, fleets by area, invasion support; prototype, then C#) and the canals. |
