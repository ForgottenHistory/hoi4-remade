# HOI4 Remade - Current Features

**Last Updated:** 2026-11-30

One line per feature. The details are in the code, `Docs/` and the prototypes under `Tools/prototypes/`. The goal is to stress-test Archon-Engine, not to ship a game, so big visual wins come before exact HOI4 fidelity.

**Not implemented:** laws and advisors (shown, not changeable), strategic resources and trade, doctrines, command power, commander traits gained in play, air and navy (the sea is open to everyone), naval invasions, the diplomacy screen (diplomacy works, through commands, scripts and the AI), volunteers and lend-lease, conditional surrender, saving and loading HOI4 state, multiplayer in practice.

---

## Map

- **Terrain** - HOI4 terrain atlas blended per pixel, tinted by the colormap, lit with specular
- **Coasts and water** - Smooth heightmap coasts, port of HOI4's water shader
- **Map modes** - Political (F1), terrain, diplomatic (from the diplomacy panel), supply (F4)
- **Borders** - Smooth mesh borders with HOI4 textures and classes (sea, country, state, impassable, province)
- **Rivers** - HOI4 river texture, width by level, frozen under snow
- **Labels** - Country names on the capital's territory; state names when zoomed in while placing buildings
- **Atmosphere** - Haze and lit volumetric clouds
- **Day/night** - Sun cycle with HOI4 city lights
- **Weather on the map** - Snow cover, mud and sea ice from HOI4's shaders; rain and snowfall when zoomed in (weather clouds and fog switched off for now)
- **Outlines** - Selected province with glow, its state in a lighter outline; no hover highlight, like HOI4
- **Railways, ports, sea routes** - Rail track by level, naval base anchors, convoy ships on sea supply routes
- **Visual style tuning** - Hot reloaded from `Hoi4Data/map/visual_style.json5`, master copy in `Tools/hoi4_visual_style.json5`

## Units

- **1936 armies** - HOI4's order of battle with HOI4 division names; the game starts 1 January 1936
- **Counters** - One per country per province: plate, icon, flag, bars, count, action icons (rail too), army colour, battle bubbles, low supply crates, exercise cog, attrition skull
- **Selection and orders** - Click and box select, move (right-click), halt (H), move arrows along the route
- **Movement** - Hourly, HOI4 speed, terrain, river and infrastructure modifiers; access rules, straits and impassable borders
- **Strategic redeployment** - By rail (B, or the button by the division count): HOI4's rail and infrastructure speeds, routes along railways, organisation held at 10%, off the train before contested land or the sea; plan marches of 8+ provinces go by rail; HOI4's movement icons in the division list
- **Naval transfer** - Between friendly ports over any water (no navy yet, so nothing intercepts it)
- **Impassable land** - Goes to whoever holds most of its border, as in HOI4
- **Combat** - Province-to-province battles from HOI4 equipment stats, combat width and reserves, terrain, rivers, straits, battalion terrain modifiers, entrenchment, planning
- **Retreat, overrun, occupation** - Broken divisions retreat or are destroyed; captured land changes controller; stranded divisions go home
- **Manpower and equipment** - Manpower pools, per-archetype stockpiles with equipment versions, upgrades, 10% daily reinforcement
- **Division stats** - From the equipment versions held plus technology unit bonuses
- **Tank designs** - Chassis, modules and upgrades with HOI4 stats; history designs; the AI designs from `ai_equipment`
- **Exercises** - Experience gain up to Regular, with HOI4's org and attrition cost

## Armies and Battle Plans

- **Armies and army groups** - Army cards with colours, field marshals over army groups, an army header over the division list
- **Commanders** - Generals and field marshals from HOI4 characters, the commander picker with promotion, sorting and search
- **Commander effects** - Skills (attack, defence, planning, logistics) and traits (terrain, unit type, dig-in, doctrines) apply to the army's divisions; field marshals pass on half; bonuses fall off past 24 divisions
- **Commander experience** - Generals and field marshals gain experience in battle with HOI4's formula and level up with weighted skill points; AI armies get generals
- **Front lines** - Per border stretch, partial lines by dragging, split per pocket, retraced as land changes hands
- **Offensives** - Drag over targets, arrows from the front, broad-front advance when executed, planning bonus
- **Fallback lines and area defence** - HOI4's fallback line and garrison order for chosen states
- **Plan tools** - Assign, unassign, delete, line labels along the front

## Economy

- **Production** - Military factories from owned states, prioritised lines, per-factory efficiency, switching equipment with retention, HOI4 production screen
- **Construction** - Civilian factories after consumer goods, shared slots, the queue with infrastructure speed-up, naval bases, supply hubs and railways placed on the map, HOI4 construction screen
- **Modifiers** - Ideas, laws, technologies, landmarks and stability summed like HOI4
- **Research** - Slots, HOI4 speed and ahead-of-time penalty, saved research, tech bonuses, research screen and tech tree (checked against a real game)
- **Recruit and deploy** - Training lines per order, manpower up front, equipment sharing with reinforcement, deploy location, series amounts, templates window
- **Division designer** - HOI4 grid, divisional and regimental support, stats matching HOI4's designer, experience cost (shown, not charged), saving updates divisions
- **Tank designer** - Chassis, modules, upgrades, variant window, rename and remove

## Politics, Focuses, Events and Decisions

- **Politics** - Political power, party popularity with drift, ruling party, stability, war support, world tension, army/navy/air experience
- **Political screen** - Leader, national spirits, parties and pie, laws and idea slots, the running focus
- **Scripting** - Focus trees, events and decisions converted to Lua and run in the game's script world; missing triggers and effects are reported and return false
- **Effect text** - Effects describe themselves with HOI4's tooltip templates
- **National focuses** - Progress with saved days, prerequisites, exclusives, bypasses, cancelling, hidden branches, game rule defaults, AI picks by weight
- **Focus screen** - HOI4's tree with links, exclusive markers, filters, search and zoom; detail window; National Focus Completed popup
- **Events** - Fired with delays, FROM, AI options, HOI4's event window with option effects
- **Decisions** - Categories, targeted decisions, costs, timers, missions, AI picks; HOI4's events and decisions panel

## Supply and Weather

- **Railways and hubs** - HOI4's 1936 rail network and hubs, conversion after capture, connection to the capital, capacity
- **Supply** - Hub supply flowing through provinces, state supply pools, division supply ratios (checked against HOI4 tooltips and a real game)
- **Low supply** - Combat, organisation, speed, reinforcement and attrition penalties
- **Sea supply** - Ports supplied by sea from connected ports, one route at a time
- **Supply map mode** - HOI4's supply colours, rail arrows, hub icons
- **Weather** - Per strategic region events, province temperature, snow and mud, with HOI4's effects on supply, speed, attack and attrition

## Diplomacy

- **Start** - HOI4's 1936 factions (Allies, Axis, Comintern), 18 subjects with autonomy levels, guarantees, access and the Italian-Ethiopian war, checked against a real game's start
- **Wars with sides** - Leaders, war goals, joining; the defender's faction, overlord and guarantors join, the attacker's faction gets calls to arms
- **War goals** - Justification with HOI4's days and political power (measured against a real game), tension building up, expiry
- **Factions** - Create, invite, ask to join, leave, kick, dismantle, leader succession; members are allied (access, ports)
- **Subjects** - Puppets and autonomy levels, following the overlord into its wars and faction; annexation
- **Pacts** - Guarantees (with cost and tension limit), non-aggression pacts (expiry), military access
- **Opinion** - One-way opinion modifiers by type, decaying and timed
- **Rules** - Ideology tension limits and rules (democracies), country rules, the AI's answers by HOI4's defines
- **Cosmetic tags** - HOI4's names, flags and colours a country goes by (the British Raj, Mandatory Palestine); set and dropped by scripts, the map and its label follow
- **Scripts** - Declaring war, war goals, factions, puppets, annexation, guarantees, opinion and their triggers; effect texts
- **Commands** - Every action as a command for the player and the AI; requests to the player wait for an answer

## War and Peace

- **War participation and surrender** - HOI4's participation points and surrender progress from victory points
- **Capitulation** - Divisions disband, land goes to the winner, a peace conference opens; beside a major that fights on, the country waits occupied until its side loses
- **Peace conference** - Take State with HOI4 costs, HOI4's conference screen, AI winners take what they control
- **World tension** - From wars (by war goal and ideology), factions, guarantees and justification, decaying, raising war support

## AI

- **War AI** - Theatres, budgets and 24-division armies holding front sections; reserves shipped by sea; supply caps; long marches by rail (see `Docs/ai-layers.md`)
- **AI defensive stance** - a landmass whose divisions' power is under 0.6 of the enemy's near it (back above 0.85) holds a chosen line instead of the border: a minimum cut over its land by terrain, rivers, victory points and factories, the main line keeping the most victory points its divisions hold above the surrender limit; divisions per line province by need from both armies' stats and the enemy massing there, critical cities stacked; held as AI fallback lines; attacks only to take back land inside it; chosen again when a quarter is lost or after 28 days (`Hoi4BattlePlans.AIDefence`, notes `ai_defence`)
- **AI offensives** - HOI4's force concentration: per attacking theatre a target (supply hub, port, victory points, capital) along the cheapest path by terrain, rivers, forts and rail; freshness, activation, at most 4; drawn with HOI4 > Show AI Plans
- **Attacks** - Daily, from the line, odds-based, with reserves; along an active offensive's path first (uneven fights only there); called off when going badly; pockets break out
- **Other AI** - Production, construction, recruitment, army templates and production plan, research (HOI4's weights), tank designs, focuses, decisions, event options
- **War declarations** - Stress test without war goals, off by default, F8 toggles it; wars from focuses, events and decisions
- **Deterministic** - Seeded dice, same commands as the player

## Simulation

- **Commands** - Every player and AI decision goes through `TryExecuteCommand`
- **Fixed-order tick** - Hourly combat and plans, daily systems, AI reviews spread over the day's hours
- **Determinism** - Fixed-point maths, id-ordered loops, adjacency-based fronts, host-only AI
- **Loading screen** - HOI4's loading screen with phases; loading spread over frames with the engine's frame budget
- **Performance** - Profiler markers per system, first-day work moved into loading, throttled counter redraws
- **Session recordings** - Every editor play session to `Recordings/` (divisions, battles, commands, notes, perf); read with `Tools/recorder/`
- **Scene guard** - Game registrations only run in HOI4 scenes

## UI

- **Pattern** - UXML + USS + C# presenter and view; HOI4 sprites loaded at runtime from `Hoi4Data`, none in the project
- **Screens** - Top bar, state panel, division panel, army cards, battle plan window, diplomacy panel, production, construction, research, tech tree, recruit and deploy, division and tank designers, political screen, focus tree, events and decisions, event window, peace conference, loading screen
- **Details** - HOI4 scrollbars, the Oswald font, the mouse wheel scrolls panels instead of the map

## Data and Tools

- **Converter** - `python Tools/hoi4_convert.py` turns the HOI4 install into an Archon data directory, with its own Paradox-script parser; formats in `Docs/data-formats.md`
- **Script translators** - `hoi4_focus.py`, `hoi4_events.py`, `hoi4_decisions.py`
- **Build check** - `Tools/check_build.py` compiles without the editor
- **Reference tools** - `Tools/reference/` measures the real game; `manpower_pools.py`, `equipment_outlook.py`, `hoi4_modifiers.py` print ours
- `Hoi4Data/` is gitignored and derived from the user's install; never commit or redistribute it

## Known Gaps

- Combat ignores forts, night and stacking; commanders gain no new traits, and recon, speed and capture traits do nothing yet
- Offensives are broad-front only; the AI's offensives are its own (not the player's arrows), and it draws no fallback lines or area defence and never exercises
- Many triggers and effects the scripts call are still missing (see the `script` / `missing` notes); state-targeted decisions aren't offered
- Party popularity, war support and experience change little: no elections, no war support effects, no tension limits
- Laws and advisors can't be changed; decisions are the only thing that spends political power
- Construction has no repairs, conversion or forts; the construction AI builds no supply buildings
- Production has no strategic resources, trade or MIO bonuses; air and naval lines aren't converted
- Supply: no convoys or air supply, no allied hubs or rail, a lost capital doesn't move
- Weather isn't saved and has no organisation, breakthrough or dig-in effects
- Peace conferences are one turn, Take State only
- Diplomacy has no screen yet (the diplomacy panel justifies, declares and makes peace); the AI only answers and joins, it doesn't justify, invite or guarantee by itself
- Province selection doesn't persist after the state panel closes
