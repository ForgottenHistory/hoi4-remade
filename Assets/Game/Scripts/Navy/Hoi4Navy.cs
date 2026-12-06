using System.Collections;
using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Core.Units;
using Newtonsoft.Json.Linq;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>One ship: its design and the state it is in. Numbers in fixed point (simulation state).</summary>
    public sealed class Hoi4Ship
    {
        public int Id;
        public string Name;
        public string Design;       // Hoi4ShipDesigns id ("GER:Deutschland")
        public string Type;         // ship type (sub-unit): destroyer, light_cruiser... the 1936 OOB's own
        public FP Strength, MaxStrength;   // HP
        public FP Organisation, MaxOrganisation;
        public FP Experience;       // 0..1 of the most a ship can have (start_experience_factor)
        public bool Pride;          // pride of the fleet
        public ushort TaskForce;    // the task force's engine unit (fleets layer)

        public Hoi4ShipDesigns.Design DesignData => Hoi4ShipDesigns.Get(Design);
        public Hoi4ShipDesigns.ShipType TypeData => Hoi4ShipDesigns.Type(Type);
    }

    /// <summary>A task force: ships that sail and fight together. Its place and moves are an engine unit of the
    /// fleets layer (UnitId), whose unit count is its number of ships.</summary>
    public sealed class Hoi4TaskForce
    {
        public ushort UnitId;
        public int Fleet;
        public string Name;
        public string Mission = "hold"; // what it does (Hoi4Navy.Missions.cs): hold, patrol, strike_force...
        public int Engagement = 2;      // engagement rule: 0 never, 1 low, 2 medium, 3 high, 4 always (AGGRESSION_SETTINGS_VALUES)
        public int RepairPriority = 3;  // 0 don't repair, 1 low, 2 medium, 3 high (REPAIR_AND_RETURN_PRIO_*)
        public bool ExerciseToMax;      // training goes on past Regular, to the most experience
        public int Station;             // the strategic region its mission keeps it in (0: none)
        public bool Repairing;          // sent home to repair: its mission waits until it is whole
        public ushort Target;           // the enemy task force it sails to intercept (0: none)
        public readonly List<Hoi4Ship> Ships = new List<Hoi4Ship>();
    }

    /// <summary>A fleet: task forces of one country with a home naval base.</summary>
    public sealed class Hoi4Fleet
    {
        public int Id;
        public ushort Country;
        public string Name;
        public ushort HomeBase;     // land province with the naval base
        public readonly List<ushort> TaskForces = new List<ushort>();
        public readonly List<int> Regions = new List<int>();   // strategic sea regions its missions cover, sorted
    }

    /// <summary>
    /// GAME: the HOI4 navy (Docs/navy.md, phase 2): fleets, task forces and ships.
    ///
    /// Task forces are engine units of a unit layer of their own ("fleets", GameState.CreateUnitLayer), so nothing
    /// written for divisions (GameState.Units: combat, supply, plans, selection) ever meets a ship. One engine unit a
    /// task force, in a province (a naval base's land province while in port, a sea province at sea); the ships are
    /// game data in it. The engine unit's count is the number of ships: when the last one goes, the unit goes.
    ///
    /// Start: each country's 1936 fleets from common/hoi4_navy.json5 (Tools/hoi4_ships.py: the naval OOB its history
    /// runs with our DLC). A ship's HP is its design's max_strength, its organisation its ship type's
    /// max_organisation (full at the start), its experience the OOB's start_experience_factor.
    /// At sea (Hoi4Navy.Sea.cs): moves, organisation, repair. Not yet: missions, modifiers on ship stats (doctrines,
    /// techs, admirals), combat.
    /// Saved as the section "navy" (the engine saves the layer's units itself). Civil wars: SplitCountry.
    /// </summary>
    public sealed partial class Hoi4Navy : MonoBehaviour
    {
        public static Hoi4Navy Instance { get; private set; }
        public const string Layer = "fleets";
        const string NavyFile = "common/hoi4_navy.json5";

        /// <summary>The fleets layer (null until the game is set up).</summary>
        public UnitSystem Units { get; private set; }

        public bool IsLoaded { get; private set; }

        readonly Dictionary<ushort, Hoi4TaskForce> taskForces = new Dictionary<ushort, Hoi4TaskForce>();
        readonly SortedDictionary<int, Hoi4Fleet> fleets = new SortedDictionary<int, Hoi4Fleet>();
        int nextShip = 1, nextFleet = 1;

        public IEnumerable<Hoi4Fleet> Fleets => fleets.Values;

        public Hoi4TaskForce TaskForce(ushort unitId) => taskForces.TryGetValue(unitId, out var t) ? t : null;

        public Hoi4Fleet Fleet(int id) => fleets.TryGetValue(id, out var f) ? f : null;

        /// <summary>A country's fleets, in id order.</summary>
        public List<Hoi4Fleet> FleetsOf(ushort country)
        {
            var list = new List<Hoi4Fleet>();
            foreach (var f in fleets.Values) if (f.Country == country) list.Add(f);
            return list;
        }

        /// <summary>A country's ships, every task force.</summary>
        public IEnumerable<Hoi4Ship> ShipsOf(ushort country)
        {
            foreach (var f in fleets.Values)
                if (f.Country == country)
                    foreach (ushort u in f.TaskForces)
                        if (taskForces.TryGetValue(u, out var tf))
                            foreach (var s in tf.Ships) yield return s;
        }

        /// <summary>The country of a task force (0 when unknown).</summary>
        public ushort CountryOf(ushort unitId) => Units != null && Units.HasUnit(unitId) ? Units.GetUnit(unitId).countryID : (ushort)0;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            if (Instance != null) return;
            var go = new GameObject("Hoi4Navy");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Navy>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            TearDownConvoys();
            if (Instance == this) Instance = null;
        }

        IEnumerator Start()
        {
            while (StarterKit.Initializer.Instance == null || !StarterKit.Initializer.Instance.IsInitialized)
                yield return null;
            var gs = Engine.ArchonEngine.Instance != null ? Engine.ArchonEngine.Instance.GameState : null;
            if (gs == null) yield break;
            Units = gs.CreateUnitLayer(Layer, 4000);
            SetUpSea(gs);
            SetUpConvoys(gs);
            Hoi4.SaveLoad.Hoi4Saves.Register("navy", 7, Save, Load);
            if (Units.GetUnitCount() == 0) Spawn1936(gs);
            IsLoaded = true;
        }

        void Spawn1936(GameState gs)
        {
            string path = DataFileResolver.Resolve(NavyFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Navy: {NavyFile} not found (rerun Tools/hoi4_convert.py --only units)", "game_navy");
                return;
            }
            JObject root;
            try { root = Json5Loader.LoadJson5File(path); }
            catch (System.Exception e)
            {
                ArchonLogger.LogError($"Hoi4Navy: failed to read {path}: {e.Message}", "game_navy");
                return;
            }
            int ships = 0, made = 0, skipped = 0;
            var unknownDesigns = new HashSet<string>();
            foreach (var c in root.Properties())
            {
                ushort country = gs.Countries.GetCountryIdFromTag(c.Name);
                if (country != 0 && (int?)c.Value["convoys"] is int convoys && convoys > 0) AddConvoys(country, convoys);
                if (country == 0 || !(c.Value["fleets"] is JArray fl)) continue;
                foreach (JObject f in fl)
                {
                    var fleet = new Hoi4Fleet { Id = nextFleet++, Country = country, Name = (string)f["name"], HomeBase = (ushort)((int?)f["base"] ?? 0) };
                    fleets[fleet.Id] = fleet;
                    if (!(f["task_forces"] is JArray tfs)) continue;
                    foreach (JObject t in tfs)
                    {
                        if (!(t["ships"] is JArray sl) || sl.Count == 0) continue;
                        ushort at = (ushort)((int?)t["location"] ?? 0);
                        if (!gs.Provinces.HasProvince(at)) at = fleet.HomeBase;
                        if (!gs.Provinces.HasProvince(at)) { skipped += sl.Count; continue; }
                        ushort unit = Units.CreateUnit(at, country, 0, (ushort)sl.Count);
                        if (unit == 0) { skipped += sl.Count; continue; }
                        var tf = new Hoi4TaskForce { UnitId = unit, Fleet = fleet.Id, Name = (string)t["name"] };
                        foreach (JObject s in sl)
                        {
                            var ship = NewShip((string)s["design"], (string)s["type"], (string)s["name"],
                                               s["experience"] != null ? FP.FromDouble((double)s["experience"]) : FP.Zero);
                            if (ship.DesignData == null) unknownDesigns.Add(ship.Design);
                            ship.Pride = (bool?)s["pride"] ?? false;
                            ship.TaskForce = unit;
                            tf.Ships.Add(ship);
                            ships++;
                        }
                        taskForces[unit] = tf;
                        fleet.TaskForces.Add(unit);
                        made++;
                    }
                }
            }
            int pool = 0;
            foreach (int n in convoyPool.Values) pool += n;
            ArchonLogger.Log($"Hoi4Navy: {ships} ships in {made} task forces, {fleets.Count} fleets, {pool} convoys" +
                             (skipped > 0 ? $", {skipped} ships skipped (no province)" : "") +
                             (unknownDesigns.Count > 0 ? $", unknown designs: {string.Join(", ", unknownDesigns)}" : ""), "game_navy");
        }

        /// <summary>A new ship of the design, at full HP and organisation (ship type: the design's when not given).</summary>
        public Hoi4Ship NewShip(string design, string type, string name, FP experience)
        {
            var d = Hoi4ShipDesigns.Get(design);
            type = type ?? d?.ShipType;
            var st = Hoi4ShipDesigns.Type(type);
            FP hp = d != null ? d.Stat("max_strength") : FP.One;
            if (hp <= FP.Zero) hp = FP.One;
            FP org = st != null ? st.Organisation : FP.FromInt(30);
            return new Hoi4Ship
            {
                Id = nextShip++, Name = name ?? "", Design = design, Type = type,
                Strength = hp, MaxStrength = hp, Organisation = org, MaxOrganisation = org, Experience = experience,
            };
        }

        /// <summary>Keep the engine unit's count at the task force's number of ships (0: the unit and the task force go).</summary>
        void SyncCount(Hoi4TaskForce tf)
        {
            if (tf.Ships.Count > 0)
            {
                Units.SetUnitCount(tf.UnitId, (ushort)tf.Ships.Count);
                return;
            }
            Units.DisbandUnit(tf.UnitId);
            taskForces.Remove(tf.UnitId);
            if (fleets.TryGetValue(tf.Fleet, out var f)) f.TaskForces.Remove(tf.UnitId);
        }

        /// <summary>Give a task force (and its ships) to another country, into its fleet of the same home base (made when it has none).</summary>
        public void Transfer(ushort unitId, ushort to)
        {
            if (!taskForces.TryGetValue(unitId, out var tf) || to == 0 || CountryOf(unitId) == to) return;
            var battle = BattleOf(unitId);
            if (battle != null) Leave(battle, unitId, false);
            var from = Fleet(tf.Fleet);
            from?.TaskForces.Remove(unitId);
            Hoi4Fleet into = null;
            foreach (var f in fleets.Values)
                if (f.Country == to && f.HomeBase == (from?.HomeBase ?? 0)) { into = f; break; }
            if (into == null)
            {
                into = new Hoi4Fleet { Id = nextFleet++, Country = to, Name = from?.Name ?? tf.Name, HomeBase = from?.HomeBase ?? 0 };
                fleets[into.Id] = into;
            }
            into.TaskForces.Add(unitId);
            tf.Fleet = into.Id;
            tf.Mission = "hold"; tf.Station = 0; tf.Target = 0; // a new owner gives its own orders
            spotting.Remove(unitId);
            Units.TransferUnit(unitId, to);
            DropEmptyFleets();
        }

        void DropEmptyFleets()
        {
            var empty = new List<int>();
            foreach (var f in fleets.Values) if (f.TaskForces.Count == 0) empty.Add(f.Id);
            foreach (int id in empty) fleets.Remove(id);
        }

        /// <summary>
        /// A civil war's split (and its end): whole task forces go from FROM to TO, the largest first, until TO has
        /// SHARE of FROM's ships (1: all of them). HOI4 splits ships by the revolt's size; a task force isn't broken up.
        /// Returns the ships moved.
        /// </summary>
        public int SplitCountry(ushort from, ushort to, FP share)
        {
            if (Units == null || from == 0 || to == 0 || from == to) return 0;
            var list = new List<Hoi4TaskForce>();
            int total = 0;
            foreach (var f in FleetsOf(from))
                foreach (ushort u in f.TaskForces)
                    if (taskForces.TryGetValue(u, out var tf)) { list.Add(tf); total += tf.Ships.Count; }
            list.Sort((a, b) => b.Ships.Count != a.Ships.Count ? b.Ships.Count.CompareTo(a.Ships.Count) : a.UnitId.CompareTo(b.UnitId));
            int want = (FP.FromInt(total) * FP.Clamp(share, FP.Zero, FP.One) + FP.Half).ToInt();
            int moved = 0;
            foreach (var tf in list)
            {
                if (moved >= want) break;
                if (share < FP.One && moved + tf.Ships.Count > want && moved > 0) continue; // would overshoot: a smaller one may fit
                Transfer(tf.UnitId, to);
                moved += tf.Ships.Count;
            }
            int convoys = (FP.FromInt(Convoys(from)) * FP.Clamp(share, FP.Zero, FP.One)).ToInt();
            if (convoys > 0) { AddConvoys(from, -convoys); AddConvoys(to, convoys); }
            if (moved > 0 || convoys > 0)
                Core.Recording.SessionRecorder.Note("naval", "split", to, 0, 0, from, $"{moved} of {total} ships, {convoys} convoys from country {from}");
            return moved;
        }

        /// <summary>Every task force of the country is gone (the beaten side of a civil war). Returns the ships lost.</summary>
        public int RemoveCountry(ushort country)
        {
            if (Units == null || country == 0) return 0;
            int lost = 0;
            foreach (var f in FleetsOf(country))
                foreach (ushort u in new List<ushort>(f.TaskForces))
                    if (taskForces.TryGetValue(u, out var tf))
                    {
                        lost += tf.Ships.Count;
                        tf.Ships.Clear();
                        SyncCount(tf);
                    }
            DropEmptyFleets();
            return lost;
        }

        /// <summary>A strategic region's name (localisation), "" when it has none.</summary>
        public static string RegionName(int region) =>
            Hoi4.UI.Hoi4Text.Has("STRATEGICREGION_" + region) ? Hoi4.UI.Hoi4Text.Get("STRATEGICREGION_" + region) : "";

        // --- save ----------------------------------------------------------------------------------------

        static void WriteFP(BinaryWriter w, FP v) => w.Write(v.RawValue);
        static FP ReadFP(BinaryReader r) => FP.FromRaw(r.ReadInt64());

        void Save(BinaryWriter w)
        {
            w.Write(nextShip);
            w.Write(nextFleet);
            w.Write(fleets.Count);
            foreach (var f in fleets.Values)
            {
                w.Write(f.Id); w.Write(f.Country); w.Write(f.Name ?? ""); w.Write(f.HomeBase);
                w.Write(f.Regions.Count);
                foreach (int region in f.Regions) w.Write(region);
                w.Write(f.TaskForces.Count);
                foreach (ushort u in f.TaskForces)
                {
                    var tf = taskForces[u];
                    w.Write(u); w.Write(tf.Name ?? ""); w.Write(tf.Mission ?? "");
                    w.Write(tf.Engagement); w.Write(tf.RepairPriority); w.Write(tf.ExerciseToMax); w.Write(tf.Station);
                    w.Write(tf.Repairing); w.Write(tf.Target);
                    w.Write(tf.Ships.Count);
                    foreach (var s in tf.Ships)
                    {
                        w.Write(s.Id); w.Write(s.Name ?? ""); w.Write(s.Design ?? ""); w.Write(s.Type ?? "");
                        WriteFP(w, s.Strength); WriteFP(w, s.MaxStrength); WriteFP(w, s.Organisation); WriteFP(w, s.MaxOrganisation);
                        WriteFP(w, s.Experience); w.Write(s.Pride);
                    }
                }
            }
            SaveSpotting(w);
            SaveBattles(w);
            SaveConvoys(w);
            SaveDominance(w);
            SaveInvasions(w);
            Hoi4ShipDesigns.Save(w);
            SaveRoutes(w);
        }

        void Load(BinaryReader r, int version)
        {
            fleets.Clear();
            taskForces.Clear();
            nextShip = r.ReadInt32();
            nextFleet = r.ReadInt32();
            int nf = r.ReadInt32();
            for (int i = 0; i < nf; i++)
            {
                var f = new Hoi4Fleet { Id = r.ReadInt32(), Country = r.ReadUInt16(), Name = r.ReadString(), HomeBase = r.ReadUInt16() };
                fleets[f.Id] = f;
                if (version >= 2)
                {
                    int nr = r.ReadInt32();
                    for (int k = 0; k < nr; k++) f.Regions.Add(r.ReadInt32());
                }
                int nt = r.ReadInt32();
                for (int j = 0; j < nt; j++)
                {
                    var tf = new Hoi4TaskForce { UnitId = r.ReadUInt16(), Fleet = f.Id, Name = r.ReadString(), Mission = r.ReadString() };
                    if (version >= 2)
                    {
                        tf.Engagement = r.ReadInt32(); tf.RepairPriority = r.ReadInt32(); tf.ExerciseToMax = r.ReadBoolean();
                        tf.Station = r.ReadInt32(); tf.Repairing = r.ReadBoolean(); tf.Target = r.ReadUInt16();
                    }
                    int ns = r.ReadInt32();
                    for (int k = 0; k < ns; k++)
                        tf.Ships.Add(new Hoi4Ship
                        {
                            Id = r.ReadInt32(), Name = r.ReadString(), Design = r.ReadString(), Type = r.ReadString(),
                            Strength = ReadFP(r), MaxStrength = ReadFP(r), Organisation = ReadFP(r), MaxOrganisation = ReadFP(r),
                            Experience = ReadFP(r), Pride = r.ReadBoolean(), TaskForce = tf.UnitId,
                        });
                    taskForces[tf.UnitId] = tf;
                    f.TaskForces.Add(tf.UnitId);
                }
            }
            if (version >= 2) LoadSpotting(r);
            else ClearSpotting();
            if (version >= 3) LoadBattles(r);
            else ClearBattles();
            if (version >= 4) LoadConvoys(r);
            else ClearConvoys();
            if (version >= 5) { LoadDominance(r); LoadInvasions(r); }
            else { ClearDominance(); ClearInvasions(); }
            if (version >= 6) Hoi4ShipDesigns.Load(r);
            else Hoi4ShipDesigns.ClearMadeInPlay();
            if (version >= 7) LoadRoutes(r); // else none until the day's convoy step builds them
            Hoi4ShipDesigns.RebuildRoles(gameState);
        }
    }
}
