# War AI

How the AI fights its land wars: three layers, each writing only its own outputs and reading the layers below as
reports, never ordering units of another layer's. The AI uses the player's kind of front lines and the same
commands. This doc describes how it works now. The rebuild that led here (2026-11-23 to 12-05, recordings and fixes
step by step) is in the git history of `Docs/ai-layers.md`. Every value named here is an AI define
(`Hoi4AIDefines`, `common/hoi4_ai.json5`, Docs/ai-settings.md); the numbers given are the defaults.

| Layer | Owns | Code | When |
|---|---|---|---|
| Country | theatres, postures, budgets, armies and their membership | `Hoi4BattlePlans.AICountry.cs`, `AIDefence.cs` | plans weekly or early on a change, follows daily |
| Strategic | each army's front lines, offensives | `Hoi4BattlePlans.AICountry.cs` (lines), `AIOffensives.cs` | daily per country at its hour |
| Tactical | attack, break-off, breakout and exploit orders | `Hoi4EnemyAI.cs` | hourly, each country at its hour of the day |

Peacetime garrisons are `Hoi4BattlePlans.AIPeace.cs`; armies are `Hoi4Armies` (an owner each; the player's UI
lists only the player's). At peace, border posts stand on our side's provinces next to a likely enemy (allied land
included, see **Our side**). Likely (`NeighbourThreats`): a war goal, a justification or a running focus that leads to war with it
(`will_lead_to_war_with`, `Hoi4Focus.LeadsToWar`) either way, also between the two
blocs (each country with its faction, overlord and subjects, who join the war), then a war strategy either way, then
a neighbour at war elsewhere. A landmass whose posts want more divisions than it has gets them by sea from landmasses
with spare (`ShipPeace`, weekly: East Prussia against Poland).

**Our side:** an AI country's fronts, its peacetime border posts and its tactical targets run over the land it
controls and over allied land it may stand in on its own landmasses (`AISide`, an hour's cache), so it holds an
ally's border as its own (Germany in Slovakia and the Bohemian protectorate against Poland). Allied land it can't
walk to (an ally's colonies across the sea) stays the ally's. The player's lines run over the player's land only.

## Country layer

- **When:** `RunCountry` decides. `PlanCountry` runs weekly (`PlanDays`) or early: first plan, other enemies, front
  ±25%, an army gone, or over a tenth of the front beyond every section's `CarryHops` reach. On other days
  `FollowCountry` carries the sections onto today's front (a front province goes to a section within `FollowHops`)
  and updates lines, membership and posture with the plan's theatres and budgets. Route costs are cached for a
  plan's lifetime. Each plan's note says why it planned.
- **Landmasses:** pieces of our land walkable from each other, split only on enemy-controlled land. Budgets are per
  landmass (its own divisions, its own main effort).
- **Theatres:** our front provinces against every enemy we border, joined through land adjacency across enemies.
  Stretches within `MergeHops` are one theatre; one shorter than `MinTheatre` joins one within `SliverHops`.
- **Need:** max(front provinces, facing x (`HoldMin` + danger)). Facing is the enemy divisions within `FacingHops`,
  counted in our divisions' worth (attack, defence, breakthrough, times strength and organisation left). Danger =
  `HomeScale` / (`HomeScale` + the enemy's cheapest route from that front to our core victory points), so a front
  needs 0.5x the enemy far from home up to 1.5x at the core. The main effort needs `AttackRatio` x facing.
- **Own land first:** a front province on an ally's land counts `AllyFrontShare` (0.5) toward the need (the ally
  holds it too; land we took from the enemy counts in full). Within a theatre a province weighs 1, plus
  `OwnLandExtra` on our own land and `LiberateExtra` next to our land the enemy holds (`FrontWants`, on top of the
  pocket weights): armies' budgets and their lines' slots follow it. A theatre's score is times 1 + `LiberateScore`
  x the share of its front next to our lost land. China's divisions held Shanxi's front in the north while Japan
  took China's south; the plan note shows each theatre's `own`, `ally` and `liberate` provinces.
- **Score:** (`ProgressBase` + the enemy's surrender progress) x `ScoreScale` / (1 + route cost on to the enemy's
  victory points), times 1 + danger, times the liberation factor (above), times momentum. Each connected piece of the
  enemy's land has routes to its own victory points; off its main body they start `DetachedObjective` (2) times as
  far, so a front touching only a colony or a pocket still ranks (Ethiopia against Italy's East Africa, Egypt against
  Libya) while the main body pulls harder where both are in reach. No route (a piece without victory points): score 0.
- **Posture:** the best score is the main effort; it attacks while its armies have `AttackRatio` (1.5) times what
  faces it. It is kept `CommitDays` (60) and a switch needs `ScoreToSwitch` (1.5) times its score. Any other theatre
  attacks once it has `OverwhelmRatio` (2) times what faces it, else holds.
- **Feedback:** momentum, (`MomentumBase` + offensives reached) / (`MomentumBase` + given up) in the last
  `MomentumDays`, between 1/2 and 2, scales the score (a stalling main effort gives way). Pressure, the front
  provinces lost in the last `PressureDays` that the enemy still holds, as a share of the front, raises the need.
- **Budget:** needs first, capped by supply: `SupplyOverstack` (2) times what the front's supply feeds
  (`DivisionsPerSupplyPoint`), never under `EnemyCountFactor` (1.2, HOI4's AI_FRONT_MAX_UNITS_ENEMY_COUNT_FACTOR)
  times the enemy facing it. At half supply a division keeps ~0.88 of its attack and its organisation (the cap
  starts below half), so twice the divisions hit ~1.75 times as hard; capped at 1x, Germany held Poland's front for
  months with 70-80 divisions in reserve. The surplus to the main effort, then the next scores; the rest is
  reserve. When short, each theatre gets the same share of its need.
- **Armies:** ⌈budget / `ArmySize` (24)⌉ per theatre, each holding a contiguous section of its front. Sections are
  carried to the new front by nearness (`CarryHops`), so army ids hold; a theatre needing fewer armies merges the
  smallest away, needing more splits the longest. Each army keeps one connected stretch. Armies left without a
  theatre go to a pool, and a theatre short of armies takes the nearest pooled one within `TransferKm`.
- **Enemy pockets:** each enemy pocket province with defenders (`Hoi4EnemyAI.FindEnemyPockets`, the tactical
  layer's definition) needs `AttackRatio` x their worth, shared over our section provinces next to it; a province
  weighs 1 plus its shares (`PocketWants`). Armies' budgets split by weighted section size (weekly), and their AI
  lines place divisions by the weights (`Hoi4BattlePlan.Want`, refreshed daily; note `ai_country` / `pocket`).
  With an even spread 17 German divisions faced 23 Polish ones in Warsaw while 80 sat in reserve; with the
  weights Poland fell on 13 December 1939 (war from 1 September) instead of June 1940.
- **Membership:** a division keeps its army while there's room. A theatre over budget releases (furthest first);
  an army more than a quarter (at least 2) over its share hands divisions to one of the same theatre as far under.
  Armies fill from reserve within `MaxTransferHops`. The main effort's armies take reserves first, and the fast
  ones (`FastKmh` and up: motorised, mechanised, armour). Pockets (a theatre off the capital's landmass) keep the
  divisions already inside; nobody is sent in.
- **Reserves:** starving reserve divisions walk to fed provinces (`RestReserves`, below `RestBelow` of their
  need). With none in reach, on a landmass other than the capital's that holds more than its theatres need, they
  sail home (`ShipHome`; Italy's surplus starved a year in East Africa fighting nobody). A landmass short of divisions gets idle reserves from landmasses with more by naval transfer
  (`ShipReserves`); divisions being shipped are out of the armies' reach until they land. Marches of 8 provinces or
  more go by rail (`Hoi4Redeployment`, HOI4's FRONT_MIN_PATH_TO_REDEPLOY), never with a sea leg.
- **Posts:** the reserve left after the armies took theirs (supply caps their budgets, so a large army at war has
  far more than its fronts use) waits where it's useful instead of where its last war left it (`PostReserves`,
  `Hoi4BattlePlans.AIReserves.cs`; Germany, mid-1943 in a stress test, had 365 of 538 divisions idle in France,
  Switzerland and Yugoslavia). Weekly per landmass, the line's gaps first (front provinces no army division stands
  on or marches to, one each: the line is covered before anything else), then our ports (one each, by `PortWeight` + victory points),
  then our side's borders with countries we're not at war with (each at least one, up to `BorderMax` by the
  peacetime threat), then the reserve lines behind the front (below), then the capital, victory points and ports as
  garrisons; each place at most what its supply feeds, never the front (the armies') beyond its gaps. Daily orders, at most a tenth of the
  reserve; daily too, a gap that opens takes the nearest free reserve division within `GapHops` (4) that isn't
  holding another front province (`FillGaps`, note `gap_fill`). Posted divisions stay
  reserve, so an army short of divisions still takes them. A country at war without a land front (no armies)
  posts all its divisions this way.
- **Notes:** `ai_country` (`theatres`, `main_effort`, `armies`, `transfer`, `reserve`, `ship`, `posts`, `post_move`, `reserve_lines`).

### Reserve lines

The armies always hold the front itself, every province of it, as HOI4's AI does: a weak country fights for each
province instead of giving land up. The reserve the armies didn't take waits on lines behind the front, so a
breakthrough meets a manned line instead of empty land; a big army (Germany, the Soviet Union) gets several, one
behind the other (`Hoi4BattlePlans.AIDefence.cs` `SolveReserveLines`, prototype `Tools/prototypes/defence/lines.py`,
after hoi4-custom-ai). This replaced a defensive stance in which an outmatched landmass gave up its border to hold
one such line with every division (Ethiopia, Poland); the line solver is the same.

- **The line:** a minimum cut (engine `Core.Graph.MinCut`) over our land on the landmass behind a band `ReserveGap`
  (3) provinces deep: behind the front for the first line, behind the line before for the next, up to
  `ReserveLines` (3). The band counts as the enemy's. Within `CutHops` of it, crossing a province costs the
  divisions needed to hold it (from the divisions' real stats, terrain, rivers, dug in); giving it up costs its
  victory points, factories and a little land. Swept over `Prices` x `Depths`. The pick: the most victory points
  the reserve left can hold; else the most with a division per front province (the cheapest within `VpSlack`);
  else no line. A line takes its need (at least one a front province), spread by need and the enemy that can reach
  it; a capital or a city whose loss breaks the surrender buffer is critical (a full stack).
- **Manning:** the weekly posts (above) fill each line's provinces up to its want, lines in order, while the reserve
  lasts. Posted divisions stay reserve: an army short of divisions takes them.
- **Rarely solved:** lines aren't fought on, so they are kept until `ReserveLineDays` (30) old, the landmass's front
  or the reserve left for the lines changes by a third, or the enemy reaches a line. Note `ai_country` /
  `reserve_lines` (why, each line's front, kept land, victory points, need and divisions), cost `ai_reserve_lines`.

## Strategic layer

- **Front lines:** one plan per army and enemy its section faces, the player's kind of plan (Section: the section's
  front against that enemy; Outside: the enemy's other front, so the hourly refresh follows the border without
  creeping into a neighbour's stretch). AI plans aren't drawn and don't fire `Changed` unless shown.
- **Offensives** (`AIOffensives.cs`, prototype `Tools/prototypes/ai_armies/offensives.py`, after HOI4's NAI.AIFC_*):
  daily after the country layer, each attacking theatre searches cheapest paths into enemy land (adjacency x
  terrain x forts x hub x naval base x rail) up to `MaxCost`. Targets are enemy-held supply hubs (`HubScore`), naval
  bases (`NavalScore` + level), victory points of `VpThreshold` or more and capitals (+`CapitalScore`); at most
  `MaxFronts` a country. An offensive belongs to its target and is run by the theatre that reaches it cheapest.
  Freshness starts at `FreshBase`, drains `FreshPerDay` + `FreshSupplyPerDay` x supply a day while its theatre
  attacks, gains `FreshOnProgress` a province of progress; at 0 the target waits `RetryDays`. Active while the
  theatre's divisions average `ActivateOrg` organisation and `ActivateInPosition` stand in their sections; off after
  `DeactivationDays` failing days. These are light per-country states, not `Hoi4Offensive` objects. Notes
  `ai_offensive` (pick, progress, activate, deactivate, stale, reached, ended, out_of_reach).

## Tactical layer

`Hoi4EnemyAI`, each country at its own hour (`Core.AI.AICadence`):

- **Attackers come only from the line** (`Reach` 1: divisions next to the target), and leave it rested
  (`MinOrganisation`) and not battered (`MinStrength`), one from each neighbouring province in turn, those without a
  river to cross first, so a group comes from every side. The width is the battle's (`Hoi4Combat.AttackWidth`: the
  terrain's plus its support width per direction beyond the first), in the odds too; a group short of good odds
  gathers up to `ReserveDepth` times it. **One stays behind** (`MustStay`, as a player keeps one back): a division
  doesn't leave when that would empty its province, none of ours is marching in to fill it, and an enemy division
  next to it from another direction than the target could walk in. With one on its way there, or no enemy beside
  it but the target's, it goes. A breakout takes everyone.
- **Walking into empty land:** an enemy province with no defenders and nobody marching to it may also be taken by a
  tired division next to it (below `MinOrganisation`, down to `WalkOrganisation` 0.2, not battered): Italy's
  divisions at half supply in Ethiopia sat under the attack threshold, in front of empty provinces, for weeks.
- **Enemy pockets** (`EnemyPockets`): enemy-held land of at most `PocketProvinces` (8) whose other neighbours are
  held by nobody allied to its holder (the coast doesn't count): its defenders have nowhere to retreat, so they are
  destroyed when they break. Their provinces are attacked right after breakouts, smallest pocket first, on any
  front (holding or not, offensive stale or not), at `PocketOdds` (0.6) without the bold roll (note
  `ai/attack_pocket`). Before this, a ringed Dutch capital with 8 divisions and Gdynia with 14 sat unattacked for
  months: the odds used one side's width and no front was attacking there.
- **Targets:** after breakouts and enemy pockets, an active offensive's path and its neighbours first, nearest the target first, the only place
  uneven fights (`BoldOdds`, `BoldChance`) are taken; good odds (`GoodOdds`) on the rest of that theatre's front;
  holding fronts take bulges at `StrongOdds` and walk into undefended provinces.
- **Break-off**, hourly: attackers worn to `BreakOffOrganisation` / `BreakOffStrength`, or a side below
  `BreakOffPercent` of the battle's organisation.
- **Pockets** (cut off with no coast and no neutral or allied neighbour) break out across the border province
  nearest the main body, at any odds but hopeless.
- **Exploit:** on an active path with 2+ empty enemy provinces ahead, up to `ExploitGroup` free fast divisions drive
  up to `ExploitHops` deep in one march (note `ai/exploit`, `ai/exploit_none`).
- Orders go through the player's commands (`QueueUnitMovementCommand`), so combat, retreat and occupation apply
  unchanged. AI offensives aren't the player's `Hoi4Offensive` objects, so the player's offensive mover (`Advance`)
  never moves AI divisions: one attack decider per division.

## Reading it

- Menu **HOI4 > Show AI Plans** draws every AI army's lines and offensive arrows in its colour.
- `python Tools/recorder/report.py`: the War AI section (theatres, main efforts, armies, plans by reason), defence,
  and the offensives table. Notes as above; `perf.tsv`'s "plans" and "ai" columns for cost.
- `python Tools/recorder/unit.py REC ID` for one division's story.

## Invariants

- **Determinism:** game time only, id-ordered loops, integer or fixed-point maths, no float positions in decisions
  (the drawn path is presentation and never feeds the simulation; see the note in `Hoi4Offensive`).
- **No AI churn in the UI:** AI plan changes don't fire `Changed` or rebuild the mesh unless drawn.
- **One owner per decision:** the country layer owns army membership, the strategic layer owns slots (through plans)
  and offensives, the tactical layer owns attack and break-off orders.
- **Cost:** run only as often as needed (weekly plans, daily follow, hourly only next to the line); memoise fronts
  within a run (`BeginFrontsMemo`). Check `perf.tsv` after a change.

## Lessons from the rebuild

- Budgets that follow the front's length day to day cause churn (thousands of joins and releases): release per
  theatre and only well over budget, fetch from far only when well under.
- Gathering attackers from 3-5 provinces away pulled holders off the line and left holes; attack from the line.
- An enemy counted by number, not worth, made 94 divisions hold a front they beat 23 to 1.
- Theatres joined across landmasses let a cut-off piece take the main front with it.
- Check numeric helpers on real ranges: `FP.Pow` overflowed in the defence line's price bisection and every line
  before 2026-12-05 was chosen from garbage prices.

Open items are in `Docs/to-look-at.md` ("War AI").
