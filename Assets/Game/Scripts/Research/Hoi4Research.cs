using System.Collections;
using System.Collections.Generic;
using System.IO;
using Core;
using Hoi4.SaveLoad;
using Core.Data;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Research
{
    /// <summary>One technology of the tech tree (common/hoi4_technologies.json5).</summary>
    public sealed class TechDef
    {
        public int Index;
        public string Id;            // infantry_weapons1
        public string Name;          // Infantry Equipment I
        public FP Cost;              // research_cost (x BaseTechCost = research points)
        public int Year;             // start_year: ahead of 1 January of it costs time
        public string Folder;
        public float X, Y;           // grid position in the folder
        /// <summary>Every folder it shows in, with its grid position there (motorised_infantry: infantry and support).</summary>
        public readonly List<(string folder, float x, float y)> Places = new List<(string, float, float)>();
        public readonly List<int> Children = new List<int>();    // leads_to
        public string EquipmentName;                              // the tree card's short name ("Basic Eq.")
        public Dictionary<string, string> EquipmentNames;         // per country tag ("ALZ 13"), null when none
        public readonly List<int> Parents = new List<int>();     // techs that lead here: any one is enough
        public readonly List<FP> ParentCoeff = new List<FP>();    // the path's research_cost_coeff, per parent
        public readonly List<int> Requires = new List<int>();    // dependencies: every one needed
        public readonly List<int> Excludes = new List<int>();    // xor
        public readonly List<string> Categories = new List<string>();   // infantry_weapons, industry...: what research bonuses name
        public readonly List<string> Equipment = new List<string>();
        public readonly List<string> SubUnits = new List<string>();
        public readonly Dictionary<string, int> Buildings = new Dictionary<string, int>();
        public readonly Dictionary<string, FP> Modifiers = new Dictionary<string, FP>();
        public JObject Ai;           // ai_will_do: base and modifiers with their triggers (Hoi4ResearchAI)
        // per sub-unit or unit category its stat bonuses ({"artillery_brigade": {"soft_attack": 0.1}}, terrain
        // under "terrain"), null when none (Hoi4.Units.Hoi4UnitBonuses)
        public JObject Bonuses;
    }

    /// <summary>One research slot. Technology is -1 while the slot is empty. Its tech's progress is SyncProgress at the
    /// end of SyncDay plus each later day's rate; FinishDay is the day that reaches the cost (Hoi4Research books it).</summary>
    public sealed class ResearchSlot
    {
        public int Technology = -1;
        public int EmptySince;       // day it emptied (saved days: min(30, days since))
        public int SyncDay;          // day SyncProgress was taken, after that day's research
        public FP SyncProgress;
        public int FinishDay;
        public bool Empty => Technology < 0;
    }

    /// <summary>
    /// GAME: HOI4 research (NDefines.NCountry / NTechnology; prototype Tools/prototypes/research/research_cost.py, checked
    /// against a real 1936 German game's daily save blocks).
    /// - Technologies: the tech tree folders' technologies (common/hoi4_technologies.json5, every DLC assumed owned), each
    ///   country's 1936 ones from its history.
    /// - Slots: set_research_slots in the 1936 history, else BASE_RESEARCH_SLOTS (2). Research speed: research_speed_factor
    ///   of the country's ideas and technologies, from the modifier system (Hoi4Modifiers; Germany +1% at the start);
    ///   a change rebooks its slots.
    /// - A tech needs research_cost x BASE_TECH_COST (110) points, x the research_cost_coeff of the path from a parent
    ///   it has (the cheapest). It can be researched once any one of the techs leading to it is known (a tech nothing
    ///   leads to: always), every dependency is known, nothing it excludes (xor) is known or in a slot, and no other
    ///   slot has it.
    /// - A slot gains each day max(MIN_RESEARCH_SPEED 0.1, 1 + research speed) / (1 + 2 x years ahead), years ahead
    ///   counted from today to 1 January of the tech's start_year (BASE_YEAR_AHEAD_PENALTY_FACTOR 2), so research ahead
    ///   of time speeds up as the year nears. The real game matches this within a day's reading.
    /// - Progress stays with the tech when it leaves its slot (HOI4 keeps research_points), and the tech goes on from it.
    /// - An empty slot saves a day of research each day, up to BASE_RESEARCH_POINTS_SAVED (30). Picking a tech spends
    ///   them at once at the slot's rate (HOI4: 3 saved days + the first day = 4 x the day's points).
    /// - Cost: nothing runs per slot per day. A day's rate depends only on the country's speed and the date, so when a
    ///   tech goes into a slot (or the speed changes) its finish day is found by summing the rates ahead, and booked;
    ///   a day only finishes the slots booked for it. Progress is summed on demand (the UI's one country), saved days
    ///   are the days since the slot emptied. Same sums, same order: the same results as adding the rate every day.
    ///   A speed change counts from the next day.
    /// - Research bonuses (add_tech_bonus, from focuses): a bonus names categories and/or technologies and has uses.
    ///   When a tech goes into a slot it takes the best bonus that fits it (and the best ahead_reduction, which may
    ///   be another bonus's), using one use of each, and keeps them until it is researched, also while out of a
    ///   slot. With them a day gives max(0.1, 1 + research speed + bonus) / (1 + 2 x max(0, years ahead -
    ///   ahead_reduction)). A bonus gained while a fitting tech is already in a slot waits for the next one.
    ///   (HOI4's rule for a tech already in research, and the exact formula, are not checked against a real game.)
    /// - Not modelled yet: what a technology unlocks (equipment, sub-units, buildings) and its other modifiers, limited
    ///   bonuses, design teams, research AI, doctrines, experimental facilities.
    /// - Research sharing groups (Hoi4TechSharing): a tech in a slot gets its groups' bonus for every other member
    ///   knowing it, added like a research bonus; worked out when it goes into the slot and again when it can change.
    /// Changes come only through the commands (Hoi4ResearchCommands).
    /// </summary>
    public sealed class Hoi4Research : MonoBehaviour
    {
        const string EconomyFile = "common/hoi4_country_economy.json5";
        const string TechFile = "common/hoi4_technologies.json5";
        public const int BaseSlots = 2;                                     // NCountry BASE_RESEARCH_SLOTS
        public static readonly FP SavedMaxDays = FP.FromInt(30);            // NTechnology BASE_RESEARCH_POINTS_SAVED
        public static readonly FP BaseTechCost = FP.FromInt(110);           // NTechnology BASE_TECH_COST
        public static readonly FP YearAheadFactor = FP.FromInt(2);          // NTechnology BASE_YEAR_AHEAD_PENALTY_FACTOR
        public static readonly FP MinSpeed = FP.FromFraction(1, 10);        // NTechnology MIN_RESEARCH_SPEED

        public static Hoi4Research Instance { get; private set; }
        public bool IsReady { get; private set; }

        /// <summary>Raised after a slot changed or a tech finished, with the country (UI refresh).</summary>
        public event System.Action<ushort> Changed;
        /// <summary>Raised when a country finishes a technology (country, tech index).</summary>
        public event System.Action<ushort, int> Researched;
        /// <summary>Raised on the main thread when a country's research slot finishes a technology (country, tech index):
        /// research done, not a tech granted outside a slot. The player's "Research Finished!" popup.</summary>
        public event System.Action<ushort, int> Finished;

        sealed class CountryResearch
        {
            public readonly List<ResearchSlot> Slots = new List<ResearchSlot>();
            public int StartSlots;       // slots at the start of the game (original_research_slots)
            public FP Speed;
            // + speed per technology category from the country's ideas (an industrial concern's research_bonus)
            public readonly Dictionary<string, FP> CategoryBonus = new Dictionary<string, FP>();
            public bool[] Known;
            public readonly Dictionary<int, FP> Progress = new Dictionary<int, FP>(); // started, not finished
            public readonly List<ResearchBonus> Bonuses = new List<ResearchBonus>();  // unused ones, oldest first
            public readonly Dictionary<int, (FP bonus, FP ahead)> Applied = new Dictionary<int, (FP, FP)>(); // tech -> what it took
            public readonly Dictionary<int, FP> Shared = new Dictionary<int, FP>();   // tech in a slot -> its sharing bonus
        }

        /// <summary>A research bonus a country holds (add_tech_bonus).</summary>
        public sealed class ResearchBonus
        {
            public string Name;
            public FP Bonus;             // + research speed on the tech (1 = +100%)
            public FP AheadReduction;    // years taken off the ahead-of-time penalty
            public int Uses;
            public readonly HashSet<string> Categories = new HashSet<string>();
            public readonly HashSet<int> Technologies = new HashSet<int>();

            public bool Fits(TechDef t)
            {
                if (Technologies.Contains(t.Index)) return true;
                foreach (string c in t.Categories) if (Categories.Contains(c)) return true;
                return false;
            }
        }

        GameState gameState;
        readonly List<TechDef> techs = new List<TechDef>();
        readonly Dictionary<string, int> techIndex = new Dictionary<string, int>();
        readonly SortedDictionary<ushort, CountryResearch> countries = new SortedDictionary<ushort, CountryResearch>();
        readonly List<JObject> strategies = new List<JObject>();
        // day number (year x 365 + day of the year) -> slots finishing then, as country << 8 | slot
        readonly Dictionary<int, List<int>> finishing = new Dictionary<int, List<int>>();
        readonly Dictionary<string, List<(int tech, int level)>> buildingGates = new Dictionary<string, List<(int, int)>>(); // building -> techs enabling it, up to a level
        int today;                         // the last simulated day (the start date before the first)
        const int MaxResearchDays = 36500; // a booking past this never finishes (speed floor 0.1: 5500 days at most)

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4Research");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Research>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            Hoi4.Modifiers.Hoi4Modifiers.Changed -= OnModifiersChanged;
            Hoi4.SaveLoad.Hoi4Saves.Loaded -= AfterLoad;
        }

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || !DataFileResolver.IsInitialized
                   // the countries must exist before their tags resolve
                   || Hoi4.Units.Hoi4Divisions.Instance == null || !Hoi4.Units.Hoi4Divisions.Instance.IsLoaded)
                yield return null;
            gameState = Engine.ArchonEngine.Instance.GameState;
            today = DayNumber();

            var start = LoadTechnologies();
            // the modifier system: ideas now, each country's known technologies below (their keys get ids too)
            var keys = new HashSet<string>();
            foreach (var t in techs) foreach (var k in t.Modifiers.Keys) keys.Add(k);
            Hoi4.Modifiers.Hoi4Modifiers.Initialize(gameState, keys);
            Hoi4.Modifiers.Hoi4Modifiers.Changed += OnModifiersChanged;
            string path = DataFileResolver.Resolve(EconomyFile);
            if (File.Exists(path))
                foreach (var p in Json5Loader.LoadJson5File(path).Properties())
                {
                    ushort country = gameState.Countries.GetCountryIdFromTag(p.Name);
                    if (country == 0 || !(p.Value is JObject o)) continue;
                    int slots = o["research_slots"] != null ? (int)o["research_slots"] : BaseSlots;
                    var c = Create(country, slots);
                    if (start.TryGetValue(p.Name, out var known))
                        foreach (int t in known)
                        {
                            c.Known[t] = true;
                            Hoi4.Modifiers.Hoi4Modifiers.AddTechnology(country, t, techs[t].Modifiers, quiet: true);
                        }
                    c.Speed = Hoi4.Modifiers.Hoi4Modifiers.Sum(country, Hoi4.Modifiers.Hoi4Modifiers.ResearchSpeed);
                    RefreshCategoryBonus(country, c);   // an industrial concern its history gives
                }
            else
                ArchonLogger.LogWarning($"Hoi4Research: no {EconomyFile} (run Tools/hoi4_convert.py); no country researches", "game_research");
            // the characters: leaders' traits are modifiers too
            Hoi4.Characters.Hoi4Characters.Initialize(gameState);
            Hoi4.Doctrines.Hoi4Doctrines.Initialize(gameState); // the doctrines each country starts with
            Hoi4TechSharing.Initialize(gameState);              // the research sharing groups countries start in
            // with ideas and technologies in: stability (from their stability_factor) and landmarks
            Hoi4.Modifiers.Hoi4Stability.Initialize(gameState);
            Hoi4.SaveLoad.Hoi4Saves.Register("research", 1, Save, Load,
                missing: () => ArchonLogger.LogWarning("Hoi4Research: the save has no research; the research before it is kept", "game_research"));
            Hoi4.SaveLoad.Hoi4Saves.Loaded += AfterLoad;
            IsReady = true;
            ArchonLogger.Log($"Hoi4Research: {techs.Count} technologies, {countries.Count} countries", "game_research");
        }

        /// <summary>Technologies from TechFile; returns each country's 1936 techs by tag.</summary>
        Dictionary<string, List<int>> LoadTechnologies()
        {
            var start = new Dictionary<string, List<int>>();
            string path = DataFileResolver.Resolve(TechFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Research: no {TechFile} (run Tools/hoi4_convert.py); nothing to research", "game_research");
                return start;
            }
            var root = Json5Loader.LoadJson5File(path);
            if (!(root["technologies"] is JObject all)) return start;
            foreach (var p in all.Properties())
            {
                techIndex[p.Name] = techs.Count;
                techs.Add(new TechDef { Index = techs.Count, Id = p.Name });
            }
            foreach (var p in all.Properties())
            {
                var t = techs[techIndex[p.Name]];
                var o = (JObject)p.Value;
                t.Name = (string)o["name"] ?? p.Name;
                t.Cost = Num(o["cost"]);
                t.Year = o["year"] != null ? (int)o["year"] : 0;
                t.Folder = (string)o["folder"];
                t.X = o["x"] != null ? (float)o["x"] : 0f;
                t.Y = o["y"] != null ? (float)o["y"] : 0f;
                if (o["leads_to"] is JArray leads)
                    foreach (var l in leads)
                        if (l is JArray pair && techIndex.TryGetValue((string)pair[0], out int child))
                        {
                            techs[child].Parents.Add(t.Index);
                            t.Children.Add(child);
                            techs[child].ParentCoeff.Add(Num(pair[1]));
                        }
                Names(o["requires"], t.Requires);
                Names(o["xor"], t.Excludes);
                if (o["categories"] is JArray cats) foreach (var c in cats) t.Categories.Add((string)c);
                if (o["equipment"] is JArray eq) foreach (var e in eq) t.Equipment.Add((string)e);
                if (o["subunits"] is JArray su) foreach (var s in su) t.SubUnits.Add((string)s);
                if (o["buildings"] is JObject b) foreach (var x in b.Properties()) t.Buildings[x.Name] = (int)x.Value;
                if (o["modifiers"] is JObject m) foreach (var x in m.Properties()) t.Modifiers[x.Name] = Num(x.Value);
                foreach (var gate in t.Buildings)
                {
                    if (!buildingGates.TryGetValue(gate.Key, out var gates)) buildingGates[gate.Key] = gates = new List<(int, int)>();
                    gates.Add((t.Index, gate.Value));
                }
                t.Ai = o["ai"] as JObject;
                t.Bonuses = o["bonuses"] is JObject bo && bo.Count > 0 ? bo : null;
                if (o["places"] is JArray places)
                    foreach (var pl in places)
                        if (pl is JArray a && a.Count >= 3) t.Places.Add(((string)a[0], (float)a[1], (float)a[2]));
                if (t.Places.Count == 0 && t.Folder != null) t.Places.Add((t.Folder, t.X, t.Y));
                t.EquipmentName = (string)o["equipment_name"];
                if (o["equipment_names"] is JObject en)
                {
                    t.EquipmentNames = new Dictionary<string, string>();
                    foreach (var x in en.Properties()) t.EquipmentNames[x.Name] = (string)x.Value;
                }
            }
            if (root["ai_strategies"] is JArray strats)
                foreach (var x in strats) if (x is JObject so) strategies.Add(so);
            // xor is listed on one side only: both exclude each other
            foreach (var t in techs)
                foreach (int x in t.Excludes.ToArray())
                    if (!techs[x].Excludes.Contains(t.Index)) techs[x].Excludes.Add(t.Index);
            if (root["countries"] is JObject cs)
                foreach (var c in cs.Properties())
                {
                    var list = new List<int>();
                    Names(c.Value, list);
                    start[c.Name] = list;
                }
            return start;
        }

        void Names(JToken token, List<int> into)
        {
            if (token is JArray a)
                foreach (var n in a)
                    if (techIndex.TryGetValue((string)n, out int i)) into.Add(i);
        }

        static FP Num(JToken t) => t != null && t.Type != JTokenType.Null ? FP.FromDouble((double)t) : FP.Zero;

        CountryResearch Create(ushort country, int slots)
        {
            var c = new CountryResearch { Known = new bool[techs.Count] };
            for (int i = 0; i < Mathf.Max(0, slots); i++) c.Slots.Add(new ResearchSlot { EmptySince = today });
            c.StartSlots = c.Slots.Count;
            countries[country] = c;
            return c;
        }

        // countries missing from the economy file have no research state; queries read them as empty (a query must
        // never add simulation state: the UI asks on one client only)
        static readonly CountryResearch None = new CountryResearch { Known = System.Array.Empty<bool>() };

        CountryResearch Of(ushort country) => countries.TryGetValue(country, out var c) ? c : None;

        // ---- queries ------------------------------------------------------------------------------------

        public IReadOnlyList<TechDef> Technologies => techs;

        /// <summary>AI strategies weighting technologies (common/ai_strategy, research_weight_factor / research_tech).</summary>
        public IReadOnlyList<JObject> AiStrategies => strategies;

        /// <summary>Countries with research (the economy file's).</summary>
        // a dynamic country that owns nothing yet (Spain's reserved civil war sides) waits: no research, focus or
        // production of its own until it has land, as in HOI4
        public IEnumerable<ushort> Countries => System.Linq.Enumerable.Where(countries.Keys, Active);

        static bool Active(ushort c) => !Hoi4.Diplomacy.Hoi4CivilWars.IsDynamic(c) || Hoi4.Diplomacy.Hoi4Diplomacy.Exists(c);

        public TechDef Tech(int index) => index >= 0 && index < techs.Count ? techs[index] : null;

        public TechDef Tech(string id) => id != null && techIndex.TryGetValue(id, out int i) ? techs[i] : null;
        /// <summary>A technology's index by id, -1 when unknown.</summary>
        public int TechIndex(string id) => id != null && techIndex.TryGetValue(id, out int i) ? i : -1;

        public IReadOnlyList<ResearchSlot> Slots(ushort country) => Of(country).Slots;

        /// <summary>Research speed bonus (0.01 = +1%).</summary>
        public FP Speed(ushort country) => Of(country).Speed;

        public bool Known(ushort country, int tech)
        {
            var k = Of(country).Known;
            return tech >= 0 && tech < k.Length && k[tech];
        }

        /// <summary>Research slots the country started the game with.</summary>
        public int StartSlots(ushort country) => Of(country).StartSlots;

        /// <summary>More research slots (a focus reward), empty from today. Part of the simulation: call it from a
        /// command or the daily tick only.</summary>
        public void AddSlots(ushort country, int n)
        {
            if (n <= 0 || !countries.TryGetValue(country, out var c)) return;
            for (int i = 0; i < n && c.Slots.Count < 255; i++) c.Slots.Add(new ResearchSlot { EmptySince = today }); // 255: a booking keys the slot in a byte
            Changed?.Invoke(country);
        }

        public int EmptySlots(ushort country)
        {
            int n = 0;
            foreach (var s in Of(country).Slots) if (s.Empty) n++;
            return n;
        }

        /// <summary>Research points a tech needs: research_cost x 110 x the cheapest path from a parent the country has.</summary>
        public FP Cost(ushort country, int tech)
        {
            var t = Tech(tech);
            if (t == null) return FP.Zero;
            FP coeff = FP.One;
            bool any = false;
            for (int i = 0; i < t.Parents.Count; i++)
                if (Known(country, t.Parents[i]) && (!any || t.ParentCoeff[i] < coeff)) { coeff = t.ParentCoeff[i]; any = true; }
            return t.Cost * BaseTechCost * coeff;
        }

        /// <summary>Research points the tech has so far (kept when it leaves its slot; its cost once known).</summary>
        public FP Progress(ushort country, int tech)
        {
            if (Known(country, tech)) return Cost(country, tech);
            var c = Of(country);
            int slot = SlotOf(country, tech);
            if (slot >= 0) return ProgressNow(c, c.Slots[slot]);
            return c.Progress.TryGetValue(tech, out var p) ? p : FP.Zero;
        }

        /// <summary>Research days a slot has saved while empty (0 while it researches).</summary>
        public FP Saved(ushort country, int slot)
        {
            var slots = Of(country).Slots;
            if (slot < 0 || slot >= slots.Count || !slots[slot].Empty) return FP.Zero;
            return FP.Min(SavedMaxDays, FP.FromInt(System.Math.Max(0, today - slots[slot].EmptySince)));
        }

        /// <summary>Slot index researching the tech, or -1.</summary>
        public int SlotOf(ushort country, int tech)
        {
            var slots = Of(country).Slots;
            for (int i = 0; i < slots.Count; i++) if (slots[i].Technology == tech) return i;
            return -1;
        }

        /// <summary>Whether the country may start the tech: not known, not in a slot, any parent known (or none), every
        /// dependency known, nothing it excludes known or being researched (it would be dropped when that finishes).</summary>
        public bool CanResearch(ushort country, int tech)
        {
            var t = Tech(tech);
            if (t == null || !countries.ContainsKey(country) || Known(country, tech) || SlotOf(country, tech) >= 0) return false;
            if (t.Parents.Count > 0)
            {
                bool any = false;
                foreach (int p in t.Parents) if (Known(country, p)) { any = true; break; }
                if (!any) return false;
            }
            foreach (int r in t.Requires) if (!Known(country, r)) return false;
            foreach (int x in t.Excludes) if (Known(country, x) || SlotOf(country, x) >= 0) return false;
            return true;
        }

        /// <summary>Today's day number: year x 365 + day of the year (the calendar has no leap years, like HOI4).</summary>
        int DayNumber()
        {
            var now = gameState.Time.GetCurrentGameTime();
            return now.Year * CalendarConstants.DAYS_PER_YEAR + CalendarConstants.DAYS_BEFORE_MONTH[now.Month] + now.Day - 1;
        }

        /// <summary>Years before 1 January of the tech's start_year on a day (0 once there).</summary>
        static FP YearsAhead(TechDef t, int day)
        {
            int days = t.Year > 0 ? t.Year * CalendarConstants.DAYS_PER_YEAR - day : 0;
            return days > 0 ? FP.FromFraction(days, CalendarConstants.DAYS_PER_YEAR) : FP.Zero;
        }

        /// <summary>Years before 1 January of the tech's start_year, from today (0 once there).</summary>
        public FP YearsAhead(int tech) => Tech(tech) is TechDef t ? YearsAhead(t, today) : FP.Zero;

        /// <summary>Research points a day on a tech: the country's speed and the bonus the tech took (Applied).</summary>
        static FP Rate(CountryResearch c, TechDef t, int day)
        {
            c.Applied.TryGetValue(t.Index, out var b);
            FP ahead = FP.Max(FP.Zero, YearsAhead(t, day) - b.ahead);
            c.Shared.TryGetValue(t.Index, out FP shared);
            FP ideas = FP.Zero;
            if (c.CategoryBonus.Count > 0)
                foreach (string cat in t.Categories) if (c.CategoryBonus.TryGetValue(cat, out FP v)) ideas += v;
            return FP.Max(MinSpeed, FP.One + c.Speed + b.bonus + shared + ideas) / (FP.One + YearAheadFactor * ahead);
        }

        /// <summary>Research points a slot of the country gains a day on the tech today.</summary>
        public FP DailyRate(ushort country, int tech) => Tech(tech) is TechDef t ? Rate(Of(country), t, today) : FP.Zero;

        // ---- research bonuses ---------------------------------------------------------------------------

        /// <summary>The country's unused research bonuses, oldest first.</summary>
        public IReadOnlyList<ResearchBonus> Bonuses(ushort country) => Of(country).Bonuses;

        /// <summary>The bonus and ahead reduction a tech has taken (zeros when none).</summary>
        public (FP bonus, FP ahead) AppliedBonus(ushort country, int tech) =>
            Of(country).Applied.TryGetValue(tech, out var b) ? b : (FP.Zero, FP.Zero);

        /// <summary>Give the country a research bonus (a focus reward). Part of the simulation: from a command or
        /// the daily tick only. Technologies are ids; unknown ones are skipped.</summary>
        public void AddBonus(ushort country, string name, FP bonus, FP aheadReduction, int uses,
                             IEnumerable<string> categories, IEnumerable<string> technologies)
        {
            if (!countries.TryGetValue(country, out var c) || uses <= 0 || (bonus <= FP.Zero && aheadReduction <= FP.Zero)) return;
            var b = new ResearchBonus { Name = name ?? "", Bonus = bonus, AheadReduction = aheadReduction, Uses = uses };
            if (categories != null) foreach (string cat in categories) if (!string.IsNullOrEmpty(cat)) b.Categories.Add(cat);
            if (technologies != null) foreach (string id in technologies) if (id != null && techIndex.TryGetValue(id, out int i)) b.Technologies.Add(i);
            if (b.Categories.Count == 0 && b.Technologies.Count == 0) return;
            c.Bonuses.Add(b);
            Core.Recording.SessionRecorder.Note("research", "bonus", country, 0, 0, 0,
                $"{b.Name}: +{bonus.ToDouble():0.##} speed, {aheadReduction.ToDouble():0.##} years ahead, {uses} use(s)");
            Changed?.Invoke(country);
        }

        /// <summary>A tech entering a slot takes the best fitting bonus and the best fitting ahead reduction (the
        /// oldest on a tie), one use of each. A tech that has taken its bonus before keeps that one.</summary>
        void TakeBonus(ushort country, CountryResearch c, TechDef t)
        {
            if (c.Bonuses.Count == 0 || c.Applied.ContainsKey(t.Index)) return;
            ResearchBonus speed = null, ahead = null;
            foreach (var b in c.Bonuses)
            {
                if (!b.Fits(t)) continue;
                if (b.Bonus > FP.Zero && (speed == null || b.Bonus > speed.Bonus)) speed = b;
                if (b.AheadReduction > FP.Zero && (ahead == null || b.AheadReduction > ahead.AheadReduction)) ahead = b;
            }
            if (speed == null && ahead == null) return;
            c.Applied[t.Index] = (speed != null ? speed.Bonus : FP.Zero, ahead != null ? ahead.AheadReduction : FP.Zero);
            if (speed != null && --speed.Uses <= 0) c.Bonuses.Remove(speed);
            if (ahead != null && ahead != speed && --ahead.Uses <= 0) c.Bonuses.Remove(ahead);
            string names = speed != null && ahead != null && ahead != speed ? speed.Name + " + " + ahead.Name : (speed ?? ahead).Name;
            Core.Recording.SessionRecorder.Note("research", "bonus_used", country, 0, 0, 0, t.Id + ": " + names);
        }

        /// <summary>Days until the tech finishes: its booked day while in a slot, else at today's rate (an upper
        /// bound: the rate rises as the start year nears).</summary>
        public int DaysLeft(ushort country, int tech)
        {
            var c = Of(country);
            int slot = SlotOf(country, tech);
            if (slot >= 0) return System.Math.Max(0, c.Slots[slot].FinishDay - today);
            FP rate = DailyRate(country, tech);
            if (rate <= FP.Zero) return int.MaxValue;
            FP left = Cost(country, tech) - Progress(country, tech);
            return left <= FP.Zero ? 0 : FP.Ceiling(left / rate).ToInt();
        }

        /// <summary>A slot's progress after today's research: its sync point plus each day's rate since.</summary>
        FP ProgressNow(CountryResearch c, ResearchSlot s)
        {
            FP p = s.SyncProgress;
            var t = techs[s.Technology];
            for (int d = s.SyncDay + 1; d <= today; d++) p += Rate(c, t, d);
            return p;
        }

        // ---- commands -----------------------------------------------------------------------------------

        public bool CanSet(ushort country, int slot, int tech)
        {
            var c = Of(country);
            if (slot < 0 || slot >= c.Slots.Count) return false;
            return tech < 0 ? !c.Slots[slot].Empty : CanResearch(country, tech);
        }

        /// <summary>Put a tech in a slot (tech -1 empties it). The tech in it before keeps its progress; a pick in an
        /// empty slot gets the saved days at once, at the slot's rate.</summary>
        public void SetSlot(ushort country, int slot, int tech)
        {
            if (!CanSet(country, slot, tech)) return;
            var c = countries[country];
            var s = c.Slots[slot];
            FP saved = Saved(country, slot);
            if (!s.Empty) c.Progress[s.Technology] = ProgressNow(c, s); // the tech leaving keeps its progress
            s.Technology = tech;
            if (tech < 0)
            {
                s.EmptySince = today;
                Changed?.Invoke(country);
                return;
            }
            c.Progress.TryGetValue(tech, out var p);
            c.Progress.Remove(tech);
            TakeBonus(country, c, techs[tech]); // before the first day's rate
            SetShared(country, c, tech);         // and the sharing groups' bonus
            s.SyncDay = today;
            s.SyncProgress = p + saved * Rate(c, techs[tech], today); // the saved days, at once
            Core.Recording.SessionRecorder.Note("research", "start", country, 0, 0, 0, $"{techs[tech].Id} in slot {slot + 1}");
            if (s.SyncProgress >= Cost(country, tech)) Finish(country, c, slot); // the saved days may finish it
            else Book(country, c, slot);
            Changed?.Invoke(country);
        }

        // ---- daily --------------------------------------------------------------------------------------

        /// <summary>The finish day of a slot's tech: its progress plus each coming day's rate, until the cost.</summary>
        void Book(ushort country, CountryResearch c, int slot)
        {
            var s = c.Slots[slot];
            var t = techs[s.Technology];
            FP cost = Cost(country, s.Technology), p = s.SyncProgress;
            int d = s.SyncDay;
            while (p < cost && d - s.SyncDay < MaxResearchDays) p += Rate(c, t, ++d);
            s.FinishDay = d;
            if (!finishing.TryGetValue(d, out var list)) finishing[d] = list = new List<int>();
            list.Add(country << 8 | slot);
        }

        /// <summary>A country's modifiers changed: research_speed_factor may have.</summary>
        void OnModifiersChanged(ushort country)
        {
            if (!countries.TryGetValue(country, out var c)) return;
            FP speed = Hoi4.Modifiers.Hoi4Modifiers.Sum(country, Hoi4.Modifiers.Hoi4Modifiers.ResearchSpeed);
            bool bonusChanged = RefreshCategoryBonus(country, c);
            if (speed != c.Speed || bonusChanged) SetSpeed(country, c, speed);
        }

        /// <summary>Most levels of a building the country's technologies allow: int.MaxValue when no technology gates
        /// it, 0 while none of its technologies is researched (HOI4 greys it out), else the highest level unlocked
        /// (radar 1..6 by technology).</summary>
        public int BuildingLevel(ushort country, string building)
        {
            if (!buildingGates.TryGetValue(building, out var gates)) return int.MaxValue;
            int best = 0;
            foreach (var (tech, level) in gates) if (Known(country, tech) && level > best) best = level;
            return best;
        }

        void SetShared(ushort country, CountryResearch c, int tech)
        {
            FP shared = Hoi4TechSharing.Bonus(country, techs[tech]);
            if (shared > FP.Zero) c.Shared[tech] = shared;
            else c.Shared.Remove(tech);
        }

        /// <summary>The sharing bonus of the country's techs in slots may have changed (Hoi4TechSharing: a member
        /// learned one, a country joined or left, a new month): a slot whose bonus changed keeps its progress so far
        /// and is booked again with the new bonus, from the next day.</summary>
        public void RefreshSharing(ushort country)
        {
            if (!IsReady || !countries.TryGetValue(country, out var c)) return;
            bool any = false;
            for (int i = 0; i < c.Slots.Count; i++)
            {
                var s = c.Slots[i];
                if (s.Empty) continue;
                c.Shared.TryGetValue(s.Technology, out FP had);
                FP now = Hoi4TechSharing.Bonus(country, techs[s.Technology]);
                if (now == had) continue;
                s.SyncProgress = ProgressNow(c, s);
                s.SyncDay = today;
                if (now > FP.Zero) c.Shared[s.Technology] = now;
                else c.Shared.Remove(s.Technology);
                Book(country, c, i);
                any = true;
            }
            if (any) Changed?.Invoke(country);
        }

        /// <summary>A tech's sharing bonus in the country's slot (0 when none).</summary>
        public FP SharedBonus(ushort country, int tech) =>
            countries.TryGetValue(country, out var c) && c.Shared.TryGetValue(tech, out FP b) ? b : FP.Zero;

        /// <summary>The country's research speed changed (a tech or, later, a law): its slots keep the progress made
        /// so far and are booked again at the new speed, which counts from the next day.</summary>
        /// <summary>The country's ideas' research bonus per category, again; whether it changed.</summary>
        static bool RefreshCategoryBonus(ushort country, CountryResearch c)
        {
            var now = new Dictionary<string, FP>();
            foreach (string idea in Hoi4.Modifiers.Hoi4Modifiers.Ideas(country))
                foreach (var (cat, _, v) in Hoi4.Modifiers.Hoi4Modifiers.IdeaResearch(idea))
                    now[cat] = (now.TryGetValue(cat, out FP had) ? had : FP.Zero) + FP.FromDouble(v);
            bool same = now.Count == c.CategoryBonus.Count;
            if (same) foreach (var kv in now) if (!c.CategoryBonus.TryGetValue(kv.Key, out FP v) || v != kv.Value) { same = false; break; }
            if (same) return false;
            c.CategoryBonus.Clear();
            foreach (var kv in now) c.CategoryBonus[kv.Key] = kv.Value;
            return true;
        }

        void SetSpeed(ushort country, CountryResearch c, FP speed)
        {
            for (int i = 0; i < c.Slots.Count; i++)
            {
                var s = c.Slots[i];
                if (s.Empty) continue;
                s.SyncProgress = ProgressNow(c, s);
                s.SyncDay = today;
            }
            c.Speed = speed;
            for (int i = 0; i < c.Slots.Count; i++) if (!c.Slots[i].Empty) Book(country, c, i);
        }

        /// <summary>Daily, from Hoi4Simulation: the slots booked to finish today finish (in country, slot order).
        /// Nothing else runs: progress and saved days follow from the day numbers.</summary>
        public void SimulateDay()
        {
            if (!IsReady) return;
            today = DayNumber();
            if (gameState.Time.GetCurrentGameTime().Day == 1) Hoi4TechSharing.Monthly(); // the groups' available triggers
            if (!finishing.TryGetValue(today, out var list)) return;
            finishing.Remove(today);
            list.Sort();
            int last = -1;
            foreach (int key in list)
            {
                if (key == last) continue;
                last = key;
                ushort country = (ushort)(key >> 8);
                int slot = key & 0xFF;
                if (!countries.TryGetValue(country, out var c) || slot >= c.Slots.Count) continue;
                var s = c.Slots[slot];
                if (s.Empty || s.FinishDay != today) continue; // moved or booked again since
                if (ProgressNow(c, s) < Cost(country, s.Technology)) { Book(country, c, slot); continue; } // cost rose
                Finish(country, c, slot);
                Changed?.Invoke(country);
            }
        }

        /// <summary>set_research_slots: the country's slots become N (from 1 to 255; those taken away lose their tech,
        /// its progress kept). Part of the simulation.</summary>
        public void SetSlots(ushort country, int n)
        {
            if (!countries.TryGetValue(country, out var c)) return;
            n = Mathf.Clamp(n, 1, 255);
            while (c.Slots.Count > n)
            {
                var last = c.Slots[c.Slots.Count - 1];
                if (!last.Empty) c.Progress[last.Technology] = ProgressNow(c, last);
                c.Slots.RemoveAt(c.Slots.Count - 1);
            }
            if (c.Slots.Count < n) AddSlots(country, n - c.Slots.Count);
            Changed?.Invoke(country);
        }

        /// <summary>A civil war's new country (Hoi4CivilWars): research as the original's, as in HOI4 (both sides keep
        /// what was researched and what is in progress; the slots are as many, empty; unused bonuses stay with the
        /// original). Its technologies' modifiers join its own. Part of the simulation.</summary>
        public void CloneCountry(ushort from, ushort to)
        {
            if (!countries.TryGetValue(from, out var src) || from == to) return;
            var c = Create(to, src.Slots.Count);
            c.StartSlots = src.StartSlots;
            c.Speed = src.Speed;
            foreach (var kv in src.CategoryBonus) c.CategoryBonus[kv.Key] = kv.Value;
            foreach (var kv in src.Progress) c.Progress[kv.Key] = kv.Value;
            foreach (var sl in src.Slots)
                if (!sl.Empty) c.Progress[sl.Technology] = ProgressNow(src, sl);
            for (int t = 0; t < techs.Count; t++)
                if (src.Known[t])
                {
                    c.Known[t] = true;
                    Hoi4.Modifiers.Hoi4Modifiers.AddTechnology(to, t, techs[t].Modifiers);
                }
            Changed?.Invoke(to);
        }

        /// <summary>A revolter that won its civil war becomes the original (Hoi4CivilWars.TakeOver): what FROM knows
        /// and has progressed joins what TO has, each technology learned once. Part of the simulation.</summary>
        public void TakeOver(ushort from, ushort to)
        {
            if (!countries.TryGetValue(from, out var src) || from == to) return;
            var c = Of(to);
            for (int t = 0; t < techs.Count; t++)
                if (src.Known[t] && !c.Known[t]) Learn(to, c, t, "civil war");
            foreach (var kv in src.Progress)
                if (!c.Progress.TryGetValue(kv.Key, out var p) || p < kv.Value) c.Progress[kv.Key] = kv.Value;
            Changed?.Invoke(to);
        }

        /// <summary>The country gets the technology at once (script: set_technology), as if researched: out of the slot
        /// researching it, its modifiers and unlocks. False when unknown or already known.</summary>
        public bool Grant(ushort country, int tech)
        {
            if (Tech(tech) == null || Known(country, tech)) return false;
            var c = Of(country);
            int slot = SlotOf(country, tech);
            if (slot >= 0) { Finish(country, c, slot); Changed?.Invoke(country); return true; }
            Learn(country, c, tech, "granted");
            Changed?.Invoke(country);
            return true;
        }

        void Finish(ushort country, CountryResearch c, int slot)
        {
            var s = c.Slots[slot];
            int tech = s.Technology;
            s.Technology = -1;
            s.EmptySince = today;
            Learn(country, c, tech, "done");
            if (Finished != null) Core.Systems.SimulationThread.PostToMain(() => Finished?.Invoke(country, tech));
        }

        void Learn(ushort country, CountryResearch c, int tech, string how)
        {
            c.Progress.Remove(tech);
            c.Applied.Remove(tech);
            c.Shared.Remove(tech);
            c.Known[tech] = true;
            // another slot can't hold it (CanResearch), but a tech this one excludes may sit in one: drop it
            foreach (var other in c.Slots)
                if (!other.Empty && techs[tech].Excludes.Contains(other.Technology))
                {
                    other.Technology = -1;
                    other.EmptySince = today;
                }
            // its modifiers join the country's (a research speed change comes back through OnModifiersChanged)
            Hoi4.Modifiers.Hoi4Modifiers.AddTechnology(country, tech, techs[tech].Modifiers);
            Core.Recording.SessionRecorder.Note("research", how, country, 0, 0, 0, techs[tech].Id);
            Researched?.Invoke(country, tech);
            Hoi4TechSharing.OnResearched(country, tech);   // the other members researching it go faster
        }

        // ---- saves (section "research", Docs/save-load.md) ------------------------------------------------
        // Per country: slots with their sync points and finish days, start slots, the speed and category bonuses the
        // bookings were made with, known techs, progress kept out of slots, unused bonuses, the bonuses and sharing
        // bonus each tech took. Technologies by id. Derived: the finish-day bookings (from the slots) and today (the
        // date), rebuilt after the load. The technologies' modifiers are in the engine's modifier system (saved there).

        string TechId(int i) => techs[i].Id;

        int ReadTech(BinaryReader r)
        {
            string id = r.ReadString();
            if (techIndex.TryGetValue(id, out int i)) return i;
            ArchonLogger.LogWarning($"Hoi4Research: the save's technology {id} is no longer a technology", "game_research");
            return -1;
        }

        void Save(BinaryWriter w)
        {
            w.Write(countries.Count);
            foreach (var kv in countries)
            {
                var c = kv.Value;
                w.Write(kv.Key);
                w.Write(c.StartSlots);
                w.WriteFP(c.Speed);
                w.WriteMap(c.CategoryBonus, Hoi4.SaveLoad.Hoi4SaveIO.Str, Hoi4.SaveLoad.Hoi4SaveIO.Fixed);
                var known = new List<string>();
                for (int t = 0; t < c.Known.Length; t++) if (c.Known[t]) known.Add(techs[t].Id);
                w.WriteStrings(known);
                w.Write(c.Slots.Count);
                foreach (var s in c.Slots)
                {
                    w.WriteNullable(s.Empty ? null : TechId(s.Technology));
                    w.Write(s.EmptySince);
                    w.Write(s.SyncDay);
                    w.WriteFP(s.SyncProgress);
                    w.Write(s.FinishDay);
                }
                WriteByTech(w, c.Progress, (bw, v) => bw.WriteFP(v));
                w.Write(c.Bonuses.Count);
                foreach (var b in c.Bonuses)
                {
                    w.WriteStr(b.Name);
                    w.WriteFP(b.Bonus);
                    w.WriteFP(b.AheadReduction);
                    w.Write(b.Uses);
                    w.WriteSet(b.Categories);
                    var ids = new List<int>(b.Technologies);
                    ids.Sort();
                    w.Write(ids.Count);
                    foreach (int t in ids) w.Write(TechId(t));
                }
                WriteByTech(w, c.Applied, (bw, v) => { bw.WriteFP(v.bonus); bw.WriteFP(v.ahead); });
                WriteByTech(w, c.Shared, (bw, v) => bw.WriteFP(v));
            }
        }

        /// <summary>A map keyed by technology, in technology order, the keys as ids.</summary>
        void WriteByTech<T>(BinaryWriter w, Dictionary<int, T> map, System.Action<BinaryWriter, T> value)
        {
            var keys = new List<int>(map.Keys);
            keys.Sort();
            w.Write(keys.Count);
            foreach (int t in keys) { w.Write(TechId(t)); value(w, map[t]); }
        }

        void ReadByTech<T>(BinaryReader r, Dictionary<int, T> into, System.Func<BinaryReader, T> value)
        {
            into.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                int t = ReadTech(r);
                T v = value(r);
                if (t >= 0) into[t] = v;
            }
        }

        void Load(BinaryReader r, int version)
        {
            countries.Clear();
            finishing.Clear();
            today = DayNumber();   // the engine's time loads first: a resync before AfterLoad counts to the right day
            int n = r.ReadInt32();
            for (int k = 0; k < n; k++)
            {
                ushort country = r.ReadUInt16();
                var c = new CountryResearch { Known = new bool[techs.Count] };
                c.StartSlots = r.ReadInt32();
                c.Speed = r.ReadFP();
                r.ReadMap(c.CategoryBonus, Hoi4.SaveLoad.Hoi4SaveIO.ReadStr, Hoi4.SaveLoad.Hoi4SaveIO.ReadFixed);
                int known = r.ReadInt32();
                for (int i = 0; i < known; i++) { int t = ReadTech(r); if (t >= 0) c.Known[t] = true; }
                int slots = r.ReadInt32();
                for (int i = 0; i < slots; i++)
                {
                    var s = new ResearchSlot();
                    string id = r.ReadNullable();
                    s.EmptySince = r.ReadInt32();
                    s.SyncDay = r.ReadInt32();
                    s.SyncProgress = r.ReadFP();
                    s.FinishDay = r.ReadInt32();
                    if (id != null)
                    {
                        if (techIndex.TryGetValue(id, out int t)) s.Technology = t;
                        else
                        {
                            ArchonLogger.LogWarning($"Hoi4Research: the save's technology {id} (in a slot) is no longer a technology", "game_research");
                            s.EmptySince = s.SyncDay;
                        }
                    }
                    c.Slots.Add(s);
                }
                ReadByTech(r, c.Progress, br => br.ReadFP());
                int bonuses = r.ReadInt32();
                for (int i = 0; i < bonuses; i++)
                {
                    var b = new ResearchBonus { Name = r.ReadString(), Bonus = r.ReadFP(), AheadReduction = r.ReadFP(), Uses = r.ReadInt32() };
                    r.ReadSet(b.Categories);
                    int ts = r.ReadInt32();
                    for (int j = 0; j < ts; j++) { int t = ReadTech(r); if (t >= 0) b.Technologies.Add(t); }
                    c.Bonuses.Add(b);
                }
                ReadByTech(r, c.Applied, br => (br.ReadFP(), br.ReadFP()));
                ReadByTech(r, c.Shared, br => br.ReadFP());
                countries[country] = c;
            }
        }

        /// <summary>After every section: today from the loaded date, the finish-day bookings from the slots.</summary>
        void AfterLoad()
        {
            if (gameState == null) return;
            today = DayNumber();
            finishing.Clear();
            foreach (var kv in countries)
                for (int i = 0; i < kv.Value.Slots.Count; i++)
                {
                    var s = kv.Value.Slots[i];
                    if (s.Empty) continue;
                    if (!finishing.TryGetValue(s.FinishDay, out var list)) finishing[s.FinishDay] = list = new List<int>();
                    list.Add(kv.Key << 8 | i);
                }
            foreach (ushort c in countries.Keys) Changed?.Invoke(c);
        }
    }
}
