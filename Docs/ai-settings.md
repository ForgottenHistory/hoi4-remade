# AI settings: plan

Status: **step 1 done** (2026-12-05). Update the checkboxes and notes as work lands.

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
  and written to the session recording (`ai` / `defines` notes), so a recording shows the values it ran with.
- **Cheap.** Hot paths read plain fields. Lookups and layering happen when values change, never per read.
- **ENGINE vs GAME.** Generic mechanisms (binding a data file to fields; later layered profiles per country) go
  in the engine. Which knobs exist and the HOI4 presets stay in the game.

## The three tiers

1. **Game rules** (HOI4's, the player picks them). `common/hoi4_game_rules.json5` already has each rule's
   default, and the converted scripts ask `has_game_rule` about 1,000 times (per-country AI behaviour such as
   `GER_ai_behavior`, and the `allow_*` diplomacy rules). They are fixed at their defaults for now.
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
   - Each AI file keeps its old names as properties (`static FP AttackRatio => Hoi4AIDefines.Current.Country.AttackRatio`),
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
2. [ ] **Profiles.** Layering in the engine (`Core.AI`: defaults → preset → per-country override, settled into one
   object per country when settings change), saved with the game and noted in the recording. AI code moves from
   `Hoi4AIDefines.Current` to the country's profile where a value can differ by country. Bridge: `ai [@TAG]`
   shows a country's profile; `ai set [@TAG] KEY VALUE` changes it (through a command, so it is saved and
   deterministic).
3. [ ] **Game rules selectable.** Chosen at game start and saved; `has_game_rule` answers the chosen option, not the
   default. Bridge: `rule [NAME [OPTION]]`.
4. [ ] **First knobs.** A skill preset and aggression, each a set of overrides on tier-3 values. Measure each
   against the default in AI-only recordings (`report.py`): fronts, offensives, encirclements, wars' length.
5. [ ] **Settings screen.** Prototype first (`Tools/prototypes/`, after HOI4's game rules screen), then UI Toolkit.

## Later

- An AI-vs-AI harness: many headless runs at high speed, comparing defines and settings by outcome. Self-play
  tuning of tier 3 would happen offline and ship fixed values.
- Economic openings per major (construction, research and production plans for 1936–39), the AI's equivalent of
  build orders: mostly data, probably the biggest competence win.
- Intel: the AI reads what its country perceives, not the game state.
