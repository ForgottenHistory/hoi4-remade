using System.Collections.Generic;
using Core.Data;
using Hoi4.Map;
using Hoi4.Supply;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: naval missions (Docs/navy.md, phase 4). A task force's mission says where it keeps itself and what it does
    /// there; a fleet's regions (strategic sea regions) are where its task forces' missions work.
    ///
    ///   hold            stays where it is (a manual move puts a task force on hold).
    ///   reserve_fleet   waits in its home base (else the nearest friendly one).
    ///   patrol          one region a task force (the fleet's regions in range, dealt out in order over the fleet's
    ///                   patrols), where it spots enemy ships (Hoi4Navy.Spotting.cs); with its engagement rule it sails
    ///                   on what it spots.
    ///   strike_force    waits in port; sails to intercept an enemy its country has spotted in one of its fleet's regions,
    ///                   when its engagement rule and repair allow (MIN_REPAIR_FOR_JOINING_COMBATS by repair priority).
    ///   convoy_raiding,
    ///   convoy_escort   one region a task force, as patrols; they spot too. Raiding and escorting convoys: Hoi4Navy.Convoys.cs.
    ///   naval_invasion_support  waits in port; sails to the landing of its country's launched invasion in its fleet's
    ///                   regions in range and stays there; escorts invasions caught at sea (Hoi4Navy.Invasions.cs).
    /// Naval dominance from the missions: Hoi4Navy.Dominance.cs.
    ///   training        exercises in the sea by its home base (else the nearest friendly one): each ship gains
    ///                   MISSION_DAILY_EXP_GAIN_PER_SHIP 0.3 x FIELD_EXPERIENCE_FACTOR 0.7 points (of NAVY_MAX_XP 100) a
    ///                   day, up to Regular (30%, as divisions' exercises) or to the most (ExerciseToMax); organisation
    ///                   held at TRAINING_ORG 20%; accidents (TRAINING_ACCIDENT_CHANCES 0.02 x ACCIDENTS_CHANCE_BALANCE_FACTOR
    ///                   0.04 a ship an hour, the pride of the fleet 1% of that: 4 + 5% of its most HP lost, a critical
    ///                   hit (30%) four times that, and 30% of its organisation; none below TRAINING_MIN_STRENGTH 10%).
    ///                   The country gains navy experience: min(TRAINING_MAX_DAILY_COUNTRY_EXP 1, 0.001 x (300 x
    ///                   training ships / ships + 0.006 x their manpower + 0.01 x their manpower / ships)) a day.
    /// Ships on other missions gain MISSION_EXP_RATIOS of the training gain (patrol 20%, strike force 5%...).
    /// Regions beyond the task force's range (from the nearest friendly base) are left out; with none in range it
    /// waits in port. Not yet: mines, shore bombardment, roaming inside a region (a task force keeps to one spot, the water province nearest the
    /// region's middle), the country navy experience of missions other than training.
    /// </summary>
    public sealed partial class Hoi4Navy
    {
        public const string Hold = "hold", Patrol = "patrol", StrikeForce = "strike_force", Raiding = "convoy_raiding",
                            Escort = "convoy_escort", Training = "training", Reserve = "reserve_fleet";

        /// <summary>The missions there are, in HOI4's order.</summary>
        public static readonly string[] Missions = { Hold, Patrol, StrikeForce, Raiding, Escort, Training, Reserve, InvasionSupport };

        public static bool IsMission(string m) => System.Array.IndexOf(Missions, m) >= 0;

        // AGGRESSION_SETTINGS_VALUES: the enemy's strength over ours a task force will take on
        public static readonly FP[] Aggression = { FP.Zero, FP.FromFraction(6, 10), FP.FromFraction(125, 100), FP.FromInt(2), FP.FromInt(10000) };
        public static readonly string[] EngagementNames = { "never", "low", "medium", "high", "always" };
        public static readonly string[] RepairNames = { "never", "low", "medium", "high" };
        static readonly FP[] MinRepairToJoin = { FP.Zero, FP.Half, FP.FromFraction(7, 10), FP.FromFraction(9, 10) }; // MIN_REPAIR_FOR_JOINING_COMBATS

        static readonly FP ExpPerDay = FP.FromFraction(3, 10) * FP.FromFraction(7, 10) / FP.FromInt(100); // 0.3 x 0.7 of 100
        static readonly FP RegularExperience = FP.FromFraction(3, 10);
        static readonly FP TrainingOrg = FP.FromFraction(2, 10);                                         // TRAINING_ORG
        static readonly FP AccidentPerHour = FP.FromFraction(2, 100) * FP.FromFraction(4, 100);        // 0.02 x 0.04
        static readonly FP TrainingMinStrength = FP.FromFraction(1, 10);

        static FP MissionExpRatio(string m) => m switch
        {
            Patrol => FP.FromFraction(2, 10), StrikeForce => FP.FromFraction(5, 100), Raiding => FP.FromFraction(2, 10),
            Escort => FP.FromFraction(2, 10), InvasionSupport => FP.FromFraction(2, 10), Training => FP.One, _ => FP.Zero,
        };

        /// <summary>ORG_COST_WHILE_MOVING by mission, a ship an hour; nothing inside the mission's own regions.</summary>
        FP MovingOrgCost(Hoi4TaskForce tf)
        {
            if (tf.Mission != Hold && tf.Mission != Reserve && Units.HasUnit(tf.UnitId) && InMissionZone(tf, Units.GetUnit(tf.UnitId).provinceID))
                return FP.Zero;
            return tf.Mission switch
            {
                Hold or Reserve => FP.FromFraction(3, 10),
                StrikeForce => FP.FromFraction(25, 100),
                _ => FP.FromFraction(2, 10),
            };
        }

        bool InMissionZone(Hoi4TaskForce tf, ushort province)
        {
            int region = Hoi4Regions.Region(province);
            if (region < 0) return false;
            if (tf.Station == region) return true;
            var fleet = Fleet(tf.Fleet);
            return fleet != null && fleet.Regions.BinarySearch(region) >= 0;
        }

        static readonly FP LightOnLight = FP.One, HeavyOnLight = FP.FromFraction(25, 100), TorpedoOnLight = FP.FromFraction(2, 10);   // AGGRESSION_*_ON_LIGHT_SHIPS
        static readonly FP LightOnHeavy = FP.FromFraction(1, 10), HeavyOnHeavy = FP.One, TorpedoOnHeavy = FP.FromFraction(15, 10);   // AGGRESSION_*_ON_HEAVY_SHIPS
        static readonly FP MinArmourEfficiency = FP.Half, MaxArmourEfficiency = FP.FromFraction(15, 10);                           // AGGRESSION_MIN/MAX_ARMOR_EFFICIENCY

        static bool IsHeavy(Hoi4Ship s) => s.TypeData != null && (s.TypeData.Is("capital_ship") || s.TypeData.Is("carrier"));
        static bool IsSub(Hoi4Ship s) => s.TypeData != null && s.TypeData.Is("submarine");

        /// <summary>
        /// A task force's strength against another, for engagement rules (HOI4's AGGRESSION_* scoring, our reading):
        /// each ship's guns and torpedoes weighed by what the enemy is made of (its HP in capital ships and carriers
        /// against the rest: light guns 1 on light ships and 0.1 on heavy, heavy guns 0.25 and 1, torpedoes 0.2 and
        /// 1.5; against submarines only depth charges count), by the ship's share of its HP, and by its armour over
        /// the enemy's mean piercing (AGGRESSION_ARMOR_EFFICIENCY_MULTIPLIER 1, kept within 0.5 and 1.5).
        /// </summary>
        public static FP StrengthAgainst(Hoi4TaskForce tf, Hoi4TaskForce enemy) => StrengthAgainst(tf.Ships, enemy.Ships);

        /// <summary>StrengthAgainst over lists of ships (a battle's sides).</summary>
        public static FP StrengthAgainst(List<Hoi4Ship> ships, List<Hoi4Ship> enemy)
        {
            FP heavyHp = FP.Zero, allHp = FP.Zero, pierce = FP.Zero;
            int n = 0;
            bool subsOnly = enemy.Count > 0;
            foreach (var e in enemy)
            {
                allHp += e.Strength;
                if (IsHeavy(e)) heavyHp += e.Strength;
                if (!IsSub(e)) subsOnly = false;
                var ed = e.DesignData;
                if (ed != null) { pierce += FP.Max(ed.Stat("lg_armor_piercing"), ed.Stat("hg_armor_piercing")); n++; }
            }
            FP h = allHp > FP.Zero ? heavyHp / allHp : FP.Zero;
            FP meanPierce = n > 0 ? pierce / FP.FromInt(n) : FP.Zero;
            FP sum = FP.Zero;
            foreach (var s in ships)
            {
                var d = s.DesignData;
                if (d == null || s.MaxStrength <= FP.Zero) continue;
                FP lg = d.Stat("lg_attack"), hg = d.Stat("hg_attack"), tor = d.Stat("torpedo_attack");
                FP score = subsOnly ? d.Stat("sub_attack")
                    : (FP.One - h) * (lg * LightOnLight + hg * HeavyOnLight + tor * TorpedoOnLight)
                      + h * (lg * LightOnHeavy + hg * HeavyOnHeavy + tor * TorpedoOnHeavy);
                FP armour = meanPierce > FP.Zero ? FP.Clamp(d.Stat("armor_value") / meanPierce, MinArmourEfficiency, MaxArmourEfficiency) : MaxArmourEfficiency;
                sum += score * armour * (s.Strength / s.MaxStrength);
            }
            return sum;
        }

        /// <summary>Would the task force take on the enemy, by its engagement rule (the enemy's strength against it
        /// at most the rule's value times its own against the enemy)?</summary>
        public static bool WillEngage(Hoi4TaskForce tf, Hoi4TaskForce enemy)
        {
            int rule = System.Math.Clamp(tf.Engagement, 0, Aggression.Length - 1);
            if (rule == 0) return false;
            FP own = StrengthAgainst(tf, enemy);
            if (own <= FP.Zero) return false;
            return StrengthAgainst(enemy, tf) <= own * Aggression[rule];
        }

        // --- orders ----------------------------------------------------------------------------------------

        /// <summary>Set a task force's mission and rules (NavalMissionCommand); it takes up its station at once.
        /// Null or negative leave a part as it is.</summary>
        public void SetMission(ushort unitId, string mission, int engagement, int repair, int exerciseToMax)
        {
            if (!taskForces.TryGetValue(unitId, out var tf)) return;
            if (mission != null && mission != tf.Mission)
            {
                tf.Mission = mission;
                tf.Station = 0;
                tf.Target = 0;
            }
            if (engagement >= 0) tf.Engagement = System.Math.Clamp(engagement, 0, Aggression.Length - 1);
            if (repair >= 0) tf.RepairPriority = System.Math.Clamp(repair, 0, RepairNames.Length - 1);
            if (exerciseToMax >= 0) tf.ExerciseToMax = exerciseToMax > 0;
            Core.Recording.SessionRecorder.Note("naval", "mission", CountryOf(unitId), unitId, 0, 0,
                $"{tf.Mission}, engage {EngagementNames[tf.Engagement]}, repair {RepairNames[tf.RepairPriority]}");
            AssignStations(tf.Fleet);
            KeepStation(tf);
        }

        /// <summary>Set a fleet's regions (SetFleetRegionsCommand); its task forces re-take their stations.</summary>
        public void SetRegions(int fleetId, List<int> regions)
        {
            var fleet = Fleet(fleetId);
            if (fleet == null) return;
            fleet.Regions.Clear();
            foreach (int r in regions) if (!fleet.Regions.Contains(r)) fleet.Regions.Add(r);
            fleet.Regions.Sort();
            Core.Recording.SessionRecorder.Note("naval", "regions", fleet.Country, 0, 0, 0, $"fleet {fleet.Id} {fleet.Name}: {string.Join(",", fleet.Regions)}");
            AssignStations(fleetId);
            foreach (ushort u in fleet.TaskForces) if (taskForces.TryGetValue(u, out var tf)) KeepStation(tf);
        }

        static bool UsesRegions(string mission) => mission == Patrol || mission == Raiding || mission == Escort;

        /// <summary>Deal the fleet's regions in range out over its task forces whose missions keep to one (patrol,
        /// raiding, escort), in id order, round the regions again when there are more task forces than regions.</summary>
        void AssignStations(int fleetId)
        {
            var fleet = Fleet(fleetId);
            if (fleet == null || Units == null) return;
            var ids = new List<ushort>(fleet.TaskForces);
            ids.Sort();
            foreach (string mission in new[] { Patrol, Raiding, Escort })
            {
                int next = 0;
                foreach (ushort u in ids)
                {
                    if (!taskForces.TryGetValue(u, out var tf) || tf.Mission != mission) continue;
                    var inRange = RegionsInRange(tf, fleet);
                    tf.Station = inRange.Count > 0 ? inRange[next++ % inRange.Count] : 0;
                }
            }
        }

        /// <summary>The fleet's regions the task force can reach: their spot no farther from a friendly base than its range.</summary>
        public List<int> RegionsInRange(Hoi4TaskForce tf, Hoi4Fleet fleet)
        {
            var list = new List<int>();
            ushort country = fleet.Country;
            FP range = RangePixels(tf);
            foreach (int region in fleet.Regions)
            {
                ushort spot = RegionSpot(region);
                if (spot == 0) continue;
                long d = Sea.DistanceToBase(country, spot, out _);
                if (d >= 0 && FP.FromInt((int)System.Math.Min(int.MaxValue, d)) <= range) list.Add(region);
            }
            return list;
        }

        readonly Dictionary<int, ushort> regionSpot = new Dictionary<int, ushort>();

        /// <summary>Where a task force keeps to in a sea region: the water province nearest the middle of the region's
        /// water provinces (0: no water).</summary>
        public ushort RegionSpot(int region)
        {
            if (regionSpot.TryGetValue(region, out ushort spot)) return spot;
            long sx = 0, sy = 0;
            int n = 0;
            var water = new List<(ushort p, int x, int y)>();
            foreach (ushort p in Hoi4Regions.ProvincesOfRegion(region))
                if (Hoi4Regions.IsWater(p) && Hoi4Ports.TryGetPoint(p, out int x, out int y)) { water.Add((p, x, y)); sx += x; sy += y; n++; }
            spot = 0;
            if (n > 0)
            {
                long mx = sx / n, my = sy / n, best = long.MaxValue;
                foreach (var w in water)
                {
                    long d = (w.x - mx) * (w.x - mx) + (w.y - my) * (w.y - my);
                    if (d < best) { best = d; spot = w.p; }
                }
            }
            regionSpot[region] = spot;
            return spot;
        }

        /// <summary>The friendly base a task force waits in: its home base when friendly, else the nearest friendly one.</summary>
        public ushort BaseFor(Hoi4TaskForce tf)
        {
            var unit = Units.GetUnit(tf.UnitId);
            var fleet = Fleet(tf.Fleet);
            if (fleet != null && Sea.FriendlyPort(unit.countryID, fleet.HomeBase)) return fleet.HomeBase;
            return Sea.DistanceToBase(unit.countryID, unit.provinceID, out ushort port) >= 0 ? port : (ushort)0;
        }

        /// <summary>Where the task force's mission keeps it now (0: where it is).</summary>
        ushort StationProvince(Hoi4TaskForce tf)
        {
            switch (tf.Mission)
            {
                case Reserve:
                case StrikeForce:
                    return BaseFor(tf);
                case Training:
                {
                    ushort b = BaseFor(tf);
                    return b != 0 ? Hoi4Ports.Sea(b) : (ushort)0;
                }
                case Patrol:
                case Raiding:
                case Escort:
                    return tf.Station != 0 ? RegionSpot(tf.Station) : BaseFor(tf);
                case InvasionSupport:
                {
                    // the landing of an invasion of its country in its fleet's regions in range, else in port
                    var fleet = Fleet(tf.Fleet);
                    ushort landing = fleet != null ? LandingFor(fleet.Country, RegionsInRange(tf, fleet)) : (ushort)0;
                    return landing != 0 ? landing : BaseFor(tf);
                }
                default:
                    return 0;
            }
        }

        /// <summary>Sail to the mission's station when not there and not busy (moving, repairing, intercepting).</summary>
        void KeepStation(Hoi4TaskForce tf)
        {
            if (tf.Repairing || tf.Target != 0 || !Units.HasUnit(tf.UnitId) || Units.MovementQueue.IsUnitMoving(tf.UnitId) || InBattle(tf.UnitId)) return;
            ushort at = Units.GetUnit(tf.UnitId).provinceID;
            ushort to = StationProvince(tf);
            if (to == 0 || to == at) return;
            if (PlanSail(tf.UnitId, to, out var path, out _) == null && path.Count >= 2)
                Sail(tf.UnitId, path, false, $"{tf.Mission} station {to}");
        }

        // --- daily -----------------------------------------------------------------------------------------

        readonly Dictionary<ushort, (int ships, int training, FP manpower)> trainingCount = new Dictionary<ushort, (int, int, FP)>();

        void MissionsDay()
        {
            long day = (long)(gameState.Time.CurrentTick / 24);
            trainingCount.Clear();
            foreach (ushort u in unitOrder)
            {
                if (!taskForces.TryGetValue(u, out var tf) || !Units.HasUnit(u)) continue;
                ushort country = Units.GetUnit(u).countryID;
                trainingCount.TryGetValue(country, out var tc);
                tc.ships += tf.Ships.Count;
                bool moving = Units.MovementQueue.IsUnitMoving(u);
                bool exercising = tf.Mission == Training && !tf.Repairing && !moving && Units.GetUnit(u).provinceID == StationProvince(tf);
                FP ratio = MissionExpRatio(tf.Mission);
                foreach (var s in tf.Ships)
                {
                    if (tf.Repairing || ratio <= FP.Zero || s.Strength < s.MaxStrength * TrainingMinStrength) continue;
                    if (tf.Mission == Training && !exercising) continue;
                    FP cap = tf.Mission == Training && !tf.ExerciseToMax ? RegularExperience : FP.One;
                    if (s.Experience >= cap) continue; // a ship at its cap no longer trains (no experience, no accidents)
                    s.Experience = FP.Min(cap, s.Experience + ExpPerDay * ratio);
                    if (exercising)
                    {
                        tc.training++;
                        tc.manpower += s.DesignData != null ? s.DesignData.Stat("manpower") : FP.Zero;
                        Accident(tf, s, day);
                    }
                }
                trainingCount[country] = tc;
                KeepStation(tf);
            }
            // the country's navy experience from training (sorted: the order countries gain in)
            var countries = new List<ushort>(trainingCount.Keys);
            countries.Sort();
            foreach (ushort c in countries)
            {
                var tc = trainingCount[c];
                if (tc.training == 0 || tc.ships == 0) continue;
                FP n = FP.FromInt(tc.ships);
                FP gain = FP.FromFraction(1, 1000) * (FP.FromInt(300) * FP.FromInt(tc.training) / n
                                                      + FP.FromFraction(6, 1000) * tc.manpower
                                                      + FP.FromFraction(1, 100) * tc.manpower / n);
                gain = FP.Min(FP.One, gain) * Hoi4.Units.Hoi4Experience.Factor(c, Hoi4.Units.Hoi4Experience.Kind.Navy);
                Hoi4.Units.Hoi4Experience.Add(c, Hoi4.Units.Hoi4Experience.Kind.Navy, gain);
            }
        }

        /// <summary>A day's chance of a training accident for one ship (24 hourly chances folded into one roll).</summary>
        void Accident(Hoi4TaskForce tf, Hoi4Ship s, long day)
        {
            FP chance = AccidentPerHour * FP.FromInt(24);
            if (s.Pride) chance *= FP.FromFraction(1, 100);
            var rng = new DeterministicRandom((uint)(s.Id * 2654435761u) ^ (uint)(day * 40503 + 17));
            if (FP.FromInt((int)rng.NextUInt(1000000)) >= chance * FP.FromInt(1000000)) return;
            bool critical = rng.NextUInt(100) < 30;
            FP loss = FP.FromInt(4) + s.MaxStrength * FP.FromFraction(5, 100);
            if (critical) loss *= FP.FromInt(4);
            s.Strength = FP.Max(s.MaxStrength * FP.FromFraction(1, 100), s.Strength - loss);
            s.Organisation = s.Organisation * FP.FromFraction(7, 10);
            Core.Recording.SessionRecorder.Note("naval", "accident", CountryOf(tf.UnitId), tf.UnitId, Units.GetUnit(tf.UnitId).provinceID, 0,
                $"{s.Name}: -{loss.ToInt()} HP{(critical ? " (critical)" : "")} in training");
        }
    }
}
