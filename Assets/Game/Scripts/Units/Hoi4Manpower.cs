using System.Collections;
using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Core.Resources;
using Hoi4.SaveLoad;
using Newtonsoft.Json.Linq;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: HOI4 manpower and reinforcement. The pool is the engine's ResourceSystem resource "manpower" (so it is
    /// saved with the game); this class is the policy:
    /// - Recruitable manpower = (core population + non-core population x 2%) x conscription x (1 + conscription_factor)
    ///   (HOI4 LOCAL_MANPOWER_ACCESSIBLE_NON_CORE_FACTOR; population from common/hoi4_country_stats.json5, the two
    ///   modifiers from Hoi4Modifiers: the mobilisation law gives conscription, national spirits both).
    /// - Start: the pool is the recruitable manpower minus the manpower of the divisions already in the field.
    /// - When the recruitable manpower changes (a new mobilisation law, a spirit), the pool changes by as much, at
    ///   once (Refresh, from the law change), or at the next day for other changes; never below 0.
    /// - Daily: the pool grows by the yearly population growth (POPULATION_YEARLY_GROWTH_BASE, 1.5%) of the
    ///   recruitable manpower, a 365th a day.
    /// - Daily: every division short of men gets up to 10% of its manpower back (REINFORCEMENT_MANPOWER_CHUNK) from the
    ///   pool; with too little in the pool it gets what is left. Countries and divisions go in id order, so the pool
    ///   runs out the same way on every machine.
    /// - Then every division's strength rises to what its equipment (Hoi4Equipment) and men allow
    ///   (Hoi4Division.FullStrength). Men lost in battle are gone; refilling them is what drains the pool.
    /// </summary>
    public sealed class Hoi4Manpower : MonoBehaviour
    {
        const string StatsFile = "common/hoi4_country_stats.json5";

        /// <summary>The engine resource id of manpower.</summary>
        public const ushort ResourceId = 1;

        static readonly FP NonCoreFactor = FP.FromFraction(2, 100);          // LOCAL_MANPOWER_ACCESSIBLE_NON_CORE_FACTOR
        static readonly FP GrowthPerDay = FP.FromFraction(15, 1000 * 365);   // POPULATION_YEARLY_GROWTH_BASE, a day
        static readonly FP ReinforceChunk = FP.FromFraction(1, 10);          // REINFORCEMENT_MANPOWER_CHUNK, of its manpower a day

        public static Hoi4Manpower Instance { get; private set; }

        GameState gameState;
        readonly Dictionary<ushort, FP> recruitable = new Dictionary<ushort, FP>();
        readonly Dictionary<ushort, FP> population = new Dictionary<ushort, FP>();   // core + non-core counted
        readonly List<ushort> countries = new List<ushort>(); // with a pool, in id order

        public bool IsReady { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4Manpower");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Manpower>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        /// <summary>The country's manpower pool (men available to reinforce and recruit).</summary>
        public FP Available(ushort country) =>
            IsReady ? gameState.Resources.GetResource(country, ResourceId) : FP.Zero;

        /// <summary>The country's recruitable manpower (the pool before the divisions in the field took theirs).</summary>
        public FP Recruitable(ushort country) => recruitable.TryGetValue(country, out var r) ? r : FP.Zero;

        IEnumerator Start()
        {
            while (Hoi4Divisions.Instance == null || !Hoi4Divisions.Instance.IsLoaded
                   || Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || Engine.ArchonEngine.Instance.GameState.Resources == null || !DataFileResolver.IsInitialized
                   || !Hoi4.Modifiers.Hoi4Modifiers.IsReady)
                yield return null;
            gameState = Engine.ArchonEngine.Instance.GameState;
            Hoi4.SaveLoad.Hoi4Saves.Register("manpower", 1, Save, Load,
                missing: () => ArchonLogger.LogWarning("Hoi4Manpower: the save has no manpower section; the recruitable manpower of the game before is kept", "game_units"));

            var resources = gameState.Resources;
            Hoi4Equipment.EnsureResources(gameState);
            if (!resources.IsResourceRegistered(ResourceId))
                resources.RegisterResource(ResourceId, new ResourceDefinition
                {
                    id = "manpower", displayName = "Manpower", icon = "manpower", startingAmount = 0, minValue = 0, maxValue = 0,
                });

            // Men already in the field, per country
            var fielded = new Dictionary<ushort, FP>();
            foreach (var d in Hoi4Divisions.Instance.All.Values)
            {
                if (!gameState.Units.HasUnit(d.UnitId)) continue;
                ushort c = gameState.Units.GetUnit(d.UnitId).countryID;
                fielded[c] = (fielded.TryGetValue(c, out var f) ? f : FP.Zero) + FP.FromInt(d.Manpower);
            }

            string path = DataFileResolver.Resolve(StatsFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Manpower: no {StatsFile}; no manpower pools (rerun Tools/hoi4_convert.py)", "game_units");
                yield break;
            }
            resources.BeginBatch();
            foreach (var p in Json5Loader.LoadJson5File(path).Properties())
            {
                if (!(p.Value is JObject s)) continue;
                ushort country = gameState.Countries.GetCountryIdFromTag(p.Name);
                if (country == 0) continue;
                population[country] = Num(s["population"]) + Num(s["noncore_population"]) * NonCoreFactor;
                FP total = RecruitableNow(country);
                recruitable[country] = total;
                countries.Add(country);
                FP used = fielded.TryGetValue(country, out var u) ? u : FP.Zero;
                resources.SetResource(country, ResourceId, FP.Max(FP.Zero, total - used));
            }
            resources.EndBatch();
            countries.Sort();
            IsReady = true;
            ArchonLogger.Log($"Hoi4Manpower: pools for {countries.Count} countries", "game_units");
        }

        /// <summary>A civil war's new country (Hoi4CivilWars): SHARE of the original's population and of its pool
        /// (HOI4 splits by the revolt's size); its recruitable manpower then follows its own conscription. Part of
        /// the simulation. When the war ends the winner's annexation leaves the population where it is (population
        /// doesn't follow states yet), so Merge gives it back.</summary>
        public void SplitCountry(ushort from, ushort to, FP share)
        {
            if (!IsReady || from == to || to == 0 || !population.TryGetValue(from, out var pop)) return;
            share = FP.Clamp(share, FP.Zero, FP.One);
            var resources = gameState.Resources;
            FP moved = pop * share;
            population[from] = pop - moved;
            population[to] = (population.TryGetValue(to, out var had) ? had : FP.Zero) + moved;
            FP pool = resources.GetResource(from, ResourceId);
            resources.SetResource(from, ResourceId, pool - pool * share);
            resources.SetResource(to, ResourceId, resources.GetResource(to, ResourceId) + pool * share);
            if (!countries.Contains(to)) { countries.Add(to); countries.Sort(); }
            recruitable[from] = RecruitableNow(from);
            recruitable[to] = RecruitableNow(to);
        }

        /// <summary>SHARE of the country's manpower pool to another (transfer_units_fraction: the men go with their
        /// army). Part of the simulation.</summary>
        public void SplitPool(ushort from, ushort to, FP share)
        {
            if (!IsReady || from == to || to == 0) return;
            var resources = gameState.Resources;
            FP pool = resources.GetResource(from, ResourceId), moved = pool * FP.Clamp(share, FP.Zero, FP.One);
            resources.SetResource(from, ResourceId, pool - moved);
            resources.SetResource(to, ResourceId, resources.GetResource(to, ResourceId) + moved);
        }

        /// <summary>The end of a civil war: the loser's population and pool go to the winner. Part of the simulation.</summary>
        public void MergeCountry(ushort loser, ushort winner)
        {
            if (!IsReady || loser == winner || winner == 0 || !population.TryGetValue(loser, out var pop)) return;
            var resources = gameState.Resources;
            population[winner] = (population.TryGetValue(winner, out var had) ? had : FP.Zero) + pop;
            population[loser] = FP.Zero;
            resources.SetResource(winner, ResourceId, resources.GetResource(winner, ResourceId) + resources.GetResource(loser, ResourceId));
            resources.SetResource(loser, ResourceId, FP.Zero);
            recruitable[loser] = FP.Zero;
            recruitable[winner] = RecruitableNow(winner);
            if (!countries.Contains(winner)) { countries.Add(winner); countries.Sort(); }
        }

        /// <summary>Recruitable manpower from the population and the country's conscription modifiers now.</summary>
        FP RecruitableNow(ushort country)
        {
            FP share = Hoi4.Modifiers.Hoi4Modifiers.Sum(country, Hoi4.Modifiers.Hoi4Modifiers.Conscription)
                       * (FP.One + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, Hoi4.Modifiers.Hoi4Modifiers.ConscriptionFactor));
            return population.TryGetValue(country, out var p) ? p * FP.Max(FP.Zero, share) : FP.Zero;
        }

        /// <summary>The recruitable manpower follows the conscription modifiers: the pool gains (or loses, down to 0)
        /// the difference. From a law change (at once) and daily.</summary>
        public void Refresh(ushort country)
        {
            if (!IsReady || !recruitable.TryGetValue(country, out var old)) return;
            FP now = RecruitableNow(country);
            if (now == old) return;
            recruitable[country] = now;
            var resources = gameState.Resources;
            FP pool = FP.Max(FP.Zero, resources.GetResource(country, ResourceId) + now - old);
            resources.SetResource(country, ResourceId, pool);
            Core.Recording.SessionRecorder.Note("manpower", "recruitable", country, 0, 0, 0,
                $"recruitable {old.ToInt()} -> {now.ToInt()}, pool {pool.ToInt()}");
        }

        /// <summary>Daily, from Hoi4Simulation after Hoi4Equipment: growth, men sent to the divisions missing some,
        /// then every division's strength rises to what its equipment and men now allow.</summary>
        public void SimulateDay()
        {
            if (!IsReady) return;
            var resources = gameState.Resources;
            var divisions = Hoi4Divisions.Instance;
            if (divisions == null) return;
            var byCountry = Hoi4Equipment.DivisionsByCountry(gameState, divisions);
            foreach (ushort country in countries) Refresh(country);   // a spirit changed the conscription modifiers

            resources.BeginBatch();
            foreach (ushort country in countries)
            {
                FP pool = resources.GetResource(country, ResourceId) + recruitable[country] * GrowthPerDay;
                FP spent = FP.Zero;
                int helped = 0;
                if (byCountry.TryGetValue(country, out var list))
                    foreach (var d in list)
                    {
                        if (pool <= FP.Zero) break;
                        FP manpower = FP.FromInt(d.Manpower);
                        if (d.Men >= manpower) continue;
                        if (Hoi4Encirclement.IsCutOff(gameState, d.UnitId)) continue; // encircled: no men reach it (HOI4)
                        // low supply slows the men reaching it (Hoi4Supply.ReinforceFactor)
                        FP men = FP.Min(pool, FP.Min(manpower * (ReinforceChunk + Hoi4CommanderEffects.For(d.UnitId).ReinforceRate) * Hoi4.Supply.Hoi4Supply.ReinforceFactor(d.UnitId), manpower - d.Men));
                        d.Men += men;
                        pool -= men;
                        spent += men;
                        helped++;
                    }
                resources.SetResource(country, ResourceId, pool);
                if (helped > 0)
                    Core.Recording.SessionRecorder.Note("manpower", "reinforce", country, 0, 0, 0,
                        $"{helped} divisions, {spent.ToInt()} men, pool {pool.ToInt()}");
            }
            resources.EndBatch();

            // Strength follows the equipment and men delivered (both already limited to a chunk a day)
            bool changed = false;
            foreach (var d in divisions.All.Values)
            {
                FP full = d.FullStrength;
                if (d.Strength < full) { d.Strength = full; changed = true; }
            }
            if (changed) Hoi4UnitCounters.Instance?.MarkDirty(); // strength bars
        }

        /// <summary>Section "manpower": each country's recruitable manpower (the pool moves by its change when the
        /// conscription modifiers change, so the last value is state) and population (civil wars move it), and the
        /// countries with a pool. The pool itself is the engine's resource, saved with the game.</summary>
        void Save(BinaryWriter w)
        {
            w.WriteMap(recruitable, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.Fixed);
            w.WriteMap(population, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.Fixed);
            w.WriteIds(countries);
        }

        void Load(BinaryReader r, int version)
        {
            r.ReadMap(recruitable, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadFixed);
            r.ReadMap(population, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadFixed);
            countries.Clear();
            r.ReadIds(countries);
        }

        static FP Num(JToken t) => t != null && t.Type != JTokenType.Null ? FP.FromDouble((double)t) : FP.Zero;
    }
}
