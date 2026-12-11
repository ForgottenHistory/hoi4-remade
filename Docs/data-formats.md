# Data formats

This is a remake, not a port: we do not read HOI4's files at runtime. `Tools/hoi4_convert.py` reads the HOI4 install once and writes everything the game needs into `Hoi4Data/`, in formats that suit this project. The game and the engine only ever read `Hoi4Data/`.

`Hoi4Data/` is derived from the HOI4 install: it is gitignored and must never be committed or shared.

## Why not Paradox formats

- **Paradox script** (`.txt`: `key = { ... }`) has no standard parser, no (official) tooling and several dialects. One small parser for it lives in the converter (`parse_pdx`) and nowhere else.
- **DDS / TGA** images need decoders; the game loads PNG.
- **Scripted logic** in Paradox script (triggers, effects) is dated and awkward to write. Ours is Lua, which is common, well tooled, and written well by AI assistants, which is how most of this project's code and content is written.

The rule for a new kind of data: pick the format below that fits, convert to it in the converter, and add a row here.

## The formats

| Format | Used for | Read by |
|---|---|---|
| **JSON5** (`.json5`) | All structured data: definitions, start values, UI layout numbers | `Json5Loader` (engine), into `JObject` |
| **Lua** (`.lua`) | Scripted content: logic the game calls (focus trees, events, decisions) | The engine's `ScriptEngine`, through the game's `Hoi4Script` |
| **PNG** (`.png`) | Every image: map data, terrain, UI sprites, flags, icons | Engine map loaders, `Hoi4Sprites` |
| **CSV** (`.csv`) | Flat tables keyed by province: definitions, adjacencies, centres | Engine loaders and small game readers |
| **YAML** (`.yml`) | Localisation text, in the engine's layout | Engine `LocalizationManager` |
| **TSV** (`.tsv`) | Session recordings (output, not input) | `Tools/recorder/*.py` |
| **TTF** (`.ttf`) | Fonts (OFL, from `Tools/fonts/`) | Map labels, UI |
| **glTF** (`.glb`) | 3D models: meshes, skeletons, animations | The engine's model loader |

### JSON5

Data, never logic. Comments allowed, so every generated file starts with a line saying what made it and from what. Files the engine defines keep the engine's names and layout (`Assets/Archon-Engine/Template-Data` is the reference). Files only the game reads are prefixed `hoi4_`.

| Where | What |
|---|---|
| `map/default.json5`, `terrain.json5` | Engine map setup and terrain types (with HOI4 combat width and attack penalty) |
| `map/hoi4_regions.json5` | States, strategic regions, impassable states, capitals |
| `map/hoi4_state_data.json5` | Building definitions and state categories; per state: category, population, buildings, resources, victory points, cores, continent |
| `map/hoi4_railways.json5`, `hoi4_ports.json5`, `hoi4_river_crossings.json5`, `hoi4_weather.json5` | Supply network, naval bases, river crossings, weather zones |
| `map/hoi4_victory_points.json5` | Victory point map icons (`Hoi4VictoryPointIcons`): each victory point's spot (`map/unitstacks.txt` type 38: x, y down, height) and its names (`VICTORY_POINTS_<id>` and the holders' own, `GER_VICTORY_POINTS_692`). Beside it `gfx/map/victory_points/strip.png` (the 20 icons) and HOI4's bitmap font `gfx/fonts/hoi_20bs.fnt` with its page `hoi_20bs.png` |
| `map/visual_style.json5` | Shader parameters. Master copy: `Tools/hoi4_visual_style.json5`; this copy is hot reloaded in play mode |
| `common/countries/*.json5`, `history/provinces/*.json5` | Engine country and province files. The country list ends with the first 20 of HOI4's dynamic tags (`D01`...), countries with no land or history that a civil war gives the split-off side (`Hoi4CivilWars`) |
| `common/hoi4_technologies.json5` | Tech tree: costs, positions, links, modifiers, AI weights |
| `common/hoi4_ideas.json5` | Ideas and laws with their category (slot), name, picture and modifiers (the starting ones, every law, every idea a focus names); a law also has its political power `cost`, `order` (its place in HOI4's files: the slot's list order) and `level` |
| `common/hoi4_country_economy.json5`, `hoi4_country_stats.json5` | Per country: research slots, laws, starting ideas; stability, war support, population, ideology |
| `common/hoi4_politics.json5` | Per country: the ruling ideology and each ideology's popularity (shares adding up to 1), party names, the country's name under each ideology, the leader under each ideology, the starting faction, election dates; `ideologies`: each ideology's name, colour, and whether it hosts governments in exile or collaborates |
| `common/hoi4_diplomacy.json5` | Diplomacy (`Tools/hoi4_diplomacy.py`, `Docs/diplomacy.md`): the NDiplomacy defines it uses; per ideology its rules, war and faction tension impact, tension thresholds and generic faction names; war goal types (justification cost, expiry, threat, script only, what they take); autonomy levels; opinion modifier types; faction templates; the 1936 start (factions, subjects with autonomy, guarantees, pacts, military access, wars, war goals, opinion modifiers, `set_rule` changes) |
| `common/hoi4_cosmetic.json5` | Cosmetic tags (`Hoi4Cosmetic`): every tag history or a script sets with `set_cosmetic_tag`, with its own names (plain, definite, adjective, per ideology) and map colour from `common/countries/cosmetic.txt`; the start's (`RAJ` wears `RAJ_UK`, the British Raj); the own colour of countries whose start cosmetic tag recolours them. Their flags are written as `COS.png` and `COS_ideology.png` beside the countries' own |
| `common/hoi4_idea_categories.json5` | The political screen's idea categories with their slots (laws, advisors, organisations), and which categories hold national spirits |
| `gfx/leaders/TAG_ideology.png` | The portrait of a country's leader under an ideology |
| `gfx/interface/ideas/*.png` | The pictures of laws and national spirits (an idea's `picture` in `hoi4_ideas.json5`) |
| `gfx/interface/politics/*.png` | The political screen's sprites |
| `common/hoi4_officer_corps.json5` | The Officer Corps screen's modifier cells per section (army, navy, air, special_forces): the modifier, its name and description, the base value it is shown on top of, how the number is written and which way is good (`Tools/hoi4_officers.py`) |
| `gfx/interface/officers/*.png` | The Officer Corps screen's sprites: the window's, `mod_<modifier>.png` (a cell's icon), `spirit_icon_<n>.png` and `doctrine_<grand doctrine>.png` |
| `gfx/interface/doctrines/*.png` | The doctrine view's sprites: the window's, `tab_<folder>_<n>.png`, `icon_<doctrine>.png` (a grand doctrine's or subdoctrine's picture) and a track's `track_<id>_bg.png`, `track_<id>_icon_<n>.png` and `track_<id>_decor_<n>.png` (`Tools/hoi4_doctrines.py` `write_gfx`, read by `Hoi4DoctrinePanel`) |
| `common/hoi4_focus_view.json5` | The focus screen's text: every focus's name (scripted localisation resolved, per ideology where it differs; `{ROOT_NAME}`, `{ROOT_PLAIN}`, `{ROOT_DEF}`, `{ROOT_ADJ}` stand for the country's own names), each focus's description the same way, the search filters (priority, name), the icon shown for a focus whose icon is chosen by triggers |
| `gfx/interface/focus/*.png`, `gfx/interface/focus/goals/*.png` | The focus screen's sprites (the tree and the detail window) and every focus icon (by GFX name) |
| `common/hoi4_event_texts.json5` | The texts events show (titles, descriptions, option names) by localisation key, resolved like the focus names; `{FROM_NAME}`, `{FROM_DEF}`... stand for the sender's names |
| `gfx/interface/events/*.png`, `gfx/interface/events/pictures/*.png` | The event window's sprites and every event picture (by GFX name) |
| `common/hoi4_decision_texts.json5` | The names and descriptions of decisions and categories and their custom cost texts, resolved like the event texts (`{FROM_...}`: the decision's target) |
| `gfx/interface/decisions/*.png`, `gfx/interface/decisions/icons/*.png` | The events and decisions panel's sprites and every decision icon, category icon and category picture (by GFX name) |
| `gfx/interface/loading/*.png`, `gfx/interface/loading/pictures/*.jpg`, `gfx/interface/loading/tips.json5` | The loading screen: its frame textures, HOI4's loading pictures (JPEG: decoded fast while loading) and the `LOADING_TIP_N` quotes |
| `common/hoi4_game_rules.json5` | Each game rule (`rules`): its default, options in order with text, description and DLC, name, groups, and `uses` (how often the converted scripts ask it); plus `historical_focus`, HOI4's game setup option. `Hoi4GameRules` keeps the options chosen |
| `common/hoi4_ai.json5` | The AI's tuning values (thresholds, ratios, cadences; `Hoi4AIDefines`). Master copy: `Tools/hoi4_ai.json5`; this copy is hot reloaded in play mode |
| `common/hoi4_commanders.json5` | Per country its land commanders at the start: id, name, rank (field marshal or general), skill, attack, defense, planning, logistics, traits, advisor role (slot, ledger) |
| `common/hoi4_leader_traits.json5` | What land commanders' skills and traits do: the experience per skill level, one level's modifiers per skill, and every land trait (kind, personality, skill bonuses, level-up weights, modifier, field marshal and corps commander blocks, own modifiers) |
| `common/hoi4_commanders.lua` | The commanders' role `visible` triggers as Lua (`commander { tag, id, visible = function(c) }`): who is there for the country |
| `gfx/leaders/army/*.png` | The commanders' army portraits (by character id) and HOI4's unknown leader and field marshal |
| `gfx/leaders/advisors/*.png` | Advisors' small portraits (by character id: `portraits.army.small`, else `civilian.small`), for the political screen's slots and the advisor window |
| `gfx/interface/armies/*.png` | The army bar's cards (armies, army groups) and the army header's sprites |
| `gfx/interface/leaderselect/*.png` | The commander picker (`unitleaderwindow.gui`): window, entry backgrounds, buttons, sort buttons, advisor role icons |
| `gfx/interface/traits/*.png` | The land commanders' trait icons (`GFX_trait_<name>`) |
| `common/hoi4_texts.json5` | HOI4 texts the game shows that the engine's localisation doesn't hold: screen labels, the effect templates (`EFFECT_*`), technology category and building names, and the tooltip texts focus and event scripts list (`custom_effect_tooltip`). HOI4's markup is kept (`§Y...§!` colours, `$FIELD\|format$` fields); `Hoi4Text` turns it into rich text |
| `common/scripted_loc.lua` | HOI4's scripted localisation (`defined_text`) the converted texts call, as `defined_text(name, { {trigger, key, text} })` (`Tools/hoi4_scripted_loc.py`). Bracketed code the converter can't settle (texts that depend on the game, leaders, capitals, variables like `[?Root.party_popularity@communism\|%0G]`) is left in the texts and filled by `Hoi4Loc` when shown |
| `common/scripted.lua` | HOI4's scripted effects and triggers the converted scripts call, as `scripted_effect(name, function(c, from) ... end)` and `scripted_trigger(...)` (`Tools/hoi4_scripted.py`); the game makes each a method of every scope type |
| `common/on_actions.lua` | HOI4's on_actions as `on_action(hook, { effect = function(c, from), events, random_events })`, one call per block, a further call per extra `random_events` block (`Tools/hoi4_on_actions.py`); `Hoi4OnActions` runs on_startup and the periodic hooks and gives the rest to the systems that fire them |
| `common/tag_aliases.lua` | HOI4's tag aliases as `tag_alias(tag, { original_tag, targets, variable, event_target, trigger = function(c), score = function(c) })` (`Tools/hoi4_tag_aliases.py`); `Hoi4Script` resolves them when a script names the tag |
| `common/hoi4_dynamic_modifiers.json5` | Every dynamic modifier by name: its modifier keys with a number or the name of the variable holding the value (`Hoi4Script.Dynamic` applies a country's with its variables, `Hoi4Script.StateDynamic` a state's with the state's variables or its `scope` country's) |
| `common/hoi4_modifier_text.json5` | How each modifier is shown: its name and its number in HOI4's `$VALUE\|format$` flags (HOI4's own where a `<key>_tt` text writes one, else a guess) (`Hoi4ModifierText`) |
| `common/hoi4_characters.json5` | Every character (name, roles: country leader by ideology, advisor slot and idea token, commander), leader and advisor traits with names and modifiers, sub-ideologies' groups and names, advisor slots' names, and per country its start: recruited characters, leader, hired advisors (`Tools/hoi4_characters.py`, read by `Hoi4Characters`) |
| `common/hoi4_doctrines.json5` | Doctrine folders (with the colour frame of the doctrine view's sprites), tracks (mastery multiplier and what counts), grand doctrines and subdoctrines (experience cost, tracks, xor, rewards with their mastery) with what each gives (modifiers, unit stat blocks, tactics, equipment bonuses), per country the doctrines it starts with, and `texts`: the names the tooltips word them with (tactics, sub-units and categories, equipment, stats, terrain) (`Tools/hoi4_doctrines.py`, read by `Hoi4Doctrines`) |
| `common/ai_strategies.lua` | HOI4's AI strategies that steer war (`common/ai_strategy`'s conquer, declare_war, antagonize) as `ai_strategy(name, { tags, allowed, enable, abort, abort_when_not_enabled, plans = { {type, tag, value} } })` (`write_ai_strategies` in the converter); `Hoi4DiplomacyAI` turns them on and off and justifies and declares by them |
| `common/ai_strategy_plans.lua` | HOI4's AI strategy plans (`common/ai_strategy_plans`), each country's course, as `ai_strategy_plan(name, { tags, allowed, enable, abort, weight, focuses = {...}, focus_factors, research, ideas, traits = { [key] = factor }, strategies = { {type, tag, value} } })` (`write_ai_strategy_plans`); `Hoi4StrategyPlans` turns them on and off, the focus AI follows them |
| `common/ideas.lua` | The ideas' `on_add` / `on_remove` effects, and what choosing a law needs: `allowed`, `visible`, `available` with their C# gates, `available_tt` and `ai` (`ai_will_do`), one `idea_scripts(name, {...})` call each (`write_idea_scripts` and `law_fields` in the converter; `Hoi4Script.Ideas`, `Hoi4Laws`) |
| `common/advisors.lua` | What hiring each advisor needs, by idea token, written like a law's: `advisor(token, { allowed, visible, available, their gates, available_tt, ai })` (`Tools/hoi4_characters.py`; `Hoi4Advisors`) |
| `common/doctrines.lua` | The doctrines' scripted parts: `available` / `visible` triggers (`available_tt`: its lines for the tooltip), `ai_will_do` weights and effect blocks, one `doctrine_scripts(id, {...})` call each (`Tools/hoi4_doctrines.py`) |
| `common/hoi4_equipment.json5`, `hoi4_tank_designs.json5` | Equipment catalogue (with the variant upgrades and the countries' short names) and tank designs (chassis, modules, upgrades, AI designs, and the designer screen's names, experience costs and slot places) |
| `common/hoi4_ship_designs.json5`, `hoi4_navy.json5` | Ships (Man the Guns, `Tools/hoi4_ships.py`): hulls, modules, ship types and every country's ship designs with their stats; each country's 1936 fleets, task forces and ships from the naval OOB its history runs (`set_naval_oob`), and its convoys (`set_convoys`) and ships under construction (`add_equipment_production` of a ship hull); the convoy (`common/units/equipment/convoys.txt`) as the design and ship type `convoy`; the technologies' hulls and modules, the modules only special projects unlock, the ship name groups (`common/units/names_ships`) and the AI's naval design groups (`common/ai_equipment`) |
| `common/hoi4_dlc.json5` | The DLC counted as not owned (everything after Expansion Pass 1; master list: `Tools/hoi4_dlc.py`), for the game's `has_dlc` |
| `common/hoi4_static_modifiers.json5`, `hoi4_landmarks.json5` | Stability modifiers, landmark buildings |
| `units/*.json5`, `history/units/*.json5` | Sub-unit types; the 1936 armies |
| `gfx/**/**.json5` | Sprite sheets' frame tables and UI layout numbers taken from HOI4's `.gui` files |

Conditions that are simple data (a technology's AI weight modifiers) stay in JSON5 as nested lists the game compiles into its own trigger nodes (`Hoi4ResearchAI`). Anything with effects, scopes or loops goes to Lua instead.

### Lua

Logic. `Tools/hoi4_focus.py` translates `common/national_focus/*.txt` into `common/focus/*.lua`, one file per HOI4 file; its docstring has the full translation rules. A file is a list of calls that register content:

```lua
focus {
  id = "political_effort",
  icon = "GFX_goal_generic_demand_territory",
  x = 19,
  y = 0,
  cost = 10,
  filters = { "FOCUS_FILTER_POLITICAL" },
  available = function(c) return c:has_war(false) end,
  reward = function(c)
    c:add_political_power(120)
  end,
}
```

Conventions:

- **Fields are data or functions.** Plain values (`id`, `cost`, `x`) are read once. Functions take the country `c` and are kept and called later: triggers return whether they hold (`available`, `bypass`), effects do things (`reward`), `ai` returns a weight.
- **Scopes are objects**, triggers and effects are their methods, named as in HOI4 with a few renames: `c:has_government("fascism")`, `s:owner()`, `country("SOV")`, `state(64)`.
- **Arguments:** `no` is `false` (`c:has_war(false)`), a comparison is the operator then the value (`c:num_of_factories(">", 50)`), a block is a table.
- **Shown triggers** use `all(...)`, `any(...)`, `none(...)`, so every line is evaluated and a tooltip can tick each one. Inside effects it is Lua's own `and`, `or`, `not`.
- **Iterators:** `c:any_owned_state(function(s) ... end)`; `for _, s in ipairs(c:owned_states()) do`; `local s = c:random_owned_state(function(s) ... end)` then `if s then`.
- **No state in Lua.** Flags, variables and anything else that must be saved go through methods into C# state. Scripts do no simulation arithmetic: they pass numbers to methods.
- **Triggers asked often are also data.** Beside a decision's, category's, law's or advisor's trigger function the converter writes the same trigger as a table (`visible_tree = { "all", { t = "has_government", v = "fascism" }, { scope = "FROM", ... }, ... }`: `hoi4_focus.data_tree_field`), and each scripted trigger gets its table as a third argument. `Hoi4Trigger` answers it in C# and calls the function only when the table can't tell (a trigger, iterator or scope C# doesn't answer yet).
- **Everything is translated, by shape.** The translator does not know what the game implements. A method the game lacks returns false and is noted once in the recording (`script` / `missing` in `notes.tsv`); that list is the work still owed in `Assets/Game/Scripts/Scripting/Hoi4Script*.cs`.

Events (`Tools/hoi4_events.py`, `events/*.txt` to `common/events/*.lua`) use the same rules. Their functions take
two scopes, the country that gets the event and the one that sent it, and HOI4's `FROM` is `from`:

```lua
event {
  id = "germany.60",
  kind = "country",
  title = "germany.60.t",
  desc = "germany.60.d",
  picture = "GFX_report_event_german_troops",
  triggered_only = true,
  options = {
    {
      name = "germany.60.b",
      ai = function(c, from) ... return w end,
      effect = function(c, from)
        country("ENG"):fire_event("germany.62", { hours = 2 })
        c:add_opinion_modifier { target = "GER", modifier = "protest_action" }
      end,
    },
  },
}
```

Decisions (`Tools/hoi4_decisions.py`, `common/decisions` to `common/decisions/*.lua`: `decision_category { }` and `decision { }`) follow the same rules; their `from` is the decision's target. `categories.lua` also carries what the countries' history starts with: missions, variables, and `start_effect(tag, function(c) ... end)` for history effects no data file holds (`create_dynamic_country`, flags and variables set inside scopes or ifs), which `Hoi4OnActions` runs on the first day before on_startup.

A title, description or picture chosen by triggers is a list instead (`titles = { { text = key, when = function(c, from) ... end } }`).

The generated files are meant to be readable and hand-editable, but the converter overwrites them: change the translator, or (once we write our own content) keep hand-written scripts in files the converter does not produce.

### PNG

All images are converted from DDS/TGA to PNG. The engine caches decoded map images next to them (`*.pixels`, `*.adjacency`, `*.borders`); delete those or rerun the converter after changing a map image.

- `map/provinces.png`, `terrain.png`, `heightmap.png`, `rivers.png`, `world_normal.png`: map data. Data textures must be loaded **linear**, not sRGB.
- `gfx/map/`: terrain atlases, colormaps, snow, mud, ice, water, borders, rails, ports.
- `gfx/interface/<screen>/`: UI sprites per screen, with a `.json5` beside them where a sheet has frames.
- `gfx/counters/`, `gfx/maparrows/`: unit counters and movement arrows.

### glTF

HOI4's binary `.mesh` and `.anim` files (Paradox's "@@b@" tree, read by `Tools/pdx_asset.py`) become glTF 2.0 binaries, an open standard that Blender and other viewers open: one `.glb` per HOI4 `pdxmesh`, with its meshes, its skeleton as nodes in the bind pose, and as animations the clips its entities use, named by HOI4's animation id and sampled every frame. Textures stay beside it as PNG, referenced by URI (`baseColorTexture`, `normalTexture`; the specular map and HOI4's shader name in the material's `extras`). HOI4's data is left-handed with Y up and its figures face -Z: the converter mirrors Z into glTF's right-handed axes, and a Unity reader mirrors X back, so the figure faces +Z. `python Tools/hoi4_models.py --check ENTITY` poses a model from the `.glb` and from the HOI4 files and compares them.

- `gfx/models/<folder>/<pdxmesh>.glb` and its `*.png`
- `gfx/models/entities.json5`: HOI4's entities (gfx/entities/*.asset, clone chains resolved): model, scale, states (clip, chance, loop, blend, speed, next state) and attachments (slot, joint, entity).
- `gfx/models/frame/`: the map frame (the metal strips past the map's north and south edges, the logo): a static `.glb` per mesh with its `*.png`, and `frame.json5` with each piece's model, position and scale in HOI4 world units (from `map/ambient_object.txt`'s `frame_border*` types).

### CSV

`map/definition.csv` (province id to colour, the engine's format), `adjacencies.csv` (straits, impassable borders and the canals: special links), `hoi4_province_centres.csv`, `hoi4_impassable_borders.csv`. Use CSV only for wide flat tables with one row per province; anything nested is JSON5.

### Recordings (TSV)

Not input data: what the game writes while it runs, to `Recordings/<stamp>_<TAG>/` (gitignored). One file per table, tab separated, starting with `tick` and `date`. See "Session recordings" in `CLAUDE.md`.

## Where each HOI4 source goes

| HOI4 | Ours |
|---|---|
| `map/*.bmp`, `definition.csv`, `map/strategicregions`, `history/states` | `map/*.png`, `map/*.csv`, `map/hoi4_*.json5`, `history/provinces/` |
| `common/countries`, `history/countries` | `common/countries/`, `common/hoi4_country_*.json5` |
| `common/technologies`, `common/ideas`, `common/units` | `common/hoi4_technologies.json5`, `hoi4_ideas.json5`, `units/` |
| `common/buildings`, `common/state_category` | inside `map/hoi4_state_data.json5` |
| `history/units` (orders of battle) | `history/units/` |
| `common/national_focus` | `common/focus/*.lua` |
| `events` | `common/events/*.lua`, `common/hoi4_event_texts.json5` |
| `common/decisions` (and the missions, variables and effects `history/countries` starts with) | `common/decisions/*.lua`, `common/hoi4_decision_texts.json5` |
| `common/scripted_localisation` (the defined texts the texts call) | `common/scripted_loc.lua` |
| `common/scripted_effects`, `common/scripted_triggers` (the ones scripts call) | `common/scripted.lua` |
| `common/dynamic_modifiers` | `common/hoi4_dynamic_modifiers.json5` |
| `common/on_actions` | `common/on_actions.lua` |
| `documentation/modifiers_documentation.md`, modifier names and `_tt` texts | `common/hoi4_modifier_text.json5` |
| `common/characters`, `common/country_leader`, `history/countries` (`recruit_character`, `create_country_leader`, `activate_advisor`); advisor roles also as ideas in `hoi4_ideas.json5`, with their traits' modifiers | `common/hoi4_characters.json5`, `common/advisors.lua` |
| `common/doctrines` (folders, grand doctrines, tracks, subdoctrines), `history/countries` (`set_grand_doctrine`, `set_sub_doctrine`, `add_mastery`) | `common/hoi4_doctrines.json5`, `common/doctrines.lua` |
| `common/game_rules` | `common/hoi4_game_rules.json5` |
| `common/ai_strategy_plans` | `common/ai_strategy_plans.lua` |
| `common/characters` (the land commanders `history/countries` recruits) | `common/hoi4_commanders.json5`, `gfx/leaders/army/`, `gfx/interface/traits/` |
| `common/unit_leader` (skill levels and land traits) | `common/hoi4_leader_traits.json5` |
| `interface/*.gui`, `*.gfx`, `gfx/**/*.dds` | `gfx/**/*.png` and layout `.json5` |
| `gfx/entities/*.asset`, `*.gfx` (entities, pdxmeshes), `gfx/models/**/*.mesh`, `*.anim` (the land units' and what they attach) | `gfx/models/**/*.glb`, `gfx/models/entities.json5` |
| `map/ambient_object.txt` (`frame_border*`), their pdxmeshes in `gfx/entities/mapitems.*` | `gfx/models/frame/*.glb`, `gfx/models/frame/frame.json5` |
| `localisation/english/*.yml` | `localisation/english/*.yml` (country, state and province names); other names are written into the JSON5 that uses them |
