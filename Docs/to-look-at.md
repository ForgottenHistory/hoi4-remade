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

- **One stays behind with a thin line** (2026-12-09): `MustStay` holds back the only division of a province bordered
  by enemy divisions from another side. Germany against Poland started in January 1936 (about 28 divisions on 21
  front provinces) took 25% fewer provinces in 120 days than before; check the real September 1939 war.
- **Reserve lines, not yet** (they replaced the defensive stance, 2026-12-08): the reserve on them counterattacking a
  breach or blocking around it (hoi4-custom-ai's fastest fifth at 1.5x); an army taking the nearest line's divisions
  when it is short (now any reserve division); no stack in a province with one way out; pulling back early from a
  closing pocket. Whether a weak country (Ethiopia, Poland) still needs to give its border up for a line, now that it
  fights for every province: measure Ethiopia against Italy. On a small landmass a line can keep almost nothing
  (JAP 1943-02-11: front 1, keeps 1 province, 6 divisions; GXC keeps 5): such a line should go to garrisons instead. `Hoi4BattlePlan.Want` (a fallback line's divisions per
  province) has no AI user left.
- **Empty fronts** (2026-12-08, `Tools/recorder/fronts.py` and the benchmark's Fronts section; HOI4 `obs_1945`
  against ours `20261208_213217_CUB` and the stress run `20261208_220437_CUB`). HOI4's majors keep 90-99% of their
  front provinces covered and 50-73% of their divisions on the front; ours 40-75%, and Germany 5-17% on the front
  from 1941. Three causes seen:
  - **Armies of ended wars sat idle.** Germany mid-1943 (stress run): 365 of 538 divisions without a plan, 290 of
    them idle 16+ provinces behind the front, in France, Switzerland and Yugoslavia (wars that ended). The surplus
    now waits at ports, then borders, then garrisons (`PostReserves`, 2026-12-08). Left: the surplus exists because
    supply caps the theatres' budgets; whether a capped front should still take more (HOI4 keeps 60-70% of its
    divisions on its fronts) is open. In the 1941 run 93 of the plan against France stood 6-15 provinces back.
  - **The defence line flipped.** SOV against JAP (1941-09-26, ratio 0.55): the border plans removed, a defence line
    inside and the border empty while the divisions marched there; new solves on 10-01 and 10-05 moved it and back.
    Coverage 61% to 18% for six weeks. Gone with the stance (2026-12-08): the armies hold the border, the line
    solver only places the reserve. Check the SOV front in the next run.
  - **Stacked, not spread.** SOV mid-1943 (stress run): 96 of 143 front provinces empty while 35 hold 2-6 divisions
    each and 87 divisions stand 1-5 provinces back; the AI pool counted 221 of 249 divisions tired.
- **China dies in a year** (HOI4 `obs_1945`: still fighting in 1941; ours capitulated 1938-03-23, and 1938-06-03 after
  the reserve lines). Three causes found (2026-12-08):
  - **No united front.** `WTT_current_china_leader` was never set (a history `save_global_event_target_as` the
    converter didn't run), so no warlord could take `CHI_instigate_xian_incident`. Fixed in `hoi4_decisions.py`
    `START_EFFECTS`; now the warlords join, but far too early (below). HOI4 has 30-50 warlord divisions on China's side.
  - **Decision AI takes any lone decision.** `Hoi4DecisionsAI` picks at random by relative weight, so an only open
    decision is taken whatever its weight: Yunnan took the Xi'an decision on 1936-01-19 at weight 0.03 (HOI4:
    1936-12-08, the day its "before 1936.12.8 x0.1" factor lifted; 1937-05-06 in another session), and Mengkukuo,
    not yet Japan's subject, joined the front. HOI4 picks by priority (`DECISION_PRIORITY_RANDOMIZER` 0.1) with
    decisions competing for political power against ideas scored 100-200 (`MIN/MAX_SCALED_IDEA_WEIGHT_TO_COMPARE_
    WITH_DECISIONS`, `MIN_SCORE_FOR_LOWER_PRIO_TASKS` 100): low weights wait.
  - **China doesn't recruit.** 57 to 62 divisions by mid-1937 (HOI4 57 to 81, 92 in 1938). Cause found
    (2026-12-08): the army AI redesigned Sanjiao Jun in place on 1937-06-21 (6 to 8 battalions, artillery and
    engineers, forced by the defence role's required support though its score fell 2.52 to 2.43), so all 62 divisions
    needed refitting and production went there; 3 new divisions in a year. Fixed: a changed design goes to a new
    template while divisions use the old one (HOI4's AI: Sanjiao Jun obsolete, Infantry 1937 A new). Check the next
    run's division count. Left: in 1936 the plan put 5 of 11 factories on artillery for a design that waited for
    army experience; 207 guns sat in stock unused.
  - **The faction fell whole** with Shanxi (1938-03-16): a faction of minors had no major to fight on for. Fixed
    (`SideFightsOn`: the faction leader holds it); the next run lasted to 1938-07-07, the warlords fighting on.
  - **One-province stacks pocketed.** 19 Chinese divisions held province 6904 for a month and all died retreating on
    1937-12-23 (1590, its last way out, fell): the "no stack in a province with one way out" item above.
- **The Soviet army is small:** 66 divisions in 1941 against HOI4's 365, 192 in 1942 against 382 (same run). Worth
  seeing whether it's the 1939 war with Japan, manpower or production.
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

- **Japan never attacks the USA** (run `20261209_010606_BHU`): it justified and held a war goal on the USA from
  May 1942 but never declared. `strike_usa` is an `antagonize` plan (justify only), and the declaration score of a
  non-neighbour is times `DECLARE_WAR_NOT_NEIGHBOR_FACTOR` (0.25), so it stays far under `DeclareAt` (50). How does
  HOI4's AI reach Pearl Harbor (focus, event, or a different score)?
- **Dead countries keep simulating:** an annexed country still researches, plans its army and builds (Austria after
  January 1938). Focus progress and faction joins now skip it; the other daily systems don't check yet.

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

- **The bridge's `@TAG` commands fail at tick 0** (`lua @GER ...`, `wars @GER`: NullReferenceException right after
  Play), and work after `advance 1`.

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

## Unit models

- No entity in HOI4's files for the `amphibious_armor` and `amphibious_mechanized` sprites (`Tools/hoi4_models.py`): find what HOI4 shows for them (another sprite's model?).
- `GER_infantry_alt_*_entity` and the other `_alt_` and `_desert` / `_snow` variants aren't converted: find how HOI4 picks them.
- pdxmesh `variant`s (the horse's 19 coats in `gfx/entities/horse_variations.gfx`: same .mesh, own `meshsettings` textures, picked by `weight`) and `meshsettings` texture overrides aren't converted: every horse shows the default coat.
- `Tools/prototypes/models/render_model.py` has its own entity reader and ignores a pdxmesh's own `scale` (the converter bakes it in, `hoi4_models.scale_mesh`): make it use `hoi4_models.Library`.
- Demilitarized zones at the start (`hoi4_state_data.json5` `demilitarized`): besides the Rhineland (42, 51, 978) the converter marks state 85 (POL) and 726 (NZL); check their history files' dated `set_demilitarized_zone` blocks against the 1936 start (the map outlines every zone).
- The map wraps east-west on screen only: province adjacency, pathfinding and supply don't cross the seam (the Pacific between Asia and the Americas). Decide whether HOI4 connects provinces there and add the cross-seam adjacencies if so.
