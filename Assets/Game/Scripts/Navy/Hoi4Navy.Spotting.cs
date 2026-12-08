using System.Collections.Generic;
using System.IO;
using Core.Data;
using Hoi4.Map;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: spotting enemy ships and sailing on them (Docs/navy.md, phase 4), hourly.
    ///
    /// A task force on patrol, convoy raiding or escort, at sea in a strategic region, spots one enemy task force at a
    /// time there (one of a country at war with its own), and each enemy is spotted by one of a country's task forces
    /// at a time. Progress starts at the country's base spotting in the region and grows every hour until 100%:
    ///   base     BASE_SPOTTING 1% + BASE_SPOTTING_FROM_NAVY 10% x T(NAVY_SPOTTER_DETECTION_FACTOR 0.1 x the surface
    ///            detection of every ship the country has at sea there), T(x) = x / (1 + x) standing in for HOI4's
    ///            "logistic transform" (0 to 1);
    ///   hourly   the spotter's best detection x 0.1 x the target's best visibility x VISIBILITY_MULTIPLIER_FOR_SPOTTING
    ///            0.1 (surface; sub detection and visibility for a target of submarines only), plus
    ///            SPOTTING_SPEED_MULT_FOR_CATCHING_UP 0.2 x the knots the spotter is faster by; a target that wouldn't
    ///            engage the spotter runs: x SPOTTING_ENEMY_SPOTTING_MULTIPLIER_FOR_RUNNING_AWAY 0.8, less
    ///            SPOTTING_SPEED_MULT_FOR_RUNNING_AWAY 0.5 x the knots it is faster by; at least MIN_SPOTTING_PROGRESS
    ///            0.01%. A Leipzig-class cruiser (detection 27) on the Deutschland (visibility 18): 4.9% an hour.
    ///   subs     spotting submarines starts only on a roll, each hour: SUB_DETECTION_CHANCE_BASE 5% x (2 x hourly +
    ///            0.5 x base^1.5) / 100 (the wiki's formula, percent points in it): about 1% an hour for a cruiser.
    /// The scaling of detection and visibility into percent is ours: HOI4 documents the defines, not the formula.
    /// At 100% the enemy is spotted: the spotter sails on it when its engagement rule allows (Hoi4Navy.WillEngage),
    /// and so do strike forces whose fleet covers the region, in port or idle, repaired enough to join, with the
    /// target's place in range (checked when it is spotted, then every 6 hours). A task force sailing on a target
    /// follows it while it stays spotted, and keeps
    /// station again once it is lost. Meeting it in the same province is contact: a naval battle (Hoi4Navy.Battles.cs).
    /// In a region the country controls, base spotting is 5 points higher (Hoi4Navy.Dominance).
    /// Spotting needs a war: at peace nothing is done. Not yet: radar, planes, decryption.
    /// </summary>
    public sealed partial class Hoi4Navy
    {
        static readonly FP SpotBase = FP.One;                                   // BASE_SPOTTING, %
        static readonly FP SpotFromNavy = FP.FromInt(10);                       // BASE_SPOTTING_FROM_NAVY, %
        static readonly FP SpotterDetection = FP.FromFraction(1, 10);           // NAVY_SPOTTER_DETECTION_FACTOR
        static readonly FP VisibilityMult = FP.FromFraction(1, 10);             // VISIBILITY_MULTIPLIER_FOR_SPOTTING
        static readonly FP CatchUp = FP.FromFraction(2, 10);                    // SPOTTING_SPEED_MULT_FOR_CATCHING_UP
        static readonly FP RunAway = FP.FromFraction(5, 10);                    // SPOTTING_SPEED_MULT_FOR_RUNNING_AWAY
        static readonly FP RunAwayMult = FP.FromFraction(8, 10);                // SPOTTING_ENEMY_SPOTTING_MULTIPLIER_FOR_RUNNING_AWAY
        static readonly FP MinProgress = FP.FromFraction(1, 100);               // MIN_SPOTTING_PROGRESS, %
        static readonly FP SubChanceBase = FP.FromInt(5);                       // SUB_DETECTION_CHANCE_BASE, %
        static readonly FP Hundred = FP.FromInt(100);

        // spotter -> (target, progress %)
        readonly SortedDictionary<ushort, (ushort target, FP progress)> spotting = new SortedDictionary<ushort, (ushort, FP)>();
        readonly HashSet<(ushort, ushort)> contacts = new HashSet<(ushort, ushort)>();
        readonly HashSet<ushort> justSpotted = new HashSet<ushort>();
        readonly Dictionary<int, List<ushort>> atSea = new Dictionary<int, List<ushort>>();
        readonly List<int> seaRegionsNow = new List<int>();

        /// <summary>Whether a country has the enemy task force spotted (one of its task forces at 100% on it).</summary>
        public bool IsSpotted(ushort country, ushort target)
        {
            foreach (var kv in spotting)
                if (kv.Value.target == target && kv.Value.progress >= Hundred && CountryOf(kv.Key) == country) return true;
            return false;
        }

        /// <summary>What a task force is spotting and how far (0: nothing).</summary>
        public (ushort target, FP progress) SpottingOf(ushort spotter) => spotting.TryGetValue(spotter, out var v) ? v : ((ushort)0, FP.Zero);

        static bool Spots(string mission) => mission == Patrol || mission == Raiding || mission == Escort;

        void ClearSpotting()
        {
            spotting.Clear();
            contacts.Clear();
        }

        /// <summary>Peace everywhere: nothing is being spotted, interceptions end and task forces keep station.</summary>
        void EndSpotting()
        {
            ClearSpotting();
            foreach (var tf in taskForces.Values)
                if (tf.Target != 0) { tf.Target = 0; KeepStation(tf); }
        }

        /// <summary>Hourly, from SimulateHour: spotting progress, then task forces sailing on what they spotted.</summary>
        void SimulateSpotting()
        {
            var diplomacy = gameState.Diplomacy;
            // who is at sea, by region
            foreach (var l in atSea.Values) l.Clear();
            seaRegionsNow.Clear();
            foreach (var kv in taskForces)
            {
                if (!Units.HasUnit(kv.Key)) continue;
                ushort p = Units.GetUnit(kv.Key).provinceID;
                if (!Hoi4Regions.IsWater(p)) continue;
                int region = Hoi4Regions.Region(p);
                if (region < 0) continue;
                if (!atSea.TryGetValue(region, out var list)) atSea[region] = list = new List<ushort>();
                if (list.Count == 0) seaRegionsNow.Add(region);
                list.Add(kv.Key);
            }
            seaRegionsNow.Sort();
            ulong tick = gameState.Time.CurrentTick;

            // drop pairs that no longer hold (either gone, apart, at peace, spotter off its mission)
            var drop = new List<ushort>();
            foreach (var kv in spotting)
            {
                ushort s = kv.Key, t = kv.Value.target;
                if (!taskForces.TryGetValue(s, out var stf) || !taskForces.ContainsKey(t) || !Units.HasUnit(s) || !Units.HasUnit(t)
                    || !Spots(stf.Mission) || stf.Repairing
                    || Hoi4Regions.Region(Units.GetUnit(s).provinceID) != Hoi4Regions.Region(Units.GetUnit(t).provinceID)
                    || !Hoi4Regions.IsWater(Units.GetUnit(t).provinceID)
                    || diplomacy == null || !diplomacy.IsAtWar(Units.GetUnit(s).countryID, Units.GetUnit(t).countryID))
                    drop.Add(s);
            }
            foreach (ushort s in drop) spotting.Remove(s);

            // progress, region by region
            foreach (int region in seaRegionsNow)
            {
                var here = atSea[region];
                if (here.Count < 2) continue;
                here.Sort();
                bool summed = false;
                foreach (ushort s in here)
                {
                    var stf = taskForces[s];
                    if (!Spots(stf.Mission) || stf.Repairing) continue;
                    ushort country = Units.GetUnit(s).countryID;
                    if (!spotting.TryGetValue(s, out var pair))
                    {
                        ushort target = PickTarget(country, here, diplomacy);
                        if (target == 0) continue;
                        // the base is only needed to start on a target: summed once a region, when one is found
                        if (!summed) { SumDetection(here); summed = true; }
                        FP baseSpot = BaseSpotting(country) + DominanceSpottingBonus(country, region); // +5 in a region it controls
                        pair = (target, FP.Zero);
                        var ttf0 = taskForces[target];
                        if (SubmarinesOnly(ttf0))
                        {
                            FP chance = SubChanceBase * (FP.FromInt(2) * Hourly(stf, ttf0) + FP.Half * baseSpot * FP.Sqrt(baseSpot)) / Hundred;
                            var rng = new DeterministicRandom((uint)(tick * 2654435761u) ^ (uint)(s * 40503 + target * 7919 + 3));
                            if (FP.FromInt((int)rng.NextUInt(100000)) >= chance * FP.FromInt(1000)) continue; // chance in percent
                        }
                        pair.progress = baseSpot;
                        Core.Recording.SessionRecorder.Note("naval", "spotting", country, s, Units.GetUnit(s).provinceID, target,
                            $"starts on task force {target} ({Tag(CountryOf(target))}) at {baseSpot.ToFloat():0.#}%");
                    }
                    if (pair.progress < Hundred)
                    {
                        pair.progress = FP.Min(Hundred, pair.progress + Hourly(stf, taskForces[pair.target]));
                        if (pair.progress >= Hundred) justSpotted.Add(s);
                        if (pair.progress >= Hundred)
                            Core.Recording.SessionRecorder.Note("naval", "spotted", country, s, Units.GetUnit(s).provinceID, pair.target,
                                $"task force {pair.target} ({Tag(CountryOf(pair.target))}) spotted in region {region}");
                    }
                    spotting[s] = pair;
                }
            }

            // sailing on what is spotted: when first spotted, then every 6 hours (strike forces back from repair, in port again)
            foreach (var kv in spotting)
                if (kv.Value.progress >= Hundred && (justSpotted.Contains(kv.Key) || tick % 6 == 0)) React(kv.Key, kv.Value.target);
            justSpotted.Clear();
            FollowTargets();
        }

        string Tag(ushort country) => gameState.Countries.GetCountryTag(country);

        // each country's surface detection summed over its ships in the region being worked on (SumDetection)
        readonly Dictionary<ushort, FP> detectionHere = new Dictionary<ushort, FP>();

        /// <summary>Sums each country's surface detection in a region once: per spotter it walked every ship there, and
        /// with ~150 spotters among ~900 ships at sea in 1941 that was most of the navy's time (20 ms a game day).</summary>
        void SumDetection(List<ushort> here)
        {
            detectionHere.Clear();
            foreach (ushort u in here)
            {
                ushort c = Units.GetUnit(u).countryID;
                FP sum = detectionHere.TryGetValue(c, out FP had) ? had : FP.Zero;
                foreach (var s in taskForces[u].Ships)
                    if (s.DesignData != null) sum += s.DesignData.Stat("surface_detection");
                detectionHere[c] = sum;
            }
        }

        /// <summary>The country's base spotting in the region SumDetection last summed, % (BASE_SPOTTING + navy share).</summary>
        FP BaseSpotting(ushort country)
        {
            FP x = (detectionHere.TryGetValue(country, out FP detection) ? detection : FP.Zero) * SpotterDetection;
            return SpotBase + SpotFromNavy * x / (FP.One + x);
        }

        /// <summary>An enemy task force in the region no other task force of the country is spotting (lowest id first).</summary>
        ushort PickTarget(ushort country, List<ushort> here, Core.Diplomacy.DiplomacySystem diplomacy)
        {
            if (diplomacy == null) return 0;
            foreach (ushort t in here)
            {
                ushort tc = Units.GetUnit(t).countryID;
                if (tc == country || !diplomacy.IsAtWar(country, tc)) continue;
                bool taken = false;
                foreach (var kv in spotting)
                    if (kv.Value.target == t && Units.HasUnit(kv.Key) && Units.GetUnit(kv.Key).countryID == country) { taken = true; break; }
                if (!taken) return t;
            }
            return 0;
        }

        static bool SubmarinesOnly(Hoi4TaskForce tf)
        {
            foreach (var s in tf.Ships)
                if (s.TypeData == null || !s.TypeData.Is("submarine")) return false;
            return tf.Ships.Count > 0;
        }

        static FP Best(Hoi4TaskForce tf, string stat, bool surfaceShipsOnly)
        {
            FP best = FP.Zero;
            foreach (var s in tf.Ships)
            {
                if (surfaceShipsOnly && s.TypeData != null && s.TypeData.Is("submarine")) continue;
                var d = s.DesignData;
                if (d != null && d.Stat(stat) > best) best = d.Stat(stat);
            }
            return best;
        }

        /// <summary>A spotter's hourly progress on a target, % (see the class summary).</summary>
        FP Hourly(Hoi4TaskForce spotter, Hoi4TaskForce target)
        {
            bool subs = SubmarinesOnly(target);
            FP det = Best(spotter, subs ? "sub_detection" : "surface_detection", false) * SpotterDetection;
            FP vis = Best(target, subs ? "sub_visibility" : "surface_visibility", !subs) * VisibilityMult;
            FP change = det * vis;
            FP sSpeed = SpeedKmh(spotter) / KmPerKnot, tSpeed = SpeedKmh(target) / KmPerKnot;
            if (sSpeed > tSpeed) change += (sSpeed - tSpeed) * CatchUp;
            if (!WillEngage(target, spotter))
            {
                change *= RunAwayMult;
                if (tSpeed > sSpeed) change -= (tSpeed - sSpeed) * RunAway;
            }
            return FP.Max(MinProgress, change);
        }

        /// <summary>A target is spotted: the spotter sails on it if its rule allows, and so do the country's strike
        /// forces covering the region.</summary>
        void React(ushort spotter, ushort target)
        {
            var ttf = taskForces[target];
            var stf = taskForces[spotter];
            ushort country = Units.GetUnit(spotter).countryID;
            ushort at = Units.GetUnit(target).provinceID;
            if (stf.Target == 0 && WillEngage(stf, ttf)) Intercept(stf, target, at, "spotted");
            int region = Hoi4Regions.Region(at);
            foreach (var f in fleets.Values)
            {
                if (f.Country != country || f.Regions.BinarySearch(region) < 0) continue;
                foreach (ushort u in f.TaskForces)
                {
                    if (!taskForces.TryGetValue(u, out var tf) || tf.Mission != StrikeForce || tf.Target != 0 || tf.Repairing) continue;
                    if (HpShare(tf) < MinRepairToJoin[System.Math.Clamp(tf.RepairPriority, 0, MinRepairToJoin.Length - 1)]) continue;
                    if (Units.MovementQueue.IsUnitMoving(u) && !InPort(u)) continue; // already out on something
                    if (!WillEngage(tf, ttf)) continue;
                    Intercept(tf, target, at, $"strike force on task force spotted by {spotter}");
                }
            }
        }

        void Intercept(Hoi4TaskForce tf, ushort target, ushort at, string why)
        {
            if (InBattle(tf.UnitId) || Immune(target)) return;
            if (PlanSail(tf.UnitId, at, out var path, out int hours) != null) return; // no way or out of range
            tf.Target = target;
            if (path.Count >= 2) Sail(tf.UnitId, path, false, $"intercept {target} ({Tag(CountryOf(target))}), {hours} h: {why}");
        }

        /// <summary>Task forces sailing on a target follow it while their country has it spotted; at its place it is
        /// contact (a battle, from phase 5); once lost they keep station again.</summary>
        void FollowTargets()
        {
            foreach (var kv in taskForces)
            {
                var tf = kv.Value;
                if (tf.Target == 0 || InBattle(kv.Key)) continue;
                ushort u = kv.Key, t = tf.Target;
                ushort country = Units.GetUnit(u).countryID;
                if (!taskForces.ContainsKey(t) || !Units.HasUnit(t) || !IsSpotted(country, t))
                {
                    tf.Target = 0;
                    contacts.Remove((u, t));
                    Core.Recording.SessionRecorder.Note("naval", "lost", country, u, Units.GetUnit(u).provinceID, t, "target lost: back to station");
                    KeepStation(tf);
                    continue;
                }
                ushort here = Units.GetUnit(u).provinceID, there = Units.GetUnit(t).provinceID;
                if (Immune(t))
                {
                    tf.Target = 0; // it got away: not to be caught again at once
                    continue;
                }
                if (here == there)
                {
                    if (Units.MovementQueue.IsUnitMoving(u)) Units.MovementQueue.CancelMovement(u);
                    if (contacts.Add((u, t)))
                        Core.Recording.SessionRecorder.Note("naval", "contact", country, u, here, t, $"meets task force {t} ({Tag(CountryOf(t))})");
                    StartBattle(u, t, here);
                    continue;
                }
                contacts.Remove((u, t));
                var queue = Units.MovementQueue;
                if (!queue.IsUnitMoving(u) || queue.GetFinalDestination(u) != there)
                    if (PlanSail(u, there, out var path, out _) == null && path.Count >= 2) Sail(u, path, false, $"follow {t}");
            }
        }

        // --- save ------------------------------------------------------------------------------------------

        void SaveSpotting(BinaryWriter w)
        {
            w.Write(spotting.Count);
            foreach (var kv in spotting)
            {
                w.Write(kv.Key); w.Write(kv.Value.target); w.Write(kv.Value.progress.RawValue);
            }
        }

        void LoadSpotting(BinaryReader r)
        {
            ClearSpotting();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort s = r.ReadUInt16(), t = r.ReadUInt16();
                spotting[s] = (t, FP.FromRaw(r.ReadInt64()));
            }
        }
    }
}
