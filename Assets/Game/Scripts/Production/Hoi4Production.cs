using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Core;
using Core.Loaders;
using Core.Modding;
using Hoi4.Map;
using Hoi4.SaveLoad;
using Hoi4.Units;
using Newtonsoft.Json.Linq;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Production
{
    /// <summary>A country's production rules from its modifiers (ideas and technologies, Hoi4Modifiers), shared by
    /// its lines. Measured on a real game's daily lines (Tools/reference/hoi4_production_modifiers.py): the factory
    /// output factor multiplies, the cap and start efficiency add points (BASE 50% + 10 per machine tools technology,
    /// 10% + 5 per dispersed industry), the gain factor scales the daily growth.</summary>
    public sealed class ProductionRates
    {
        public static readonly ProductionRates Default = new ProductionRates();
        public FP Output = FP.One;                     // 1 + industrial_capacity_factory, at least 0
        public FP Cap = Hoi4Production.MaxEfficiency;   // BASE_FACTORY_MAX_EFFICIENCY_FACTOR + max efficiency factor
        public FP Start = Hoi4Production.BaseEfficiency; // BASE_FACTORY_START_EFFICIENCY_FACTOR + start factor
        public FP Gain = FP.One;                       // 1 + production_factory_efficiency_gain_factor
    }

    /// <summary>One HOI4 production line: one equipment, a requested number of military factories, an
    /// efficiency per factory slot, and the IC put into the unit being made.</summary>
    public sealed class ProductionLine
    {
        public int Id;                 // unique within the country
        public int Archetype;          // index into Hoi4Divisions.Archetypes
        public string Equipment;       // HOI4 equipment name (infantry_equipment_1)
        public FP Cost;                // build_cost_ic of one unit
        public int Requested;          // factories the line asks for
        public int Active;             // factories it got today (priority order, up to the country's total)
        public readonly List<FP> Efficiency = new List<FP>(); // per factory slot, kept for slots < Active
        public FP Progress;            // IC toward the next unit
        public FP StartEfficiency;     // a 1936 line's starting efficiency (zero for lines made in the game)
        public FP OutputToday;         // IC made today (all active factories)
        public int MadeToday;          // whole units made today
        public ProductionRates Rates = ProductionRates.Default; // the owner's output factor and efficiency rules

        public FP AverageEfficiency
        {
            get
            {
                if (Active == 0 || Efficiency.Count == 0) return Efficiency.Count > 0 ? Efficiency[0] : Hoi4Production.BaseEfficiency;
                FP sum = FP.Zero;
                int n = System.Math.Min(Active, Efficiency.Count);
                for (int i = 0; i < n; i++) sum += Efficiency[i];
                return sum / n;
            }
        }
    }

    /// <summary>
    /// GAME: HOI4 production (wiki "Production", NDefines.NProduction).
    /// - Military factories: a state's arms_factory buildings (Hoi4Buildings: the 1936 ones plus what construction
    ///   built) count for its owner (the country owning most of its provinces) while the owner controls more than
    ///   half of them. Recounted when ownership, control or the buildings change.
    /// - Lines: per country, in priority order. Each day the lines take factories top-down (Requested, at most
    ///   MAX_MIL_FACTORIES_PER_LINE 150) until the country's factories run out; a lost factory comes off the bottom
    ///   and its slot loses EFFICIENCY_LOSS_PER_UNUSED_DAY 1% a day down to the start efficiency while unused (it
    ///   resumes from there if the factory comes back); a new slot starts at the start efficiency,
    ///   BASE_FACTORY_START_EFFICIENCY_FACTOR 10% + production_factory_start_efficiency_factor (as points).
    /// - Output: per active factory POWERED_FACTORY_SPEED_MIL 4.5 IC x its efficiency x (1 + industrial_capacity_factory)
    ///   a day. Whole units come out once the line's progress reaches the equipment's build_cost_ic; the rest carries
    ///   over.
    /// - Assigning: a line keeps the factories it has. Asking for more takes only free factories, never those of the
    ///   lines below; what it asks for beyond them waits (a placeholder for a future factory) and is filled in
    ///   priority order as factories come free or are built. Factories the country loses come off the bottom line first.
    /// - First day: until the first game day has passed, factories move freely between the 1936 lines: one added to
    ///   such a line starts at the line's starting efficiency and one taken off costs nothing (HOI4 lets the player
    ///   rearrange the start lines). A line made that day starts at the base like any other new line.
    /// - Efficiency grows per active factory by 0.001 x cap^2 / current x (1 + production_factory_efficiency_gain_factor)
    ///   a day, up to the cap: BASE_FACTORY_MAX_EFFICIENCY_FACTOR 50% + production_factory_max_efficiency_factor (as
    ///   points; 500 days from 0 to the cap). A slot above the cap stays there.
    /// - Modifiers: the country's ideas and researched technologies (Hoi4Modifiers, ProductionRates), updated when they
    ///   change. Rules measured on a real game (Tools/reference/hoi4_production_modifiers.py).
    /// - Stability's factory output comes in as a modifier too (Hoi4Stability).
    /// - Outdated equipment: a country knows what it builds now and the older versions of it (the parents; for tank
    ///   designs its own older designs of the archetype). The older ones are marked outdated, as is what research
    ///   replaces; the player can mark or unmark any of them (SetEquipmentObsoleteCommand). Outdated equipment can
    ///   still get a line; the mark only says how the production screen shows it.
    /// - Resources are shown only (the production screen's balance): lacking one costs nothing yet.
    /// - Variants (Hoi4EquipmentVariants): a variant the country makes is equipment it knows; it becomes what new
    ///   lines build when it upgrades what they built until then. The base stays current (HOI4 does not mark it
    ///   outdated); a line switches between them keeping 90%.
    /// - Not modelled: strategic resources' penalty and trade, MIO bonuses, licences, naval and air production.
    /// Changes come only through the commands (Hoi4ProductionCommands); the AI (Hoi4ProductionAI) uses the same ones.
    /// Countries, lines and states go in id or list order: the same on every machine.
    /// </summary>
    public sealed partial class Hoi4Production : MonoBehaviour
    {
        const string OobFile = "history/units/oob_1936.json5";

        public static readonly FP FactoryOutput = FP.FromFraction(9, 2);          // POWERED_FACTORY_SPEED_MIL
        public static readonly FP BaseEfficiency = FP.FromFraction(1, 10);        // BASE_FACTORY_START_EFFICIENCY_FACTOR
        public static readonly FP MaxEfficiency = FP.Half;                        // BASE_FACTORY_MAX_EFFICIENCY_FACTOR
        static readonly FP GrowthFactor = FP.FromFraction(1, 1000);
        static readonly FP UnusedLoss = FP.FromFraction(1, 100);                  // EFFICIENCY_LOSS_PER_UNUSED_DAY 1 (%)
        static readonly FP MinCap = FP.FromFraction(1, 10);
        ushort outputId, maxId, startId, gainId, lineChangeId;
        public const int MaxFactoriesPerLine = 150;                               // MAX_MIL_FACTORIES_PER_LINE
        public const int MaxLines = 64;

        public static Hoi4Production Instance { get; private set; }

        /// <summary>What a country can build of an archetype: the equipment, its cost, and for the production screen
        /// its design name (FRA "MAS-36"), general name ("Infantry Equipment I"), picture (a data-directory path) and
        /// the resources each factory building it uses (shown only; null when unknown).</summary>
        public struct Buildable
        {
            public string Equipment; public FP Cost; public string Name, General, Picture;
            public IReadOnlyDictionary<string, int> Resources;
        }

        sealed class CountryProduction
        {
            public readonly List<ProductionLine> Lines = new List<ProductionLine>();
            public readonly Dictionary<int, Buildable> Buildable = new Dictionary<int, Buildable>();
            public readonly Dictionary<string, int> Known = new Dictionary<string, int>(); // equipment -> archetype index
            public readonly HashSet<string> Obsolete = new HashSet<string>();              // marked outdated
            public int NextLineId = 1;
            public int Factories;
            public readonly ProductionRates Rates = new ProductionRates();
        }

        GameState gameState;
        readonly SortedDictionary<ushort, CountryProduction> countries = new SortedDictionary<ushort, CountryProduction>();
        readonly Dictionary<ushort, int> factoryCount = new Dictionary<ushort, int>();
        int countedUsers = int.MinValue, countedBuildings = -1;
        int day;
        const int ReportEveryDays = 7;

        public bool IsReady { get; private set; }

        /// <summary>Raised after a command changed a country's lines (UI refresh).</summary>
        public event System.Action<ushort> LinesChanged;
        // Presentation listens: raised on the main thread, after the hours that caused it (SimulationThread.PostToMain)
        void RaiseLinesChanged(ushort country) => Core.Systems.SimulationThread.PostToMain(() => LinesChanged?.Invoke(country));

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4Production");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Production>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            Hoi4.Modifiers.Hoi4Modifiers.Changed -= OnModifiersChanged;
            Hoi4.SaveLoad.Hoi4Saves.Loaded -= OnSavesLoaded;
            if (Hoi4.Research.Hoi4Research.Instance != null) Hoi4.Research.Hoi4Research.Instance.Researched -= OnResearched;
            if (Instance == this) Instance = null;
        }

        /// <summary>A civil war's new country (Hoi4CivilWars): what it can build is the original's (equipment known,
        /// marked obsolete, the version each archetype builds); no lines yet, its AI assigns them. Part of the
        /// simulation.</summary>
        public void CloneCountry(ushort from, ushort to)
        {
            if (!countries.TryGetValue(from, out var src) || from == to) return;
            var c = new CountryProduction();
            foreach (var kv in src.Known) c.Known[kv.Key] = kv.Value;
            foreach (var kv in src.Buildable) c.Buildable[kv.Key] = kv.Value;
            c.Obsolete.UnionWith(src.Obsolete);
            countries[to] = c;
            RaiseLinesChanged(to);
        }

        // ---- queries ------------------------------------------------------------------------------------

        /// <summary>Countries with production data (an OOB), in id order.</summary>
        // a dynamic country that owns nothing yet (Spain's reserved civil war sides) waits: no research, focus or
        // production of its own until it has land, as in HOI4
        public IEnumerable<ushort> Countries => System.Linq.Enumerable.Where(countries.Keys, Active);

        static bool Active(ushort c) => !Hoi4.Diplomacy.Hoi4CivilWars.IsDynamic(c) || Hoi4.Diplomacy.Hoi4Diplomacy.Exists(c);

        /// <summary>The country's lines in priority order (empty when it has none). Read only.</summary>
        public IReadOnlyList<ProductionLine> Lines(ushort country) =>
            countries.TryGetValue(country, out var c) ? c.Lines : (IReadOnlyList<ProductionLine>)System.Array.Empty<ProductionLine>();

        public ProductionLine Line(ushort country, int lineId)
        {
            if (!countries.TryGetValue(country, out var c)) return null;
            foreach (var l in c.Lines) if (l.Id == lineId) return l;
            return null;
        }

        /// <summary>Military factories the country has (owned and controlled states).</summary>
        public int Factories(ushort country)
        {
            if (IsReady) CountFactories();
            return factoryCount.TryGetValue(country, out int n) ? n : 0;
        }

        /// <summary>Factories its lines ask for, and those they actually got today.</summary>
        public int Requested(ushort country)
        {
            int n = 0;
            foreach (var l in Lines(country)) n += l.Requested;
            return n;
        }

        /// <summary>Factories no line asks for.</summary>
        public int Free(ushort country) => System.Math.Max(0, Factories(country) - Requested(country));

        readonly Dictionary<int, string> archetypeNames = new Dictionary<int, string>();

        /// <summary>An archetype's display name (HOI4: "Infantry Equipment", "Truck"), else its id made readable.</summary>
        public string ArchetypeName(int archetype)
        {
            if (archetypeNames.TryGetValue(archetype, out var n)) return n;
            var ids = Hoi4.Units.Hoi4Divisions.Archetypes;
            string id = archetype >= 0 && archetype < ids.Length ? ids[archetype] : "?";
            return id.Length > 0 ? char.ToUpper(id[0]) + id.Substring(1).Replace('_', ' ') : id;
        }

        public bool TryGetBuildable(ushort country, int archetype, out Buildable b)
        {
            b = default;
            return countries.TryGetValue(country, out var c) && c.Buildable.TryGetValue(archetype, out b);
        }

        /// <summary>How the production screen shows a line's own equipment (it may be older than what the country can
        /// build now): its design name, general name, picture and cost.</summary>
        public Buildable Describe(ushort country, string equipment)
        {
            if (countries.TryGetValue(country, out var c))
                foreach (var b in c.Buildable.Values) if (b.Equipment == equipment) return b;
            var e = Hoi4EquipmentCatalog.Get(equipment);
            string tag = gameState?.Countries.GetCountryTag(country);
            return new Buildable
            {
                Equipment = equipment, Cost = e?.Cost ?? FP.Zero, Name = Hoi4EquipmentCatalog.Name(tag, equipment),
                General = e?.General ?? equipment, Picture = Hoi4EquipmentCatalog.Picture(tag, equipment),
                Resources = e?.Resources,
            };
        }

        // ---- known and outdated equipment ----------------------------------------------------------------

        /// <summary>The country knows EQUIPMENT (it builds it now, or a line does) and with it the older versions:
        /// its parents, for a tank design the owner's older designs of the archetype. The older ones are outdated.</summary>
        void Learn(CountryProduction c, int archetype, string equipment)
        {
            if (string.IsNullOrEmpty(equipment)) return;
            c.Known[equipment] = archetype;
            var e = Hoi4EquipmentCatalog.Get(equipment);
            if (e == null) return;
            void Older(Hoi4EquipmentCatalog.Entry o)
            {
                if (o.Cost <= FP.Zero || o.Legacy || c.Known.ContainsKey(o.Name)) return;
                c.Known[o.Name] = archetype;
                c.Obsolete.Add(o.Name);
            }
            int guard = 0;
            for (var p = Hoi4EquipmentCatalog.Get(e.Parent); p != null && p.Archetype == e.Archetype && guard++ < 16;
                 p = Hoi4EquipmentCatalog.Get(p.Parent))
                Older(p);
            if (e.IsDesign && e.Owner != null)
                foreach (var d in Hoi4EquipmentCatalog.All)
                    if (d.IsDesign && d.Owner == e.Owner && d.Archetype == e.Archetype && Hoi4EquipmentCatalog.Compare(e, d) > 0)
                        Older(d);
        }

        /// <summary>The equipment the country can put on a line: what it builds now and the older versions, by
        /// archetype, the newest first.</summary>
        public List<string> KnownEquipment(ushort country)
        {
            var list = new List<string>();
            if (!countries.TryGetValue(country, out var c)) return list;
            list.AddRange(c.Known.Keys);
            list.Sort((x, y) =>
            {
                int ax = c.Known[x], ay = c.Known[y];
                if (ax != ay) return ax.CompareTo(ay);
                var ex = Hoi4EquipmentCatalog.Get(x);
                var ey = Hoi4EquipmentCatalog.Get(y);
                int age = ex != null && ey != null ? Hoi4EquipmentCatalog.Compare(ey, ex) : 0;
                return age != 0 ? age : string.CompareOrdinal(x, y);
            });
            return list;
        }

        /// <summary>The archetype index of an equipment the country knows, -1 when it does not.</summary>
        public int ArchetypeOf(ushort country, string equipment) =>
            equipment != null && countries.TryGetValue(country, out var c) && c.Known.TryGetValue(equipment, out int a) ? a : -1;

        /// <summary>The equipment is marked outdated (by research replacing it, or by the country).</summary>
        public bool IsObsolete(ushort country, string equipment) =>
            equipment != null && countries.TryGetValue(country, out var c) && c.Obsolete.Contains(equipment);

        /// <summary>Mark an equipment the country knows outdated, or current again.</summary>
        public bool SetObsolete(ushort country, string equipment, bool obsolete)
        {
            if (!countries.TryGetValue(country, out var c) || equipment == null || !c.Known.ContainsKey(equipment)) return false;
            if (!(obsolete ? c.Obsolete.Add(equipment) : c.Obsolete.Remove(equipment))) return false;
            Core.Recording.SessionRecorder.Note("production", "obsolete", country, 0, 0, 0,
                $"{equipment} marked {(obsolete ? "outdated" : "current")}");
            RaiseLinesChanged(country);
            return true;
        }

        /// <summary>A line for this equipment can be added: the country knows it and has room for a line.</summary>
        public bool CanAddLine(ushort country, string equipment) =>
            IsReady && countries.TryGetValue(country, out var c) && equipment != null && c.Known.ContainsKey(equipment)
            && c.Lines.Count < MaxLines && Describe(country, equipment).Cost > FP.Zero;

        // ---- research unlocks ---------------------------------------------------------------------------

        /// <summary>A finished technology's equipment (Hoi4EquipmentCatalog.Unlocks) becomes what the country builds
        /// of its archetype when it is newer than what it builds now. Lines keep their equipment until switched.</summary>
        void OnResearched(ushort country, int tech)
        {
            var def = Hoi4.Research.Hoi4Research.Instance?.Tech(tech);
            if (def == null || !countries.TryGetValue(country, out var c)) return;
            bool any = false;
            foreach (string eq in Hoi4EquipmentCatalog.Unlocks(def.Id))
            {
                var e = Hoi4EquipmentCatalog.Get(eq);
                int a = e != null ? System.Array.IndexOf(Hoi4Divisions.Archetypes, e.Archetype) : -1;
                if (a < 0) continue; // an archetype no sub-unit uses
                if (c.Buildable.TryGetValue(a, out var now) && !Hoi4EquipmentCatalog.IsNewer(eq, now.Equipment)) continue;
                c.Buildable[a] = Describe(country, eq);
                if (now.Equipment != null) c.Obsolete.Add(now.Equipment); // replaced: outdated
                Learn(c, a, eq);
                c.Obsolete.Remove(eq);
                any = true;
                Core.Recording.SessionRecorder.Note("production", "unlock", country, 0, 0, 0,
                    $"{eq} ({def.Id}) replaces {(now.Equipment ?? "nothing")} for new lines");
            }
            if (any) RaiseLinesChanged(country);
        }

        /// <summary>Make EQUIPMENT (a new tank design, Hoi4TankDesigns) what new lines of the archetype build; the
        /// production AI switches the old lines (LinesChanged). KEEPOLD: what they built until now is not marked
        /// outdated (the player's designer, as in HOI4).</summary>
        public void SetBuildable(ushort country, int archetype, string equipment, string why, bool keepOld = false)
        {
            if (!countries.TryGetValue(country, out var c)) return;
            c.Buildable.TryGetValue(archetype, out var now);
            c.Buildable[archetype] = Describe(country, equipment);
            if (now.Equipment != null && now.Equipment != equipment && !keepOld) c.Obsolete.Add(now.Equipment); // replaced: outdated
            Learn(c, archetype, equipment);
            c.Obsolete.Remove(equipment);
            Core.Recording.SessionRecorder.Note("production", "unlock", country, 0, 0, 0,
                $"{equipment} ({why}) replaces {(now.Equipment ?? "nothing")} for new lines");
            RaiseLinesChanged(country);
        }

        /// <summary>The country made VARIANT of BASE (Hoi4EquipmentVariants.Create): it knows it, and new lines build
        /// it when they built the base (or another variant of the same equipment) until now.</summary>
        public void AddVariant(ushort country, string baseEquipment, string variant)
        {
            if (!countries.TryGetValue(country, out var c) || !c.Known.TryGetValue(baseEquipment, out int archetype)) return;
            Learn(c, archetype, variant);
            c.Obsolete.Remove(variant);
            if (c.Buildable.TryGetValue(archetype, out var now)
                && Hoi4EquipmentCatalog.Root(now.Equipment) == Hoi4EquipmentCatalog.Root(variant))
                c.Buildable[archetype] = Describe(country, variant);
            RaiseLinesChanged(country);
        }

        /// <summary>The country renames an equipment it knows (RenameEquipmentCommand, the Create Variant window's
        /// Rename).</summary>
        public bool RenameEquipment(ushort country, string equipment, string name)
        {
            if (!countries.TryGetValue(country, out var c) || equipment == null || !c.Known.ContainsKey(equipment)
                || string.IsNullOrWhiteSpace(name)) return false;
            name = name.Trim();
            Hoi4EquipmentCatalog.Rename(gameState.Countries.GetCountryTag(country), equipment, name);
            foreach (int a in new List<int>(c.Buildable.Keys)) // what it builds now carries the name
            {
                var b = c.Buildable[a];
                if (b.Equipment != equipment) continue;
                b.Name = name;
                c.Buildable[a] = b;
            }
            Core.Recording.SessionRecorder.Note("production", "rename", country, 0, 0, 0, $"{equipment} is now \"{name}\"");
            RaiseLinesChanged(country);
            return true;
        }

        // ---- switching a line's equipment ----------------------------------------------------------------

        /// <summary>The equipment a line would switch to for this archetype: what the country builds of it now, if it
        /// differs from the line's.</summary>
        public bool CanSwitch(ushort country, int lineId, int archetype)
        {
            var l = Line(country, lineId);
            return l != null && TryGetBuildable(country, archetype, out var b) && b.Equipment != l.Equipment && b.Cost > FP.Zero;
        }

        /// <summary>Share of its efficiency the line keeps switching to the archetype's current equipment.</summary>
        public FP SwitchRetention(ushort country, int lineId, int archetype)
        {
            var l = Line(country, lineId);
            if (l == null || !TryGetBuildable(country, archetype, out var b)) return FP.One;
            return Hoi4EquipmentCatalog.Retention(l.Equipment, b.Equipment, Hoi4.Modifiers.Hoi4Modifiers.Sum(country, lineChangeId));
        }

        /// <summary>Switch a line to the country's current equipment of an archetype (HOI4 changing a line's
        /// equipment): each slot keeps efficiency x retention, at least the start efficiency, and the unit in
        /// progress is lost.</summary>
        public bool SwitchLine(ushort country, int lineId, int archetype)
        {
            if (!CanSwitch(country, lineId, archetype)) return false;
            var l = Line(country, lineId);
            TryGetBuildable(country, archetype, out var b);
            FP keep = SwitchRetention(country, lineId, archetype);
            for (int i = 0; i < l.Efficiency.Count; i++) l.Efficiency[i] = FP.Max(l.Efficiency[i] * keep, l.Rates.Start);
            Core.Recording.SessionRecorder.Note("production", "switch", country, 0, 0, 0,
                $"line {l.Id} {l.Equipment} -> {b.Equipment}, keeps {FP.Round(keep * 100).ToInt()}%");
            l.Equipment = b.Equipment;
            l.Cost = b.Cost;
            l.Archetype = archetype;
            l.Progress = FP.Zero;
            l.StartEfficiency = FP.Zero; // no longer a 1936 line
            RaiseLinesChanged(country);
            return true;
        }

        /// <summary>Archetypes the country can build, in index order.</summary>
        public List<int> BuildableArchetypes(ushort country)
        {
            var list = new List<int>();
            if (countries.TryGetValue(country, out var c)) list.AddRange(c.Buildable.Keys);
            list.Sort();
            return list;
        }

        /// <summary>Units of an archetype the country's lines make a day at today's factories and efficiency.</summary>
        public FP PerDay(ushort country, int archetype)
        {
            FP sum = FP.Zero;
            foreach (var l in Lines(country))
                if (l.Archetype == archetype && l.Cost > FP.Zero) sum += LineOutput(l) / UnitCost(country, l);
            return sum;
        }

        /// <summary>IC a line makes a day with its active factories.</summary>
        public static FP LineOutput(ProductionLine l)
        {
            FP sum = FP.Zero;
            int n = System.Math.Min(l.Active, l.Efficiency.Count);
            for (int i = 0; i < n; i++) sum += l.Efficiency[i];
            return sum * FactoryOutput * l.Rates.Output;
        }

        // ---- loading ------------------------------------------------------------------------------------

        IEnumerator Start()
        {
            while (Hoi4Divisions.Instance == null || !Hoi4Divisions.Instance.IsLoaded
                   || Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || Engine.ArchonEngine.Instance.GameState.Provinces == null || !DataFileResolver.IsInitialized
                   || Hoi4Equipment.Instance == null || !Hoi4Equipment.Instance.IsReady
                   || !Hoi4StateData.Available || !Hoi4Regions.Available // factories come from the states
                   // output and efficiency rules: the modifier system, filled by research (ideas and technologies)
                   || Hoi4.Research.Hoi4Research.Instance == null || !Hoi4.Research.Hoi4Research.Instance.IsReady)
                yield return null;
            gameState = Engine.ArchonEngine.Instance.GameState;
            Hoi4EquipmentCatalog.EnsureLoaded();
            Hoi4TankDesigns.EnsureLoaded();
            outputId = Hoi4.Modifiers.Hoi4Modifiers.Id(Hoi4.Modifiers.Hoi4Modifiers.FactoryOutput);
            lineChangeId = Hoi4.Modifiers.Hoi4Modifiers.Id(Hoi4.Modifiers.Hoi4Modifiers.LineChange);
            maxId = Hoi4.Modifiers.Hoi4Modifiers.Id(Hoi4.Modifiers.Hoi4Modifiers.MaxEfficiency);
            startId = Hoi4.Modifiers.Hoi4Modifiers.Id(Hoi4.Modifiers.Hoi4Modifiers.StartEfficiency);
            gainId = Hoi4.Modifiers.Hoi4Modifiers.Id(Hoi4.Modifiers.Hoi4Modifiers.EfficiencyGain);
            var archetypes = Hoi4Divisions.Archetypes;
            var index = new Dictionary<string, int>();
            for (int i = 0; i < archetypes.Length; i++) index[archetypes[i]] = i;

            string path = DataFileResolver.Resolve(OobFile);
            var data = File.Exists(path) ? Json5Loader.LoadJson5File(path)["countries"] as JObject : null;
            if (data == null)
            {
                ArchonLogger.LogWarning($"Hoi4Production: no {OobFile}; no production", "game_production");
                yield break;
            }

            int lineCount = 0;
            foreach (var p in data.Properties())
            {
                ushort country = gameState.Countries.GetCountryIdFromTag(p.Name);
                if (country == 0) continue;
                var cp = new CountryProduction();
                UpdateRates(country, cp.Rates);
                if (p.Value["equipment"] is JObject eq)
                    foreach (var e in eq.Properties())
                    {
                        FP cost = Num(e.Value["cost"]);
                        string sprite = (string)e.Value["sprite"];
                        if (index.TryGetValue(e.Name, out int named) && e.Value["archetype_name"] != null)
                            archetypeNames[named] = (string)e.Value["archetype_name"];
                        if (index.TryGetValue(e.Name, out int a) && cost > FP.Zero)
                            cp.Buildable[a] = new Buildable
                            {
                                Equipment = (string)e.Value["equipment"], Cost = cost,
                                Name = (string)e.Value["name"] ?? e.Name, General = (string)e.Value["general"] ?? e.Name,
                                Picture = string.IsNullOrEmpty(sprite) ? null : $"gfx/interface/production/equipment/{sprite}.png",
                                Resources = Hoi4EquipmentCatalog.Get((string)e.Value["equipment"])?.Resources,
                            };
                    }
                if (p.Value["production"] is JArray list)
                    foreach (var l in list)
                    {
                        if (!index.TryGetValue((string)l["archetype"] ?? "", out int a) || cp.Lines.Count >= MaxLines) continue;
                        FP cost = Num(l["cost"]);
                        if (cost <= FP.Zero) continue;
                        int factories = System.Math.Max(1, System.Math.Min(MaxFactoriesPerLine, (int)l["factories"]));
                        // histories start some lines at 100%: the game caps them (research raises the cap)
                        FP eff = FP.Clamp(Num(l["efficiency"]), cp.Rates.Start, cp.Rates.Cap);
                        var line = new ProductionLine
                        {
                            Id = cp.NextLineId++, Archetype = a, Equipment = (string)l["equipment"], Cost = cost,
                            Requested = factories, Rates = cp.Rates,
                        };
                        for (int i = 0; i < factories; i++) line.Efficiency.Add(eff);
                        line.StartEfficiency = eff;
                        cp.Lines.Add(line);
                        if (!cp.Buildable.ContainsKey(a))
                            cp.Buildable[a] = new Buildable
                            {
                                Equipment = line.Equipment, Cost = cost, Name = line.Equipment, General = line.Equipment,
                                Resources = Hoi4EquipmentCatalog.Get(line.Equipment)?.Resources,
                            };
                        lineCount++;
                    }
                foreach (var kv in cp.Buildable) Learn(cp, kv.Key, kv.Value.Equipment);
                foreach (var l in cp.Lines) // a 1936 line may build something older than what the country builds now
                    if (!cp.Known.ContainsKey(l.Equipment))
                    {
                        Learn(cp, l.Archetype, l.Equipment);
                        cp.Obsolete.Add(l.Equipment);
                    }
                countries[country] = cp;
            }
            IsReady = true;
            Hoi4.Modifiers.Hoi4Modifiers.Changed += OnModifiersChanged;
            Hoi4.Research.Hoi4Research.Instance.Researched += OnResearched;
            CountFactories();
            AllocateFactories();
            LoadNavalLines();
            Hoi4.SaveLoad.Hoi4Saves.Register("production", 1, SaveSection, LoadSection, missing: () =>
                ArchonLogger.LogWarning("Hoi4Production: the save has no production; the lines, known equipment and naval lines stay as they were", "game_production"));
            Hoi4.SaveLoad.Hoi4Saves.Loaded += OnSavesLoaded;
            int total = 0;
            foreach (int n in factoryCount.Values) total += n;
            ArchonLogger.Log($"Hoi4Production: {lineCount} lines in {countries.Count} countries, {total} military factories", "game_production");
        }

        // ---- factories ----------------------------------------------------------------------------------

        /// <summary>Military factories per country from the states, when ownership or control changed.</summary>
        void CountFactories()
        {
            if (!Construction.Hoi4Buildings.Available) return; // not loaded yet: count later, never cache an empty count
            int users = Construction.Hoi4Buildings.UsersVersion(gameState);
            if (countedUsers == users && countedBuildings == Construction.Hoi4Buildings.Version) return;
            countedUsers = users;
            countedBuildings = Construction.Hoi4Buildings.Version;
            factoryCount.Clear();
            foreach (var kv in Construction.Hoi4Buildings.Users(gameState))
            {
                int mil = Construction.Hoi4Buildings.Level(kv.Key, "arms_factory");
                if (mil <= 0) continue;
                factoryCount.TryGetValue(kv.Value, out int have);
                factoryCount[kv.Value] = have + mil;
            }
        }

        /// <summary>Lines keep the factories they have (Active, up to what they ask for); when the country has fewer,
        /// the bottom lines lose theirs first; the free ones then go top-down to the lines asking for more. So a line
        /// asking for more never takes a factory from a line below. Each line keeps an efficiency slot per requested factory:
        /// a slot that loses its factory (it was active, now the lines above took it or the country lost it) drops to
        /// the base efficiency, a newly requested slot starts there, a request lowered drops slots off the end. Slots
        /// waiting for a factory keep their value, so a line that has not had its factories yet (the 1936 lines before
        /// the first count) keeps its starting efficiency.</summary>
        void AllocateFactories()
        {
            CountFactories();
            foreach (var kv in countries)
            {
                factoryCount.TryGetValue(kv.Key, out int left);
                var lines = kv.Value.Lines;
                var keep = new int[lines.Count];
                for (int i = 0; i < lines.Count; i++) // what each line holds on to
                {
                    keep[i] = System.Math.Min(lines[i].Active, System.Math.Min(lines[i].Requested, MaxFactoriesPerLine));
                    left -= keep[i];
                }
                for (int i = lines.Count - 1; i >= 0 && left < 0; i--) // factories lost: off the bottom first
                {
                    int drop = System.Math.Min(keep[i], -left);
                    keep[i] -= drop;
                    left += drop;
                }
                for (int i = 0; i < lines.Count; i++)
                {
                    var l = lines[i];
                    int was = l.Active;
                    int slots = System.Math.Min(l.Requested, MaxFactoriesPerLine);
                    int more = System.Math.Max(0, System.Math.Min(slots - keep[i], left)); // free ones, top-down
                    l.Active = keep[i] + more;
                    left -= more;
                    if (l.Efficiency.Count > slots) l.Efficiency.RemoveRange(slots, l.Efficiency.Count - slots);
                    // first day: a 1936 line's new or freed slots stay at its starting efficiency. Later a new
                    // slot starts at the country's start efficiency; a freed one keeps its efficiency and loses
                    // EFFICIENCY_LOSS_PER_UNUSED_DAY a day while unused (SimulateDay)
                    bool firstDay = day == 0 && l.StartEfficiency > FP.Zero;
                    FP fresh = firstDay ? l.StartEfficiency : l.Rates.Start;
                    while (l.Efficiency.Count < slots) l.Efficiency.Add(fresh);
                    if (firstDay) for (int s = l.Active; s < was && s < l.Efficiency.Count; s++) l.Efficiency[s] = fresh;
                }
            }
        }

        void UpdateRates(ushort country, ProductionRates r)
        {
            r.Output = FP.Max(FP.Zero, FP.One + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, outputId));
            r.Cap = FP.Max(MinCap, MaxEfficiency + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, maxId));
            r.Start = FP.Clamp(BaseEfficiency + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, startId), FP.Zero, r.Cap);
            r.Gain = FP.Max(FP.Zero, FP.One + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, gainId));
        }

        void OnModifiersChanged(ushort country)
        {
            if (countries.TryGetValue(country, out var c)) UpdateRates(country, c.Rates);
        }

        /// <summary>The country's production rules (output factor, efficiency cap and start).</summary>
        public ProductionRates Rates(ushort country) =>
            countries.TryGetValue(country, out var c) ? c.Rates : ProductionRates.Default;

        // ---- daily --------------------------------------------------------------------------------------

        /// <summary>The IC one unit of the line's equipment takes: its build_cost_ic times the country's equipment
        /// bonus on it (an industrial concern's -2.5% on infantry equipment; Hoi4EquipmentBonuses).</summary>
        public static FP UnitCost(ushort country, ProductionLine l) =>
            l.Cost * Hoi4EquipmentBonuses.Factor(country, Hoi4EquipmentCatalog.Get(l.Equipment), Hoi4EquipmentBonuses.Cost);

        /// <summary>Daily, from Hoi4Simulation before Hoi4Equipment's deliveries: factories to lines, output into
        /// the stockpiles, efficiency growth.</summary>
        public void SimulateDay()
        {
            if (!IsReady) return;
            AllocateFactories();
            var resources = gameState.Resources;
            var equipment = Hoi4Equipment.Instance;
            resources.BeginBatch();
            foreach (var kv in countries)
                foreach (var l in kv.Value.Lines)
                {
                    l.OutputToday = LineOutput(l);
                    l.MadeToday = 0;
                    for (int i = l.Active; i < l.Efficiency.Count; i++) // unused slots fall back to the start
                        if (l.Efficiency[i] > l.Rates.Start) l.Efficiency[i] = FP.Max(l.Rates.Start, l.Efficiency[i] - UnusedLoss);
                    if (l.Active == 0) continue;
                    l.Progress += l.OutputToday;
                    FP cost = UnitCost(kv.Key, l);
                    if (l.Progress >= cost)
                    {
                        int units = (l.Progress / cost).ToInt();
                        l.Progress -= cost * units;
                        l.MadeToday = units;
                        FP made = FP.FromInt(units);
                        if (equipment != null) equipment.AddStock(kv.Key, l.Archetype, l.Equipment, made); // with its version
                        else resources.AddResource(kv.Key, (ushort)(Hoi4Equipment.StockResourceBase + l.Archetype), made);
                        equipment?.CountMade(kv.Key, l.Archetype, made);
                    }
                    var r = l.Rates;
                    for (int i = 0; i < l.Active; i++)
                    {
                        FP e = l.Efficiency[i];
                        if (e >= r.Cap) continue; // above the cap (the cap fell, or a history line): stays
                        l.Efficiency[i] = FP.Min(r.Cap, e + GrowthFactor * r.Gain * r.Cap * r.Cap / FP.Max(e, BaseEfficiency));
                    }
                }
            resources.EndBatch();
            SimulateNavalDay();
            if (++day % ReportEveryDays == 0) Report();
        }

        /// <summary>Weekly note per country with factories: "factories 28 free 11 | infantry_equipment 10/10 50% 26.4ic ...".</summary>
        void Report()
        {
            if (!IsReady) return;
            var names = Hoi4Divisions.Archetypes;
            foreach (var kv in countries)
            {
                int f = Factories(kv.Key);
                string nav = NavalReport(kv.Key);
                if (f == 0 && kv.Value.Lines.Count == 0 && nav.Length == 0) continue;
                var sb = new StringBuilder($"factories {f} free {Free(kv.Key)}");
                foreach (var l in kv.Value.Lines)
                    sb.Append($" | {names[l.Archetype]} {l.Active}/{l.Requested} {FP.Round(l.AverageEfficiency * 100).ToInt()}% {LineOutput(l).ToFloat():0.0}ic");
                Core.Recording.SessionRecorder.Note("production", "week", kv.Key, 0, 0, 0, sb.ToString() + nav);
            }
        }

        // ---- changes (commands only) ---------------------------------------------------------------------

        public bool CanAddLine(ushort country, int archetype) =>
            IsReady && countries.TryGetValue(country, out var c) && c.Buildable.ContainsKey(archetype) && c.Lines.Count < MaxLines;

        /// <summary>A new line at the bottom of the queue, building what the country builds of the archetype now, or
        /// EQUIPMENT when given (an outdated one it knows). Returns its id (0 when not possible).</summary>
        public int AddLine(ushort country, int archetype, int factories, string equipment = null)
        {
            if (equipment != null ? !CanAddLine(country, equipment) : !CanAddLine(country, archetype)) return 0;
            var c = countries[country];
            if (equipment != null) archetype = c.Known[equipment];
            var b = equipment != null ? Describe(country, equipment) : c.Buildable[archetype];
            var line = new ProductionLine
            {
                Id = c.NextLineId++, Archetype = archetype, Equipment = b.Equipment, Cost = b.Cost,
                Requested = System.Math.Max(0, System.Math.Min(MaxFactoriesPerLine, factories)), Rates = c.Rates,
            };
            c.Lines.Add(line);
            AllocateFactories();
            RaiseLinesChanged(country);
            return line.Id;
        }

        public bool SetFactories(ushort country, int lineId, int factories)
        {
            var l = Line(country, lineId);
            if (l == null) return false;
            l.Requested = System.Math.Max(0, System.Math.Min(MaxFactoriesPerLine, factories));
            AllocateFactories();
            RaiseLinesChanged(country);
            return true;
        }

        public bool RemoveLine(ushort country, int lineId)
        {
            if (!countries.TryGetValue(country, out var c)) return false;
            int i = c.Lines.FindIndex(l => l.Id == lineId);
            if (i < 0) return false;
            c.Lines.RemoveAt(i);
            AllocateFactories();
            RaiseLinesChanged(country);
            return true;
        }

        /// <summary>Move a line to a position in the priority queue (0 = top).</summary>
        public bool MoveLine(ushort country, int lineId, int position)
        {
            if (!countries.TryGetValue(country, out var c)) return false;
            int i = c.Lines.FindIndex(l => l.Id == lineId);
            if (i < 0) return false;
            var line = c.Lines[i];
            c.Lines.RemoveAt(i);
            c.Lines.Insert(System.Math.Max(0, System.Math.Min(c.Lines.Count, position)), line);
            AllocateFactories();
            RaiseLinesChanged(country);
            return true;
        }

        static FP Num(JToken t) => t != null && t.Type != JTokenType.Null ? FP.FromDouble((double)t) : FP.Zero;

        // ---- saves (Docs/save-load.md) ----------------------------------------------------------------------
        // Section "production": the day count, then per country its lines, what it builds of each archetype, the
        // equipment it knows and what is marked outdated, then the naval lines. Archetypes and equipment are written
        // by name. Not saved: the factory and dockyard counts (from the buildings), the production rules (from the
        // modifiers), archetype display names (the OOB file): all worked out again on Loaded.

        static string ArchetypeId(int a) =>
            a >= 0 && a < Hoi4Divisions.Archetypes.Length ? Hoi4Divisions.Archetypes[a] : "";

        static int ArchetypeIndex(string id) => System.Array.IndexOf(Hoi4Divisions.Archetypes, id);

        void SaveSection(BinaryWriter w)
        {
            w.Write(day);
            w.Write(countries.Count);
            foreach (var kv in countries) // SortedDictionary: id order
            {
                var c = kv.Value;
                w.Write(kv.Key);
                w.Write(c.NextLineId);
                var buildable = new SortedDictionary<int, Buildable>(c.Buildable);
                w.Write(buildable.Count);
                foreach (var b in buildable)
                {
                    w.WriteStr(ArchetypeId(b.Key));
                    w.WriteNullable(b.Value.Equipment); w.WriteFP(b.Value.Cost);
                    w.WriteNullable(b.Value.Name); w.WriteNullable(b.Value.General); w.WriteNullable(b.Value.Picture);
                }
                w.WriteMap(c.Known, Hoi4SaveIO.Str, (bw, a) => bw.WriteStr(ArchetypeId(a)));
                w.WriteSet(c.Obsolete);
                w.Write(c.Lines.Count);
                foreach (var l in c.Lines) // priority order
                {
                    w.Write(l.Id); w.WriteStr(ArchetypeId(l.Archetype)); w.WriteStr(l.Equipment);
                    w.WriteFP(l.Cost); w.Write(l.Requested); w.Write(l.Active);
                    w.Write(l.Efficiency.Count);
                    foreach (FP e in l.Efficiency) w.WriteFP(e);
                    w.WriteFP(l.Progress); w.WriteFP(l.StartEfficiency); w.WriteFP(l.OutputToday); w.Write(l.MadeToday);
                }
            }
            w.Write(naval.Count);
            foreach (var kv in naval)
            {
                w.Write(kv.Key);
                w.Write(kv.Value.Count);
                foreach (var l in kv.Value)
                {
                    w.Write(l.Id); w.WriteStr(l.Design); w.Write(l.Requested); w.Write(l.Active); w.WriteFP(l.Progress);
                    w.Write(l.Amount); w.WriteNullable(l.NextName); w.WriteFP(l.OutputToday); w.Write(l.WaitingForMen);
                }
            }
            w.WriteMap(nextNavalId, Hoi4SaveIO.U16, Hoi4SaveIO.I32);
        }

        void LoadSection(BinaryReader r, int version)
        {
            countries.Clear();
            naval.Clear();
            int skipped = 0;
            day = r.ReadInt32();
            int n = r.ReadInt32();
            for (int k = 0; k < n; k++)
            {
                ushort country = r.ReadUInt16();
                var c = new CountryProduction { NextLineId = r.ReadInt32() };
                int nb = r.ReadInt32();
                for (int i = 0; i < nb; i++)
                {
                    int a = ArchetypeIndex(r.ReadString());
                    var b = new Buildable
                    {
                        Equipment = r.ReadNullable(), Cost = r.ReadFP(), Name = r.ReadNullable(), General = r.ReadNullable(),
                        Picture = r.ReadNullable(),
                    };
                    var e = Hoi4EquipmentCatalog.Get(b.Equipment);
                    if (a < 0 || e == null) { skipped++; continue; }
                    b.Resources = e.Resources;
                    c.Buildable[a] = b;
                }
                var known = new Dictionary<string, string>();
                r.ReadMap(known, Hoi4SaveIO.ReadStr, Hoi4SaveIO.ReadStr);
                foreach (var kv in known)
                {
                    int a = ArchetypeIndex(kv.Value);
                    if (a < 0 || Hoi4EquipmentCatalog.Get(kv.Key) == null) { skipped++; continue; }
                    c.Known[kv.Key] = a;
                }
                var obsolete = new HashSet<string>();
                r.ReadSet(obsolete);
                foreach (string eq in obsolete) if (Hoi4EquipmentCatalog.Get(eq) != null) c.Obsolete.Add(eq); else skipped++;
                int nl = r.ReadInt32();
                for (int i = 0; i < nl; i++)
                {
                    var l = new ProductionLine { Id = r.ReadInt32(), Rates = c.Rates };
                    l.Archetype = ArchetypeIndex(r.ReadString());
                    l.Equipment = r.ReadString();
                    l.Cost = r.ReadFP(); l.Requested = r.ReadInt32(); l.Active = r.ReadInt32();
                    int ne = r.ReadInt32();
                    for (int j = 0; j < ne; j++) l.Efficiency.Add(r.ReadFP());
                    l.Progress = r.ReadFP(); l.StartEfficiency = r.ReadFP(); l.OutputToday = r.ReadFP(); l.MadeToday = r.ReadInt32();
                    if (l.Archetype < 0 || Hoi4EquipmentCatalog.Get(l.Equipment) == null)
                    {
                        ArchonLogger.LogWarning($"Hoi4Production: the save's line {l.Id} of country {country} builds {l.Equipment}, no longer equipment; dropped", "game_production");
                        continue;
                    }
                    c.Lines.Add(l);
                }
                countries[country] = c;
            }
            int nn = r.ReadInt32();
            for (int k = 0; k < nn; k++)
            {
                ushort country = r.ReadUInt16();
                int m = r.ReadInt32();
                var lines = new List<NavalLine>(m);
                for (int i = 0; i < m; i++)
                    lines.Add(new NavalLine
                    {
                        Id = r.ReadInt32(), Design = r.ReadString(), Requested = r.ReadInt32(), Active = r.ReadInt32(),
                        Progress = r.ReadFP(), Amount = r.ReadInt32(), NextName = r.ReadNullable(), OutputToday = r.ReadFP(),
                        WaitingForMen = r.ReadBoolean(),
                    });
                naval[country] = lines;
            }
            r.ReadMap(nextNavalId, Hoi4SaveIO.ReadU16, Hoi4SaveIO.ReadI32);
            if (skipped > 0)
                ArchonLogger.LogWarning($"Hoi4Production: {skipped} of the save's buildable or known equipment no longer in the data; skipped", "game_production");
        }

        /// <summary>After a load: the production rules from the loaded modifiers, factories and dockyards counted
        /// again, naval lines of a design no longer there dropped (the navy's section has the designs made in play),
        /// screens told.</summary>
        void OnSavesLoaded()
        {
            foreach (var kv in countries) UpdateRates(kv.Key, kv.Value.Rates);
            countedUsers = int.MinValue; countedBuildings = -1;
            dockCountedUsers = int.MinValue; dockCountedBuildings = -1;
            foreach (var kv in naval)
                for (int i = kv.Value.Count - 1; i >= 0; i--)
                {
                    var l = kv.Value[i];
                    if (l.Design == Hoi4.Navy.Hoi4Navy.ConvoyDesign || Hoi4.Navy.Hoi4ShipDesigns.Get(l.Design) != null) continue;
                    ArchonLogger.LogWarning($"Hoi4Production: the save's naval line {l.Id} of country {kv.Key} builds {l.Design}, no longer a ship design; dropped", "game_production");
                    kv.Value.RemoveAt(i);
                }
            var ids = new SortedSet<ushort>(countries.Keys);
            ids.UnionWith(naval.Keys);
            foreach (ushort c in ids) RaiseLinesChanged(c);
        }
    }
}
