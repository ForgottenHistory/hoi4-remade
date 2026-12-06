using System.Collections.Generic;
using Core;
using Hoi4.SaveLoad;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>What an army's commanders give its divisions (Hoi4CommanderEffects.For). Factors are fractions
    /// (0.1 = +10%), added to the value's own 1.</summary>
    public sealed class Hoi4LeaderEffect
    {
        public FP Offence;            // soft and hard attack (attack skill: offence)
        public FP Defence;            // defence and breakthrough (defense skill, Unyielding Defender: defence)
        public FP Breakthrough;       // breakthrough_factor (Aggressive Assaulter)
        public FP PlanningSpeed;      // planning_speed: daily planning gain (planning skill, Organizer, Reckless/Cautious)
        public FP MaxPlanning;        // max_planning: added to the 30% cap (planning skill, Thorough Planner)
        public FP SupplyConsumption;  // supply_consumption_factor (logistics skill, Logistics Wizard)
        public FP MaxDigIn;           // max_dig_in: entrenchment levels (Old Guard +1)
        public FP MaxDigInFactor;     // max_dig_in_factor (Defensive Doctrine +30%)
        public FP DigInSpeed;         // dig_in_speed_factor (Guerilla Fighter +50%)
        public FP OrgLossMoving;      // org_loss_when_moving (Offensive Doctrine -30%)
        public FP ReinforceRate;      // land_reinforce_rate: added to the daily 10% (Organisational Leader +2%)
        public FP OutOfSupply;        // out_of_supply_factor: low supply's penalties (Commando -25%)
        public FP WinterAttrition;    // winter_attrition_factor (Winter Specialist -50%)
        public FP Morale;             // army_morale_factor: organisation recovery (Harsh Leader -10%, Inspirational +10%)
        public Dictionary<string, Hoi4TerrainModifier> Terrain; // added to its divisions' (Hill Fighter...); null: none
        public List<UnitBonus> Units;                           // per unit type or sub-unit (Panzer Leader...); null: none

        /// <summary>A modifier on some sub-units: army_armor_attack_factor (by type), cavalry_attack_factor and
        /// modifier_army_sub_unit_militia_defence_factor (by sub-unit name).</summary>
        public sealed class UnitBonus
        {
            public string Name; public bool ByType;
            public FP Attack, Defence, MaxOrg;
        }

        public static readonly Hoi4LeaderEffect None = new Hoi4LeaderEffect();

        public bool SameAs(Hoi4LeaderEffect o)
        {
            if (o == null || Offence != o.Offence || Defence != o.Defence || Breakthrough != o.Breakthrough
                || PlanningSpeed != o.PlanningSpeed || MaxPlanning != o.MaxPlanning || SupplyConsumption != o.SupplyConsumption
                || MaxDigIn != o.MaxDigIn || MaxDigInFactor != o.MaxDigInFactor || DigInSpeed != o.DigInSpeed
                || OrgLossMoving != o.OrgLossMoving || ReinforceRate != o.ReinforceRate || OutOfSupply != o.OutOfSupply
                || WinterAttrition != o.WinterAttrition || Morale != o.Morale) return false;
            return SameStats(o);
        }

        /// <summary>The same terrain and unit bonuses: what Hoi4Divisions.RefreshStats bakes into a division.</summary>
        public bool SameStats(Hoi4LeaderEffect o)
        {
            if (o == null) return false;
            if ((Terrain?.Count ?? 0) != (o.Terrain?.Count ?? 0) || (Units?.Count ?? 0) != (o.Units?.Count ?? 0)) return false;
            if (Terrain != null)
                foreach (var kv in Terrain)
                    if (!o.Terrain.TryGetValue(kv.Key, out var m) || m.Attack != kv.Value.Attack || m.Defence != kv.Value.Defence || m.Movement != kv.Value.Movement)
                        return false;
            if (Units != null)
                for (int i = 0; i < Units.Count; i++)
                {
                    var a = Units[i]; var b = o.Units[i];
                    if (a.Name != b.Name || a.ByType != b.ByType || a.Attack != b.Attack || a.Defence != b.Defence || a.MaxOrg != b.MaxOrg) return false;
                }
            return true;
        }
    }

    /// <summary>
    /// GAME: commanders at work (HOI4 wiki "Commander", common/unit_leader, NDefines.NMilitary).
    ///
    /// What an army gets (For, cached per army, recomputed when the armies change and daily):
    /// - Its general: every skill level gives its skill file's modifiers (attack +2.5% attack, defense +2.5% defence
    ///   and breakthrough, planning +5% planning speed and +2% max planning, logistics -2.5% supply use), and every
    ///   trait its modifier block. A field marshal leading an army counts as its general; their field marshal blocks
    ///   don't apply then.
    /// - Its army group's field marshal: skills and general traits at half strength (FIELD_MARSHAL_ARMY_BONUS_RATIO),
    ///   personality traits and field marshal blocks in full, on top of the general's.
    /// - Past the command limit (CORPS_COMMANDER_DIVISIONS_CAP 24 divisions, + max_commander_army_size, x3 on area
    ///   defence, GARRISON_ORDER_ARMY_CAP_FACTOR; a field marshal 5 armies + max_army_group_size) it falls off
    ///   linearly, to nothing at twice the limit (the wiki says so for experience; we read "reduced proportionally"
    ///   for the bonuses the same way).
    /// - Divisions outside an army get nothing.
    /// The modifiers are read where they act: attack and defence in battle (Hoi4Combat), planning (Hoi4BattlePlans),
    /// supply use and low supply (Hoi4Supply), entrenchment, organisation loss on the move and recovery (Hoi4Combat),
    /// reinforcement (Hoi4Manpower, Hoi4Equipment), winter attrition. Terrain and unit-type bonuses go into the
    /// division's stats (Hoi4Divisions.RefreshStats, refreshed daily when they change): terrain attack, defence and
    /// movement, and army_[type]_attack/defence_factor or a sub-unit's attack, defence and max organisation.
    /// Not modelled: recon, forts, equipment capture, naval invasions, acclimatisation, speed factors, command power
    /// (promotion and abilities are free), the 15-day modifier cooldown after a reassignment, traits gained in play.
    ///
    /// Experience (OnBattleHour, every battle hour): each general whose divisions fight gains
    /// 0.45 (BASE_LEADER_TRAIT_GAIN_XP) x 0.1 per fighting division (ARMY_LEADER_XP_GAIN_PER_UNIT_IN_COMBAT; under 8
    /// battalions and companies it counts less, DIVISION_SIZE_FOR_XP) x half of that for levels (the wiki's table:
    /// 25 division-combat-hours a trait XP, 50 a level XP), times: the side dealing more damage (organisation and
    /// strength, the last 24 hours) up to 4x as much as it took gets up to 4x (ramped in over the first day), the other
    /// side its divisions' mean equipment x organisation ratio; 1 - 0.03 a day of battle down to 10%; 0.5 + 0.5 / n
    /// with n generals on the side; the command limit penalty; 1 + experience_gain_factor (Old Guard -25%,
    /// Politically Connected -10%). A field marshal gets 30% of what their generals get (FIELD_MARSHAL_XP_RATIO; the
    /// wiki's table suggests less, 400 hours a level XP). Overrunning or shattering a division: +35
    /// (XP_GAIN_PER_OVERRUN_UNIT, XP_GAIN_FOR_SHATTERING) to the general with the most divisions in the fight.
    /// Level up at the level's cost (100, 300, 500...): skill +1 and 3 skill points (COMMANDER_LEVEL_UP_STAT_COUNT),
    /// drawn by weight 5 each (COMMANDER_LEVEL_UP_STAT_WEIGHTS) + 5 per trait skill factor (our reading of "skews"),
    /// a skill at 10 out of the draw, with deterministic dice per country, commander and level.
    ///
    /// AI: daily, each AI country's armies without a general get its best free commander (skill points, then skill),
    /// biggest army first, through AssignCommanderCommand.
    /// </summary>
    public static class Hoi4CommanderEffects
    {
        const int GeneralCap = 24;              // CORPS_COMMANDER_DIVISIONS_CAP
        const int MarshalCap = 5;               // FIELD_MARSHAL_ARMIES_CAP
        const int GarrisonFactor = 3;           // GARRISON_ORDER_ARMY_CAP_FACTOR
        const int StatCount = 3;                // COMMANDER_LEVEL_UP_STAT_COUNT
        const int StatMax = 10;                 // the skill files go to level 10
        static readonly FP MarshalRatio = FP.Half;                  // FIELD_MARSHAL_ARMY_BONUS_RATIO
        static readonly FP MarshalXpRatio = FP.FromFraction(3, 10); // FIELD_MARSHAL_XP_RATIO
        static readonly FP BaseXp = FP.FromFraction(45, 100);       // BASE_LEADER_TRAIT_GAIN_XP, per hour
        static readonly FP PerDivision = FP.FromFraction(1, 10);    // ARMY_LEADER_XP_GAIN_PER_UNIT_IN_COMBAT
        static readonly FP LevelShare = FP.Half;                    // the wiki's table: a level XP takes twice a trait XP's hours
        const int DivisionSizeForXp = 8;                            // DIVISION_SIZE_FOR_XP
        static readonly FP MaxDamageFactor = FP.FromInt(4);         // XP_GAIN_FACTOR_FOR_MAX_RELATIVE_COMBAT_DAMAGE
        static readonly FP DecayPerDay = FP.FromFraction(3, 100);   // XP_DECAY_RATE_PER_HOUR_IN_COMBAT (0.03 a day, the wiki's 0.125% an hour)
        static readonly FP MinDecay = FP.FromFraction(1, 10);       // MIN_XP_RATE_TO_DECAY
        static readonly FP SharedRatio = FP.Half;                   // CONSTANT_XP_RATIO_FOR_MULTIPLE_LEADERS_IN_SAME_COMBAT
        static readonly FP KillXp = FP.FromInt(35);                 // XP_GAIN_PER_OVERRUN_UNIT, XP_GAIN_FOR_SHATTERING
        static readonly FP BaseWeight = FP.FromInt(5);              // COMMANDER_LEVEL_UP_STAT_WEIGHTS
        static readonly FP DigInBase = FP.FromInt(5);               // UNIT_DIGIN_CAP
        static readonly FP PlanningBase = FP.FromFraction(3, 10);   // PLANNING_MAX
        static readonly FP MinFactor = FP.FromFraction(1, 10);

        static readonly Dictionary<int, Hoi4LeaderEffect> byArmy = new Dictionary<int, Hoi4LeaderEffect>();
        static readonly Dictionary<ushort, Hoi4LeaderEffect> baked = new Dictionary<ushort, Hoi4LeaderEffect>(); // what RefreshStats used
        static readonly Dictionary<ushort, BattleXp> battles = new Dictionary<ushort, BattleXp>();
        static readonly HashSet<string> unused = new HashSet<string>();
        static int armiesVersion = -1;

        /// <summary>Bumped when a commander levels up (presentation: the picker and the army header).</summary>
        public static int Version { get; private set; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            byArmy.Clear(); baked.Clear(); battles.Clear(); unused.Clear();
            armiesVersion = -1; Version = 0;
        }

        // --- what divisions get --------------------------------------------------------------------------

        /// <summary>What the division's commanders give it (None outside an army or without commanders).</summary>
        public static Hoi4LeaderEffect For(ushort unitId)
        {
            var armies = Hoi4Armies.Instance;
            var army = armies != null ? armies.ArmyOf(unitId) : null;
            return army != null ? ForArmy(army) : Hoi4LeaderEffect.None;
        }

        public static Hoi4LeaderEffect ForArmy(Hoi4Army army)
        {
            var armies = Hoi4Armies.Instance;
            if (armies == null || army == null) return Hoi4LeaderEffect.None;
            if (armies.Version != armiesVersion) { armiesVersion = armies.Version; Invalidate(); }
            if (byArmy.TryGetValue(army.Id, out var e)) return e;
            return byArmy[army.Id] = Compute(armies, army);
        }

        // Recompute every army on next use; one that comes out the same keeps its object (RefreshStats compares by reference)
        static readonly Dictionary<int, Hoi4LeaderEffect> previous = new Dictionary<int, Hoi4LeaderEffect>();
        static void Invalidate()
        {
            foreach (var kv in byArmy) previous[kv.Key] = kv.Value;
            byArmy.Clear();
        }

        static Hoi4LeaderEffect Compute(Hoi4Armies armies, Hoi4Army army)
        {
            var e = new Hoi4LeaderEffect();
            ushort owner = army.Owner;
            var general = Hoi4Commanders.Get(owner, army.General);
            if (general != null)
            {
                int cap = GeneralCap + Sum(general, t => t.Corps, "max_commander_army_size");
                var plans = Hoi4BattlePlans.Instance;
                if (plans != null && plans.AreaOf(army.Id) != null) cap *= GarrisonFactor;
                FP scale = CapScale(army.Units.Count, cap);
                if (scale > FP.Zero)
                {
                    AddSkills(e, armies, owner, general, scale);
                    foreach (string id in general.Traits)
                    {
                        var t = Hoi4LeaderTraits.Get(id);
                        if (t != null) Add(e, t.Modifier, scale);
                    }
                }
            }
            var group = armies.GroupOf(army.Id);
            var marshal = group != null ? Hoi4Commanders.Get(owner, group.Marshal) : null;
            if (marshal != null)
            {
                FP scale = CapScale(group.Armies.Count, MarshalCap + Sum(marshal, t => t.FieldMarshal, "max_army_group_size"));
                if (scale > FP.Zero)
                {
                    AddSkills(e, armies, owner, marshal, scale * MarshalRatio);
                    foreach (string id in marshal.Traits)
                    {
                        var t = Hoi4LeaderTraits.Get(id);
                        if (t == null) continue;
                        bool full = t.Personality || t.Kind == "field_marshal";
                        Add(e, t.Modifier, full ? scale : scale * MarshalRatio);
                        Add(e, t.FieldMarshal, scale);
                    }
                }
            }
            return previous.TryGetValue(army.Id, out var old) && old.SameAs(e) ? old : e;
        }

        /// <summary>1 up to the limit, then down linearly to 0 at twice it.</summary>
        static FP CapScale(int n, int cap)
        {
            if (cap <= 0 || n <= cap) return FP.One;
            return FP.Max(FP.Zero, FP.FromInt(2) - FP.FromInt(n) / cap);
        }

        static int Sum(Hoi4Commander c, System.Func<Hoi4LeaderTrait, JObject> block, string key)
        {
            int n = 0;
            foreach (string id in c.Traits)
            {
                var t = Hoi4LeaderTraits.Get(id);
                var b = t != null ? block(t) : null;
                if (b?[key] != null) n += (int)Hoi4LeaderTraits.Num(b[key]).ToFloat();
            }
            return n;
        }

        static void AddSkills(Hoi4LeaderEffect e, Hoi4Armies armies, ushort owner, Hoi4Commander c, FP scale)
        {
            Add(e, Hoi4LeaderTraits.Skill("attack"), scale * armies.Effective(owner, c, c.Attack));
            Add(e, Hoi4LeaderTraits.Skill("defense"), scale * armies.Effective(owner, c, c.Defense));
            Add(e, Hoi4LeaderTraits.Skill("planning"), scale * armies.Effective(owner, c, c.Planning));
            Add(e, Hoi4LeaderTraits.Skill("logistics"), scale * armies.Effective(owner, c, c.Logistics));
        }

        static void Add(Hoi4LeaderEffect e, JObject block, FP scale)
        {
            if (block == null || scale == FP.Zero) return;
            foreach (var p in block.Properties())
            {
                if (p.Name == "terrain" && p.Value is JObject terrain)
                {
                    foreach (var tp in terrain.Properties())
                    {
                        if (!(tp.Value is JObject v)) continue;
                        if (e.Terrain == null) e.Terrain = new Dictionary<string, Hoi4TerrainModifier>();
                        e.Terrain.TryGetValue(tp.Name, out var m);
                        m.Attack += Hoi4LeaderTraits.Num(v["attack"]) * scale;
                        m.Defence += Hoi4LeaderTraits.Num(v["defence"]) * scale;
                        m.Movement += Hoi4LeaderTraits.Num(v["movement"]) * scale;
                        e.Terrain[tp.Name] = m;
                    }
                    continue;
                }
                FP x = Hoi4LeaderTraits.Num(p.Value) * scale;
                switch (p.Name)
                {
                    case "offence": e.Offence += x; break;
                    case "defence": e.Defence += x; break;
                    case "breakthrough_factor": e.Breakthrough += x; break;
                    case "planning_speed": e.PlanningSpeed += x; break;
                    case "max_planning": e.MaxPlanning += x; break;
                    case "supply_consumption_factor": e.SupplyConsumption += x; break;
                    case "max_dig_in": e.MaxDigIn += x; break;
                    case "max_dig_in_factor": e.MaxDigInFactor += x; break;
                    case "dig_in_speed_factor": e.DigInSpeed += x; break;
                    case "org_loss_when_moving": e.OrgLossMoving += x; break;
                    case "land_reinforce_rate": e.ReinforceRate += x; break;
                    case "out_of_supply_factor": e.OutOfSupply += x; break;
                    case "winter_attrition_factor": e.WinterAttrition += x; break;
                    case "army_morale_factor": e.Morale += x; break;
                    default:
                        if (!AddUnit(e, p.Name, x) && unused.Add(p.Name))
                            Core.Recording.SessionRecorder.Note("commanders", "unused", 0, 0, 0, 0, $"modifier {p.Name} has no effect yet");
                        break;
                }
            }
        }

        /// <summary>army_[type]_attack_factor, modifier_army_sub_unit_[name]_defence_factor, [name]_attack_factor
        /// (a sub-unit's name, else a type): attack, defence and max organisation of those sub-units.</summary>
        static bool AddUnit(Hoi4LeaderEffect e, string key, FP x)
        {
            string stat = key.EndsWith("_attack_factor") ? "attack" : key.EndsWith("_defence_factor") ? "defence"
                : key.EndsWith("_max_org_factor") ? "org" : null;
            if (stat == null) return false;
            string name = key.Substring(0, key.Length - (stat == "org" ? "_max_org_factor".Length : stat == "attack" ? "_attack_factor".Length : "_defence_factor".Length));
            bool byType;
            if (name.StartsWith("army_")) { name = name.Substring(5); byType = true; }
            else if (name.StartsWith("modifier_army_sub_unit_")) { name = name.Substring("modifier_army_sub_unit_".Length); byType = false; }
            else byType = Hoi4Divisions.Instance?.SubUnit(name) == null;
            if (e.Units == null) e.Units = new List<Hoi4LeaderEffect.UnitBonus>();
            var b = e.Units.Find(u => u.Name == name && u.ByType == byType);
            if (b == null) e.Units.Add(b = new Hoi4LeaderEffect.UnitBonus { Name = name, ByType = byType });
            if (stat == "attack") b.Attack += x; else if (stat == "defence") b.Defence += x; else b.MaxOrg += x;
            return true;
        }

        /// <summary>The commanders' bonus for one sub-unit (by its name and HOI4 unit types): attack (soft and hard),
        /// defence, max organisation factor. Read by Hoi4Divisions.RefreshStats.</summary>
        public static void UnitBonus(Hoi4LeaderEffect e, string subUnit, out FP attack, out FP defence, out FP maxOrg)
        {
            attack = defence = maxOrg = FP.Zero;
            if (e?.Units == null || subUnit == null) return;
            string[] types = TypesOf(subUnit);
            foreach (var b in e.Units)
            {
                bool hit = b.ByType ? System.Array.IndexOf(types, b.Name) >= 0 : b.Name == subUnit;
                if (!hit) continue;
                attack += b.Attack; defence += b.Defence; maxOrg += b.MaxOrg;
            }
        }

        static readonly Dictionary<string, string[]> typesOf = new Dictionary<string, string[]>();
        static string[] TypesOf(string subUnit)
        {
            if (typesOf.TryGetValue(subUnit, out var t)) return t;
            t = (Hoi4Divisions.Instance?.SubUnit(subUnit)?["types"] as JArray)?.ToObject<string[]>() ?? System.Array.Empty<string>();
            return typesOf[subUnit] = t;
        }

        /// <summary>Remember which effect a division's stats were built with (Hoi4Divisions.RefreshStats).</summary>
        public static void Baked(ushort unitId, Hoi4LeaderEffect e) => baked[unitId] = e;

        // --- values where they act -----------------------------------------------------------------------

        /// <summary>The division's entrenchment cap: (UNIT_DIGIN_CAP + max_dig_in) x (1 + max_dig_in_factor).</summary>
        public static FP DigInCap(ushort unitId)
        {
            var e = For(unitId);
            return (DigInBase + e.MaxDigIn) * (FP.One + e.MaxDigInFactor);
        }

        /// <summary>The division's planning cap: PLANNING_MAX + max_planning.</summary>
        public static FP MaxPlanning(ushort unitId) => PlanningBase + For(unitId).MaxPlanning;

        /// <summary>1 + a factor, at least 10%.</summary>
        public static FP Factor(FP f) => FP.Max(MinFactor, FP.One + f);

        // --- daily ---------------------------------------------------------------------------------------

        /// <summary>Daily, before supply and combat: effects are recomputed (Recently Promoted runs out, armies
        /// changed), divisions whose terrain or unit bonuses changed get their stats refreshed, and the AI's armies
        /// without a general get one.</summary>
        public static void SimulateDay(GameState gameState, bool runsAI, ushort player)
        {
            var armies = Hoi4Armies.Instance;
            var divisions = Hoi4Divisions.Instance;
            if (armies == null || divisions == null || gameState == null) return;
            Invalidate();
            ulong now = gameState.Time.CurrentTick;
            var over = new List<ushort>();
            foreach (var kv in battles) if (kv.Value.Last + 1 < now) over.Add(kv.Key); // battles that ended
            foreach (ushort p in over) battles.Remove(p);
            if (runsAI) AssignAI(gameState, armies, player);
            var stale = new List<ushort>();
            foreach (var d in divisions.All.Values)
            {
                var e = For(d.UnitId);
                baked.TryGetValue(d.UnitId, out var had);
                if (ReferenceEquals(had, e) || (had == null && e.Terrain == null && e.Units == null)) continue;
                if (had != null && had.SameStats(e)) { baked[d.UnitId] = e; continue; }
                stale.Add(d.UnitId);
            }
            stale.Sort();
            foreach (ushort id in stale) Hoi4Divisions.RefreshStats(divisions.Get(id));
            previous.Clear();
        }

        static void AssignAI(GameState gameState, Hoi4Armies armies, ushort player)
        {
            var byOwner = new SortedDictionary<ushort, List<Hoi4Army>>();
            foreach (var a in armies.All)
            {
                if (a.Owner == player || a.Owner == 0 || a.Units.Count == 0) continue;
                if (a.General != null && Hoi4Commanders.Get(a.Owner, a.General) != null) continue;
                if (!byOwner.TryGetValue(a.Owner, out var list)) byOwner[a.Owner] = list = new List<Hoi4Army>();
                list.Add(a);
            }
            foreach (var kv in byOwner)
            {
                ushort owner = kv.Key;
                var free = new List<Hoi4Commander>();
                foreach (var c in Hoi4Commanders.Of(owner))
                    if (!armies.Leads(owner, c.Id) && Hoi4Commanders.Visible(owner, c)) free.Add(c);
                if (free.Count == 0) continue;
                free.Sort((x, y) =>
                {
                    int sx = x.Attack + x.Defense + x.Planning + x.Logistics, sy = y.Attack + y.Defense + y.Planning + y.Logistics;
                    return sx != sy ? sy.CompareTo(sx) : y.Skill != x.Skill ? y.Skill.CompareTo(x.Skill) : string.CompareOrdinal(x.Id, y.Id);
                });
                var wanting = kv.Value;
                wanting.Sort((x, y) => x.Units.Count != y.Units.Count ? y.Units.Count.CompareTo(x.Units.Count) : x.Id.CompareTo(y.Id));
                for (int i = 0; i < wanting.Count && i < free.Count; i++)
                {
                    var cmd = new AssignCommanderCommand { CountryId = owner, ArmyId = wanting[i].Id, CommanderId = free[i].Id };
                    if (gameState.TryExecuteCommand(cmd, out _))
                        Core.Recording.SessionRecorder.Note("commanders", "assign", owner, 0, 0, (ushort)wanting[i].Id,
                            $"{free[i].Name} ({free[i].Skill}: {free[i].Attack}/{free[i].Defense}/{free[i].Planning}/{free[i].Logistics}) to {wanting[i].Name}, {wanting[i].Units.Count} divisions");
                }
            }
        }

        // --- experience ----------------------------------------------------------------------------------

        sealed class BattleXp
        {
            public ulong Start, Last;
            public readonly FP[] ByAttackers = new FP[24], ByDefenders = new FP[24]; // damage dealt, by hour of day
        }

        /// <summary>An hour of the battle at target (Hoi4Combat.Fight): the generals on both sides gain experience.
        /// dealtByA / dealtByD: organisation and strength damage each side dealt this hour.</summary>
        public static void OnBattleHour(ulong now, ushort target, List<Hoi4Division> aFront, List<Hoi4Division> dFront,
            List<Hoi4Division> attackers, List<Hoi4Division> defenders, FP dealtByA, FP dealtByD)
        {
            if (Hoi4Armies.Instance == null) return;
            if (!battles.TryGetValue(target, out var b) || b.Last + 1 < now)
                battles[target] = b = new BattleXp { Start = now };
            int slot = (int)(now % 24);
            b.ByAttackers[slot] = dealtByA; b.ByDefenders[slot] = dealtByD;
            b.Last = now;
            FP sumA = FP.Zero, sumD = FP.Zero;
            for (int i = 0; i < 24; i++) { sumA += b.ByAttackers[i]; sumD += b.ByDefenders[i]; }
            FP hours = FP.FromInt((int)(now - b.Start + 1));
            FP decay = FP.Max(MinDecay, FP.One - DecayPerDay * hours / 24);
            FP ramp = FP.Min(FP.One, hours / 24);
            FP aFactor, dFactor;
            if (sumA >= sumD)
            {
                aFactor = Winner(sumA, sumD, ramp);
                dFactor = Worn(defenders);
            }
            else
            {
                dFactor = Winner(sumD, sumA, ramp);
                aFactor = Worn(attackers);
            }
            Grant(aFront, aFactor * decay);
            Grant(dFront, dFactor * decay);
        }

        static FP Winner(FP dealt, FP taken, FP ramp)
        {
            FP ratio = taken > FP.Zero ? FP.Min(MaxDamageFactor, dealt / taken) : MaxDamageFactor;
            return FP.One + (ratio - FP.One) * ramp;
        }

        // the side dealing less: its divisions' mean equipment ratio x mean organisation ratio, reserves included
        static FP Worn(List<Hoi4Division> side)
        {
            if (side.Count == 0) return FP.Zero;
            FP eq = FP.Zero, org = FP.Zero;
            foreach (var d in side)
            {
                eq += d.EquipmentLevel;
                org += d.MaxOrganisation > FP.Zero ? FP.Clamp(d.Organisation / d.MaxOrganisation, FP.Zero, FP.One) : FP.Zero;
            }
            return eq / side.Count * (org / side.Count);
        }

        // what each general (and their field marshal) gets for their divisions on this front
        static readonly SortedDictionary<int, FP> unitsOf = new SortedDictionary<int, FP>();
        static void Grant(List<Hoi4Division> front, FP factor)
        {
            if (factor <= FP.Zero || front.Count == 0) return;
            var armies = Hoi4Armies.Instance;
            unitsOf.Clear();
            foreach (var d in front)
            {
                var army = armies.ArmyOf(d.UnitId);
                if (army?.General == null) continue;
                int size = d.Regiments + d.SupportCompanies;
                FP weight = PerDivision * FP.Min(FP.One, FP.FromInt(size) / DivisionSizeForXp);
                unitsOf[army.Id] = (unitsOf.TryGetValue(army.Id, out FP w) ? w : FP.Zero) + weight;
            }
            if (unitsOf.Count == 0) return;
            FP share = SharedRatio + SharedRatio / unitsOf.Count;
            foreach (var kv in unitsOf)
            {
                var army = armies.Get(kv.Key);
                var general = Hoi4Commanders.Get(army.Owner, army.General);
                if (general == null) continue;
                int cap = GeneralCap + Sum(general, t => t.Corps, "max_commander_army_size");
                FP xp = BaseXp * LevelShare * kv.Value * factor * share * CapScale(army.Units.Count, cap);
                Gain(army.Owner, general, xp);
                var group = armies.GroupOf(army.Id);
                var marshal = group != null ? Hoi4Commanders.Get(army.Owner, group.Marshal) : null;
                if (marshal != null) Gain(army.Owner, marshal, xp * MarshalXpRatio);
            }
        }

        /// <summary>A division was overrun or shattered by these divisions: +35 to the general with the most of them.</summary>
        public static void OnKill(List<Hoi4Division> by)
        {
            var armies = Hoi4Armies.Instance;
            if (armies == null || by == null) return;
            var count = new SortedDictionary<int, int>();
            foreach (var d in by)
            {
                var a = armies.ArmyOf(d.UnitId);
                if (a?.General != null) count[a.Id] = (count.TryGetValue(a.Id, out int n) ? n : 0) + 1;
            }
            int best = -1, most = 0;
            foreach (var kv in count) if (kv.Value > most) { most = kv.Value; best = kv.Key; }
            if (best < 0) return;
            var army = armies.Get(best);
            var general = Hoi4Commanders.Get(army.Owner, army.General);
            if (general != null) Gain(army.Owner, general, KillXp);
        }

        /// <summary>Experience for a commander, times their own experience_gain_factor; levels up at the level's cost.</summary>
        public static void Gain(ushort owner, Hoi4Commander c, FP xp)
        {
            FP own = FP.Zero;
            foreach (string id in c.Traits)
            {
                var t = Hoi4LeaderTraits.Get(id);
                if (t?.Own?["experience_gain_factor"] != null) own += Hoi4LeaderTraits.Num(t.Own["experience_gain_factor"]);
            }
            c.Experience += xp * FP.Max(FP.Zero, FP.One + own);
            while (c.Skill < Hoi4LeaderTraits.MaxLevel)
            {
                int cost = Hoi4LeaderTraits.LevelCost(c.Skill);
                if (cost <= 0 || c.Experience < FP.FromInt(cost)) break;
                c.Experience -= FP.FromInt(cost);
                LevelUp(owner, c);
            }
        }

        static void LevelUp(ushort owner, Hoi4Commander c)
        {
            c.Skill++;
            FP wa = BaseWeight, wd = BaseWeight, wp = BaseWeight, wl = BaseWeight;
            foreach (string id in c.Traits)
            {
                var t = Hoi4LeaderTraits.Get(id);
                if (t == null) continue;
                wa += BaseWeight * t.AttackWeight; wd += BaseWeight * t.DefenseWeight;
                wp += BaseWeight * t.PlanningWeight; wl += BaseWeight * t.LogisticsWeight;
            }
            uint seed = Hash(owner, c.Id, c.Skill);
            var gained = new int[4];
            for (int i = 0; i < StatCount; i++)
            {
                FP a = c.Attack < StatMax ? FP.Max(FP.Zero, wa) : FP.Zero, d = c.Defense < StatMax ? FP.Max(FP.Zero, wd) : FP.Zero;
                FP p = c.Planning < StatMax ? FP.Max(FP.Zero, wp) : FP.Zero, l = c.Logistics < StatMax ? FP.Max(FP.Zero, wl) : FP.Zero;
                FP total = a + d + p + l;
                if (total <= FP.Zero) break;
                seed = seed * 1664525u + 1013904223u;
                FP roll = total * FP.FromInt((int)(seed >> 16)) / 65536;
                if (roll < a) { c.Attack++; gained[0]++; }
                else if (roll < a + d) { c.Defense++; gained[1]++; }
                else if (roll < a + d + p) { c.Planning++; gained[2]++; }
                else { c.Logistics++; gained[3]++; }
            }
            Version++;
            Invalidate();
            Core.Recording.SessionRecorder.Note("commanders", "level_up", owner, 0, 0, 0,
                $"{c.Name} skill {c.Skill}: attack {c.Attack} (+{gained[0]}), defense {c.Defense} (+{gained[1]}), planning {c.Planning} (+{gained[2]}), logistics {c.Logistics} (+{gained[3]})");
        }

        // --- save and load (Docs/save-load.md) -------------------------------------------------------------------

        /// <summary>After a load: what armies give and what divisions were built with are worked out again.</summary>
        public static void DropCaches()
        {
            byArmy.Clear(); previous.Clear(); baked.Clear();
            armiesVersion = -1;
        }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("commanders", 1, Save, Load,
                missing: () => { Hoi4Commanders.Reload(); battles.Clear(); DropCaches(); Version++; });
        }

        /// <summary>Section "commanders": every country's land commanders as play has made them (skill, the four
        /// skills, experience towards the next level, traits), and the battles' experience memory (BattleXp: when each
        /// began and the damage each side dealt over its last 24 hours). Who leads what is the armies' section.</summary>
        static void Save(System.IO.BinaryWriter w)
        {
            var tags = Hoi4Commanders.Tags();
            w.Write(tags.Count);
            foreach (string tag in tags)
            {
                var list = Hoi4Commanders.Of(tag);
                w.Write(tag);
                w.Write(list.Count);
                foreach (var c in list)
                {
                    w.WriteStr(c.Id);
                    w.Write(c.Skill); w.Write(c.Attack); w.Write(c.Defense); w.Write(c.Planning); w.Write(c.Logistics);
                    w.WriteFP(c.Experience);
                    w.WriteStrings(c.Traits);
                }
            }
            w.WriteMap(battles, Hoi4.SaveLoad.Hoi4SaveIO.U16, (ww, b) =>
            {
                ww.Write(b.Start); ww.Write(b.Last);
                for (int i = 0; i < 24; i++) { ww.WriteFP(b.ByAttackers[i]); ww.WriteFP(b.ByDefenders[i]); }
            });
        }

        static void Load(System.IO.BinaryReader r, int version)
        {
            Hoi4Commanders.Reload(); // the data's, then the save's over them
            int nt = r.ReadInt32();
            for (int t = 0; t < nt; t++)
            {
                string tag = r.ReadString();
                var list = Hoi4Commanders.Of(tag);
                int n = r.ReadInt32();
                for (int i = 0; i < n; i++)
                {
                    string id = r.ReadString();
                    int skill = r.ReadInt32(), attack = r.ReadInt32(), defense = r.ReadInt32(), planning = r.ReadInt32(), logistics = r.ReadInt32();
                    FP xp = r.ReadFP();
                    var traits = r.ReadStrings();
                    Hoi4Commander c = null;
                    foreach (var x in list) if (x.Id == id) { c = x; break; }
                    if (c == null)
                    {
                        ArchonLogger.LogWarning($"Hoi4CommanderEffects: the save's commander {id} of {tag} is no longer one (left out)", "game_units");
                        continue;
                    }
                    c.Skill = skill; c.Attack = attack; c.Defense = defense; c.Planning = planning; c.Logistics = logistics;
                    c.Experience = xp;
                    // Kept as saved, as the data keeps them: a commander's traits include character traits that are not
                    // leader traits (political ones such as POL_sanation_left_leader), which the effects simply skip.
                    c.Traits = traits.ToArray();
                }
            }
            r.ReadMap(battles, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, rr =>
            {
                var b = new BattleXp { Start = rr.ReadUInt64(), Last = rr.ReadUInt64() };
                for (int i = 0; i < 24; i++) { b.ByAttackers[i] = rr.ReadFP(); b.ByDefenders[i] = rr.ReadFP(); }
                return b;
            });
            DropCaches();
            Version++;
        }

        static uint Hash(ushort owner, string id, int level)
        {
            uint h = 2166136261u;
            foreach (char ch in id) { h ^= ch; h *= 16777619u; }
            h ^= owner; h *= 16777619u;
            h ^= (uint)level; h *= 16777619u;
            return h;
        }
    }
}
