# Things to look at eventually

Loose ends found while working on something else: worth a look, not urgent. Add a line when you find one, with where
it showed and what is known; remove it when it's dealt with (say so in the commit).

## Determinism

- **Division strength differs between two runs with the same commands.** Two Italian divisions in Ethiopia read
  72% against 71% strength by hour 65 of two runs from the 1936 start (GER at war with POL, nothing else ordered).
  It isn't frame chunking (it shows inside the first chunk of both runs) and it isn't manpower (both runs reinforce
  the same men to the man). So it's equipment-driven strength: `Hoi4Divisions.FullStrength` = max strength x
  min(equipment, manpower level). `Hoi4Equipment`'s delivery is sorted, so look upstream (production output,
  stockpile) or at whatever else touches `Have`. Found 2026-12-05 (Docs/navy.md, phase 5). The save tests of
  2026-12-06 put the engine's hash-map lists (units, moving units, arrivals, enemies) in id order, which may have been
  the cause: run the two-runs test again before digging.
- **Modifier sources keyed by data index** (save tests, 2026-12-06): the engine's ModifierSystem saves technology
  (tech index), idea and decision sources by their index in the data. A converter run that reorders the data
  between a save and its load attaches them to the wrong source. `Hoi4Modifiers`' after-load check repairs ideas
  and leader traits; technologies aren't checked.
- **Saves from before 2026-12-05 store session-dependent country ids** (parallel loading, fixed then). An old save
  loaded today may give provinces and units to the wrong countries. Probably simplest to treat them as incompatible.
- **`savecheck` once found `ModifierSystem` different** (2026-12-06, an observer game run straight from 1936 to
  21 April 1938, first byte 136280): the game as run against its reload. Every `savecheck` after it (same session,
  +1, +30, +90 days) was clean. Seen again the same day in a fresh observer game at 3 October 1936 (first byte
  93736), so it is not rare: compare `_savecheck_a` / `_savecheck_b` at that byte.

## Navy calibration (our readings where the sources are silent)

- **Escape speeds read per day** (BASE_ESCAPE_SPEED and the rest): battles last 3 to 10 days, and a weak force that
  retreats late is picked apart while escaping. Read per hour, battles end in about a day with little harm. Check
  against a real HOI4 battle's length if one gets recorded.
- **Base hit chance 10%** (the defines) where the wiki's worked example leaves it out.
- **Navy experience from battle per ship-day** (FIELD_EXPERIENCE_SCALE 0.075): about 1 a day for 16 ships.
- **Spotting's scaling of detection and visibility into percent an hour** is ours (phase 4).
- **Convoy rules that are ours** (Hoi4Navy.Convoys.cs): a supply route's need grows by 0.5 a sea region past the
  first (CONVOY_ROUTE_SIZE_CONVOY_SCALE, how the size counts is a guess); the detection defines' spotting terms are
  folded into the 4.12% an hour; late escorts come as whole task forces (HOI4 sends a share of the ships); a
  route's crossing time is a day a region (it sets the raider's cooldown); efficiency loss counted against the pool.
  With battles' daily escape speeds a raid lasts 2 to 6 days and the raider is held there meanwhile.
- - **Naval dominance readings that are ours** (Hoi4Navy.Dominance.cs): a ship's speed, range, heavy attack and
  carrier size bonuses added (the designer lists them as "+x%" lines; they may multiply); the control minimum of 100
  (HOI4 shows a "minimum dominance for zone control" per region from somewhere not in the files); raiders' cut at
  half their value; dominance draining at 4% of the larger of yesterday's target and the current value. Strike forces
  multiply big: Italy's I Squadra (4,095) gives x3.46. Patrols count from the day they take the mission, not from
  arriving.
- **Naval production readings that are ours** (Hoi4Production.Naval.cs, Hoi4ProductionAI.Naval.cs): which ships
  CAPITAL_SHIP_MAX_NAV_FACTORIES_PER_LINE 5 covers (we take battleships, battlecruisers and carriers); the AI's
  naval role shares (screens 4, submarines 3, light cruisers 2, battleships and carriers 1 from 20 dockyards; HOI4
  weighs them in ai_strategy); the convoy line while the pool is under its use plus a fifth; a ship's manpower taken
  when it is done. The AI designer matches the real AI's module categories 55% of the time
  (naval_production.py); a spec's priority triggers it can't read (has_war_with) count as false.
- **Naval AI readings that are ours** (Hoi4NavalAI.cs, naval_ai.py): the region weights not in NAI's defines
  (the enemy term 1000 / (1 + regions away), own and enemy naval base levels, half the routes for patrol), the fight
  area of three, a third of the screens escorting, half the ships training at peace, the strike force's ladder by
  strength (always / high / hold in port past 2.5), DISTANCE_BASE read as km from the main ships. The UK's raids
  and escorts match the real AI's 14% and 11% only: HOI4's follow trade, which we don't have.
- **Canals**: Suez, Kiel and Panama are open to everyone (map/adjacencies.csv "canal"); HOI4 lets only the canal
  province's controller and those it allows through.
- - **Perf column `ai_tanks`** now also holds the AI's ship designs (Hoi4Simulation slot 22): rename it to designs
  when the report's columns are next touched.
- - **Invasions**: the AI's tactical break-off (Hoi4EnemyAI) also breaks off landings; HOI4 lets an invasion's battle
  be called off only after 720 hours at 3.5 to 1 (CANCEL_INVASION_COMBAT_*). Patrols and strike forces catch
  invasions at the transfers' 8% an hour (HOI4 spots invasion convoys ten times faster).
- - The reference recorder reads land combats only: a naval battle recorder there would let all of the above be
  checked against the real game.

## Benchmark against HOI4 (2026-12-08: HOI4 `obs_1945` against ours `20261208_142003_CUB`, `Tools/benchmark/compare.py`)

- Our run was made before `manpower_per_military_factory` existed: no AI changed economy or conscription laws, so
  pools sat at zero from 1939 and consumer goods ate every civilian factory (Germany: `civ 93 cg 93 free 0`).
  Rerun the benchmark before reading the rest of these.
- **China gone by August 1938** (HOI4: alive to 1945, 36 states at the end). Japan held 81 states in 1945 against 14.
- **No Barbarossa, the USA never at war, Japan never against the Allies**; Japan fought the Soviet Union from Feb 1939
  instead. France held to 1942 (HOI4: fell June 1940).
- **Land battles a day: 2-10 against HOI4's 15-50**; fronts much quieter.
- Civilian factories flat from 1938 for Germany, Britain and the USA; check again once the laws move.
- **Speed from 1940 (ours 80 ms of simulation a game day in 1937, 270-310 in 1944-45):** the navy grew from 4 to
  60 ms, battle plans (`plans_h`) from 11 to 77 ms (refresh 19, AI 28 of it in 1944), the recorder from 9 to 30,
  combat from 9 to 29. Our world has as many divisions as HOI4's (3,075 against 2,668 in 1944). Navy, by its parts
  (perf.tsv `navy_*`, 1941): spotting 25 ms (each spotter summed every ship in its region: fixed, summed once per
  region), battles 12. The 800 single-ship task forces held at sea are fixed too, but cost little.
- **Armies without a size goal (the slowdown's main cause):** our simulation costs a flat ~70 µs per division per
  game day from 1936 to 1945; it slows because our world grows from 1,100 to 4,400 divisions, HOI4's to 2,700.
  Our recruitment AI trains whatever manpower and equipment allow. HOI4's AI wants a number of divisions
  (`WANTED_UNITS_*` in `00_defines.lua`: fronts 0.35, military factories 0.45 with INDUSTRY_FACTOR 1.6, manpower
  0.3 per 21,000 men, a threat factor, at most 500) and builds factories and stockpiles beyond it. Mid-1944, HOI4
  against ours: Dutch East Indies 19 / 297, Guangxi 3 / 271, Switzerland 30 / 115 (with 31 military factories
  against our 6), Spain 88 / 218, Germany 358 / 610.
- **Daily replans:** Italy replanned every day of 1942 over a "breach" at an impassable province (fixed: the
  breach check skips impassable land as the line's choice does); France every day over front provinces its
  small overseas armies never reach (fixed: only more uncovered than right after the plan counts).
- **Naval battles that don't end:** one lasted 545 hours; in October 1941 Romanian submarines had been "escaping" a
  British convoy and Greek destroyers for 3 days. HOI4's battles end in hours to a few days. Every battle-hour costs
  (~0.07 ms), so these add up; and they keep ships out of the war.

## War AI

- **Defensive stance, not yet:** a reserve behind the line (hoi4-custom-ai's fastest fifth, counterattacking a
  breach at 1.5x or blocking around it); dig-in kept explicitly (fallback lines don't move with the border, and
  holders keep their slot); no stack in a province with one way out; pulling back early from a closing pocket.
- **Measure the defence with several runs per version.** One run each (Ethiopia against Italy, 2026-12-01) is only a
  first read: old AI runs ranged 1936-03-05 to 06-11. A bridge command to restart from the start would help.

- **Strategy plans, our readings:** several plans on at once, a plan picked by weight when several offer a focus,
  a listed focus that can't start yet passed over (HOI4 may wait for it instead). Check against a recorded HOI4 game's
  focus order (Poland, Germany with historical focus on). Plans' `research`, `ideas` and `traits` are read but unused
  (research AI, law and advisor picks). `USA_alternate_plan_2` is on with the defaults beside the historical plan
  (its enable is "no other rule chosen"): check that HOI4 does the same.
- **Plans' first week costs 5-10 ms a day** (allowed asked once a country); after that ~0.55 ms. Spread the first
  asks if it shows.

- **Pocket weights' cost:** after `PocketWants` (2026-12-06) `plans_ai` averaged 10.4 ms a day in the Polish war
  against 7.8 in an earlier run (different wars). Measure on the same war before blaming it.
- **Overstacked fronts run at low supply** (2026-12-06, after `SupplyOverstack` 2): in the Polish war Germany's mean
  supply ratio was 0.60 with ~58 divisions under half (0.82 and ~15 before); attrition 842 rifles against 633, the
  war 12 weeks against 15. If the organisation cap starts to cost battles, try 1.5.
- **Germany at war with Italy by mid-1940** in the same run (`wars @GER`: `[GER SLO vs ITA]`): find out who
  declared and why.

- **Events that happen on their own cost ~0.9 ms a day** (`Hoi4Events.SimulateDay`, 2026-12-06). The costliest
  trees loop over every country (`lar_spain.77`, `wtt_infiltration.1` / `.20`, `ww_BEL_event_war.5`); a trigger
  that doesn't refer to ROOT could be answered once a check for all countries. Their mean_time_to_happen chance
  (1 - e^(-20 / days) a check) is our reading.

## Province graph

- **`AdjacencySystem.GetCompactGraph`'s offsets stop at the largest province id that has a neighbour**, while
  game arrays (`Hoi4Occupation.Snapshot`'s controller) go to the largest province id. A province past the graph
  indexed `off[p + 1]` out of range in `Hoi4ReturnHome` (guarded 2026-12-05). The same unguarded loop is in
  `Hoi4Encirclement`, `Hoi4NavalAI` (twice) and `Hoi4Weather`; they start from capitals, ports, sea tiles and
  fronts, so they likely never meet one. The real fix: size the engine's offsets to every province id.

## Trigger trees (Hoi4Trigger)

- An unset event target (`event_target:WTT_current_china_leader` before China's struggle starts) is a scope C#
  leaves open, so the WTT decisions still run Lua for every country weekly. Lua gets the no-country object there,
  whose triggers are mostly false; answering that needs each C# trigger to check it matches its method for
  country 0 / state -1.
- Variables (`check_variable`, `has_variable`), `army_manpower_in_state`, `is_on_continent`, `has_equipment`,
  `has_opinion` are the triggers `triggers` reports leaving most answers open.
- Focus (`available`, `bypass`, `allow_branch`) and fired events' `trigger` still run their functions only; the
  converter can write their trees the same way (events that happen on their own have `trigger_tree`).
- `Hoi4ScriptGate` (the `_gate` fields) is now mostly covered by the trees; it could go.

## Tools

- **The bridge's `advance N` overshoots** by however many hours its last frame ran (`advance 1` took 26 hours once,
  25 the next). Runs compared after `advance` can differ by an hour for that alone: compare at equal ticks.

## Simulation thread

- The peace conference's window stops the clock a few hours after the conference opens (its event is posted to
  the main thread and arrives after the hours already out). HOI4 behaves much the same, so left as it is; if
  it ever matters, the stop becomes the simulation's own decision in the hour.
- Three writes to simulation state from `Update` outside a command: the top bar's pause and speed keys
  (`TogglePause`, `SetSpeed`), `Hoi4AiWars`' F8 stress-test flag, and `Hoi4BattlePlans.LateUpdate` tracing
  lines onto the simulation's plan objects (`Arcs`, `Chains`). Safe today because those frames have the game
  state (a key press waits for the hour; the tracing is guarded), not by construction.
- `Tools/thread_audit.py` ignores the multiplayer time sync (`NetworkTimeSync.HandleHostTick`) and the logger's
  file rotation (`FileLogger.RotateLogFile`): both would call main-thread APIs from the simulation thread.
- The read check (`SimulationThread.CheckRead`) sits in a handful of accessors (units, divisions, province
  owner and controller, movement, political power, supply ratio, army membership, the date). A per-frame
  reader of anything else (countries, battles, production) is not caught if its guard is missing.
- The production panel's slot hover (`Hoi4ProductionPanel.Hover`) was not read for game-state access when the
  hover handlers were checked for free mode.

## Docs

- The engine log `Docs/Log/2026/12/05/2-determinism-tick-order-and-load-order.md` has its `Started` / `Arrived`
  section after the Changes block's closing rule: move it into Changes.
