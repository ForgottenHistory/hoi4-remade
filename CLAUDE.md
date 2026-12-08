# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

An experimental remake of Hearts of Iron IV in Unity (6000.6, URP), built to stress-test **Archon-Engine**, the user's own grand strategy engine. The engine lives at `Assets/Archon-Engine` as a git submodule (github.com/ForgottenHistory/Archon-Engine) and is owned by the user, so engine fixes and design changes are welcome, not off-limits. The goal is seeing how far it can get, not a shippable game. Prefer big visual wins over exact HOI4 fidelity.

Work so far is the map: terrain, borders, rivers, labels, atmosphere, day/night.

## Layout

- `Assets/Archon-Engine/`: the ENGINE (submodule). Its own docs are in `Assets/Archon-Engine/Docs/`. `Docs/Engine/ARCHITECTURE_OVERVIEW.md`, `engine-game-separation.md` and `map-system-architecture.md` are the ones that matter most for map work. `Docs/CURRENT_FEATURES.md` lists what the engine already provides.
- `Assets/Game/`: the GAME layer for HOI4 (namespace `Hoi4.*`, compiled into Assembly-CSharp because it has no asmdef). It holds the shaders, the map extension classes, `Settings/Hoi4Settings.asset` (points the engine at the `Hoi4Data` directory) and `VisualStyles/Hoi4VisualStyle.asset`.
- `Assets/Scenes/Hoi4Test.unity`: the working scene.
- `Tools/`: the Python data pipeline and the prototypes.
- `Hoi4Data/`: converted game data. It is **gitignored and derived from the user's HOI4 install, so never commit it or redistribute it.**

## ENGINE vs GAME

Archon's rule is "ENGINE provides mechanisms, GAME defines policy". Anything HOI4-specific (colors, border classes, label rules, terrain look) belongs in `Assets/Game`. Put it in the engine only if it is a generic mechanism that another game could use. If the engine lacks an extension point, add one to the engine rather than hacking around it in game code.

GAME code plugs into the engine through registries, set before the scene loads:

```csharp
[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
static void Register() => MapRendererRegistry.BorderClassifier = new Hoi4BorderClassifier();
```

Unity runs these methods in every scene, the engine's own StarterKit scene included (the user runs it to check the engine). So every game `RuntimeInitializeOnLoadMethod` that registers or spawns something must start with `if (!Hoi4.Hoi4Scenes.Active) return;`. `Hoi4Scenes` lists the HOI4 scenes. Cache resets at `SubsystemRegistration` don't need the check.

The pattern is shown in `Hoi4BorderClassifier` (`IBorderClassifier`) and `Hoi4MapLabelSource` (which extends `DefaultMapLabelSource`). Both read the extra HOI4 data (states, strategic regions, impassable states, capitals) from `map/hoi4_regions.json5` through `DataFileResolver`, and they fall back to engine defaults when that file is missing.

### Shaders

`Assets/Game/Shaders/Hoi4TerrainMap.shader` is a thin wrapper. It includes the engine's `MapShaderSetup.hlsl`, then the GAME policy (`MapModes/Hoi4MapModes.hlsl` and `Hoi4Terrain.hlsl`), then the engine pass `MapPassTerrain.hlsl`.

- Engine-owned values (map textures, map mode, borders, fog and so on) are shader **globals** set by `MapShaderGlobals`. Do not declare them as material properties, because a material property shadows the global.
- Per-material properties must match the `UnityPerMaterial` CBUFFER in the engine's `DefaultCommon.hlsl`.
- Textures that hold data rather than colour (the heightmap, IDs, indices) must be created **linear** (`new Texture2D(..., linear: true)`, or `linear: true` in the visual style). Otherwise the GPU colour-decodes the values while CPU reads return the raw ones. See "sRGB Data Texture Trap" in `Assets/Archon-Engine/Docs/Log/learnings/unity-gpu-debugging-guide.md`.

### UI tooltips

Screens never build their own hover label. Give an element a `tooltip` string (UXML or code), or `Utils.Tooltips.Set(element, () => text)` for text worked out on hover (`live: true` for figures that change while shown). The engine's `TooltipLayer` draws them (UI Toolkit shows `tooltip` only in Editor windows), and `Hoi4Tooltips` sets up the HOI4 look (`TooltipStyle.uss`, HOI4's box, Oswald), the `§` colour markup (HOI4's own colour codes in tooltips: `Hoi4Text.TooltipRich`), `£icon£` text icons drawn inline from `gfx/texticons` (labels show none, except the ticks as √ and ×) and the map's tooltip. Write tooltip text as raw HOI4 markup and let the layer format it: text already made rich loses its icons. `Hoi4TriggerText` ticks with `£trigger_yes£`/`£trigger_no£`; `topTicksOnly` ticks only the top lines, as HOI4's idea (law) tooltips do. Only elements that can be picked (and their parents) show one.

### Escape

Escape closes what is open first; the escape menu (`Hoi4GameMenu`, HOI4's `ingamemenu.gui`) opens only on an Escape no screen took. So every screen or tool that does something on Escape (closes, steps back, drops a selection or a tool) calls `Hoi4Escape.Handled()` there. Without it, that Escape also opens the menu.

Engine-level findings like this belong in the Archon docs (`Docs/Log/learnings/`, `Docs/Log/decisions/`, `Docs/Engine/`), not only here.
- The HOI4-specific textures and tuning values (`_Hoi4*`) come from the visual style file, not from the material (see below).

## Data pipeline

```
python Tools/hoi4_convert.py [--hoi4 "<HOI4 install>"] [--out Hoi4Data] [--only STAGE,...]
```

The default `--hoi4` path is the Steam install under `C:\Program Files (x86)`. The script needs `numpy`, `scipy` and `Pillow`. It reads HOI4 map, state, country, localisation and gfx files and writes an Archon-format data directory (the same layout as `Assets/Archon-Engine/Template-Data`). That covers provinces, definitions, terrain (with HOI4 combat width and attack penalty), heightmap, rivers, `hoi4_regions.json5`, `hoi4_river_crossings.json5` and the converted terrain atlases and colormaps under `gfx/map/`. It contains its own small Paradox-script parser (`parse_pdx`).

Rerun the converter after changing it. A full run (about 1.5 minutes) clears `Hoi4Data` and writes everything; `--only` rewrites just the stages named, over the existing output: `map` (provinces, states, map images, terrain textures), `units` (the 1936 armies), `gfx` (the screens' sprites), `scripts` (focus trees, events, decisions, on_actions), `data` (ideas and laws, characters and advisors, politics, doctrines, diplomacy, technologies...). Scripted localisation, effects and triggers are rewritten after any of scripts, data or gfx, since they read what those wrote. A stage alone gives the same files as a full run; files a stage no longer writes stay until the next full run. The engine caches decoded images next to them as `*.pixels` and `*.adjacency` files.

The formats `Hoi4Data` uses (JSON5 for data, Lua for logic, PNG, CSV), why, and where each HOI4 source ends up are in `Docs/data-formats.md`. Add a row there when the converter writes a new kind of file.

### Scripted content is Lua

HOI4's scripted content (focus trees, events and decisions) is not kept as Paradox script. The converter translates it to Lua, and the game runs it with the engine's script engine (`Assets/Archon-Engine/Docs/Engine/scripting.md`).

- `Tools/hoi4_focus.py` translates `common/national_focus` to `Hoi4Data/common/focus/*.lua` (the converter calls it; `python Tools/hoi4_focus.py generic --stats` runs it alone and lists the triggers and effects the scripts call). Its docstring has the translation rules.
- `Assets/Game/Scripts/Scripting/Hoi4Script*.cs` is the game's script world: the country and state objects and their methods (HOI4's trigger and effect names). A method the game lacks is reported once (a `script` / `missing` note in the recording) and returns false, so content can be ahead of the game. Growing HOI4 support mostly means adding methods here.
- `Tools/hoi4_events.py` translates `events/` to `Hoi4Data/common/events/*.lua` with the same rules; an event's functions take `(c, from)`, `from` being HOI4's FROM (the sender).
- `Assets/Game/Scripts/Focus/` holds the focus system on top of it (trees, progress, `SelectFocusCommand`, the AI's pick).
- `Tools/hoi4_decisions.py` translates `common/decisions` (and its categories) to `Hoi4Data/common/decisions/*.lua`; a decision's functions take `(c, from)`, `from` being its target.
- `Assets/Game/Scripts/Decisions/` holds the decision system (categories, targets, taking with `TakeDecisionCommand`, timers, missions, the AI's weekly pick); `Hoi4DecisionPanel` is the events and decisions panel.
- `Assets/Game/Scripts/Events/` holds the event system (firing with delays, happening hourly, the AI's option, `ChooseEventOptionCommand`); `Hoi4EventWindow` is the player's window.
- HOI4's scripted effects and triggers (`common/scripted_effects`, `common/scripted_triggers`) are translated by `Tools/hoi4_scripted.py` to `common/scripted.lua` (only the ones converted content calls) and become methods of every scope type without a built-in of that name (`Hoi4Script.Scripted.cs`).
- HOI4's on_actions (`Tools/hoi4_on_actions.py`, `common/on_actions.lua`) run through `Assets/Game/Scripts/Events/Hoi4OnActions.cs`: on_startup and the daily, weekly and monthly hooks in the day's simulation; a system where a hook's happening occurs (a war declared, a capitulation, a state changing hands) calls `Hoi4OnActions.Queue(hook, root, from, fromFrom)`, and the queued hooks run at the next hour. `FROM.FROM` in scripts is `sender(2)`.
- Characters (leaders, advisors, generals) are the engine's `CharacterSystem` with HOI4's roles on top: `Assets/Game/Scripts/Characters/Hoi4Characters.cs` (data from `Tools/hoi4_characters.py`), script methods in `Hoi4Script.Characters.cs`. The leader's traits are modifiers; an advisor is hired as their idea token.
- Laws (conscription, trade, economy) and advisors are `Assets/Game/Scripts/Politics/`: `Hoi4Laws` and `Hoi4Advisors` (what each needs and costs), `ChangeLawCommand`, `HireAdvisorCommand`, `FireAdvisorCommand`, and the AI's weekly pick (`Hoi4PoliticsAI`). Their triggers and AI weights come from `common/ideas.lua` and `common/advisors.lua` (the converter's `law_fields`) as `Hoi4Choice`. Manpower follows the `conscription` and `conscription_factor` modifiers (`Hoi4Manpower.Refresh`). A law slot of the political screen opens the law window (`Hoi4LawWindow`: each law with its cost and stats, its triggers in the tooltip, a click enacts it); conscription laws cost the base cost per `level` step. An advisor slot opens the advisor window (`Hoi4AdvisorWindow`, HOI4's `command_character_view.gui`: the slot's candidates with portrait, category badge and cost, those available first; filters by category, the trait's `sprite`, with Click / Shift+Click / Ctrl+Click and the keys 1, 2...; a click hires, from a hired advisor's slot in their place, `HireAdvisorCommand.Replace`). The industrial concern (Research & Production) is an optional law slot (`LawInfo.Optional`): the law window shows it as HOI4's grid, a held concern is removed with `RemoveLawCommand`, and its `research_bonus` speeds research of its categories (`Hoi4Research`). Equipment bonuses (`equipment_bonus` of ideas' traits and doctrines, by archetype, HOI4 equipment type or equipment group) are `Assets/Game/Scripts/Production/Hoi4EquipmentBonuses.cs`: production cost (`Hoi4Production.UnitCost`) and the stats divisions take from their equipment; instant ones (`instant = yes`) apply to everything at once, the rest only to equipment made after the country gained them (each made equipment keeps the non-instant bonuses it was made with).
- The Officer Corps screen (`Hoi4OfficerCorpsPanel`, HOI4's `countryofficercorpview.gui`, the top bar's last menu button) shows the military advisors (high command, theorist, the three chiefs: the political screen's, hired through the same advisor window), a doctrine button per folder (state and tooltip; a click opens the doctrine view) and the modifier cells of `Hoi4OfficerCorps` (`common/hoi4_officer_corps.json5` from `Tools/hoi4_officers.py`: each cell's base plus the country's modifier, so the cells' keys are among those `Hoi4Modifiers` keeps). The spirit plaques (army, navy, air) are ideas chosen like laws (`Hoi4Laws`, `LawInfo.Xp`: paid with the branch's experience, replaced but never removed, `ChangeLawCommand`); a plaque opens the law window in its spirit look (`Hoi4LawWindow`, HOI4's `spirit_window`). Preferred tactics and the rosters are drawn but not in yet.
- Doctrines (grand doctrines, tracks, subdoctrines, mastery, rewards and milestones) are `Assets/Game/Scripts/Doctrines/Hoi4Doctrines.cs` (data and scripted parts from `Tools/hoi4_doctrines.py`), bought with experience through `BuyDoctrineCommand`; what they give goes to the modifiers, `Hoi4UnitBonuses` and `Hoi4EquipmentBonuses`, script methods in `Hoi4Script.Doctrines.cs`. The doctrine view (`Hoi4DoctrinePanel`, HOI4's `doctrines/doctrines_view.gui`, opened by a doctrine button of the Officer Corps screen, whose place it takes; full screen, so it holds the wheel and the edge scrolling: `Hoi4ScrollCapture.ReportFullScreen`) has a tab a folder, the grand doctrine's button, its tracks (subdoctrine button, mastery, the rewards down the mastery bar) and the selection list: picking a doctrine there previews it in the view, Unlock buys it (replacing one asks first). Its sprites are `gfx/interface/doctrines/` (`Tools/hoi4_doctrines.py` `write_gfx`). Its tooltips are `Hoi4DoctrineText` (what a doctrine, reward or milestone gives, worded with the names the converter writes as the data's `texts`; the list's details button expands them; the theorists whose trait speeds a doctrine's mastery show as portraits on its entry). `battalion_mult` bonuses are listed but not applied yet; the track lock is not in.
- Script variables (`set_variable`, `check_variable`, temp variables...) live in C# (`Hoi4Script.Variables.cs`); dynamic modifiers read their values (`Hoi4Script.Dynamic.cs`, `common/hoi4_dynamic_modifiers.json5`); a state's dynamic modifiers (`Hoi4Script.StateDynamic.cs`, with `scope` and `days`) are summed by `Hoi4Script.StateModifier(state, key)`, which construction speed, shared slots, resources and supply read. Arrays, event targets (`save_event_target_as`, `event_target:x`) and collections (`any_collection_element`) are in `Hoi4Script.Arrays.cs`; `random_list` and `random` in `Hoi4Script.Random.cs` (seeded picks; tooltips list each branch with its chance).
- Lua is slower than C# (~1 µs a call, ~0.8 µs more per method it calls), so hot paths do as little as possible in it: they settle what they can in C# first (political power, flags, ownership) and call a script function last. The converter writes a trigger's cheap required facts next to it as a gate (`visible_gate`, `available_gate`), which `Hoi4ScriptGate` checks before the Lua runs, and the whole trigger as data (`visible_tree`..., `hoi4_focus.data_tree_field`; scripted triggers too), which `Hoi4Trigger` (`Hoi4Script.Trigger.cs`) answers in C# with three values: yes, no, or open, where it meets a trigger, iterator or scope C# doesn't answer, and only open calls the function. Decisions, categories, laws, advisors, focuses (`available`, `allow_branch`, `bypass`) and the events that happen on their own (checked for every country every 20 days, `Hoi4Events.SimulateDay`) use it; fired events' triggers don't yet. Each trigger C# answers shares its function with its script method, so the two agree; `triggers` on the bridge checks every tree against its function and lists what leaves answers open (the next triggers to answer in C#).
- Effects change game state, so effect functions run only inside a command or the daily tick (`Hoi4Script.RunEffect`). No game state lives in Lua: flags and the like go through methods into C# state.
- Localisation's bracketed code (`[GER.GetTheUSSRName]`, `[FROM.GetLeader]`, `[?Root.party_popularity@communism|%0G]`) is filled when a text is shown by `Hoi4Loc` (`Assets/Game/Scripts/UI/Hoi4Loc.cs`): scopes, the common `Get...` commands, variables, and HOI4's scripted localisation, which `Tools/hoi4_scripted_loc.py` translates to `common/scripted_loc.lua` (only the defined texts our texts call). Code it can't fill shows nothing and leaves a `loc` / `missing` note; supporting more means adding a case there.
- Shown triggers (decisions' and focuses' `available`, decisions' cancel and remove triggers) are also written as data beside their Lua (`available_tt`...: `tree_field` in `Tools/hoi4_focus.py`), each line with its own check, and `Hoi4TriggerText` words them with HOI4's `TRIGGER_*` texts, ticked. A trigger without a text shows its own name: adding a case there (or an alias) is how coverage grows.
- Effects also describe themselves, for HOI4's effect tooltips: `Hoi4Script.Describe` runs an effect function in describe mode, where each effect records what it would do and changes nothing, and `Hoi4EffectText` words it with HOI4's templates. So every new effect method starts with its `DescribedOnCountry` / `DescribedOnState` check (or `Silent` for one that is never listed), and gets a case in `Hoi4EffectText`.

### Visual style tuning

- `Tools/hoi4_visual_style.json5` is the **master** copy of the shader parameters. The converter copies it to `Hoi4Data/map/visual_style.json5`.
- In play mode the copy in `Hoi4Data` is **hot reloaded**. Tweak values there live, then copy the good ones back to `Tools/hoi4_visual_style.json5`, because the next converter run overwrites the `Hoi4Data` copy.

## Prototyping workflow

For tricky map algorithms (border tracing and smoothing, river tracing, label placement), first prototype in Python under `Tools/prototypes/<topic>/` and render preview PNGs to check the result visually. Port to C# or HLSL only after that. Existing prototypes include `borders/trace_borders.py` with `render_borders.py`, `rivers/trace_rivers.py`, `labels/place_labels.py`, `peace/peace_conference.py` (peace conference costs and score, checked against a live HOI4 conference), `peace/peace_stripes.py` (the conference's map stripes) `supply/rail_network.py` (railways, supply hubs and their connection to the capital), `supply/render_rails.py` (railway track on the map), `supply/supply_flow.py` (hub and state supply in every province, with a supply map preview) and `supply/supply_demand.py` (divisions' supply use against it: state pool first, then hubs and their throughput; each division's supply ratio), `supply/supply_mapmode.py` (the supply map mode's heatmap and white railway arrows, checked against an HOI4 screenshot), `navy/naval_battle.py` (naval battles on the 1936 fleets: lines, screening, hit chance, damage, submarines, retreat, convoys; checked against the wiki's worked examples), `navy/convoy_raid.py` (convoy raids: finding convoys, how many are caught, escorts by efficiency, convoys sinking after the battle), `navy/supremacy.py` (naval dominance: each ship's value on the 1936 fleets, a region's target and control over days, and a naval invasion's numbers), `navy/naval_production.py` (dockyards and the 1936 naval lines checked against a real game's daily country blocks, and the AI's ship designs from `common/ai_equipment` checked against the designs the real AI made in recorded games), `navy/naval_ai.py` (the naval AI: task forces regrouped by kind, and the sea regions its patrols, strike forces, raiders and escorts go to, checked against HOI4's own AI's choices in a recorded game), `ports/sea_supply.py` (naval bases as supply hubs: which ports the capital reaches by rail and which are supplied by sea, with a preview of the port icons and the convoy ships of the sea routes, checked against an HOI4 screenshot), `weather/weather.py` (weather events, temperature, snow and mud through a year, with preview maps and monthly snow and mud shares; `--dump` writes the day's state), `weather/snow_render.py` (HOI4's snow cover, mud and sea ice on our terrain from that state), `weather/weather_clouds.py` (clouds gathering over the weather: dark over thunderstorms, white over blizzards), `weather/cloud_volume.py` (the clouds' volume as the engine's atmosphere shader draws it: a height field with parallax, sun light, self shadow and lightning glowing inside), `weather/weather_fog.py` (the fog of rain and thunderstorms when zoomed in, checked against an HOI4 screenshot), `research/render_research.py` (the research screen's slots tab from `countrytechnologyview.gui`, checked against an HOI4 screenshot), `research/render_techtree.py` (the tech tree folders from `countrytechtreeview.gui`: gridboxes, cards, links and states, checked against an HOI4 screenshot), `research/research_cost.py` (research cost, daily speed and the ahead-of-time penalty, checked against a real game's daily save blocks), `research/research_ai.py` (the research AI's tech scores, checked against the AI's real picks in recorded games), `tanks/tank_designs.py` (tank designs: chassis, module and upgrade stats checked against the wiki's chassis table, each country's history designs, and the AI's designs from `common/ai_equipment`; the shared rules are in `Tools/hoi4_tanks.py`, which the converter uses), `tanks/render_designer.py` (the tank designer screen from `tank_designer_view.gui`: main view, role list and module lists, with the designer's rules for roles and army experience cost checked against HOI4 screenshots), `politics/render_politics.py` (the political screen from `countrypoliticsview.gui`: leader, national spirits, parties and pie, the idea slots, checked against an HOI4 screenshot), `politics/render_law_tooltip.py` (HOI4's tooltip for a law: box, text icons, colours, line spacing and wrap width, drawn in HOI4's own bitmap font beside an HOI4 screenshot), `politics/render_advisors.py` (the advisor window from `command_character_view.gui`: header strip, category filters, two columns of advisors with portrait, badge, trait and cost, checked against an HOI4 screenshot of Germany's political advisors), `politics/render_concerns.py` (the industrial concern window: the law window's two-column grid with each concern's picture, trait and cost, checked against an HOI4 screenshot of Germany's), `politics/render_laws.py` (the law window, `countrypoliticsview.gui`'s `political_ideas_window`: a row a law with its cost, the crossed cost of one not available and the slot's stats, checked against HOI4 screenshots of Germany's three law slots), `officers/render_officer_corps.py` (the Officer Corps screen from `countryofficercorpview.gui`: the high command and theorist strip, the army, navy, air and special forces sections with chief, doctrine button, spirit plaques and modifier cells, checked against an HOI4 screenshot of Germany's), `officers/render_spirits.py` (the spirit window from `countryofficercorpview.gui`'s `spirit_window`: header decoration and emblem, the grid of spirits with picture, name and experience cost, and the plaque's looks, checked against an HOI4 screenshot of Germany's Spirit of the Academy), `doctrines/render_doctrines.py` (the doctrine view from `doctrines/doctrines_view.gui`: the folder tabs, the grand doctrine's button, the tracks with subdoctrine, mastery and rewards, and the selection list with its previews, checked against HOI4 screenshots of Denmark's land doctrines), `focus/render_focus.py` (the national focus screen from `nationalfocusview.gui`: the tree's layout, link routing and colours, exclusive markers, plate states, filters, checked against an HOI4 screenshot of Oman's generic tree), `focus/render_focus_detail.py` (the focus detail window: cost box, Start, prerequisites, description, effect text from HOI4's `EFFECT_*` templates, checked against HOI4 screenshots), `focus/render_focus_done.py` (the National Focus Completed popup from `popupwindow.gui`'s `focus_finished_popup_window`, checked against an HOI4 screenshot), `battleplan/stack.py` (front lines of several armies along the same border drawn side by side, checked against an HOI4 screenshot), `armies/render_army_bar.py` (the army bar with army groups from `leadergroups.gui`: field marshal card, army colour markers, the boxes above the cards), `armies/render_army_badge.py` (the army header over the selected divisions from `unitview.gui`'s `army_badge_view`: army and army group, with and without a commander), `armies/render_leader_select.py` (the commander picker from `unitleaderwindow.gui`: generals for an army, field marshals for an army group with the generals greyed out, checked against HOI4 screenshots), `decisions/render_decisions.py` (the events and decisions panel from `countrydecisionview.gui`: waiting events, category headers, descriptions and decision rows in their states, checked against an HOI4 screenshot of Germany's), `events/render_event.py` (the country event window from `eventwindow.gui`: title, description, picture and options, checked against an HOI4 screenshot of `germany.60`), `loading/render_loading.py` (the loading screen from `load_screen.gui`: picture, status box with the bar, tip; checked against an HOI4 screenshot), `navy/ship_designs.py` (ship designs' stats and ship types from hulls and modules, and the 1936 fleets, checked against the wiki's hull tables and the OOBs' own ship types; the shared rules are in `Tools/hoi4_ships.py`, which the converter uses), `defence/lines.py` (where an outmatched country should hold: candidate lines as minimum cuts over its land by terrain, rivers, forts, victory points and factories, the main and fallback line and divisions per line province, after hoi4-custom-ai's `defence.py`; rendered for Ethiopia in 1936 and Poland in 1939).

## Work in progress

- Loose ends found along the way (determinism leads, calibration guesses, doc fixes) go in `Docs/to-look-at.md`: add a line when you find one, remove it when it's dealt with.

- Diplomacy (wars with sides, war goals, factions, subjects, pacts, opinion) lives in `Assets/Game/Scripts/Diplomacy/` (`Hoi4Diplomacy`), on top of the engine's war and treaty pairs, with its data from `Tools/hoi4_diplomacy.py`. The rules, their sources and what's left are in `Docs/diplomacy.md`. The UI comes later. Civil wars (`start_civil_war`) are `Hoi4CivilWars`: the revolt becomes a dynamic tag (`D01`...) with the original as its original tag; each system that keeps per-country state copies or splits it for the new side (`CloneCountry` / `SplitCountry` in research, focus, production, doctrines, politics, equipment, manpower, navy, templates, script flags and variables), so a new per-country system needs one too.

- Saves (`Hoi4Saves`): a new system with state registers a save section, and simulation code keeps the rules that let a loaded game play on the same as the running one (walks in a canonical order, caches ended at the hour, synchronous hooks rather than queued events). Both are in `Docs/save-load.md`, with the `savecheck` / `savecompare` tests.

- Germany fully playable (its focus tree first, then the events and decisions it leads into): the plan, the progress table and the checkboxes are in `Docs/germany-playable.md`; `python Tools/focus_audit.py` measures the tree, `python Tools/content_audit.py` the events and decisions it uses. Update both as work lands.

- The navy (ships with Man the Guns designs, fleets, missions, naval battles, convoys, supremacy and invasions, dockyards, naval AI) is being added, mechanics before UI. The plan, sources and progress are in `Docs/navy.md`. Read it before naval work and update its checkboxes as work lands. Task forces are engine units of their own unit layer (`Hoi4Navy.Units`, the layer "fleets"), not of `GameState.Units`: code over divisions never sees a ship, and a handler of a unit or movement event checks `evt.Layer` (0 for divisions) since unit ids overlap between layers.

- AI settings (tuning the AI without making it cheat: HOI4's game rules, skill and personality settings, and the AI defines in `common/hoi4_ai.json5`, hot reloaded) are planned in `Docs/ai-settings.md`. HOI4's game rules are `Hoi4GameRules` (`Assets/Game/Scripts/Rules/`); the AI follows HOI4's strategy plans (`Hoi4StrategyPlans`: a country's historical or chosen course, the focus AI takes their focus lists first). AI tuning values go in `Hoi4AIDefines` (master `Tools/hoi4_ai.json5`), not in constants; only AI code reads them, never game rules.

- The war AI works in three layers (country: theatres, budgets and armies; strategic: army front lines and offensives; tactical: per-division attacks), described in `Docs/war-ai.md`. Read it before touching `Hoi4BattlePlans*`, `Hoi4EnemyAI` or `Hoi4Armies`, and keep it current when the behaviour changes.

## Session recordings (how to read the game)

The engine provides the mechanism (`Core.Recording.SessionRecorder`, see `Assets/Archon-Engine/Docs/Engine/session-recording.md`). The game decides when to record and which HOI4 tables to add. In the editor, `Hoi4Recorder` (`Assets/Game/Scripts/Units/Hoi4Recorder.cs`) records every play session to `Recordings/<stamp>_<TAG>/` (gitignored; the newest 12 are kept). Recording stays on: it is how we read the game, and its own cost is measured (a weekly `recording` / `cost` note per source, shown by `report.py`'s Timing section), so a source that costs too much gets made cheaper rather than switched off. The menu toggle **HOI4 > Record Sessions** (remembered per machine) exists, but with it off there is no recording to read, `perf.tsv` included. The files are TSVs that start with `tick` (game hours) and `date`. They cover:

- division changes, plus weekly snapshots;
- plan figures and fronts;
- task forces (`navy.tsv`: weekly snapshots and changes), naval battles (`naval_battles.tsv`, every hour) and convoys (`convoys.tsv`: each country's, daily changes); naval dominance (`dominance.tsv`, weekly);
- battles every hour;
- control changes;
- every executed command;
- `notes.tsv`, the decisions and why they were made (AI odds, targets and break-offs, plan distribution, retreats);
- warnings and errors;
- `perf.tsv`, one row per game day: milliseconds per simulation system, frame times, wars and divisions.

When the user reports odd behaviour, read the newest recording before guessing:

```
python Tools/recorder/report.py [REC]            # overview and anomalies: divisions off the line, stuck, thrashing, AI outcomes, activity (holding/marching/attacking shares), strategy
python Tools/recorder/unit.py [REC] ID           # one division's whole story
python Tools/recorder/battles.py [REC]           # whole battles: outcome by terrain/river and attacker, entrenchment at the start
python Tools/recorder/rows.py [REC] FILE col=val --cols a,b   # filter by column name; --schema, --count COL
```

`rows.py` is the engine's tool (`Assets/Archon-Engine/Tools~/recording/`), pointed at `Recordings/`. `report.py`, `unit.py` and `battles.py` are HOI4-specific. New systems should call `SessionRecorder.Note(system, kind, country, unit, province, target, text)` at their decision points.

## Testing in play (debug bridge)

While the game runs in the editor (someone has pressed Play), it listens on 127.0.0.1:47115 (the engine's `DebugBridge`, `Assets/Archon-Engine/Docs/Engine/debug-bridge.md`). Use it to check a change yourself instead of asking for screenshots:

```
python Assets/Archon-Engine/Tools~/bridge/bridge.py "time" "tooltip decision GER_cancel_mefos" "advance 30" "log"
```

Exit code 2 means the game isn't in Play: press it yourself with the Unity CLI (below). The engine's commands: `help`, `time`, `pause`, `speed N`, `advance N [hours]`, `log [N] [all|warnings|errors]`, `screenshot [path]` (read the PNG it names). The HOI4 ones (`Assets/Game/Scripts/Bridge/Hoi4Bridge.cs`) act for the player's country, or another with a leading `@TAG`:

- `lua [@TAG] code`: an expression's value with `c` the country (`lua c:has_dynamic_modifier{modifier="GER_mefo_bills_modifier"}`), or statements run as an effect;
- `describe [@TAG] statements`: an effect's tooltip text, without doing it;
- `tooltip decision ID [TARGET]`, `tooltip focus ID`: the text the player sees;
- `focus [@TAG] ID` (completes it, the reward runs), `decision [@TAG] ID [TARGET]`, `event [@TAG] ID`, `pp [@TAG] N`, `xp [@TAG] N [army|navy|air]`;
- `navy [@TAG] [ships]` (fleets, task forces with region, speed, range, where they sail, ships and their design stats), `navymove [@TAG] TASKFORCE PROVINCE|stop`, `navymission [@TAG] TF[,TF] MISSION [engage=N] [repair=N] [max]`, `navyregions [@TAG] FLEET REGION,...` (through the commands), `navybattles` (each naval battle's sides and ships), `convoys [@TAG]` (convoys, divisions at sea, sea supply routes and their convoys), `dominance [REGION|@TAG]` (naval dominance and control by region), `invasion [@TAG] [plan PORT TARGET DIVS | launch ID | cancel ID | ready ID]` (naval invasion plans, through the commands; `ready` is a test aid), `naval [@TAG] [add DESIGN DOCKYARDS [AMOUNT] | set LINE N | remove LINE]` (naval production: dockyards, lines, the AI's design per role), `shipdesign [@TAG] [DESIGN | hulls | make NAME HULL slot=module,...]` (ship designs, what's researched, a new design), `navalai [@TAG] [TAG,...]` (the naval AI's region scores and fight area against its enemies or the ones named), `navydamage [@TAG] TASKFORCE SHARE` (test aid);
- `triggers [N]`: every decision's, category's, law's and advisor's trigger tree against its function, for every country (and target): mismatches, the share C# answered, what left answers open;
- `country [TAG]` (party, political power, ideas, focus, flags, variables, dynamic modifiers), `state ID` (owner, controller, cores, claims, shared slots, dynamic modifiers), `supply PROVINCE` (hub supply with each source's flow, state supply, the divisions there and their supply ratio), `missing [N]` (script calls the game lacks so far);
- `wars [@TAG]`: the AI's war strategies on, war goals held and being justified, wars;
- `law [@TAG] [LAW]`: the law slots, the Officer Corps' spirit slots among them (current, each law's cost, AI weight and why it can't be enacted), or enact one through the command; `advisor [@TAG] [hire|fire KEY SLOT]`: the advisor slots (hired, candidates), or hire or fire through the command;
- `ai [@TAG]`: the country's AI values that differ from the tuning file and the overrides behind them; `ai defines` (the file against the built-in values); `ai set global|@TAG Section.Field VALUE`, `ai clear global|@TAG [KEY]` (through `SetAIValueCommand`, saved);
- `rule [all | NAME [OPTION]]`: the game rules the scripts ask (all: every rule) with the option in force, a rule's options, or choose one (`SetGameRuleCommand`, saved); `historical_focus` is HOI4's historical focus setting; `plans [@TAG | all]`: the AI strategy plans on (each country's course) and the focus each offers next;
- `research [@TAG] [SLOT TECH|-]`: the research slots (progress / cost, daily rate, sharing bonus, finish day), or a tech put in a slot through the command.

Add a command there when a check needs one.

### Driving the editor (Unity CLI)

The editor itself is driven with Unity's `unity` CLI through the project's `com.unity.pipeline` package (the `unity` plugin's `unity-cli` and `unity-pipeline` skills have the details). Pass `--caller plugin --skill unity-cli` on every `unity command`. First check `unity command editor status`: if `playMode` isn't `stopped`, the session is the user's, so read it but don't start, stop or change it.

```
unity command script recompile                      # Unity compiles; then `script recompile_status` until done, read its errors
unity command editor set_auto_tick                  # before Play: keeps the editor ticking while unfocused
unity command editor.playmode set_run_in_background # same, for the game loop
unity command editor.playmode start
unity status --until-ready --project-path "D:\Stuff\My Games\hoi4-remade"
# ...the map loads; then the bridge answers (retry until its exit code is 0)
unity command editor.playmode stop                  # when done, then undo the two settings:
unity command editor.playmode set_run_in_background -- --enabled false
unity command editor set_auto_tick -- --enabled false
```

`unity command script eval 'return ...;'` runs C# in the editor (in Play too) and returns the value. Use it for checks the bridge has no command for.

## Build and test

Work happens in the Unity editor: open `Hoi4Test.unity` and press Play. To catch C# errors without the editor, `python Tools/check_build.py` compiles the game layer with `dotnet build` against the engine DLLs Unity last built (so engine changes need a Unity compile first: `unity command script recompile` when the editor is open, see "Driving the editor"). `python Tools/check_build.py MapAssembly` (or `Core`, `StarterKit`...) compiles one engine project the same way, for engine changes. `python Tools/check_build.py --with Scripting` (comma-separated) builds those engine projects first and compiles the game against them, so a game change that uses a new engine API can be checked before Unity compiles.

### Simulation thread

The hours are being moved to a thread of their own (`Assets/Archon-Engine/Docs/Planning/simulation-thread.md`; `TimeManager.ThreadMode`, the bridge's `simthread [inline|blocking|window]`; the engine's default is inline, this game runs in window mode, the hours while the main thread renders, unless the menu **HOI4 > Simulation Thread** is off). Code the hour or day tick can reach must not call Unity APIs that only work on the main thread (`Time.*`, textures, shader globals, UI elements, object searches): `python Tools/thread_audit.py` lists every such call with its call chain (it reads the assemblies Unity last compiled). Presentation the simulation triggers is posted with `Core.Systems.SimulationThread.PostToMain`; an event only UI listens to is raised through it (`RaiseLinesChanged`...). Scratch native memory in simulation code is `Core.Systems.TempMemory.Allocator`, never `Allocator.Temp`.

### Checking against real HOI4

Mechanics should match real HOI4 data, not only the defines. `Tools/reference/` measures the real game: `hoi4_reinforcement.py` (refill rates from the reference workspace's daily division snapshots), `save_dig_in.py` (entrenchment in battles from a plain-text save), `wiki_text.py` (text of a wiki page saved as HTML), `hoi4_supply.py` (supply ratio dynamics, organisation cap and attrition from a recording's daily division blocks), `hoi4_production_modifiers.py` (factory output multiplier, efficiency cap and start efficiency over a game from the daily country blocks' production lines, beside the techs and laws that moved them), `hoi4_experience.py` (army experience over a game from the daily country blocks: HOI4's own daily gain from exercises against the exercising divisions and the army size, and the rest of each day's change). The reference workspace (`D:\Stuff\Coding\hoi4`, read its `CLAUDE.md`) has recordings of real games: daily division snapshots, battles, country figures, production output. Whole-game benchmark: `python Tools/benchmark/compare.py HOI4_REC [OUR_REC]` sets one of our observer runs against a hoi4-recorder observer recording of the same years (speed per game day, wars, countries gone and new, governments and factions, the majors' factories, divisions, manpower and states, maps at milestone dates, battles) as `Recordings/benchmark/*.html`; both recorders write `world.tsv` (every country daily) and `states.tsv` in the same columns. `Tools/manpower_pools.py` prints our starting manpower pools, `Tools/hoi4_modifiers.py` a country's start modifiers (ideas and technologies, summed like the game's `Hoi4Modifiers`), `Tools/equipment_outlook.py` each country's equipment shortfall, stockpile and production.

### Tests

The engine's tests use the Unity Test Framework (`Assets/Archon-Engine/Scripts/Tests`, `Scripts/Map/Tests`) and run from the Test Runner window. The game layer has no tests. The `.csproj` and `.slnx` files are Unity-generated and gitignored.

## Git

- If the engine changed, commit inside `Assets/Archon-Engine` first, then commit the outer repo (which includes the submodule pointer bump).
- Never push without the user's explicit OK, and ask again each time.
- Don't create or update `.meta` files: Unity writes them itself when it imports a file (they are tracked, so commit the ones it made with their files).
- Keep the local fullscreen editor addon (`Packages/com.mibdev.fullscreen-editor/`, already gitignored) and its entry in `Packages/packages-lock.json` out of commits.
- Commit messages are short imperative summaries such as "HOI4 rivers" or "HOI4 day/night with city lights".
