using System.Collections;
using System.Collections.Generic;
using Core;
using Core.Units;
using Hoi4.Map;
using Hoi4.SaveLoad;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: HOI4 land battles, reduced. Like HOI4, a battle is fought across a border, not inside a
    /// province: a division ordered into a province that holds divisions of a country at war with it
    /// is held in its own province (the engine's ArrivalBlocker) and attacks from there. Every game
    /// hour the attackers of a target province fight its defenders, following the HOI4 wiki's "Land battle"
    /// page: attacks vs defences give hits, hits take
    /// organisation and strength; divisions beyond the combat width wait in reserve. A defender at zero
    /// organisation retreats to a friendly neighbouring province (destroyed when there is none); an
    /// attacker at zero organisation drops its order. Once the target is empty the attackers walk in.
    /// The ground (Hoi4CombatTerrain): the target province's terrain sets the combat width (plus its support
    /// width for each attack direction beyond the first) and the attackers' terrain penalty; attacking across a
    /// river costs 30% (small) or 60% (large) for the divisions attacking over it.
    /// Attacker modifiers (planning from Hoi4BattlePlans, terrain, river) and defender modifiers (entrenchment:
    /// +2% per level, HOI4 DIG_IN_FACTOR) multiply each division's attack, defence and breakthrough, like
    /// the wiki's combat factors. Entrenchment grows 1 a day (UNIT_DIGIN_SPEED) up to 5 (UNIT_DIGIN_CAP) for
    /// a division standing still out of battle, and is lost as soon as it moves or attacks.
    /// Commanders: attack and defence skills and traits (Hoi4CommanderEffects), and they gain experience here.
    /// Left out: forts, night, stacking. Occupation is Hoi4Occupation.
    /// All maths is FixedPoint64 and every loop runs in id order, so a battle ends the same on every machine.
    /// </summary>
    public sealed class Hoi4Combat : MonoBehaviour
    {
        // Damage scales: 1 is HOI4's own rate (the wiki's 0.053 org and 0.06 hp per hit on the displayed values;
        // hoi4-custom-ai's battle.py the same). They were 10 and 3 ("an even fight lasts a few days"), which a real
        // HOI4 game of Ethiopia (hoi4-recorder recording real_ETH_20261201) showed ten to twenty times too fast:
        // there six Italian divisions took two Ethiopian mountain divisions from 100% to 95% and 81% organisation
        // in two days in the hills, and Italy's attacks ran for weeks (some all spring); here two broke three in 59
        // hours.
        static readonly FP OrgScale = FP.One;
        static readonly FP HpScale = FP.One;
        static readonly FP RecoveryPerHour = FP.FromFraction(1, 100); // of max organisation: losing it above a low-supply cap
        static readonly FP InfraOrgImpact = FP.FromFraction(25, 100);  // ours, fitted: -25% at no infrastructure (HOI4 tooltip in Wello; INFRA_ORG_IMPACT is 0.5)
        static readonly FP ReliabilityOrgRegain = FP.FromFraction(-3, 10); // RELIABILITY_ORG_REGAIN, per missing reliability
        static readonly FP ReliabilityWeather = FP.FromInt(3);         // RELIABILITY_WEATHER: weather's effect x (1 + 3 x missing reliability)
        static readonly FP MovingOrgPerHour = FP.FromFraction(2, 10);  // HOURLY_ORG_MOVEMENT_IMPACT: organisation lost every hour on the move
        public static readonly FP ConquerOrgLoss = FP.FromFraction(2, 10); // ORG_LOSS_FACTOR_ON_CONQUER: of max organisation, on taking an enemy province
        static readonly FP DigInFactor = FP.FromFraction(2, 100);     // HOI4 DIG_IN_FACTOR: +2% per entrenchment level
        public static readonly FP DigInCap = FP.FromInt(5);           // HOI4 UNIT_DIGIN_CAP
        static readonly FP DigInPerDay = FP.One;                      // HOI4 UNIT_DIGIN_SPEED
        static readonly FP MinFactor = FP.FromFraction(1, 100);       // wiki: the combined factor is at least 1%
        static readonly FP OrgPerHit = FP.FromFraction(53, 1000);     // wiki: 0.053 org per hit, times the die
        static readonly FP HpPerHit = FP.FromFraction(9, 100);        // wiki: 0.06 hp per hit, times a 1.5 die
        static readonly FP ArmouredDie = FP.FromFraction(7, 2), Die = FP.FromFraction(5, 2);
        static readonly FP HitsWhileDefended = FP.FromFraction(1, 10), HitsBeyond = FP.FromFraction(4, 10);
        static readonly FP MinRate = FP.FromFraction(1, 10000);
        const int RetreatDays = 1;

        public sealed class Battle
        {
            public ushort From, To;       // the attackers' main province and the one attacked
            public int AttackerPercent;   // the battle's percentage: the attackers' share of the organisation both sides have left (Fight)
            public int Width;             // combat width: the target's terrain, plus support width per extra direction
            public int Directions;        // provinces the attack comes from
            public int River;             // largest river crossed by an attacker: 0 none, 1 small, 2 large
            public List<ushort> Attackers, Defenders; // everyone in it, front line and reserve (recorder)
            public List<ushort> AttackerFront, DefenderFront; // the ones within the combat width
        }

        public static Hoi4Combat Instance { get; private set; }

        /// <summary>Battles going this hour (counters draw a marker on the border between From and To).</summary>
        public static readonly List<Battle> Battles = new List<Battle>();
        readonly HashSet<ushort> underAttack = new HashSet<ushort>(); // provinces attacked in the last hour (RetreatTarget)

        GameState gameState;
        readonly Dictionary<ushort, List<ushort>> byProvince = new Dictionary<ushort, List<ushort>>();
        readonly Dictionary<ushort, List<ushort>> attackersOf = new Dictionary<ushort, List<ushort>>();
        readonly HashSet<ushort> fighting = new HashSet<ushort>();
        readonly List<ushort> destroyed = new List<ushort>();
        int lastBattleCount;
        readonly HashSet<ushort> retreating = new HashSet<ushort>(); // broken divisions marching to safety
        /// <summary>The retreating divisions (read only: Hoi4Recorder).</summary>
        public static IReadOnlyCollection<ushort> Retreating => Instance != null ? Instance.retreating : (IReadOnlyCollection<ushort>)System.Array.Empty<ushort>();
        // Defenders given a move order while in their battle (HOI4: a withdrawal, the grey arrow): they leave when
        // the march gets there. A march already under way when the attack came stays a march: the division stays
        // in the battle (ArrivalBlocker) and walks on when it is over
        readonly HashSet<ushort> withdrawing = new HashSet<ushort>();
        Core.Units.UnitMovementQueue movementQueue; // its Arrived and Started: synchronous, in order with the hour

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4Combat");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Combat>();
        }

        void Awake() => Instance = this;

        /// <summary>In a battle in the last hour, attacking or defending (front line or reserve).</summary>
        public static bool IsFighting(ushort unitId) => Instance != null && Instance.fighting.Contains(unitId);

        /// <summary>A broken division marching to safety (out of the fight; don't give it other orders).</summary>
        public static bool IsRetreating(ushort unitId) => Instance != null && Instance.retreating.Contains(unitId);

        IEnumerator Start()
        {
            while (Hoi4Divisions.Instance == null || !Hoi4Divisions.Instance.IsLoaded
                   || Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || Engine.ArchonEngine.Instance.GameState.Time == null
                   || Engine.ArchonEngine.Instance.GameState.Units == null
                   || Engine.ArchonEngine.Instance.GameState.Units.MovementQueue == null)
                yield return null;
            gameState = Engine.ArchonEngine.Instance.GameState;
            gameState.Units.MovementQueue.TicksPerDay = 24; // HOI4 divisions advance every hour
            var gs = gameState;
            gameState.Units.MovementQueue.LegTicks = (unit, from, to) => Hoi4Movement.LegHours(gs, unit, from, to); // hours
            gameState.Units.MovementQueue.ArrivalBlocker = Blocks;
            // the movement queue's own callbacks, not the per-frame events: a frame can run many hours
            movementQueue = gameState.Units.MovementQueue;
            movementQueue.Arrived += Arrived;
            movementQueue.Started += Started;
            Hoi4.SaveLoad.Hoi4Saves.Register("combat", 1, Save, Load, missing: Clear);
        }

        // ---- save and load (Docs/save-load.md) -------------------------------------------------------------------

        void Clear()
        {
            Battles.Clear(); fighting.Clear(); retreating.Clear(); withdrawing.Clear(); underAttack.Clear();
            lastBattleCount = 0;
        }

        static void WriteList(System.IO.BinaryWriter w, List<ushort> list)
        {
            w.Write(list?.Count ?? 0);
            if (list != null) foreach (ushort u in list) w.Write(u);
        }

        static List<ushort> ReadList(System.IO.BinaryReader r)
        {
            int n = r.ReadInt32();
            var list = new List<ushort>(n);
            for (int i = 0; i < n; i++) list.Add(r.ReadUInt16());
            return list;
        }

        /// <summary>Section "combat": the battles going (where from and where, percentage, width, directions, river,
        /// everyone in each and who is on the front line, in order), the divisions fighting, those retreating and those
        /// withdrawing. A battle's next hour is worked out from the divisions' marches (the engine's), so it goes on
        /// where it was; the battles list is what the hour reads before its own (retreat targets, contested provinces).</summary>
        void Save(System.IO.BinaryWriter w)
        {
            w.Write(Battles.Count);
            foreach (var b in Battles)
            {
                w.Write(b.From); w.Write(b.To); w.Write(b.AttackerPercent); w.Write(b.Width); w.Write(b.Directions); w.Write(b.River);
                WriteList(w, b.Attackers); WriteList(w, b.Defenders); WriteList(w, b.AttackerFront); WriteList(w, b.DefenderFront);
            }
            w.WriteIds(fighting);
            w.WriteIds(retreating);
            w.WriteIds(withdrawing);
        }

        void Load(System.IO.BinaryReader r, int version)
        {
            Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
                Battles.Add(new Battle
                {
                    From = r.ReadUInt16(), To = r.ReadUInt16(), AttackerPercent = r.ReadInt32(), Width = r.ReadInt32(),
                    Directions = r.ReadInt32(), River = r.ReadInt32(),
                    Attackers = ReadList(r), Defenders = ReadList(r), AttackerFront = ReadList(r), DefenderFront = ReadList(r),
                });
            r.ReadIds(fighting);
            r.ReadIds(retreating);
            r.ReadIds(withdrawing);
            lastBattleCount = Battles.Count;
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            if (gameState != null)
            {
                if (gameState.Units?.MovementQueue != null && gameState.Units.MovementQueue.ArrivalBlocker == (System.Func<ushort, ushort, bool>)Blocks)
                    gameState.Units.MovementQueue.ArrivalBlocker = null;
            }
            if (movementQueue != null)
            {
                movementQueue.Arrived -= Arrived;
                movementQueue.Started -= Started;
            }
            Battles.Clear();
        }

        /// <summary>
        /// Organisation regained in an hour out of battle, as HOI4's tooltip adds it up: the template's recovery rate
        /// (sub-units' default_morale) x (1 + modifiers), never below 0. Modifiers: low supply (minus what it lacks),
        /// infrastructure (-25% at none, 0 at full), unreliable equipment (-30% x missing reliability) and the weather
        /// (light rain to sandstorm, heat and cold; times 1 + 3 x missing reliability). Checked against an Italian
        /// irregular division in Wello, out of supply in the heat: 0.16 x (1 - 25% - 81% - 12% - 18%) = 0.
        /// It was 1% of max organisation an hour x (1 - 20% of the supply lack): starving divisions recovered at 80%.
        /// </summary>
        public static FP RecoveryRate(Hoi4Division d, ushort province)
        {
            FP missing = FP.Clamp(FP.One - d.Reliability, FP.Zero, FP.One);
            if (d.Reliability <= FP.Zero) missing = FP.Zero; // no reliability known: no penalty
            int infra = System.Math.Min(5, Hoi4.Construction.Hoi4Buildings.Level(Hoi4Regions.State(province), "infrastructure"));
            FP mod = Hoi4.Supply.Hoi4Supply.RecoveryModifier(d.UnitId)
                     - InfraOrgImpact * FP.FromInt(5 - infra) / 5
                     + ReliabilityOrgRegain * missing
                     + Hoi4.Weather.Hoi4Weather.OrgRegain(province) * (FP.One + ReliabilityWeather * missing);
            FP rate = d.Recovery > FP.Zero ? d.Recovery : d.MaxOrganisation * RecoveryPerHour; // a template without the stat: as before
            return FP.Max(FP.Zero, rate * (FP.One + mod));
        }

        /// <summary>Engine arrival gate: a division may not enter a province held by a country at war with it.</summary>
        /// <summary>
        /// True while enemies in FROM are attacking INTO: the divisions in INTO can't attack FROM back along the same
        /// line. Only that line: the province can still be attacked from our other provinces next to it (it was
        /// every one of them, so a pocket that kept attacking out could never be attacked at all).
        /// </summary>
        public static bool IsAttackedFromInto(ushort from, ushort into)
        {
            foreach (var b in Battles)
                if (b.From == from && b.To == into) return true;
            return false;
        }

        /// <summary>Presentation (grey move arrow, like a retreat): a division ordered to move while it defended in a
        /// battle. It fights on until the march gets it out of the province.</summary>
        public bool IsWithdrawing(ushort unitId) =>
            gameState != null && withdrawing.Contains(unitId) && gameState.Units.MovementQueue.IsUnitMoving(unitId);

        /// <summary>Defending in a battle this hour (not attacking, not retreating): plans and the AI leave it there
        /// until the battle ends; only the player's order moves it (a withdrawal).</summary>
        public bool IsHoldingInBattle(ushort unitId) =>
            gameState != null && fighting.Contains(unitId) && !retreating.Contains(unitId) && !IsAttacking(unitId) && Defending(unitId);

        /// <summary>The division stands in a province under attack (it defends there).</summary>
        bool Defending(ushort unitId)
        {
            if (!gameState.Units.HasUnit(unitId)) return false;
            ushort at = gameState.Units.GetUnit(unitId).provinceID;
            foreach (var b in Battles) if (b.To == at) return true;
            return false;
        }

        void Arrived(ushort unitId, ushort from, ushort to) => OnArrived(unitId, to);
        void Started(ushort unitId, ushort from, ushort to) => OnOrdered(unitId);

        /// <summary>A move order: given to a defender in its battle, it is a withdrawal (not an attack: a defender
        /// attacking out of its province is fighting another battle).</summary>
        void OnOrdered(ushort unitId)
        {
            if (gameState == null || retreating.Contains(unitId)) return;
            if (fighting.Contains(unitId) && Defending(unitId) && !IsAttacking(unitId)) withdrawing.Add(unitId);
            else withdrawing.Remove(unitId);
        }

        /// <summary>Engine arrival gate: no entering a province an enemy holds (EnemyHolds), no going to sea without
        /// free convoys (Hoi4Navy.BlocksEmbark), and a defender whose march was under way when the attack came stays
        /// in its battle until it is over (HOI4: only an order given in battle withdraws).</summary>
        bool Blocks(ushort unitId, ushort province)
        {
            if (EnemyHolds(unitId, province)) return true;
            if (Hoi4.Navy.Hoi4Navy.Instance != null && Hoi4.Navy.Hoi4Navy.Instance.BlocksEmbark(unitId, province)) return true; // no convoys free
            return fighting.Contains(unitId) && !withdrawing.Contains(unitId) && !retreating.Contains(unitId) && Defending(unitId);
        }

        /// <summary>Presentation (red move arrow, attack counter): this division's move is an attack, its next
        /// province holds an enemy division or is land an enemy controls (an empty one is taken on arrival).</summary>
        public bool IsAttacking(ushort unitId)
        {
            if (gameState == null || retreating.Contains(unitId)) return false;
            if (!gameState.Units.MovementQueue.TryGetMovementState(unitId, out var st)) return false;
            ushort to = st.destinationProvinceID;
            if (EnemyHolds(unitId, to)) return true;
            var diplomacy = gameState.Diplomacy;
            ushort country = gameState.Units.GetUnit(unitId).countryID;
            ushort holder = Hoi4Occupation.ControllerOf(gameState, to);
            return diplomacy != null && holder != 0 && holder != country && diplomacy.IsAtWar(country, holder);
        }

        bool EnemyHolds(ushort unitId, ushort province)
        {
            var diplomacy = gameState.Diplomacy;
            if (diplomacy == null || !gameState.Units.HasUnit(unitId) || retreating.Contains(unitId)) return false;
            if (Hoi4Regions.IsWater(province)) return false; // divisions at sea (naval transfer) pass each other: their convoys meet ships, not divisions (Hoi4Navy.Convoys)
            ushort country = gameState.Units.GetUnit(unitId).countryID;
            foreach (ushort other in gameState.Units.GetUnitsInProvince(province))
            {
                if (retreating.Contains(other)) continue; // already leaving
                ushort c = gameState.Units.GetUnit(other).countryID;
                if (c != country && diplomacy.IsAtWar(country, c)) return true;
            }
            return false;
        }

        /// <summary>One hour of fighting; called by Hoi4Simulation.</summary>
        public void SimulateHour()
        {
            if (gameState == null) return;
            var diplomacy = gameState.Diplomacy;
            var divisions = Hoi4Divisions.Instance;
            if (diplomacy == null || divisions == null) return;
            var units = gameState.Units;

            foreach (var l in byProvince.Values) l.Clear();
            retreating.RemoveWhere(id => !units.MovementQueue.IsUnitMoving(id));
            withdrawing.RemoveWhere(id => !units.MovementQueue.IsUnitMoving(id));
            foreach (ushort id in units.GetAllUnits())
            {
                if (retreating.Contains(id)) continue; // retreating divisions take no part
                ushort p = units.GetUnit(id).provinceID;
                if (!byProvince.TryGetValue(p, out var list)) byProvince[p] = list = new List<ushort>();
                list.Add(id);
            }

            // Attackers: every moving division whose next province holds an enemy (the attack starts with the move, and the gate holds it at the border if the march ends first), grouped by the province they attack
            foreach (var l in attackersOf.Values) l.Clear();
            foreach (ushort id in units.MovementQueue.GetMovingUnits()) // a copy, in id order
            {
                if (divisions.Get(id) == null || retreating.Contains(id)) continue;
                if (!units.MovementQueue.TryGetMovementState(id, out var st) || !EnemyHolds(id, st.destinationProvinceID)) continue;
                if (!attackersOf.TryGetValue(st.destinationProvinceID, out var list))
                    attackersOf[st.destinationProvinceID] = list = new List<ushort>();
                list.Add(id);
            }

            underAttack.Clear(); // last hour's battles: where a retreat would walk into another fight
            foreach (var b in Battles) underAttack.Add(b.To);
            Battles.Clear();
            fighting.Clear();
            destroyed.Clear();
            RedirectRetreats(diplomacy); // byProvince is this hour's: a destination an enemy took or stands in
            // Battles in province order: a division can take part in one and be destroyed in another
            var targets = new List<ushort>();
            foreach (var kv in attackersOf) if (kv.Value.Count > 0) targets.Add(kv.Key);
            targets.Sort();
            foreach (ushort target in targets)
            {
                attackersOf[target].Sort();
                Fight(target, attackersOf[target], diplomacy, divisions);
            }
            // army experience: an hour in battle for each division fighting (Hoi4Experience; counts, order-free)
            foreach (ushort id in fighting) Hoi4Experience.CombatHour(units.GetUnit(id).countryID);
            // and doctrine mastery: the hours each division fought (Hoi4Doctrines)
            foreach (ushort id in fighting) Hoi4.Doctrines.Hoi4Doctrines.CombatHour(id);

            // Divisions out of contact regain organisation, on the move too; a division on the move (marching,
            // attacking or retreating) loses 0.2 an hour on top (HOURLY_ORG_MOVEMENT_IMPACT), so a march leaves it
            // just under full (real HOI4 snapshots: a full division that moved a province has a median 97% the next
            // day), and leaves its entrenchment behind
            foreach (var d in divisions.All.Values)
            {
                if (d.Entrenchment > FP.Zero && units.MovementQueue.IsUnitMoving(d.UnitId))
                    d.Entrenchment = FP.Zero;
                if (fighting.Contains(d.UnitId)) continue;
                if (Hoi4Redeployment.HoldsOrganisation(d.UnitId)) continue; // on a train: held where it dropped to
                bool moving = units.MovementQueue.IsUnitMoving(d.UnitId) && !units.MovementQueue.IsBlocked(d.UnitId);
                // low supply caps organisation (down to 35% of max) and slows its recovery (Hoi4Supply); above the cap
                // it drains at the recovery rate. An exercise holds it at 20% (Hoi4Training)
                FP orgCap = d.MaxOrganisation * FP.Min(Hoi4.Supply.Hoi4Supply.OrganisationCap(d.UnitId), Hoi4Training.OrganisationCap(d.UnitId));
                // its commanders: army_morale_factor on recovery, org_loss_when_moving on the march (Hoi4CommanderEffects)
                var le = Hoi4CommanderEffects.For(d.UnitId);
                if (d.Organisation > orgCap)
                    d.Organisation = FP.Max(orgCap, d.Organisation - d.MaxOrganisation * RecoveryPerHour);
                else if (!retreating.Contains(d.UnitId) && d.Organisation < orgCap)
                    d.Organisation = FP.Min(orgCap, d.Organisation + RecoveryRate(d, units.GetUnit(d.UnitId).provinceID) * Hoi4CommanderEffects.Factor(le.Morale));
                if (moving)
                    d.Organisation = FP.Max(FP.Zero, d.Organisation - MovingOrgPerHour * Hoi4CommanderEffects.Factor(le.OrgLossMoving));
            }

            foreach (ushort id in destroyed)
                Destroy(id, divisions);

            if (destroyed.Count > 0 || Battles.Count > 0 || lastBattleCount > 0)
                Hoi4UnitCounters.Instance?.MarkDirty(); // bars move every hour in battle
            Hoi4MoveArrows.Instance?.MarkDirty();
            lastBattleCount = Battles.Count;
        }

        /// <summary>Daily, from Hoi4Simulation: divisions standing still out of battle dig in (HOI4 builds
        /// entrenchment while stationary and not engaged; reserves in a battle don't either).</summary>
        public void SimulateDay()
        {
            if (gameState == null || Hoi4Divisions.Instance == null) return;
            var queue = gameState.Units.MovementQueue;
            foreach (var d in Hoi4Divisions.Instance.All.Values)
            {
                if (fighting.Contains(d.UnitId) || queue.IsUnitMoving(d.UnitId)) continue;
                // its commanders' max_dig_in, max_dig_in_factor and dig_in_speed_factor (Old Guard, Defensive Doctrine, Guerilla Fighter)
                FP cap = Hoi4CommanderEffects.DigInCap(d.UnitId);
                if (d.Entrenchment < cap)
                    d.Entrenchment = FP.Min(cap, d.Entrenchment + DigInPerDay * Hoi4CommanderEffects.Factor(Hoi4CommanderEffects.For(d.UnitId).DigInSpeed));
            }
        }

        /// <summary>A retreating division that arrives where an enemy stands is overrun: gone at once.</summary>
        void OnArrived(ushort unitId, ushort province)
        {
            withdrawing.Remove(unitId); // out of the battle it left
            if (!retreating.Remove(unitId) || Hoi4Divisions.Instance == null) return;
            if (!EnemyPresent(unitId, province)) return;
            Core.Recording.SessionRecorder.Note("combat", "overrun", gameState.Units.GetUnit(unitId).countryID, unitId, province, 0, "retreated into an enemy");
            Hoi4CommanderEffects.OnKill(Overrunners(unitId, province)); // +35 for the general whose divisions stood there
            Destroy(unitId, Hoi4Divisions.Instance);
        }

        bool EnemyPresent(ushort unitId, ushort province)
        {
            var diplomacy = gameState.Diplomacy;
            if (diplomacy == null || !gameState.Units.HasUnit(unitId)) return false;
            ushort country = gameState.Units.GetUnit(unitId).countryID;
            foreach (ushort other in gameState.Units.GetUnitsInProvince(province))
            {
                if (other == unitId || retreating.Contains(other)) continue;
                ushort c = gameState.Units.GetUnit(other).countryID;
                if (c != country && diplomacy.IsAtWar(country, c)) return true;
            }
            return false;
        }

        List<Hoi4Division> Overrunners(ushort unitId, ushort province)
        {
            var list = new List<Hoi4Division>();
            ushort country = gameState.Units.GetUnit(unitId).countryID;
            foreach (ushort other in gameState.Units.GetUnitsInProvince(province))
            {
                if (other == unitId) continue;
                ushort c = gameState.Units.GetUnit(other).countryID;
                var d = Hoi4Divisions.Instance.Get(other);
                if (d != null && c != country && gameState.Diplomacy.IsAtWar(country, c)) list.Add(d);
            }
            return list;
        }

        void Destroy(ushort id, Hoi4Divisions divisions)
        {
            if (!gameState.Units.HasUnit(id)) return;
            var u = gameState.Units.GetUnit(id);
            Core.Recording.SessionRecorder.Note("combat", "destroyed", u.countryID, id, u.provinceID, 0, "");
            divisions.Remove(id);
            gameState.Units.DisbandUnit(id, DestructionReason.Combat);
        }

        void Fight(ushort target, List<ushort> attackerIds, Core.Diplomacy.DiplomacySystem diplomacy, Hoi4Divisions divisions)
        {
            var units = gameState.Units;
            var attackers = new List<Hoi4Division>();
            var attackerCountries = new HashSet<ushort>();
            var origins = new Dictionary<ushort, int>();
            foreach (ushort id in attackerIds)
            {
                var d = divisions.Get(id);
                var u = units.GetUnit(id);
                if (d.Organisation <= FP.Zero) { units.MovementQueue.CancelMovement(id); continue; } // broken: drops its order
                attackers.Add(d);
                attackerCountries.Add(u.countryID);
                origins[u.provinceID] = origins.TryGetValue(u.provinceID, out int n) ? n + 1 : 1;
            }
            if (attackers.Count == 0) return;

            // Defenders: everyone in the target at war with an attacker; the broken ones retreat first
            var defending = new List<Hoi4Division>();
            if (byProvince.TryGetValue(target, out var present))
                foreach (ushort id in Sorted(present))
                {
                    var d = divisions.Get(id);
                    if (d == null) continue;
                    ushort c = units.GetUnit(id).countryID;
                    bool enemy = false;
                    foreach (ushort a in attackerCountries) if (a != c && diplomacy.IsAtWar(a, c)) { enemy = true; break; }
                    if (!enemy) continue;
                    if (d.Organisation <= FP.Zero) { Retreat(d, target, attackerCountries, diplomacy, divisions); continue; }
                    defending.Add(d);
                }
            if (defending.Count == 0) return; // nobody left: the gate opens at the next daily tick

            foreach (var d in attackers) fighting.Add(d.UnitId);
            foreach (var d in defending) fighting.Add(d.UnitId);

            ushort from = 0; int most = 0, river = 0;
            foreach (var kv in origins)
            {
                if (kv.Value > most || (kv.Value == most && kv.Key < from)) { most = kv.Value; from = kv.Key; }
                river = System.Math.Max(river, Hoi4CombatTerrain.River(gameState, kv.Key, target));
            }

            // Width: the target's terrain, plus its support width for each direction beyond the first (flanking)
            FP width = AttackWidth(gameState, target, origins.Count);
            var aFront = LineUp(attackers, d => d.SoftAttack * Frac(d), width);
            var dFront = LineUp(defending, d => d.Defense * Frac(d), width);

            // a naval invasion's landing: attack x 0.2 to 1 and defence x 1.5 to 1 as it goes on (Hoi4Navy.InvasionScales)
            System.Func<Hoi4Division, FP> aFactor = d =>
            {
                Hoi4.Navy.Hoi4Navy.InvasionScales(d.UnitId, out FP atk, out _);
                return AttackerFactor(gameState, d, units.GetUnit(d.UnitId).provinceID, target) * atk;
            };
            System.Func<Hoi4Division, FP> aDefFactor = d =>
            {
                Hoi4.Navy.Hoi4Navy.InvasionScales(d.UnitId, out _, out FP def);
                return AttackerFactor(gameState, d, units.GetUnit(d.UnitId).provinceID, target) * def;
            };
            Sums(aFront, aFactor, true, out FP aSoft, out FP aHard, out FP aDef, out FP aBrk, out FP aHardness, out FP aArmor, out FP aPierce, aDefFactor);
            Sums(dFront, d => DefenderFactor(gameState, d, target, river > 0), false, out FP dSoft, out FP dHard, out FP dDef, out FP dBrk, out FP dHardness, out FP dArmor, out FP dPierce);
            FP weather = Hoi4.Weather.Hoi4Weather.AttackFactor(target); // mud, snow and cold where the battle is: both sides attack less
            aSoft *= weather; aHard *= weather; dSoft *= weather; dHard *= weather;
            FP aPierceFactor = PierceFactor(aPierce, dArmor), dPierceFactor = PierceFactor(dPierce, aArmor);
            FP aDie = aArmor > dPierce ? ArmouredDie : Die, dDie = dArmor > aPierce ? ArmouredDie : Die;

            // Attacks per hour, then hits: 10% while defences last, 40% beyond
            FP aAttacks = (aSoft * (FP.One - dHardness) + aHard * dHardness) / 10;
            FP dAttacks = (dSoft * (FP.One - aHardness) + dHard * aHardness) / 10;
            FP onD = Hits(aAttacks, dDef / 10) * aPierceFactor;
            FP onA = Hits(dAttacks, aBrk / 10) * dPierceFactor;

            int destroyedBefore = destroyed.Count;
            Hurt(dFront, onD * OrgPerHit * dDie * OrgScale, onD * HpPerHit * HpScale, out FP dLost, out FP dMen);
            int defendersShattered = destroyed.Count - destroyedBefore;
            Hurt(aFront, onA * OrgPerHit * aDie * OrgScale, onA * HpPerHit * HpScale, out FP aLost, out FP aMen);
            int attackersShattered = destroyed.Count - destroyedBefore - defendersShattered;
            // the generals' experience: organisation and strength damage each side dealt (Hoi4CommanderEffects)
            Hoi4CommanderEffects.OnBattleHour(gameState.Time.CurrentTick, target, aFront, dFront, attackers, defending,
                onD * OrgPerHit * dDie * OrgScale + dLost, onA * OrgPerHit * aDie * OrgScale + aLost);
            for (int i = 0; i < defendersShattered; i++) Hoi4CommanderEffects.OnKill(aFront);
            for (int i = 0; i < attackersShattered; i++) Hoi4CommanderEffects.OnKill(dFront);
            var war = Hoi4.War.Hoi4War.Instance; // war participation: damage and casualties dealt
            if (war != null)
            {
                war.CreditDamage(aFront, dFront, dLost, dMen);
                war.CreditDamage(dFront, aFront, aLost, aMen);
            }

            // The battle's percentage (the player's reading, 2026-12-01): 50 is even, under 40 the attackers are losing,
            // over 60 winning; it reaches 100 as the defenders' organisation runs out (the province is about to
            // fall) and 0 as the attackers'. So: the attackers' share of both sides' organisation left, each as a
            // share of its divisions' max (reserves included). Tried and dropped: the share of organisation lost
            // (a defender about to break still showed 60-70) and hours until each side breaks (5-15 in a slow
            // mountain battle).
            FP aOrg = FP.Zero, aMax = FP.Zero, dOrg = FP.Zero, dMax = FP.Zero;
            foreach (var d in attackers) { aOrg += d.Organisation; aMax += d.MaxOrganisation; }
            foreach (var d in defending) { dOrg += d.Organisation; dMax += d.MaxOrganisation; }
            FP aLeft = aMax > FP.Zero ? aOrg / aMax : FP.Zero, dLeft = dMax > FP.Zero ? dOrg / dMax : FP.Zero;
            int percent = aLeft + dLeft > FP.Zero ? FP.Round(FP.Hundred * aLeft / (aLeft + dLeft)).ToInt() : 50;
            if (dOrg <= FP.Zero) percent = 100;
            else if (aOrg <= FP.Zero) percent = 0;
            Battles.Add(new Battle
            {
                From = from,
                To = target,
                AttackerPercent = System.Math.Clamp(percent, 0, 100),
                Width = width.ToInt(),
                Directions = origins.Count,
                River = river,
                Attackers = attackers.ConvertAll(d => d.UnitId),
                Defenders = defending.ConvertAll(d => d.UnitId),
                AttackerFront = aFront.ConvertAll(d => d.UnitId),
                DefenderFront = dFront.ConvertAll(d => d.UnitId),
            });

            // Broken attackers drop their order; broken defenders retreat now
            foreach (var d in attackers)
                if (d.Organisation <= FP.Zero && d.Strength > FP.Zero) units.MovementQueue.CancelMovement(d.UnitId);
            foreach (var d in defending)
                if (d.Organisation <= FP.Zero && d.Strength > FP.Zero) Retreat(d, target, attackerCountries, diplomacy, divisions);
        }

        /// <summary>A province a division of the country can retreat to: passable land it or an ally controls (occupied
        /// ground is not friendly) with no enemy division in it.</summary>
        bool SafeForRetreat(ushort country, ushort p, Core.Diplomacy.DiplomacySystem diplomacy)
        {
            if (Hoi4Regions.IsWater(p) || Hoi4Regions.IsImpassable(p)) return false;
            ushort owner = Hoi4Occupation.ControllerOf(gameState, p);
            if (owner != country && !diplomacy.AreAllied(country, owner)) return false;
            if (byProvince.TryGetValue(p, out var list))
                foreach (ushort other in list)
                {
                    ushort c = gameState.Units.GetUnit(other).countryID;
                    if (c != country && diplomacy.IsAtWar(country, c)) return false;
                }
            return true;
        }

        /// <summary>The neighbour of FROM to retreat to: a safe one (SafeForRetreat); one not under attack first, then
        /// the country's own before an ally's, the lowest id first; 0 when there is none.</summary>
        ushort RetreatTarget(ushort country, ushort from, Core.Diplomacy.DiplomacySystem diplomacy, ushort except = 0)
        {
            ushort best = 0;
            int bestRank = int.MaxValue;
            var neighbours = gameState.Adjacencies.GetNeighborsWhere(from, p => p != except && SafeForRetreat(country, p, diplomacy));
            neighbours.Sort(); // the engine's adjacency map has no fixed order
            foreach (ushort p in neighbours)
            {
                // a province under attack last (a broken division walked into the next battle), then an ally's
                int rank = (underAttack.Contains(p) ? 2 : 0) + (Hoi4Occupation.ControllerOf(gameState, p) == country ? 0 : 1);
                if (rank < bestRank) { best = p; bestRank = rank; }
            }
            return best;
        }

        /// <summary>Hourly: a retreat whose destination an enemy took (or stepped into) on the way turns to the next
        /// safe neighbour of the province it is leaving; with none, the division is trapped and destroyed. It used
        /// to walk on into the enemy and be overrun on arrival. Retreating divisions in id order.</summary>
        void RedirectRetreats(Core.Diplomacy.DiplomacySystem diplomacy)
        {
            if (retreating.Count == 0) return;
            var units = gameState.Units;
            var ids = new List<ushort>(retreating);
            ids.Sort();
            foreach (ushort id in ids)
            {
                if (!units.HasUnit(id) || !units.MovementQueue.TryGetMovementState(id, out var st)) continue;
                ushort country = units.GetUnit(id).countryID;
                if (SafeForRetreat(country, st.destinationProvinceID, diplomacy)) continue;
                ushort from = units.GetUnit(id).provinceID;
                ushort next = RetreatTarget(country, from, diplomacy, st.destinationProvinceID);
                if (next == 0)
                {
                    Core.Recording.SessionRecorder.Note("combat", "trapped", country, id, from, st.destinationProvinceID, "retreat cut off and no other friendly neighbour: destroyed");
                    destroyed.Add(id);
                    continue;
                }
                Core.Recording.SessionRecorder.Note("combat", "retreat_redirect", country, id, from, next, $"{st.destinationProvinceID} fell to the enemy on the way");
                units.MovementQueue.StartMovement(id, next, RetreatDays); // still retreating (the set keeps it)
            }
        }

        /// <summary>Move a broken division to a friendly neighbouring province free of enemies; destroyed when there is none.</summary>
        void Retreat(Hoi4Division d, ushort from, HashSet<ushort> enemies, Core.Diplomacy.DiplomacySystem diplomacy, Hoi4Divisions divisions)
        {
            var units = gameState.Units;
            if (!units.HasUnit(d.UnitId)) return;
            ushort country = units.GetUnit(d.UnitId).countryID;
            ushort best = RetreatTarget(country, from, diplomacy);

            if (best == 0)
            {
                Core.Recording.SessionRecorder.Note("combat", "trapped", country, d.UnitId, from, 0, "no friendly neighbour to retreat to: destroyed");
                destroyed.Add(d.UnitId);
                return;
            }
            Core.Recording.SessionRecorder.Note("combat", "retreat", country, d.UnitId, from, best,
                $"org {d.Organisation.ToFloat():0.#}/{d.MaxOrganisation.ToFloat():0.#} str {d.Strength.ToFloat():0.#}/{d.MaxStrength.ToFloat():0.#}");
            // Retreating is a march like any other (a day), and the division is out of the fight meanwhile
            units.MovementQueue.CancelMovement(d.UnitId);
            retreating.Add(d.UnitId);
            units.MovementQueue.StartMovement(d.UnitId, best, RetreatDays);
            if (byProvince.TryGetValue(from, out var old)) old.Remove(d.UnitId);
        }

        /// <summary>
        /// Rough odds of an attack, from the same hit formula as the battle: how fast each side wears down the
        /// other's organisation. Above 1 the attackers should break the defenders first. The hits come from what
        /// fits the combat width; the organisation to wear down is every live division's, reserves included (they
        /// step in as the front line breaks), so a deep attack grinds down a thin defence. Ignores armour;
        /// infinite when nobody defends.
        /// </summary>
        public static FP Odds(List<Hoi4Division> attackers, List<Hoi4Division> defenders, ushort target)
        {
            if (defenders.Count == 0) return FP.MaxValue;
            if (attackers.Count == 0) return FP.Zero;
            FP aOrg = FP.Zero, dOrg = FP.Zero; // staying power: everyone who can still fight, reserves included
            foreach (var d in attackers) if (d.Organisation > FP.Zero) aOrg += d.Organisation;
            foreach (var d in defenders) if (d.Organisation > FP.Zero) dOrg += d.Organisation;
            var gs = Instance != null ? Instance.gameState : null;
            // Only what fits the combat width fights (the rest waits in reserve), so more divisions than the
            // width holds don't raise the odds. The width is the battle's: the terrain's, plus its support width
            // for each direction beyond the first (the attackers' provinces). With the base width only, a ring of
            // attackers was judged as one side's and a surrounded stack never looked worth attacking.
            if (gs != null)
            {
                FP width = AttackWidth(gs, target, Directions(gs, attackers, target));
                attackers = LineUp(attackers, d => d.SoftAttack * Frac(d), width);
                defenders = LineUp(defenders, d => d.Defense * Frac(d), width);
                if (defenders.Count == 0) return FP.MaxValue; // all broken
                if (attackers.Count == 0) return FP.Zero;
            }
            // The same modifiers as the battle: terrain and rivers from where each attacker stands, entrenchment
            bool riverAttack = false;
            if (gs != null)
                foreach (var d in attackers)
                    if (gs.Units.HasUnit(d.UnitId) && Hoi4CombatTerrain.River(gs, gs.Units.GetUnit(d.UnitId).provinceID, target) > 0) { riverAttack = true; break; }
            System.Func<Hoi4Division, FP> aFactor = d => gs != null && gs.Units.HasUnit(d.UnitId)
                ? AttackerFactor(gs, d, gs.Units.GetUnit(d.UnitId).provinceID, target) : FP.One + d.Planning;
            Sums(attackers, aFactor, true, out FP aSoft, out FP aHard, out _, out FP aBrk, out _, out _, out _);
            Sums(defenders, d => gs != null ? DefenderFactor(gs, d, target, riverAttack) : FP.One + DigInFactor * d.Entrenchment, false, out FP dSoft, out FP dHard, out FP dDef, out _, out _, out _, out _);
            FP weather = Hoi4.Weather.Hoi4Weather.AttackFactor(target);
            aSoft *= weather; aHard *= weather; dSoft *= weather; dHard *= weather;
            FP aRate = Hits(aSoft + aHard, dDef) / FP.Max(dOrg, FP.One);  // share of the defenders' org lost per hour
            FP dRate = Hits(dSoft + dHard, aBrk) / FP.Max(aOrg, FP.One);  // share of the attackers' org lost per hour
            return aRate / FP.Max(dRate, MinRate);
        }

        /// <summary>The battle's width when attacked from this many directions (Hoi4Combat's battles: the terrain's
        /// width plus its support width per direction beyond the first).</summary>
        public static FP AttackWidth(GameState gs, ushort target, int directions) =>
            Hoi4CombatTerrain.Width(gs, target) + Hoi4CombatTerrain.SupportWidth(gs, target) * System.Math.Max(0, directions - 1);

        /// <summary>The provinces the attackers stand in (other than the target): the battle's directions.</summary>
        static int Directions(GameState gs, List<Hoi4Division> attackers, ushort target)
        {
            int n = 0;
            System.Span<ushort> seen = stackalloc ushort[16];
            foreach (var d in attackers)
            {
                if (!gs.Units.HasUnit(d.UnitId)) continue;
                ushort at = gs.Units.GetUnit(d.UnitId).provinceID;
                if (at == target) continue;
                bool known = false;
                for (int i = 0; i < n; i++) if (seen[i] == at) { known = true; break; }
                if (known) continue;
                if (n == seen.Length) return n;
                seen[n++] = at;
            }
            return System.Math.Max(n, 1);
        }

        static List<ushort> Sorted(List<ushort> ids)
        {
            var copy = new List<ushort>(ids);
            copy.Sort();
            return copy;
        }

        static FP Frac(Hoi4Division d) => d.MaxStrength > FP.Zero ? FP.Clamp(d.Strength / d.MaxStrength, FP.Zero, FP.One) : FP.One;

        /// <summary>Divisions that fit the combat width, best first (ties: lower id); broken ones (no organisation) stay out.</summary>
        static List<Hoi4Division> LineUp(List<Hoi4Division> members, System.Func<Hoi4Division, FP> key, FP width)
        {
            var live = new List<Hoi4Division>();
            foreach (var d in members) if (d.Organisation > FP.Zero) live.Add(d);
            live.Sort((x, y) =>
            {
                int c = key(y).CompareTo(key(x));
                return c != 0 ? c : x.UnitId.CompareTo(y.UnitId);
            });
            var front = new List<Hoi4Division>();
            FP used = FP.Zero;
            foreach (var d in live)
            {
                if (front.Count > 0 && used + d.CombatWidth > width) continue; // in reserve
                front.Add(d);
                used += d.CombatWidth;
            }
            return front;
        }

        static readonly FP P3 = FP.FromFraction(3, 10), P7 = FP.FromFraction(7, 10);

        /// <summary>An attacking division's combat factor: planning (+1% per 1%), the target's terrain (its penalty
        /// plus the division's own modifier there, e.g. light tanks -20% in forest), the river between its province
        /// and the target (penalty plus its river attack) and a strait crossing (amphibious: -50% plus its amphibious
        /// attack), multiplied (wiki: combat factors stack multiplicatively).</summary>
        static FP AttackerFactor(GameState gs, Hoi4Division d, ushort from, ushort target) =>
            FP.Max(MinFactor, (FP.One + d.Planning)
                              * (FP.One + Hoi4CombatTerrain.AttackModifier(gs, target)
                                 + d.TerrainModifier(Hoi4CombatTerrain.TerrainKey(gs, target)).Attack)
                              * (FP.One + Hoi4CombatTerrain.RiverModifier(gs, from, target, d.TerrainModifier("river").Attack))
                              * (FP.One + Hoi4CombatTerrain.StraitModifier(gs, from, target, d.TerrainModifier("amphibious").Attack)));

        /// <summary>A defending division's combat factor: entrenchment, +2% per level, its own defence modifier
        /// in the province's terrain (e.g. light tanks -10% in cities) and, when the attack comes over a river, its
        /// river defence (engineers +25%).</summary>
        static FP DefenderFactor(GameState gs, Hoi4Division d, ushort province, bool river) =>
            FP.Max(MinFactor, (FP.One + DigInFactor * d.Entrenchment)
                              * (FP.One + d.TerrainModifier(Hoi4CombatTerrain.TerrainKey(gs, province)).Defence)
                              * (FP.One + (river ? d.TerrainModifier("river").Defence : FP.Zero)));

        /// <summary>A side's stats, each division's scaled by its strength and its factor (attack, defence and breakthrough
        /// alike), then by low supply (Hoi4Supply.CombatFactors: attacks and defences apart, attacker and defender apart)
        /// and its commanders (Hoi4CommanderEffects: offence on attacks, defence on defence and breakthrough).</summary>
        static void Sums(List<Hoi4Division> front, System.Func<Hoi4Division, FP> factor, bool attacking, out FP soft, out FP hard, out FP def, out FP brk,
            out FP hardness, out FP armor, out FP pierce, System.Func<Hoi4Division, FP> defFactor = null)
        {
            soft = hard = def = brk = hardness = pierce = FP.Zero;
            FP armorMax = FP.Zero, armorSum = FP.Zero;
            foreach (var d in front)
            {
                FP m = Frac(d) * factor(d); // damage output shrinks with strength
                FP md = defFactor != null ? Frac(d) * defFactor(d) : m; // defence and breakthrough (a landing's own scale)
                Hoi4.Supply.Hoi4Supply.CombatFactors(d.UnitId, attacking, out FP sa, out FP sd);
                // its commanders (Hoi4CommanderEffects): attack skill on attacks, defense skill on defence and breakthrough
                var le = Hoi4CommanderEffects.For(d.UnitId);
                FP la = FP.One + le.Offence, ld = FP.One + le.Defence, lb = FP.One + le.Defence + le.Breakthrough;
                soft += d.SoftAttack * m * sa * la; hard += d.HardAttack * m * sa * la;
                def += d.Defense * md * sd * ld; brk += d.Breakthrough * md * sd * lb;
                hardness += d.Hardness; pierce += d.Piercing;
                armorMax = FP.Max(armorMax, d.Armor); armorSum += d.Armor;
            }
            int n = System.Math.Max(1, front.Count);
            hardness /= n; pierce /= n;
            armor = P3 * armorMax + P7 * armorSum / n;
        }

        static FP Hits(FP attacks, FP defences) =>
            attacks <= defences ? HitsWhileDefended * attacks : HitsWhileDefended * defences + HitsBeyond * (attacks - defences);

        static readonly FP Pierce80 = FP.FromFraction(8, 10), Pierce65 = FP.FromFraction(65, 100);

        static FP PierceFactor(FP piercing, FP armor)
        {
            if (armor <= FP.Zero || piercing >= armor) return FP.One;
            // piercing / armor >= 0.75, >= 0.5, without dividing
            return piercing * 4 >= armor * 3 ? Pierce80 : piercing * 2 >= armor ? Pierce65 : FP.Half;
        }

        /// <summary>Spread a side's damage evenly over its front divisions; strength and men it lost come back out.</summary>
        void Hurt(List<Hoi4Division> front, FP org, FP hp, out FP strengthLost, out FP menLost)
        {
            strengthLost = menLost = FP.Zero;
            if (front.Count == 0) return;
            FP orgEach = org / front.Count, hpEach = hp / front.Count;
            foreach (var d in front)
            {
                d.Organisation = FP.Max(FP.Zero, d.Organisation - orgEach);
                FP before = d.Strength;
                d.Strength = FP.Max(FP.Zero, d.Strength - hpEach);
                strengthLost += before - d.Strength;
                menLost += d.TakeLosses(before - d.Strength); // men and 70% of the equipment go with the strength
                if (d.Strength <= FP.Zero) destroyed.Add(d.UnitId);
            }
        }
    }
}
