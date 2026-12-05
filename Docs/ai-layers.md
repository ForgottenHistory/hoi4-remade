# Layered war AI: plan

Status: **steps 1-3 and the debug toggle implemented, untested in play** (2026-11-23). Update the checkboxes and the "State" notes as
work lands, so a later session can pick up from here.

## Why

The AI's war code had three systems that each did part of the others' job, and that caused most of the bugs:

- **Holes, stray groups, back-and-forth.** The attack AI (`Hoi4EnemyAI`) picked its own attackers from up to 3-5 provinces away, and they were often the line's own holders. This was fixed by attacking only from the line, but the attack AI still owns targets that the plans should own.
- **Italy's whole army walking to Persia.** The strategy targets were set per enemy, not per area, so a beaten enemy's last 3 provinces claimed the whole army.
- **Stuck marching divisions.** No layer owned divisions that had left a line.

The player's battle plans (army front lines with a section of the border, offensives with a zone, the play button, `Advance`) already work the way the AI should fight: the line attacks across itself and moves forward as a whole. The AI never used them.

## Decisions (user, 2026-11-23)

| Question | Decision |
|---|---|
| Plan model | **Same as the player.** AI armies get the player's kind of front line (a section of the border), offensives, and the play button. The special AI lines (`IsAI` per-enemy whole-border plans, `EnsureAIPlans`, `AutoAssignAI`, `PickAILine`, per-line `Target`, `Rebalance`, `ReleaseExcess`, `homePlan`) go away. |
| Army size | **24 divisions**, HOI4's army limit. A long theatre gets several armies side by side, each holding its own stretch. |
| Show AI plans | **Debug toggle**, off by default. A HOI4 menu item draws every AI army's lines and arrows in its colour. |
| Scheduler | **Game side for now.** Fixed cadences, staggered by country id. Move it to the engine (`Core.AI.AISystem`, which has goals and distance tiers but no layers) later if it proves generic. |

The user also asked: "The AI also needs to build armies and use offensive lines for planning."

## The three layers

Each layer writes only its own outputs. It reads the layers below as reports and never reaches down to order units itself.

### 1. Country layer: theatres, postures, budgets, armies

- **When:** weekly per country (day % 7 == country id % 7), plus the next day after a change of event. The events are a war declared or ended, a capitulation, or the set of theatres changing (checked daily with a cheap signature: the bordered enemies plus the number of theatres).
- **Theatres:** all of the country's front provinces against every enemy it is at war with and borders, impassable excluded. They are grouped into connected stretches through land adjacency **across enemies**, so one theatre can face two enemies. A pocket of ours or an enemy pocket stays part of the theatre it touches; a separate stretch is a separate theatre.
- **Per theatre:**
  - **Holding need:** max(fronts, ⌈provinces/3⌉, ⌈0.8 × enemy divisions within 2 hops⌉). This is the current Strategy rule.
  - **Score:** (0.25 + the enemy's surrender progress) × 10 / (1 + route cost). The route cost is the cheapest route from the theatre on to the victory points of an enemy's main body (`RouteCosts`); a theatre facing several enemies takes the best one. No route gives 0: the theatre only holds.
  - **Posture:** the main effort is the best score. It is committed for 60 days and a switch needs 1.5× the score (current rules). The main effort's posture is **attack**. Every other theatre **holds**; it is later allowed to attack when its odds are good (a step-3 feedback item).
  - **Budget:** holding needs first. The surplus goes to the main effort up to 2 per front province, then the overflow to the next best scores the same way. What is left is **reserve** (no army). When short of divisions, each theatre gets its share of its need.
- **Armies:**
  - **Count:** a theatre gets ⌈budget / 24⌉ armies.
  - **Sections:** the theatre's front provinces are ordered along the front (end-to-end walk, as in `FrontsAgainst`) and split into that many contiguous chunks of near-equal province count. Each army's section is one chunk and its budget is in proportion to its chunk.
  - **Stable ids:** an existing army is matched to the chunk overlapping its old section most. New armies are created as needed and empty ones disbanded.
  - **Membership:** a division keeps its army while the army has room. Surplus divisions (the furthest from their section first) leave to reserve and stop where they are. Armies short of divisions take the nearest reserve or surplus division within MaxTransferHops (20, landed from the needy section, as `Rebalance` does), at most max(2, total/20) a day. New divisions join the army furthest under budget in reach; when there is none they are reserve.
- **Notes:** `ai_country` with kinds `theatres`, `main_effort` and `armies` (sizes and budgets), plus `transfer` and `reserve`.

#### Prototype results (`Tools/prototypes/ai_armies/theatres.py`, 2026-11-23)

The prototype ran on `Recordings/20261123_121736_CUB`: Italy and the Soviets, 24 days from 1938-01-20, stepping every 2–3 days. It changed the design in five ways:

- **Carry sections by nearness, not by exact province.** After 24 days only 16 of Italy's front provinces were still front provinces, so exact carrying lost the armies. Each new front province takes the army of the nearest previous front province, up to CarryHops (4) land hops through any passable land, ties going to the lower army id. Provinces still without an army join the nearest army along the front (the theatre's links).
- **Adjust instead of re-splitting.** When a theatre needs fewer armies, the smallest army is merged away. When it needs more, the army with the most provinces is split in half along the front order. Re-splitting evenly churned the army ids whenever theatres joined or split.
- **One stretch per army.** Each army keeps its largest connected run of provinces; islands go to the surrounding army. Carrying by nearness had left islands.
- **Whole armies move between theatres.** Armies merged away or left without a theatre go to a pool, and a theatre short of armies takes the nearest pooled army before creating one. The limit is TransferKm (1500 km between the army's old section centre and the theatre's centre). Beyond that the pooled army is disbanded where it stands and its divisions go to reserve. Without the limit, a main-effort switch marched three Soviet armies 12,000 km.
- **A pocket theatre** (not in the piece of our land with the capital) is out of the budget, and its budget is the divisions already inside it. Membership transfers only between provinces with the same walk label (`WalkLabels`), so nobody is sent into a pocket.

Measured: a section's centre moves a mean 47–64 km per step when carried, against 99–102 km for a fresh even split. Army ids hold for the whole run except where theatres really join or split.

**Cadence change:** the country layer runs daily at the country's hour, so sections follow the moving front. The main effort keeps its 60-day commitment and 1.5× switch rule, so a daily run doesn't make the posture flip-flop.

### 2. Strategic layer: front lines and offensives per army

- **When:** daily per country, at its own hour (country id % 24, as attacks are now), and when that army's line moved.
- **Front lines:** one plan per enemy that the army's section faces, the same kind of plan as the player's (`CreatePlan` with a Section). Section = the chunk's front provinces against that enemy; Outside = the enemy's other front provinces, so the hourly refresh follows the border without creeping into a neighbouring army's stretch. Sections are re-set from the chunk each day.
- **Offensives:** armies of an attacking theatre place one offensive each.
  - The target is reached by stepping from the section's best enemy-adjacent province along falling route cost (`RouteCosts`) for OffensiveDepth (about 4) hops; that province and its enemy neighbours on the route are the targets.
  - The offensive starts from the army's front facing that piece (`CreateOffensive`).
  - Once its targets are taken (`PruneOffensives` removes it), a new one is placed the next day.
  - The army's play button goes on (`SetExecuting`). Holding armies have no offensive and aren't executing.
- **Notes:** `ai_strategic` with kinds `line`, `offensive` and `execute`.

### 3. Tactical layer: per division, hourly

- `Hoi4EnemyAI` keeps the odds-based attack choice, gathering only divisions next to the target, plus break-off and breakout. Its targets become:
  - **inside an executing offensive's zone** (`OffensiveZone`): taken in route-cost order, with the bold fight allowed (today's "main effort" rules);
  - **elsewhere:** only good odds or undefended provinces. This is local line straightening; it doesn't advance the line.
- `Advance` (the player's offensive mover, which attacks without odds) **skips AI owners**, so there is one attack decider per division.
- Retreat, pockets and breakout stay as they are.

## Code changes (file by file)

- [x] `Hoi4Armies.cs`: `Hoi4Army.Owner`; `Create(owner, units, name)`. The player's UI (`Hoi4ArmyPanel`, selection, commands) lists only the player's armies. AI armies are named "1st Army" and so on per country (numbering per owner).
- [x] `Hoi4BattlePlans.cs`:
  - remove `EnsureAIPlans`, `AutoAssignAI` and the IsAI keep-rule (every plan keeps divisions of its army);
  - `IsAI` now means "owned by an AI country": not drawn unless debug, and not usable by the player's tools or commands;
  - add `IsDrawn(plan)` = Owner == Player || showAIPlans, and use it for TraceLine, the mesh, labels and `dirtyMesh`;
  - `Changed` fires only for drawn plans (perf: the UI shouldn't rebuild for AI churn).
- [x] (superseded 2026-11-30: AI offensives are their own lightweight state, `Hoi4BattlePlans.AIOffensives.cs`, and the tactical layer advances; the player's offensive code stays as it is) `Hoi4BattlePlans.Offensives.cs`: drop the `!IsAI` guards in IsOffensiveTarget, HasFrontLine, DirtyArmy, IsAdvancing, OnLineOf, OffensiveFrontList, AssignOffensives and RemoveOrphanedOffensives. `Advance` skips AI owners. Expose `OffensiveZones(country)` (the union of zones of its executing offensives) for the tactical layer. Draw AI arrows only when IsDrawn.
- [x] `Hoi4BattlePlans.Strategy.cs`: replaced by `Hoi4BattlePlans.AICountry.cs` (theatres, budgets, armies, transfers) and `Hoi4BattlePlans.AIStrategic.cs` (lines, offensives, execute). Keep `RouteCosts`, `TryRouteCost` and `FacingDivisions`, generalised from a plan to a province set plus enemies, along with the main-effort hysteresis. `MainEffort(country)` returns the main theatre's main enemy (used by `Hoi4EnemyAI` until it reads zones).
- [x] (2026-11-30: `OffensiveFront` zones rank first, uneven fights only there; `BorrowForAttackCommand` stays) `Hoi4EnemyAI.cs`: zone targets instead of `main`; no `BorrowForAttackCommand` needed (an attacking division keeps its slot; check that `Hold` leaves AI attackers alone, using `borrowed` or an equivalent).
- [x] Debug toggle: menu **HOI4 > Show AI Plans** (an EditorPrefs-backed static, like Record Sessions). It sets `showAIPlans` and re-traces.
- [x] (decided: no `armies.tsv`, the daily `ai_country/theatres` note carries it; offensives are `ai_offensive` notes) `Hoi4Recorder.cs`: plans.tsv gets the army column for AI plans (already has `army`); add an `armies.tsv` weekly (owner, army, theatre, budget, divisions, section size, posture)? Decide when building.
- [x] (the "War AI" section and the "War AI offensives" table) `Tools/recorder/report.py`: the Strategy section reads `ai_country` notes; add theatres and armies per country. Activity stays.
- [x] (2026-11-30) Docs: `CURRENT_FEATURES.md` (replace the Strategy, Attacks and Encirclement entries), the class doc comments, and `CLAUDE.md` (mention this doc while it's in progress).

## Order of work

1. [x] **Armies with owners**, and the player's UI filtered to the player's armies. Compile.
2. [x] **Plans:** remove the IsAI-special lines, add IsDrawn, and make offensives AI-capable. At this point AI countries have no lines, so this step must land together with step 3.
3. [x] **Country layer:** theatres, budgets, armies and transfers. Strategic layer: lines per army with sections. Compile. Check in play that AI countries still hold fronts (a recording: plans per army, Activity).
4. [x] **Offensives:** the strategic layer places them and executes; the tactical layer reads zones and `Advance` skips AI. Check in a recording that main-effort armies push with a coherent line. First part done (2026-11-30, compiles, not yet play-tested): `Hoi4BattlePlans.AIOffensives.cs`, after HOI4's AI force concentration (NAI.AIFC_*, vanilla values), prototype `Tools/prototypes/ai_armies/offensives.py`. Daily after the country layer, each attacking theatre searches cheapest paths into enemy and allied land (adjacency x terrain x forts x hub x naval base x rail), up to 7; targets are enemy-held supply hubs (20), naval bases (10 + level), victory points of 10 or more and enemy capitals (+5); the score decides, at most 4 offensives a country. An offensive belongs to its target and is run daily by the attacking theatre that reaches it cheapest (kept up to 1.5 x 7). Freshness 45, -1 - 0.8 x supply a day, +25 a province of progress; at 0 the target is blocked for 60 days. Active while the theatre's divisions average 0.2 organisation and 0.3 stand at the front, off after 5 failing days. `Hoi4EnemyAI` reads `OffensiveFront`: an active path and its neighbours first (nearest the target first) with uneven fights only there, good odds only on the rest of that theatre's front, hold where the offensive waits; fronts with no offensive keep the posture rule. Notes `ai_offensive` (pick, progress, activate, deactivate, stale, reached, ended, out_of_reach). These are lightweight per-country states, not `Hoi4Offensive` objects: nothing is drawn and nothing fires `Changed`. Drawn with HOI4 > Show AI Plans (2026-11-30): an arrow from each offensive's path start through its middle to the target in the running army's colour, faded while waiting or held; redrawn only when a target, path or activity changes. `Advance` and the `!IsAI` guards stay as they are: AI offensives aren't `Hoi4Offensive` objects, the tactical layer does the advancing. `report.py` has a War AI offensives table.

   First recording (`Recordings/20261130_123853_CUB`, to 1941-09): 832 offensives picked, 221 reached, 223 stale, 310 out of reach. Found: 636 picks started waiting and every deactivation had under 0.3 in position (mostly 0.00) at 0.9+ organisation. In position counted only divisions standing still on the weekly plan's front provinces, so attackers and a moved front didn't count, and a waiting offensive made its theatre hold. Most "out of reach" were the posture flickering for a day (Germany's 6287 out of reach on 03-18, picked again on 03-22 at path cost 0.8). `ai_offensives` was the largest plans cost some weeks (20 to 60 ms a week). Fixed the same day: in position counts the divisions in their army's section today, attackers included; a theatre holding for the day keeps its offensive, inactive; the per-province entry cost is cached weekly and the walkable land is tested by its controller instead of collected daily.

   Second recording (`Recordings/20261130_125024_CUB`, to 1940-11, shorter): waiting at pick 41% (was 76%), out of reach 119 (was 310), reached 272 (was 221), deactivations now mostly with 0.3+ in position (the theatre holding that day); cost median 27.5 ms a week (was 40.6), p90 48 (was 91). Stale rose to 375, 106 of them while the theatre held: freshness now drains only while the running theatre attacks.

   Third recording (`Recordings/20261130_125810_CUB`, to 1943-10, no errors): 1,095 picked, 383 reached (median 18 days), 404 stale (5 while the theatre held, was 106), 166 out of reach; per year about 49 reached and 52 stale (was 56 and 77); cost median 35.5 ms a week, p90 54.

   Prototype results (2026-11-30, replaying `Recordings/20261129_214931_CUB` 800 days from 1936-03-01; picked / reached (median days) / stale; vanilla then the LSM mod's values): Germany 29 / 14 (25) / 7 against 47 / 17 (7) / 18; Italy 70 / 19 (16) / 25 against 88 / 21 (12) / 54; Soviets 50 / 10 (37) / 20 against 74 / 7 (9) / 47; Poland 30 / 12 (22) / 7 against 37 / 7 (28) / 19 (France and Japan stopped: too slow). The mod's values give up two to three times as often and reach no more, so the port uses vanilla's. The previous rule (the cheapest victory point) picked the same target in 4 to 20 of each country's offensives. The replay only shows what our current AI happened to take, not how well the offensives would fight.
5. [x] **Debug drawing toggle.**
6. [x] **Report and docs.** (2026-11-30: report.py War AI and offensives sections, CURRENT_FEATURES.md, this doc)
7. [x] **Later items** (2026-11-30, compile, not yet play-tested):
   - **Feedback upward** (`ApplyFeedback`, `NoteLosses`): momentum, (2 + offensives reached) / (2 + given up) by the theatre's armies in the last 60 days, between 1/2 and 2, times its score (a main effort that keeps stalling gives way, after its 60-day commitment, at the usual 1.5x); pressure, front provinces its armies lost in the last 14 days as a share of its front, times 2, at most 1, raises its need by that share. Both are in the `ai_country/theatres` note.
   - **Breakthrough role:** reserves join the main effort's armies first, and they take the fast divisions (8 km/h and more: motorised, mechanised, armour), the other armies the slow ones; on an active offensive's path, when two or more enemy provinces ahead are empty, up to 2 free fast divisions on the line drive down it in one march, up to 3 provinces (`Hoi4EnemyAI.Exploit`, note `ai/exploit`).
   - **Cadence in the engine:** `Core.AI.AICadence` (`IsDue`, `IsDueDaily`) replaces the game's three `id % 24` staggers (country layer, attacks, decisions).
   - **Rail threshold:** kept at 8 provinces (HOI4's FRONT_MIN_PATH_TO_REDEPLOY): a train costs 90% of organisation for about 10 days, a poor trade for a short move along a line.
   First recording (`Recordings/20261130_135800_CUB`, to 1940-01, no errors): momentum moved 1,839 theatre plans off 1.0 and main effort switches stayed rare (31, was 34; the thousands of `main_effort` notes are "first choice" on landmasses without a main army, as before). Pressure was on almost every large front (816 of 871 plans of 31+ provinces, median 0.44): every loss counted, also of provinces retaken and lost again. Fixed: pressure counts each province once and only while an enemy still holds it, weight 1. No exploitation at all: a note `ai/exploit_none` now says when a gap is found with no free fast division next to it.
   Previously: feedback upward (stalled offensives and front pressure change budgets), a fast-army breakthrough role, and moving the cadence scheduler to the engine. Strategic redeployment by rail is in (2026-11-30, `Hoi4Redeployment`, compiles, not yet play-tested): every plan march (`OrderMove`: army lines, joins, reserves resting, the march to a port) of `AutoMinPath` 8 provinces or more (HOI4's FRONT_MIN_PATH_TO_REDEPLOY) goes by rail. A real 1936-41 game had AI trips of median 10 provinces, a third under 8, so the threshold may want lowering after a test. First recording (`Recordings/20261130_133856_CUB`, to 1939-11, no errors): 1,165 divisions railed, 5,831 trips; by rail a median 14.3 km/h a province step against 2.8 on foot, organisation a median 9%; land trips a median 5 days (14 provinces). Found: 939 trips had a sea leg (the shipping march counted as one rail march), sailing at a tenth of their organisation for a median 43 days. Fixed: a march with a sea leg is never made a rail march, and a division gets off the train before a step to sea.
9. [x] **Reserves by sea** (2026-11-27, compiles, not yet play-tested): `ShipReserves`, daily after the country layer. A landmass whose theatres need more divisions than it has (those already on their way counted) gets idle reserve divisions from landmasses with more than their theatres need, shipped by naval transfer to its port nearest the theatre with the largest need; at most max(2, a twentieth of the army) orders a day; note `ai_country` / `ship`. Budgets stay per landmass. Known gaps: divisions in armies are never released to go overseas (only reserves are donors, so mostly landmasses without a front give); a landed division joins an army only within MaxTransferHops of its section or when the army is below half its budget; no theatre is opened where the country has no front of its own (no naval invasions, no fighting from an ally's land). First recording (`Recordings/20261127_114535_CUB`, to 1936-06): 246 divisions ordered by 16 countries, 223 went to sea, 111 reached their port (median 22 days) and 86 of those joined an army. Found: armies took divisions on their march to the quay, released them at sea and they stood there for good (8 at the end, 6 of them Belgium's whole reinforcement for the Congo). Fixed the same day: divisions being shipped are out of the armies' reach until they land (`shipping`), and any division standing still at sea sails to the nearest port daily (`HaltUnitsCommand.RescueStranded`).
10. [x] **Secondary theatres attack** (2026-11-27, compiles, not yet play-tested): from `Recordings/20261127_122243_CUB`, 1938-06: Germany against Italy had its main effort on a 2-province front with 9 divisions while 51 and 40 divisions on its two other Italian fronts held for months, and empty provinces touching the line with one province were never entered. Now a theatre that isn't the main effort attacks once it has `OverwhelmRatio` (2) times the enemy divisions facing it, and a holding front walks into any undefended province (`Hoi4EnemyAI`), not only into bulges.
8. [x] **Supply awareness** (2026-11-24): theatre budgets capped by what the front's supply feeds (hub supply plus state pools over the average division need; HOI4's AI_FRONT_DIVISIONS_PER_SUPPLY_POINT 1.0, at least one per province), the excess to theatres with room, then reserve; starving reserve divisions walk daily to fed provinces off the front (`RestReserves`). Found in `Recordings/20261124_163531_CUB`: the Soviets put 33 divisions in Qandahar (0.3 supply) with no cap. hoi4-custom-ai learned each area's limit from its divisions' supply; here the game knows the supply, so the cap is computed.

## Defensive stance (2026-12-01, prototype)

Why: Ethiopia against Italy capitulates in 2-5 months in every recording (`Recordings/20261201_163001_CUB`: 1936-03-15).
It never digs in (entrenchment 0 in nearly every battle: the front re-planned every few days, up to 5 of 7 divisions
marching), walks single divisions into empty provinces and weeks-long hopeless attacks, loses 8 of 13 divisions to
"no friendly neighbour to retreat to" (4 at once stacked in 7944), and its only theatre is a "MAIN" attack effort
with score 0.

Plan: a country badly outmatched in a theatre stops holding the border and holds a chosen line.

- [x] Prototype `Tools/prototypes/defence/lines.py`, ported from hoi4-custom-ai's `hoi4ai/defence.py` / `defend.py`
  (tested there once: Poland against the game AI's Germany, 33.5 days). Candidate lines are minimum cuts over our
  land: a crossing costs the divisions holding it needs (terrain attack, river, forts, combat width), a province given
  up its victory points, factories and a little land, swept over prices and depths; Pareto on VP, factories, need. Main
  line: the most VP our divisions hold, above the surrender limit + 0.15 after losing its best front city; fallback
  inside it. Per line province its need, smoothed by the enemy that can attack it; a city whose loss leaves no buffer a
  full stack; a fifth in reserve. Added here: a line needs at least one division per front province.
  - Ethiopia at the start (13 divisions, 25 Italian within reach): gives up the Ogaden, holds the highlands on 5
    provinces for 12.7 divisions, keeping 84% VP; fallback a last stand at 22%. By 1936-01-20 (5 divisions left, the
    east lost) no line can be held.
  - Poland at 1939-04-21 (44 against 125): a Vistula-San line keeping 69% VP for 73 (not holdable), Warsaw on it
    with 1 division.
  - Found: need is division for division (no army stats), so weak armies look stronger than they are; the capital
    can sit on the line under-held (critical only when its loss alone breaks the buffer).
- [x] Need from army stats (prototype): soft attack, defence and breakthrough per width from the templates (OOB
  sub-units include their equipment) times how full the divisions are; the line dug in (+10% defence). Ethiopia:
  1.80 / 6.60 / 0.93 against Italy's 3.26 / 11.23 / 1.78 in Africa, so no line is fully held (35 needed for 13);
  the highland line is still the cheapest. A capital or a city with 10% of the victory points on the line is
  critical (Warsaw now 5 divisions).
- [x] C# (2026-12-01, compiles, not yet play-tested): `Hoi4BattlePlans.AIDefence.cs`, the engine's
  `Core.Graph.MinCut` (Dinic). Stance per landmass at each plan: our power (strength share x (soft attack +
  defence)) against the enemy's within 10 land hops, defend below 0.6, back to the border above 0.85 (notes
  `ai_defence` / `defend`, `stand_up`). The line: the prototype's cut over our land within 15 hops of the enemy
  (land further back is kept and joins the source), 16 prices x 9 depths, need from the divisions' real stats;
  chosen again when a quarter of its front is lost or after 28 days (note `ai_defence` / `line` with each front
  province's want, `!` critical). The landmass's border makes no theatre; one defence theatre of the line's front
  takes every division there, no main effort, never attacking; its armies hold their stretch as AI fallback lines
  (`Hoi4BattlePlan.Want`: `Distribute` spreads by it). Forts are left out (not in our combat yet).
- [x] Fixed 2026-12-05: the 16 prices were garbage until then (`FP.Pow` overflowed in the price-step bisection: step
  121.7 instead of 1.66, prices wrapping negative from the tenth), so every line before that date was chosen from
  them; play tests and recordings from before don't show the designed behaviour. Ethiopia now keeps all 33
  provinces at its first line. The search also got ~7x cheaper with the same cuts (warm ISAP solves, equal price
  ranges skipped, depths on threads): the Soviet Union's line ~750 ms -> ~100 ms. Cost note parts `ai_defence_line`
  and `def_*`; the `line` note ends with the cut's size and solves.
- [x] Fixed 2026-12-05: a country holding a line planned again every day. Its plan stored the front and enemies one
  way (defended landmasses left out, one enemy per line theatre) and the daily check measured them another (the line
  in place of the border, every enemy across it), so "other enemies" or "front N -> M" always fired (Iraq 30 days
  running in a world war). Both are now stored as the check measures them (`ScanFront`).
- [x] Defending armies, tactical: `Hoi4EnemyAI.Attack` takes only targets inside the line's kept land (a
  breakthrough), at good odds or empty; never out past it; pockets still break out.
- [ ] Not yet: a reserve behind the line (the mod's fastest fifth, counterattacking a breach at 1.5x or blocking
  around it); dig-in kept explicitly (fallback lines don't move with the border, and holders keep their slot);
  no stack in a province with one way out; pulling back early from a closing pocket.
- [x] First play tests (2026-12-01, Ethiopia against Italy from the start, one run each, no errors):

  | run | capitulated | provinces lost (fought for) | battles | dig-in at battle start | ETH destroyed | Italian strength dips (sum) |
  |---|---|---|---|---|---|---|
  | old AI (`20261201_163001_CUB`) | 03-15 | 33 (24) | 37 | 0.22 | 8 | 90 |
  | defence v1 (`20261201_183646_CUB`) | 02-13 | 26 (15) | 20 | 0.59 | 3 | 80 |
  | defence v2 (`20261201_183938_CUB`) | 03-29 | 33 (21) | 34 | 0.80 | 5 | 105 |

  v1 chose the cheapest line when none held (need 35-41 for 13 divisions): each new line gave up more (84%, 78%,
  63%, 53%, 28% of the victory points kept), Italy walked into 11 provinces unopposed and Ethiopia surrendered with
  10 divisions alive. Fixed (v2): no line held, the most victory points among the lines with a division per front
  province, within 3% the cheapest (Ethiopia: the border, weighted to where Italy masses). Still: 3 of the 6 border
  provinces fall in the first 5 days (Ethiopian divisions at 50-70% strength, not yet dug in), and cut-off pieces
  became 1-province "landmasses" with a line of their own. Old AI runs ranged 03-05 to 06-11, so one run each is
  only a first read.
- [ ] Measure more: several runs per version (a bridge command to restart from the start would help).

## Invariants to keep

- **Determinism:** game time only, id-ordered loops, integer or FixedPoint maths, no float positions in decisions (the drawn path is presentation and must never feed the simulation; see the note in `Hoi4Offensive`).
- **No AI churn in the UI:** AI plan changes must not fire `Changed` or rebuild the mesh unless they're drawn.
- **One owner per division decision:** the country layer owns army membership, the strategic layer owns slots (through plans) and offensives, and the tactical layer owns attack and break-off orders.
- **Scene guard:** `RuntimeInitializeOnLoadMethod` spawners start with `if (!Hoi4.Hoi4Scenes.Active) return;`.
- **Performance:** country layer weekly, strategic daily per country at its own hour, tactical hourly but only neighbours. Watch `perf.tsv` ("plans" and "ai" columns) against the pre-change recordings.

## Findings so far (from recordings, 2026-11-23)

- 70% of AI attacks started 2+ provinces from their target, 20% at 4+ (`Recordings/20261123_120213_CUB`), which led to the line-only attacks.
- Real HOI4: a full division that moved a province has a median 97-98% organisation the next day, so recovery continues while moving. This is implemented.
- Italy: a dissolved line's 43 divisions kept marching to Persia, and a single line's target was the whole army. Both fixed with the caps, reserves and stale-march stop, which this plan supersedes with army budgets.
- Italy's Greek land counted as "encircled" because it is cut off from Italy by land. Pockets now need no coast and no neutral or allied neighbour.

#### First play test (`Recordings/20261123_125606_CUB`, 407 days)

- **Good:** organisation stayed at 89-100% (was 2-32%), the Soviets held 53% of the time (were marching 94%), and the
  big armies filled to their budgets.
- **Bug, pockets:** any theatre not walkable from the capital was a "pocket" budgeted with the divisions in its
  piece of land, and two theatres on the same piece counted them twice. Japan's whole China front and Italy's
  African fronts were "pockets", and Italy's main effort against Poland (93 provinces) got a budget of 3.
  **Fix:** budgets are per walkable landmass (its own divisions, its own main effort; the main armies and the
  day they became main are kept per army, `MainSince`).
- **Churn:** Poland (30 divisions) had 1,066 joins, 644 releases and 46 armies disbanded in 400 days. **Fixes:** a
  release only when an army is over its budget by more than a tenth (at least 2); fronts under 4 provinces join the
  nearest theatre on their landmass within 6 hops (`MinTheatre`, `MergeHops`), instead of a one-division army each.
- **Duplicate army names** (two "5th Army"): fixed, the lowest free number is used.

#### Second play test (`Recordings/20261123_130713_CUB`, to 1942-02)

- Committed before it as a checkpoint: engine aa43f46, game 2fcf202.
- **Churn still high:** the Soviets had 5,813 joins, 3,565 releases and 167 disbands; China had 2,950, 1,963 and 66.
  Causes, and the fixes:
  - **Theatres re-cut daily** (one front in 3-4 changing pieces). Fix: stretches within MergeHops (4) are one
    theatre, slivers join one up to SliverHops (8) away.
  - **Budgets follow the front's length day to day.** Fix: release only when more than a quarter over budget (at
    least 2); fetch divisions from far only when an army is below half its budget.
  - **Landmasses flickered** because enemy divisions in our land split them. Fix: `Landmasses` splits only on
    enemy-controlled land.
  - **Big idle reserves:** a cap of 2 per front province left 103-134 of 235 Soviet divisions out of any army.
    Fix: the cap is 3.
- **Lag: plans cost 187 ms per game day** (44 before armies). Of that, line refresh was 121 ms (38 before) and the
  country layer about 50 ms. Cause: every army's line against an enemy traced and split the same border again. Fix:
  `FrontsAgainst` and `Stretches` are memoised within a refresh and within an AI run (`BeginFrontsMemo`).

#### User feedback after the second test (2026-11-23)

- "Our AI is definitely very aggressive. Fronts never really stabilize." Fix: posture. Only the main effort attacks,
  and only while its armies have AttackRatio (1.5) times the enemy divisions facing it. Holding fronts take only
  bulges into their line (target next to 2+ of our provinces) at 2:1 odds or empty (`Hoi4EnemyAI.StrongOdds`,
  `IsAttackFront`).
- "Capping armies at 2 divisions per front is arbitrary... How many units to fill the line? How many troops does my
  enemy have?" Fix: a theatre's need is max(front provinces, enemy divisions facing it), the main effort's
  max(front provinces, 1.5 x facing). The budget is each its need, the spare shared in proportion, or when short
  the same fraction each. `PerProvinceCap`, `HoldProvinces` and `HoldRatio` are gone.
- German tanks bounced between a taken province and their old slot. Fix: in `DistributeInner` a division standing
  still on a front province of its line keeps that province instead of its previous slot.

#### Third test (`Recordings/20261123_133326_CUB`): Germany against the Soviets

- User: "most german troops are now going up to scandinavia while russians are in the heartland of Germany. Core
  territory should be valued more... I don't want the enemy to have a good path to my homeland."
- **Bug found first:** from 1943-02-07 to 03-02 Germany's central front (46-81 provinces) was "overseas" with
  3 divisions while Finland got 134. Fronts facing the same enemy province were joined across landmasses, and the
  theatre's landmass came from its first province: a cut-off piece took the main front with it. Fix: that join
  only within a landmass.
- **Defence weight** (prototype `Tools/prototypes/ai_armies/defence.py`, render on 1943-03-04): the mirror of the
  attack route cost, the enemy's cheapest route from a front to our core victory points over land we control.
  Germany: central front 3.6 (danger 0.74), East Prussia 4.7 (0.68), Alps 8.6 to 13.6 (0.54 to 0.42),
  Finland 51 (0.16), cut-off pieces none (0). `danger = HomeScale / (HomeScale + cost)`, HomeScale 10; a front's
  need is max(provinces, facing x (0.5 + danger)), so 0.5x far from home to 1.5x at the core; the attack score
  times 1 + danger.

#### Fourth test (`Recordings/20261123_135230_CUB`, to 1942-05)

- **Better:** holding (last 90 days) is Soviets 71% (was 20%), and China, Germany and Japan 100%; organisation is
  98-100%.
- **Churn worse:** the Soviets had 9,570 joins, 5,973 releases and 239 disbands. With about 6 divisions per front
  province, a section a province longer or shorter swung an army's budget by around 5: one army released and its
  neighbour on the same line took them back. Fix: release per theatre (only when the theatre is over its budget);
  joins fill a theatre only up to its budget.
- **Open, stacking:** with no cap, all spare divisions go to the existing fronts. China had 170 on a 4-province
  front against Spain (about 43 per province), the Soviets 143 on 27 provinces. Candidate rule: a front province
  takes only what its battles can use (HOI4 combat width by terrain over division width, plus a reserve line); the
  rest waits in reserve behind the most dangerous front.

#### Performance pass (2026-11-23)

- **Line drawing:** `BorderWith` scanned all ~43,000 border arcs with two controller lookups each, for every drawn
  line (about 90% of a line refresh). Arcs are now indexed per hour by controller pair.
- **Line mesh:** rebuilt every frame while the simulation ran (10 ms a frame with AI lines shown). Simulation changes
  now redraw at most every 0.25 s of real time; lines the simulation moved are traced at that redraw (`TraceDirty`),
  not in the simulation step.
- **Landmasses:** flood fill from the country's own land only.
- **Country layer, weekly** (user: "we shouldnt run more than we have to"): `RunCountry` decides. `PlanCountry` (the
  old daily run) runs weekly or early (first plan, other enemies, front +-25%, an army gone, over a tenth of the front
  beyond every section's CarryHops reach). On other days `FollowCountry` carries the sections onto today's front
  (`CarrySections`), then updates army lines, membership and posture with the plan's theatres and budgets. Route
  costs are cached for a plan's lifetime (7 days). The theatres note says why it planned, and report.py counts plans
  by reason.
- **Measured after** (`Recordings/20261123_170848_CUB`, 84 war days, ~47 wars, ~1,000 divisions): sim 110 ms a game
  day (was ~250), plans 56 (was ~200), line refresh 18 (was ~100), country layer 32, frame average 31 ms (was 62).
  Plans: 364 weekly, 236 front beyond every section, 194 other enemies, 121 front +-25%, 85 first. Then: between plans
  a front province goes to a section within FollowHops (8; the plan carries CarryHops 4), and the army lines are
  skipped when no section changed (the hourly refresh follows the border within a section).

## State

- Done (compiles, untested in play): armies have an owner (the player's UI lists only the player's); the IsAI-special
  lines, `EnsureAIPlans`, `AutoAssignAI` and the old Strategy file are gone; `Hoi4BattlePlans.AICountry.cs` holds the
  country layer and the army lines (per army and enemy, Section/Outside); `UpdateAI` runs hourly for the countries
  whose hour it is, before the no-plans return in `SimulateHour`; membership releases over-budget divisions and fills
  from reserve (near first, then any walkable distance); player commands check army ownership; menu HOI4 > Show AI
  Plans; report.py "War AI" section reads `ai_country` notes.
- 2026-11-30: steps 1 to 6 done and play-tested in recordings (AI offensives after HOI4's force concentration,
  drawn with Show AI Plans; strategic redeployment by rail for the AI's long marches and the player's B). What is
  item 7 followed the same day (feedback, breakthrough role, engine cadence); next is a play test of those.

#### Player plan bugs (2026-12-01, `Recordings/20261201_135815_GER`, Germany against Poland)

- No offensive was ever created, for the player (the AI's offensives are its own, `ai_offensive`): `EnemyPieces`'
  fast path (shared piece labels, from the large-war performance pass) fills only the enemy provinces next to the
  line, and `OffensiveFrontList` looked up the target there, so every target deeper in found no front, and the
  preview arrow didn't show. Fixed with `EnemyPieces(..., also: target)`; a refused offensive now leaves a
  `plans` / `offensive_refused` note.
- Divisions couldn't reach a front across the sea (East Prussia from the rest of Germany: "can reach none of the
  fronts"): `Distribute`'s `Reaches` said two different land pieces never connect, though a path may sail between
  friendly ports as a manual order does. It now searches once per pair of pieces. Area defence and fallback lines
  still look at land pieces only.
- A manual order took the division off its plan; HOI4 keeps it assigned. Now it stays in the plan and keeps its
  place on the line (the front's count still has it); `Hold` and the offensives leave it alone until the order is
  done, then it goes back to its place.
- Merging the player's armies (or any army change) left the joined divisions out of the plans until the next hour,
  never while paused; a gone army's lines stayed drawn. `Hoi4Armies.PruneGroups` (every army change) now calls
  `PruneArmyless`: a gone army's plans and offensives go, and the player's divisions that changed army leave the
  old lines and join the new army's at once (the AI's still at the hour).
- 2026-12-01, from a run to 1939 (`Recordings/20261201_230506_CUB`), compiles, not yet play-tested:
  - Japan defended a 3-province line in Korea for a year with 94 divisions: its stance weighed the 30 divisions on
    that landmass alone against all 87 Chinese ones (ratio 0.59). The stance now also counts allies fighting the same
    enemy there and the country's divisions on landmasses without a front (they can come by sea); the line itself is
    still planned for those on the spot.
  - The posture counted the enemy facing a theatre by number: 94 Japanese divisions held a front they beat at odds of
    23 to 1. Facing enemies are now counted in our divisions' worth (attack, defence, breakthrough, times strength
    and organisation left, against our average).
  - Divisions moved between armies only when a whole theatre was over budget: China kept 32 divisions on 2 provinces
    in one army and 3 on the next 2. An army more than a quarter (at least 2) over its share now hands divisions to
    one of the same theatre as far under it, the ones nearest its section first (`ai_country` / `transfer`).
  - Peacetime: `Hoi4BattlePlans.AIPeace.cs` (borders of likely enemies, garrisons; `ai_peace` notes).
