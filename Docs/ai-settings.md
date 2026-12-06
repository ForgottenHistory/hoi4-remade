# AI settings: plan

Status: **steps 1 to 3 done** (2026-12-06). Update the checkboxes and notes as work lands.

## Why

Strategy games let players tune their game, and the AI is a big part of that. Paradox's way is difficulty that
hands the AI bonuses (factory output, attack...) and the player penalties. We don't want that. AoE2 DE (as an example) shows the
other way: an AI that doesn't cheat and is good because it decides well. So settings here change **how the AI
decides**, never the rules it plays by.

The AI already plays through the player's systems and commands. Each system got a basic "can the AI use it?"
pass (plus more work on the military), so its tuning ended up as constants spread over about 17 files. This plan
gathers them and builds settings on top.

## Rules

- **Decisions, not rules.** Only AI code reads AI settings and defines. Combat, production, research, supply and
  the other rules never do, so no setting can become a hidden bonus. Things that would cheat stay out: bonuses,
  penalties, and information the player doesn't have. Information comes with the later intel work: until then
  the AI reads game state, and new AI code should read only what a player could see where it can.
- **Deterministic.** Values are fixed-point (or settled before the simulation reads them), saved with the game,
  and written to the session recording (`ai` / `defines` and `ai` / `profile` notes), so a recording shows the values
  it ran with.
- **Cheap.** Hot paths read plain fields. Lookups and layering happen when values change, never per read.
- **ENGINE vs GAME.** Generic mechanisms (binding a data file to fields; layered profiles per country) go
  in the engine. Which knobs exist and the HOI4 presets stay in the game.

## The three tiers

1. **Game rules** (HOI4's, the player picks them): every rule of `common/game_rules`, plus HOI4's game setup
   "historical focus" option as the rule `historical_focus`. Most are per-country AI behaviour (`GER_ai_behavior`),
   which the AI strategy plans read; the `allow_*` diplomacy rules have nothing behind them yet.
2. **AI settings** (ours, the player picks them):
   - *Skill*: a preset (e.g. Easy / Normal / Hard / Expert) that changes decision quality: how often each layer
     plans again and how fast it reacts, how far ahead it plans, how much noise is in its odds, whether it
     follows the strong economic opening.
   - *Personality*: aggression, caution, expansionism, the civilian/military factory split. Global, with
     per-country overrides like HOI4's behaviour rules.
   Both are overrides on top of tier 3.
3. **AI defines** (internal tuning, not shown to the player): every threshold, ratio, cadence and limit of the AI
   systems, in `common/hoi4_ai.json5`. A future AI-vs-AI tuning harness would adjust these.

## Order of work

1. [x] **AI defines in data** (2026-12-05). No behaviour change.
   - `Hoi4.AI.Hoi4AIDefines` (`Assets/Game/Scripts/AI/`) holds 143 values in 16 sections (Country, Defence,
     Offensives, Peace, Tactical, Army, Deployment, Production, Construction, Research, Politics, Decisions,
     Focus, Diplomacy, Navy, Designs). Its field initialisers are the built-in values (the fallback).
   - Each AI file keeps its old names as properties (now `static FP AttackRatio => Hoi4AIDefines.Acting.Country.AttackRatio`),
     so the code that uses them didn't change.
   - Master copy `Tools/hoi4_ai.json5` (keys are the C# field names), copied by the converter's `data` stage to
     `Hoi4Data/common/hoi4_ai.json5`.
   - Bound by the engine's `Core.Loaders.Json5FieldBinder`, which reads fixed-point values exactly from their
     decimal text, so the file gives the same raw values as the old `FP.FromFraction` constants. Unknown keys,
     missing fields and wrong types become warnings, never errors.
   - Hot reload in the editor and development builds: checked at most once a real second at the day tick (values
     change between days, never inside one). Each load writes an `ai` / `defines` note listing what differs from
     the built-in values.
   - Bridge: `ai defines` lists the values that differ from the built-in ones.
   - Checked: all 143 old constants equal the new initialisers (a script over the diff), and the loaded file equals
     the built-in values (`ai defines` in play, no binder warnings). Hot reload was tried in play: AttackRatio
     1.75 applied at the next day, then back to the built-in value.
   - Left in code: structure (role indices, array sizes, names), HOI4 rules the AI only uses (`MinMajors`,
     `MajorRatio`), `CutScale`, and two tables that could move later: `Hoi4ArmyAI.Rules` / `Special` (role
     rules) and `Hoi4ProductionAI.NavalRoles` (naval role weights and minimum dockyards). The AI's
     content weights (`ai_will_do`, `ai_strategy`) are HOI4 data already.
2. [x] **Profiles** (2026-12-05).
   - Engine `Core.AI.AIProfiles<T>`: built-in values → the tuning file (base) → global layers by name → the
     country's overrides. Overrides are JSON objects naming only what they change ({"Country": {"AttackRatio":
     1.75}}), checked before they apply. One settled object per country, rebuilt only when a layer changes;
     countries without overrides share the global one.
   - Every value can differ by country. Rather than pass the country through ~390 uses, each AI system opens the
     country's scope for its turn (`using var acting = Hoi4AIDefines.Act(country)`) and the properties read
     `Hoi4AIDefines.Acting`; outside a scope that is the global profile. Scopes: decisions, politics, focus,
     construction, research, production (naval too), deployment, army plans, diplomacy (strategies and
     declarations), ship designs, the naval AI (and its `navalai` explanation), the war AI's country turn (country
     layer, defence, offensives, peace) and the tactical layer's attacks. Cadence checks made before a turn ask
     `Hoi4AIDefines.For(country)`; the hourly break-off reads the attacker's `For(owner)`. Global on purpose: the
     day's review limit (`Army.MaxReviewsPerDay`), the route cache's lifetime and the decisions' timing report.
   - The player's settings are the global layer `settings`. A change is `SetAIValueCommand` (country 0: global;
     a value of "" clears it; no key clears all), noted as `ai` / `profile`.
   - Saved as the section `ai_profiles` (layers and overrides; the tuning file is data). A save without it loads
     with none (`Hoi4Saves.Register` got a `missing` callback for this).
   - Bridge: `ai [@TAG]` (the country's values that differ from the file, and the overrides behind them);
     `ai set global|@TAG Section.Field VALUE`; `ai clear global|@TAG [KEY]`.
   - Checked in play: a global and a German override layered right (`ai @GER`, `ai @ITA`); saved, cleared and
     loaded back; an older save loaded with none; unknown keys and wrong types refused with the reason; the scope
     gave Germany's value inside and the global one after (`script eval`); four game years with no errors.
3. [x] **Game rules selectable, and the AI's strategy plans.**
   - The converter writes every rule (`common/hoi4_game_rules.json5`): default, options in order with texts, their
     DLC, groups, and `uses`, how often the converted scripts ask it (0: nothing behind it yet, such as the `allow_*`
     rules, which need the diplomacy system to check them: Later). `historical_focus` (ON / OFF) is added there.
   - `Hoi4GameRules` (`Assets/Game/Scripts/Rules/`) keeps the options chosen away from their default; a change is
     `SetGameRuleCommand` (refused for an option whose DLC isn't owned), noted as `rules` / `set`; saved as the
     section `game_rules`. `has_game_rule` and `is_historical_focus_on` answer it. Rules can change in play, but
     what the scripts did with the old option stays done (on_startup's random picks happen once).
   - The rules only mattered once the AI followed HOI4's **strategy plans** (`common/ai_strategy_plans`, 376 plans,
     converted to `common/ai_strategy_plans.lua`): a country's historical course, or the alternative its behaviour
     rule or on_startup's random pick (historical focus off, or RANDOM) chose. `Hoi4StrategyPlans`
     (`Assets/Game/Scripts/AI/`): a plan is on while allowed (asked once a country) and enable hold and abort
     doesn't; checked weekly on the country's focus day; several can be on. The focus AI takes the first listed
     focus of an active plan that can start (a plan picked by weight when several offer one), else picks by
     weight with the plans' `focus_factors` (0: never). The plans' war strategies add to the diplomacy AI's. Their
     `research`, `ideas` and `traits` are read but not used yet. The plans on are saved (`strategy_plans`).
   - Before this, `is_historical_focus_on` answered yes whatever it was asked, so `is_historical_focus_on = no`
     also held and on_startup made the random alternative picks in every game (England and France communist,
     Italy monarchist...), while no plan steered the focus AI: Poland never went historical.
   - Bridge: `rule [all | NAME [OPTION]]`, `plans [@TAG | all]`. The rules and AI values in force are noted when
     the recording starts (choices made paused at the start come before it).
   - Checked in play (fresh sessions, 180 days): with the defaults Poland takes its historical list in order
     (April Constitution, Four Year Plan, Central Region...) and Germany `German_historical`; 200 of 328 picks
     came from plans. With `historical_focus OFF` and `GER_ai_behavior DEMOCRATIC`, Germany follows
     `German_alternate_democratic_ww` (Oppose Hitler, Denazification) and Poland drew `POL_NSB_communist_plan`.
     A save brings back the chosen rules and every country's plans. The focus AI costs ~0.55 ms a day after the
     first week (0.36 before), as allowed is asked once and constant weights are numbers.
   - Our reading of HOI4 where the files don't say: several plans on at once and their focus offers picked by
     weight; a listed focus that can't start yet is passed over, not waited for.
   - Found after (2026-12-06): Germany hadn't annexed Austria by November 1939. `has_flag` ignored the block's
     `days`, so HOI4's weekly AI fallback (`on_weekly_GER`: give up an inner-circle focus whose flag is older than 20
     days) cancelled `GER_party_chancellor_bormann` three days after each start, 157 times, and the tree never moved
     on. Flags now keep value, set tick and expiry (`Hoi4Script.Flags.cs`; `set_flag { days }` expires,
     `modify_global_flag`; script save section version 2). Checked: Germany finishes Bormann on 12 August 1936 and
     `GER_anschluss` on 12 January 1938, Austria annexed; no country uncompletes a focus in a loop.
4. [ ] **First knobs.** A skill preset and aggression, each a set of overrides on tier-3 values. Measure each
   against the default in AI-only recordings (`report.py`): fronts, offensives, encirclements, wars' length.
5. [ ] **Settings screen.** Prototype first (`Tools/prototypes/`, after HOI4's game rules screen), then UI Toolkit.

## Later

- An AI-vs-AI harness: many headless runs at high speed, comparing defines and settings by outcome. Self-play
  tuning of tier 3 would happen offline and ship fixed values.
- Economic openings per major (construction, research and production plans for 1936–39), the AI's equivalent of
  build orders: mostly data, probably the biggest competence win.
- Intel: the AI reads what its country perceives, not the game state.
