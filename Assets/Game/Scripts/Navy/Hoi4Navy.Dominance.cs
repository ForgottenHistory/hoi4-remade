using System.Collections.Generic;
using System.IO;
using Hoi4.SaveLoad;
using Core.Data;
using Hoi4.Map;
using Hoi4.Supply;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: naval dominance, HOI4's naval supremacy since the naval rework (Docs/navy.md, phase 7; prototype
    /// Tools/prototypes/navy/supremacy.py). Per country and strategic sea region, daily.
    ///
    ///   ship       the hull's naval_dominance_factor x (1 + (max speed / 20 knots - 1) + (range / 2000 km - 1) + 0.01 x
    ///              heavy attack + 0.1 x carrier size), at least 0 (DOMINANCE_PER_SHIP_PER_*; the designer lists them as
    ///              "+x%" lines: added, ours). A task force's value is its ships' sum.
    ///   target     from the country's task forces on their missions, not repairing, whose region is in range:
    ///              patrols add their value in their region (MISSION_DOMINANCE_RATIOS 1), invasion support too (1);
    ///              strike forces multiply the patrols' and raiders' effect in every region of their fleet in range
    ///              by 1 + 0.0006 x their value (NAVAL_DOMINANCE_STRIKE_FORCE_FRACTION), less 5% a region past the first
    ///              their fleet has (MULTIREGION_DECAY); escorts add half their value, not multiplied ("guaranteed");
    ///              an enemy's raiders take half theirs (x their strike multiplier) off (ours: the 0.5 of the ratios).
    ///              The patrols' part x (1 + 1% a naval base level the country holds on the region's coast:
    ///              NAVAL_BASE_DOMINANCE_FACTOR; air bases and radars wait for the air system). At least 0.
    ///   current    up by 2% of the target a day (DOMINANCE_DAILY_GAIN_FACTOR), down by 4% (LOSS_FACTOR) of the larger
    ///              of yesterday's target and the current value (ours: so dominance a fleet left behind drains).
    ///   control    the country with its allies in its wars (Hoi4Diplomacy.FightingAllies) holds at least 60% of the
    ///              dominance there against the countries at war with it (DOMINANCE_CONTROLLED_THRESHOLD_RATIO), and at
    ///              least ControlMin 100 (ours: HOI4 shows a region's "minimum dominance for zone control" without its
    ///              source in the files). An enemy holds the same against the country: EnemyControls.
    ///   effects    convoys don't pass a region an enemy controls (CONVOY_BLOCKED_BY_ENEMY_CONTROLLED_REGION: sea supply
    ///              routes and naval transfers through it, invasions too); a controlled region gives +5 points of
    ///              base spotting and +10% organisation recovery to the country's ships there
    ///              (NAVAL_DOMINANCE_SPOTTING_BONUS, ORG_RECOVERY).
    /// Not yet: planes, radars, mines, naval headquarters, the escorts' positioning from dominance, ship recovery.
    /// </summary>
    public sealed partial class Hoi4Navy
    {
        public const string InvasionSupport = "naval_invasion_support";

        static readonly FP SpeedNeutral = FP.FromInt(20), RangeNeutral = FP.FromInt(2000);    // DOMINANCE_PER_SHIP_PER_*_NEUTRAL
        static readonly FP PerHeavyAttack = FP.FromFraction(1, 100), PerCarrierSize = FP.FromFraction(1, 10);
        static readonly FP StrikeFraction = FP.FromFraction(6, 10000);                          // NAVAL_DOMINANCE_STRIKE_FORCE_FRACTION
        static readonly FP StrikeDecay = FP.FromFraction(5, 100);                               // ..._MULTIREGION_DECAY
        static readonly FP DominanceGain = FP.FromFraction(2, 100), DominanceLoss = FP.FromFraction(4, 100);
        static readonly FP ControlRatio = FP.FromFraction(6, 10);                               // DOMINANCE_CONTROLLED_THRESHOLD_RATIO
        public static readonly FP ControlMin = FP.FromInt(100);                                 // ours
        static readonly FP NavalBaseFactor = FP.FromFraction(1, 100);                           // NAVAL_BASE_DOMINANCE_FACTOR
        static readonly FP DominanceSpotting = FP.FromInt(5);                                   // NAVAL_DOMINANCE_SPOTTING_BONUS, % points
        static readonly FP DominanceOrgRecovery = FP.FromFraction(1, 10);                       // NAVAL_DOMINANCE_ORG_RECOVERY

        struct Dominance { public FP Current, Target; }

        // (region << 16 | country) -> current and the last target; sorted: the order countries are counted in
        readonly SortedDictionary<long, Dominance> dominance = new SortedDictionary<long, Dominance>();
        // region -> its countries with dominance, as of the last day (queries)
        readonly Dictionary<int, List<(ushort country, FP value)>> byRegion = new Dictionary<int, List<(ushort, FP)>>();
        // (region << 16 | country) -> 1 controls, -1 an enemy controls, 0 neither: today's answers
        readonly Dictionary<long, sbyte> controlCache = new Dictionary<long, sbyte>();
        ulong controlCacheTick = ulong.MaxValue;
        readonly Dictionary<string, FP> designDominance = new Dictionary<string, FP>();
        Dictionary<int, List<ushort>> coastPorts; // region -> ports opening on it

        static long DomKey(int region, ushort country) => ((long)region << 16) | country;

        /// <summary>A ship design's naval dominance (cached by design).</summary>
        public FP ShipDominance(Hoi4Ship s)
        {
            if (s.Design == null) return FP.Zero;
            if (designDominance.TryGetValue(s.Design, out FP v)) return v;
            var d = s.DesignData;
            v = FP.Zero;
            if (d != null && d.Dominance > FP.Zero)
            {
                FP mult = FP.One + (d.Stat("naval_speed") / SpeedNeutral - FP.One) + (d.Stat("naval_range") / RangeNeutral - FP.One)
                          + PerHeavyAttack * d.Stat("hg_attack") + PerCarrierSize * d.Stat("carrier_size");
                v = FP.Max(FP.Zero, d.Dominance * mult);
            }
            designDominance[s.Design] = v;
            return v;
        }

        /// <summary>A task force's naval dominance: its ships' sum.</summary>
        public FP TaskForceDominance(Hoi4TaskForce tf)
        {
            FP sum = FP.Zero;
            foreach (var s in tf.Ships) sum += ShipDominance(s);
            return sum;
        }

        /// <summary>The country's dominance in the region now.</summary>
        public FP DominanceIn(int region, ushort country) =>
            dominance.TryGetValue(DomKey(region, country), out var d) ? d.Current : FP.Zero;

        /// <summary>The country's target dominance in the region (yesterday's).</summary>
        public FP DominanceTarget(int region, ushort country) =>
            dominance.TryGetValue(DomKey(region, country), out var d) ? d.Target : FP.Zero;

        /// <summary>The countries with dominance in the region, by country id (bridge, recording).</summary>
        public IReadOnlyList<(ushort country, FP value)> DominanceOf(int region) =>
            byRegion.TryGetValue(region, out var l) ? l : (IReadOnlyList<(ushort, FP)>)System.Array.Empty<(ushort, FP)>();

        /// <summary>Regions where anyone has dominance, sorted.</summary>
        public List<int> DominanceRegions()
        {
            var list = new List<int>(byRegion.Keys);
            list.Sort();
            return list;
        }

        /// <summary>The country and its allies at war control the region (HOI4's has_naval_control).</summary>
        public bool HasNavalControl(ushort country, int region) => Control(country, region) > 0;

        /// <summary>Countries at war with the country control the region (has_enemy_naval_control): convoys don't pass.</summary>
        public bool EnemyControls(ushort country, int region) => Control(country, region) < 0;

        sbyte Control(ushort country, int region)
        {
            if (country == 0 || region <= 0 || !byRegion.TryGetValue(region, out var list) || list.Count == 0) return 0;
            long key = DomKey(region, country);
            // The cache lasts an hour: it reads wars and allies, which change during a day, and a game loaded
            // between hours starts without it, so a running game must not keep one from earlier hours either.
            ulong tick = gameState?.Time != null ? gameState.Time.CurrentTick : 0;
            if (tick != controlCacheTick) { controlCache.Clear(); controlCacheTick = tick; }
            if (controlCache.TryGetValue(key, out sbyte c)) return c;
            var diplomacy = gameState?.Diplomacy;
            FP ours = FP.Zero, theirs = FP.Zero;
            List<ushort> allies = null;
            foreach (var (other, value) in list)
            {
                if (other == country) { ours += value; continue; }
                if (diplomacy != null && diplomacy.IsAtWar(country, other)) { theirs += value; continue; }
                allies ??= Hoi4.Diplomacy.Hoi4Diplomacy.FightingAllies(country);
                if (allies.Contains(other)) ours += value;
            }
            FP total = ours + theirs;
            c = 0;
            if (total > FP.Zero)
            {
                if (ours >= ControlMin && ours >= total * ControlRatio) c = 1;
                else if (theirs >= ControlMin && theirs >= total * ControlRatio) c = -1;
            }
            controlCache[key] = c;
            return c;
        }

        /// <summary>Base spotting's bonus in a region the country controls (Hoi4Navy.Spotting), % points.</summary>
        FP DominanceSpottingBonus(ushort country, int region) => HasNavalControl(country, region) ? DominanceSpotting : FP.Zero;

        /// <summary>Organisation recovery's factor for the country's ships in a region it controls.</summary>
        FP DominanceOrgFactor(ushort country, int region) => HasNavalControl(country, region) ? FP.One + DominanceOrgRecovery : FP.One;

        /// <summary>The first sea region on the path an enemy of the country controls (0: none).</summary>
        public int BlockedRegion(ushort country, IEnumerable<ushort> path)
        {
            if (byRegion.Count == 0) return 0;
            foreach (ushort p in path)
            {
                if (!Hoi4Regions.IsWater(p)) continue;
                int region = Hoi4Regions.Region(p);
                if (EnemyControls(country, region)) return region;
            }
            return 0;
        }

        // --- the day -------------------------------------------------------------------------------------------

        /// <summary>Daily (SimulateDay): every country's target in every region, then the current values move.</summary>
        void DominanceDay()
        {
            var patrol = new Dictionary<long, FP>();   // patrols and invasion support
            var escort = new Dictionary<long, FP>();
            var strike = new Dictionary<long, FP>();   // the strike multiplier's fraction
            var raid = new List<(int region, ushort country, FP value)>();
            foreach (ushort u in unitOrder)
            {
                if (!taskForces.TryGetValue(u, out var tf) || tf.Repairing || !Units.HasUnit(u)) continue;
                if (tf.Mission != Patrol && tf.Mission != StrikeForce && tf.Mission != Raiding && tf.Mission != Escort && tf.Mission != InvasionSupport) continue;
                var fleet = Fleet(tf.Fleet);
                if (fleet == null) continue;
                ushort country = fleet.Country;
                FP value = TaskForceDominance(tf);
                if (value <= FP.Zero) continue;
                if (tf.Mission == StrikeForce)
                {
                    FP decay = FP.Max(FP.Zero, FP.One - StrikeDecay * FP.FromInt(System.Math.Max(0, fleet.Regions.Count - 1)));
                    foreach (int region in RegionsInRange(tf, fleet)) Add(strike, DomKey(region, country), StrikeFraction * value * decay);
                    continue;
                }
                if (tf.Mission == InvasionSupport)
                {
                    foreach (int region in RegionsInRange(tf, fleet)) Add(patrol, DomKey(region, country), value);
                    continue;
                }
                if (tf.Station <= 0) continue; // nothing in range
                if (tf.Mission == Patrol) Add(patrol, DomKey(tf.Station, country), value);
                else if (tf.Mission == Escort) Add(escort, DomKey(tf.Station, country), value * FP.Half);
                else raid.Add((tf.Station, country, value * FP.Half));
            }

            // targets: every key with a part, and every one with dominance left
            var keys = new SortedSet<long>(dominance.Keys);
            foreach (var k in patrol.Keys) keys.Add(k);
            foreach (var k in escort.Keys) keys.Add(k);
            foreach (var r in raid)
            {
                // the raider's country (it may have nothing else there), and every enemy of it there loses
                keys.Add(DomKey(r.region, r.country));
            }
            var target = new Dictionary<long, FP>();
            foreach (long k in keys)
            {
                int region = (int)(k >> 16);
                ushort country = (ushort)(k & 0xFFFF);
                FP mult = FP.One + (strike.TryGetValue(k, out FP s) ? s : FP.Zero);
                FP p = patrol.TryGetValue(k, out FP pv) ? pv : FP.Zero;
                if (p > FP.Zero) p *= mult * (FP.One + NavalBaseFactor * FP.FromInt(CoastBaseLevels(region, country)));
                target[k] = p + (escort.TryGetValue(k, out FP e) ? e : FP.Zero);
            }
            var diplomacy = gameState.Diplomacy;
            foreach (var r in raid)
            {
                long rk = DomKey(r.region, r.country);
                FP hit = r.value * (FP.One + (strike.TryGetValue(rk, out FP s) ? s : FP.Zero));
                foreach (long k in keys)
                {
                    if ((int)(k >> 16) != r.region) continue;
                    ushort victim = (ushort)(k & 0xFFFF);
                    if (victim != r.country && diplomacy != null && diplomacy.IsAtWar(r.country, victim))
                        target[k] = FP.Max(FP.Zero, target[k] - hit);
                }
            }

            // the current values move towards the targets
            var before = new Dictionary<long, sbyte>();
            foreach (var kv in byRegion)
                foreach (var (c, _) in kv.Value) before[DomKey(kv.Key, c)] = Control(c, kv.Key);
            byRegion.Clear();
            controlCache.Clear();
            foreach (long k in keys)
            {
                dominance.TryGetValue(k, out var d);
                FP t = target.TryGetValue(k, out FP tv) ? tv : FP.Zero;
                FP cur = d.Current;
                if (cur < t) cur = FP.Min(t, cur + DominanceGain * t);
                else if (cur > t) cur = FP.Max(t, cur - DominanceLoss * FP.Max(d.Target, cur));
                if (cur <= FP.Zero && t <= FP.Zero) { dominance.Remove(k); continue; }
                dominance[k] = new Dominance { Current = cur, Target = t };
                int region = (int)(k >> 16);
                if (!byRegion.TryGetValue(region, out var list)) byRegion[region] = list = new List<(ushort, FP)>();
                list.Add(((ushort)(k & 0xFFFF), cur));
            }
            // control changes (notes)
            foreach (var kv in dominance)
            {
                int region = (int)(kv.Key >> 16);
                ushort c = (ushort)(kv.Key & 0xFFFF);
                sbyte now = Control(c, region);
                before.TryGetValue(kv.Key, out sbyte was);
                if (now == was) continue;
                Core.Recording.SessionRecorder.Note("naval", "control", c, 0, RegionSpot(region), 0,
                    $"region {region} {RegionName(region)}: {(now > 0 ? "controlled" : now < 0 ? "enemy controlled" : "contested")} " +
                    $"(was {(was > 0 ? "controlled" : was < 0 ? "enemy controlled" : "contested")}), dominance {kv.Value.Current.ToInt()}");
            }
        }

        static void Add(Dictionary<long, FP> d, long k, FP v) => d[k] = (d.TryGetValue(k, out FP o) ? o : FP.Zero) + v;

        /// <summary>Naval base levels the country controls on the region's coast (ports whose sea province is in it).</summary>
        int CoastBaseLevels(int region, ushort country)
        {
            if (coastPorts == null)
            {
                coastPorts = new Dictionary<int, List<ushort>>();
                foreach (ushort port in Hoi4Ports.Ports)
                {
                    int r = Hoi4Regions.Region(Hoi4Ports.Sea(port));
                    if (r <= 0) continue;
                    if (!coastPorts.TryGetValue(r, out var l)) coastPorts[r] = l = new List<ushort>();
                    l.Add(port);
                }
            }
            if (!coastPorts.TryGetValue(region, out var ports)) return 0;
            int sum = 0;
            foreach (ushort p in ports)
                if (Hoi4.Units.Hoi4Occupation.ControllerOf(gameState, p) == country) sum += Hoi4Ports.Level(p);
            return sum;
        }

        // --- civil wars, save ----------------------------------------------------------------------------------

        void ClearDominance()
        {
            dominance.Clear();
            byRegion.Clear();
            controlCache.Clear();
        }

        void SaveDominance(BinaryWriter w)
        {
            w.Write(dominance.Count);
            foreach (var kv in dominance.InKeyOrder()) { w.Write(kv.Key); WriteFP(w, kv.Value.Current); WriteFP(w, kv.Value.Target); }
        }

        void LoadDominance(BinaryReader r)
        {
            ClearDominance();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                long k = r.ReadInt64();
                var d = new Dominance { Current = ReadFP(r), Target = ReadFP(r) };
                dominance[k] = d;
                int region = (int)(k >> 16);
                if (!byRegion.TryGetValue(region, out var list)) byRegion[region] = list = new List<(ushort, FP)>();
                list.Add(((ushort)(k & 0xFFFF), d.Current));
            }
        }
    }
}
