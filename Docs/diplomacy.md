# Diplomacy

HOI4's diplomacy as game mechanics: wars with sides and war goals, justification, factions, subjects, guarantees,
pacts, access and opinion. The functionality comes first; the diplomacy screen's UI comes later, and until then
everything is reachable through commands, scripts and the AI.

## Where things live

- **Engine** (`Core.Diplomacy`): wars as country pairs, alliances, non-aggression pacts, guarantees, military access.
  Movement, combat, supply, ports and the war AI all ask the engine, so they keep working unchanged.
- **Game** (`Assets/Game/Scripts/Diplomacy/`, namespace `Hoi4.Diplomacy`): HOI4's policy on top.
  - A **war** (`Hoi4Wars`) has two sides, each with a leader, and war goals. Every attacker is put at engine war with
    every defender; a pair stays at engine war while any war still has them on opposite sides.
  - A **faction** (`Hoi4Factions`) has a name, a leader and members. Members are engine allies of each other, which
    gives them military access, shared ports and "friendly" in combat.
  - A **subject** (`Hoi4Subjects`) has an overlord and an autonomy level (`autonomy_colony`, `autonomy_dominion`...).
    Overlord and subject are engine allies, and the subject follows its overlord into wars and its faction.
  - **Opinion** (`Hoi4Opinion`) is one-way, as in HOI4 (A's opinion of B), so it is kept in the game. The engine's
    opinion is one shared value per pair.
  - **War goals** (`Hoi4WarGoals`): justification in progress and goals held, with expiry.
  - **Civil wars** (`Hoi4CivilWars`): a revolt becomes one of HOI4's dynamic tags (`D01`...), with the original as its
    original tag. See "Civil wars" below.
- **Data**: the converter writes `common/hoi4_diplomacy.json5` (see `Docs/data-formats.md`): the 1936 start from
  `history/countries` and the rules from `common/ideologies`, `common/wargoals`, `common/autonomous_states`,
  `common/opinion_modifiers` and `common/factions/templates`.

## Rules (with sources)

### Justifying a war goal
Measured against the reference workspace's `meme_ger` recording (the daily country blocks' `timed_wargoal`):

- Days = (`generate_base_cost` + `generate_per_state_cost` x states) of the war goal type (take_state: 200 + 50 a
  state) x (1 + `justify_war_goal_time` modifier) x (1 + `WARGOAL_WORLD_TENSION_REDUCTION` (-0.5) x tension), rounded
  to 5 days, at least 10 (`MIN_WARGOAL_JUSTIFY_COST` 2 PP). Check: Germany on the Sudetenland in August 1936,
  1 state at about 8% tension: 250 x 0.96 = 240 days, as recorded (`total_cost=240`, `daily_cost=1`).
- Cost: days x `BASE_GENERATE_WARGOAL_DAILY_PP` (0.2) political power, paid up front (`pay_upfront=yes`). Check:
  Germany's political power fell by 42 for a 210-day justification (January 1938) and by exactly 5.0 for a 25-day
  one (September 1939).
- Not measured: `WARGOAL_PER_JUSTIFY_AND_WAR_COST_FACTOR` (1.5 "per nation at war with or justifying against") and
  `WARGOAL_VERSUS_MAJOR_AT_WAR_REDUCTION`. The 1941 justifications (15 and 65 days at once) say a second one costs
  more, but not how; they are left out until measured.
- Allowed when world tension is at least the country's `generate_wargoal_tension` (ideology base: democratic 1.0,
  neutrality 0.5, others none; plus its modifiers), the target is not an ally, faction member or subject, there is
  no non-aggression pact with it or its faction leader, and the ideology allows it (democracies may not justify on
  democracies: `can_declare_war_on_same_ideology = no`).
- Tension: the goal type's `threat` builds up while justifying (`WARGOAL_THREAT_MAX_TIME_RATIO` 1: full at the end).
- A justified goal expires after the type's `expire` months unless used.

### Declaring war
- Needs a war goal on the target (scripts' `declare_war_on` brings its own).
- Tension: `TENSION_CB_WAR` (10) with a justified goal, `TENSION_NO_CB_WAR` (14) without, x the ideology's
  `war_impact_on_world_tension`, x the defender's size and the time scale (`Hoi4WorldTension`).
- Who joins: the defender's subjects and faction (automatically), its guarantors (automatically, unless they also
  guarantee or are allied with the attacker), the attacker's subjects. The attacker's faction members get a call to
  arms; an AI accepts by the rules below, the player answers with a command. Joining the attacker's side adds
  `TENSION_JOIN_ATTACKER` (2).

### Factions
- Creating one needs the country rule (faction leaders at the start, focus effects); the name from a template or the
  ideology's generic names.
- Joining: world tension at least the country's `join_faction_tension` (democratic 0.8, neutrality 0.4, fascist and
  communist none), capped at 0.5 (`JOIN_FACTION_LIMIT_CHANGE_AT_WAR`) in a defensive war. Adds `TENSION_FACTION_JOIN`
  (4) x the ideology's `faction_impact_on_world_tension`.
- Leaving is not allowed while at war alongside other members. A kicked country can't rejoin for 90 days.
- If the leader leaves or is annexed, the largest remaining member (most factories) leads.

### Surrender with allies
- A country whose side still has a major or its faction's leader fighting capitulates (its army disbands) but gets no
  peace conference: its land stays occupied and it stays in the war. When every major of its side and its faction
  leader have capitulated (or the side has none left), the rest of the side capitulates too and the conferences
  follow, one loser at a time. The faction leader counts as a major (ours: the wiki names only majors, but a faction
  of minors then fell whole with its first member; the Chinese united front with Shanxi in 1938, which HOI4's doesn't).

### Guarantees, pacts, access
- Guarantee: `GUARANTEE_COST` (15) x (1 + the number it already guarantees) PP; world tension at least
  `guarantee_tension` (democratic 0.25, neutrality 0.4). Adds `TENSION_GUARANTEE` (-5) for a democracy.
- Non-aggression pact: 48 months, unbreakable for the first 12 (`NAP_*`). Then a declaration of war breaks it when
  the attacker's battalions along the shared border are at least `NAP_BREAK_FORCE_BALANCE_1` (2) times the other's,
  `_2` (1) after `NAP_FORCE_BALANCE_RULE_MONTHS` (6) more, then `_3` (0.5) (`PactBlocks`); the AI masses there
  anyway while it holds a war goal (peacetime border posts).
- Military access: asked or offered; faction members and subjects have it already.

### AI answers
From `NDefines.NAI.DIPLOMACY_*` where they exist, otherwise simple rules (`Hoi4Diplomacy.AiAccepts`). Recorded as
`diplomacy` notes (`SessionRecorder.Note`), like every other diplomatic change.
- Faction invitations and requests: a different ideology -60 (a neutral country -50 instead), a major of the same
  ideology +10, (world tension % - the tension the faction leader caused) x 0.2, -50 for a faction at war in wars it
  doesn't share, +20 when the player asks, its opinion of the asker, +30 in a defensive war; yes above 0.
- Calls to arms: yes, unless it has a pact with, guarantees or is the overlord of someone on the other side.
- Non-aggression pacts: no war goal or justification on the asker, and opinion of it at least -25.
- Military access: the same ideology or opinion at least 25, and no war goal on it; offered access at opinion 0.
- The player's own answers wait in `Hoi4Diplomacy.Requests` (answered with `AnswerRequestCommand`; they lapse after
  30 days).

### Justification tension
- A justification builds up `WARGOAL_JUSTIFY_TENSION_FROM_PRODUCTION` (30) x the target's size (its factories over
  the second largest country's, 0.05..1, as for war declarations) x the time scale, over its days. Inferred: Germany's
  Sudetenland justification in August 1936 carried `threat=10.70836`, which this gives if Czechoslovakia had about a
  third of the second largest country's factories. Not checked against a second case.
- The war goal type's own `threat` (take_state 2, take_core_state 0.1...) is read but not used yet.

### Civil wars
- `start_civil_war` (363 calls in the converted content: focuses, events, decisions) splits the country (HOI4 wiki
  "Civil war", checked against the effect's fields in the game's scripts):
  - the revolter is the first dynamic tag not used yet, named and flagged as the original under the revolt's
    ideology (Spain's `SPR_fascism` names, `SPR_fascism.png`), its map colour the original's moved towards the
    ideology's;
  - both sides keep research (the slots empty on the new side, progress kept), focuses (the one in progress too),
    doctrines, ideas and laws (advisors stay), templates, country flags, variables and dynamic modifiers, stability
    and war support; political power, experience and command power stay with the original;
  - the land: the script's `states` (or `all`) passed through `states_filter`; with neither, a block of the original's
    states grown from the one farthest from its capital up to `size` of its states. Never the capital; the original
    keeps a state. The revolter's capital is `capital`, else its state with the most victory points; it gets cores
    where the original has them;
  - `size` (else the ideology's popularity) splits the stockpile (each version in proportion), the manpower pool and
    the population; `army_ratio` (else `size`) the divisions, those standing on the revolt's land first;
  - the revolt's party leader goes over (`Hoi4Characters.CivilWarLeader`); `ruling_party` changes the original's;
  - the revolter declares war on the original alone: no subjects, guarantors or calls to arms, no `on_declare_war`,
    tension `TENSION_CIVIL_WAR_IMPACT` (0.2) of a war without a goal;
  - the side that capitulates is annexed by the other, no conference; `on_civil_war_end_before_annexation` and
    `on_civil_war_end` run (ROOT the winner, FROM the loser). The loser's stockpile and manpower go to the winner.
    A revolter that wins becomes the original tag (`Hoi4CivilWars.TakeOver`): the original's divisions are
    disbanded; the revolter's government, leader and characters, cosmetic tag, ideas, focuses, research (joined),
    doctrines, flags, variables, templates, divisions, stockpile and manpower become the original's, which takes all
    the land with the revolter's capital; the dynamic tag and its cores are gone, and a player on the revolter's
    side plays the original.
- Scripts: `has_civil_war`, `civilwar_target`, `add_civil_war_target`; `is_original_tag` and the
  `..._country_with_original_tag` iterators include the revolters. In `start_civil_war`'s own effects THIS is the
  revolter, PREV the original and PREV.PREV the revolter again (Iraq's Kurdish revolt promotes its king that way).
- Dynamic countries made by script (`create_dynamic_country { original_tag, copy_tag }`): Spain's history (La
  Resistance) makes its three civil war sides on day 1, landless and reserved, with what the copied country has (as
  a revolter, but no stockpile or men). A dynamic country that owns nothing does no research, focus or production.
  `transfer_units_fraction` gives `army_ratio` of the divisions (those on land the receiver controls first, then the
  newest), `stockpile_ratio` of the equipment and the same share of the manpower pool.
- Tag aliases (`common/country_tag_aliases`, `Hoi4Script.Aliases.cs`): a tag such as SPA or SPD names whichever
  country fits when it is used (original tag, flag trigger, score); `Hoi4Script.Country(tag)` resolves one when the
  tag is no country's.
- Spain with La Resistance runs end to end: the 1936 election (`Hoi4Politics.HoldElections`: on each country's
  election day `on_new_term_election` runs, each `random_events` block a pick of its own among the events that can
  happen) fires `lar_spain.1`, the plot missions run, `lar_spain.2` swaps the tags and starts the war.
- Not yet: navies and air forces (no split, the game has neither), the player choosing a side, generals following their
  country (commanders are listed by tag), naming the revolter in panels that read the localised tag.

### Not modelled yet
- HOI4's built-in opinion (same ideology, faction members) and trust; country leader traits' tension modifiers
  (`generate_wargoal_tension` from traits: only ideas and the ideology count).
- `release_puppet` (releasing a country from one's cores), `transfer_troops` on annexation (the divisions disband),
  faction rules, initiative and goals; kicking new members has no 90-day wait.

## Plan

### Data
- [x] Converter: `common/hoi4_diplomacy.json5` with the 1936 start and the rules; checked against the start rows of
  `diplomacy.tsv` in the reference recordings (factions, puppets, guarantees, Italy and Ethiopia)
- [x] `Docs/data-formats.md` row

### State
- [x] Load the data; factions, subjects, guarantees, pacts, access and the Italian-Ethiopian war at the start
- [x] Wars with sides, joining, leaving; engine pairs follow
- [x] War goals: justification, expiry, the goal held
- [x] Factions: create, join, leave, kick, dismantle, leader succession; the political screen's faction name from it
- [x] Subjects: puppet, release, annex, autonomy level; follow the overlord into wars
- [x] Opinion: modifiers by type, decay, timed ones, `has_opinion`
- [x] Tension: war declarations by war goal and ideology, faction joins, joining attackers, guarantees, justification

### Commands (the player and the AI use the same ones)
- [x] Justify a war goal, cancel it
- [x] Declare war (needs a goal)
- [x] Create faction, invite, ask to join, leave, kick
- [x] Call to arms, answer it
- [x] Guarantee, revoke
- [x] Non-aggression pact, military access (ask, offer)
- [x] Answer a request sent to the player

### War and peace
- [x] Capitulation with allies (above); a lost leader passes the side's lead on
- [x] `Hoi4AiWars` (the F8 stress test) declares through the new command
- [x] The diplomacy panel's Declare War goes through the command

### Scripts (`Hoi4Script`)
- [x] Effects: `declare_war_on`, `create_wargoal`, `remove_wargoal`, `add_to_war`, `white_peace`, `create_faction`,
  `create_faction_from_template`, `add_to_faction`, `remove_from_faction`, `leave_faction`, `dismantle_faction`,
  `set_faction_name`, `set_faction_leader`, `puppet`, `set_autonomy`, `end_puppet`, `release_puppet`,
  `annex_country`, `give_guarantee`, `give_military_access`, `diplomatic_relation`, `add_opinion_modifier`,
  `reverse_add_opinion_modifier`, `remove_opinion_modifier`
- [x] Triggers: `is_in_faction`, `is_in_faction_with`, `is_faction_leader`, `faction_leader()`, `num_faction_members`,
  `has_faction_template`, subjects (`is_subject`, `is_puppet`, `is_subject_of`, `is_puppet_of`, `has_subject`,
  `num_subjects`, `overlord()`, `has_autonomy_state`), `has_wargoal_against`, `is_justifying_wargoal_against`,
  `has_defensive_war`, `has_offensive_war`, `has_defensive_war_with`, `has_offensive_war_with`, `has_opinion`,
  `has_opinion_modifier`
- [x] Effect texts for the new effects (`Hoi4EffectText`)

### AI
- [x] Answers: faction invitations and requests, calls to arms, pacts, access
- [x] Its own war goals and declarations (`Hoi4DiplomacyAI`): HOI4's war strategies (`conquer`, `declare_war`,
  `antagonize` from `common/ai_strategy`, `common/ai_strategies.lua`) on and off by their triggers; weekly, a
  justification on the target they value most; daily, a declaration on a goal held when the score (50 per goal, the
  strategies, relative strength, x 0.25 for a non-neighbour) reaches 50. The rules and what they're checked against
  are in the class's summary; HOI4's own formula is in its code, so the score's shape is ours.
- [ ] Its other own actions: join a faction when threatened, guarantee, pacts
- [ ] HOI4's front readiness before declaring; a war goal of its own on weak neighbours without a strategy

### Later
- The diplomacy screen (UI)
- Faction rules, initiative, manifestos and goals (the newer faction system)
- Volunteers, lend-lease, expeditionary forces, attachés, improve relations, coups, embargoes
- Conditional surrender, governments in exile
