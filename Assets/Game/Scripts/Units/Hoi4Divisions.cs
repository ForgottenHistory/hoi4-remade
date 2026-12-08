using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Core;
using Core.Loaders;
using Core.Modding;
using Hoi4.SaveLoad;
using Newtonsoft.Json.Linq;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: one HOI4 division. The engine unit (Core.Units.UnitState) only holds province,
    /// country and unit type; everything HOI4-specific lives here, keyed by the engine unit ID.
    /// All numbers are FixedPoint64 (simulation state must be the same on every machine); presentation
    /// reads them with ToFloat().
    /// </summary>
    public sealed class Hoi4Division
    {
        public ushort UnitId;
        public string Tag;
        public string Name;
        public string Template;
        public string MainType;        // highest-priority regiment type (HOI4 shows a division by it)
        public int Regiments;
        public int SupportCompanies;
        public FP MaxStrength;         // HOI4 HP: sum of sub-unit max_strength
        public FP Strength;
        // Equipment per archetype (index into Hoi4Divisions.Archetypes): what the template needs and what it has.
        // 1936 divisions start with Need x start_equipment_factor. Battle losses take 70% of the strength lost
        // (EQUIPMENT_COMBAT_LOSS_FACTOR); Hoi4Equipment refills from the country's stockpile.
        public FP[] Need, Have;
        // Which equipment versions its Have is made of, per archetype (null or empty: none known; HOI4 keeps every
        // version apart). Hoi4Equipment delivers the newest first and upgrades full divisions; its attack, defence,
        // armour and reliability are the held versions' stats weighted by amount (Hoi4Divisions.RefreshStats).
        public Hoi4EquipmentMix[] Versions;
        internal bool VersionsChanged; // its stats need recomputing (Hoi4Equipment, end of the day)

        /// <summary>The version mix of an archetype, made on first use.</summary>
        public Hoi4EquipmentMix Mix(int a)
        {
            if (Versions == null || Versions.Length != Need.Length) System.Array.Resize(ref Versions, Need.Length);
            return Versions[a] ?? (Versions[a] = new Hoi4EquipmentMix());
        }
        public Part[] Parts;           // sub-units: their strength share and the archetypes they need
        public FP Men;                 // manpower it has, of Manpower (casualties take it, Hoi4Manpower refills it)
        // Terrain modifiers (forest, urban..., river, amphibious): its battalions' averaged, plus its support
        // companies' (Sum). Shared with the other divisions of its template: read only.
        public Dictionary<string, Hoi4TerrainModifier> Terrain;
        public Dictionary<string, Hoi4TerrainModifier> BaseTerrain; // the template's, before technologies

        static readonly Dictionary<string, Hoi4TerrainModifier> NoTerrain = new Dictionary<string, Hoi4TerrainModifier>();

        /// <summary>Its modifiers in a terrain ("forest"), or for "river" and "amphibious"; zero when it has none.</summary>
        public Hoi4TerrainModifier TerrainModifier(string terrain) =>
            terrain != null && (Terrain ?? NoTerrain).TryGetValue(terrain, out var m) ? m : default;

        public struct Part
        {
            public FP Weight; public int[] Archetypes;
            public string SubUnit;  // "infantry": technologies' bonuses go by it and its categories (Hoi4UnitBonuses)
            public bool Line;       // a battalion (its terrain modifiers are averaged), not a support company
            public FP Organisation; // its own max_organisation
            // its own factors on its equipment's soft attack, hard attack, defence, breakthrough, armour, piercing
            // (HOI4 sub-unit stats)
            public FP SoftFactor, HardFactor, DefenseFactor, BreakthroughFactor, ArmorFactor, PiercingFactor;
        }

        /// <summary>
        /// Share of its strength the equipment allows (HOI4: a sub-unit is as strong as its equipment): per sub-unit
        /// the lowest fill of the archetypes it needs, weighted by the sub-unit's max strength.
        /// </summary>
        public FP EquipmentLevel
        {
            get
            {
                if (Parts == null || Parts.Length == 0) return FP.One;
                FP sum = FP.Zero, total = FP.Zero;
                foreach (var p in Parts)
                {
                    FP fill = FP.One;
                    foreach (int a in p.Archetypes)
                        fill = FP.Min(fill, Need[a] > FP.Zero ? FP.Min(FP.One, Have[a] / Need[a]) : FP.One);
                    sum += p.Weight * fill;
                    total += p.Weight;
                }
                return total > FP.Zero ? sum / total : FP.One;
            }
        }

        /// <summary>Share of its manpower it has.</summary>
        public FP ManpowerLevel => Manpower > 0 ? FP.Min(FP.One, Men / FP.FromInt(Manpower)) : FP.One;

        /// <summary>The strength its equipment and men allow: what reinforcement refills to, and "fully rested" for orders.</summary>
        public FP FullStrength => MaxStrength * FP.Min(EquipmentLevel, ManpowerLevel);

        /// <summary>Battle damage: men lost with the strength, and 70% of the equipment (the rest is recovered).
        /// Returns the men lost (casualties, for war score).</summary>
        public FP TakeLosses(FP strengthLost)
        {
            if (MaxStrength <= FP.Zero || strengthLost <= FP.Zero) return FP.Zero;
            FP share = FP.Min(FP.One, strengthLost / MaxStrength);
            FP before = Men;
            Men = FP.Max(FP.Zero, Men - FP.FromInt(Manpower) * share);
            if (Need != null)
            {
                var units = Engine.ArchonEngine.Instance?.GameState?.Units;
                ushort country = units != null && units.HasUnit(UnitId) ? units.GetUnit(UnitId).countryID : (ushort)0;
                for (int a = 0; a < Need.Length; a++)
                {
                    FP had = Have[a];
                    Have[a] = FP.Max(FP.Zero, Have[a] - Need[a] * share * EquipmentLossFactor);
                    Hoi4Equipment.CountLoss(country, a, had - Have[a], false);
                }
            }
            return before - Men;
        }

        public static readonly FP EquipmentLossFactor = FP.FromFraction(7, 10); // HOI4 EQUIPMENT_COMBAT_LOSS_FACTOR
        public FP SupplyUse;           // supply it needs per day: sum of sub-unit supply_consumption (Hoi4Supply)
        public FP Weight;              // sum of sub-unit weight: convoys it needs at sea, rounded up (Hoi4Navy)
        public FP Reliability;         // average of sub-unit reliability: how little attrition costs it (Hoi4Supply)
        public FP MaxOrganisation;     // average of sub-unit max_organisation
        public FP Recovery;            // organisation regained per hour at best: average of sub-unit default_morale (HOI4 recovery rate)
        public FP Organisation;
        public FP CombatWidth;         // sum over regiments
        public FP SpeedKmh;            // slowest sub-unit
        public int Manpower;
        public FP Experience;          // 0..1; its level: Level
        // HOI4 UNIT_EXP_LEVELS: experience needed for trained, regular, seasoned, veteran
        static readonly FP[] LevelThresholds =
            { FP.FromFraction(1, 10), FP.FromFraction(3, 10), FP.FromFraction(75, 100), FP.FromFraction(9, 10) };
        public static readonly string[] LevelNames = { "Green", "Trained", "Regular", "Seasoned", "Veteran" };

        /// <summary>The experience level (0 green, 1 trained, 2 regular, 3 seasoned, 4 veteran) of an experience.</summary>
        public static int LevelOf(FP experience)
        {
            int level = 0;
            while (level < LevelThresholds.Length && experience >= LevelThresholds[level]) level++;
            return level;
        }

        /// <summary>Experience at the start of a level (Trained: 0.1).</summary>
        public static FP LevelStart(int level) => level <= 0 ? FP.Zero : LevelThresholds[System.Math.Min(level, LevelThresholds.Length) - 1];

        public int Level => LevelOf(Experience);

        /// <summary>Progress from this level's start to the next level (HOI4's experience bar), 1 at veteran.</summary>
        public FP LevelProgress
        {
            get
            {
                int level = Level;
                if (level >= LevelThresholds.Length) return FP.One;
                FP start = LevelStart(level), end = LevelThresholds[level];
                return FP.Clamp((Experience - start) / (end - start), FP.Zero, FP.One);
            }
        }
        public FP Planning;            // planning bonus, 0..0.3 + its commanders' max_planning (Hoi4BattlePlans: builds on the front line with an offensive)
        public FP Entrenchment;        // dug in, 0..5 (Hoi4Combat: +1 a day standing still out of battle, lost on moving)
        public FP SoftAttack, HardAttack, Defense, Breakthrough; // sums over sub-units (of the equipment it holds)
        public FP Hardness, Armor, Piercing;
    }

    /// <summary>
    /// GAME: spawns the HOI4 1936 land armies from history/units/oob_1936.json5 (written by
    /// Tools/hoi4_convert.py) as engine units once the StarterKit is up, and keeps the
    /// per-division HOI4 data. Engine unit types are the division main types (units/*.json5).
    /// </summary>
    public sealed class Hoi4Divisions : MonoBehaviour
    {
        const string OobFile = "history/units/oob_1936.json5";

        public static Hoi4Divisions Instance { get; private set; }

        readonly Dictionary<ushort, Hoi4Division> divisions = new Dictionary<ushort, Hoi4Division>();

        public bool IsLoaded { get; private set; }
        public IReadOnlyDictionary<ushort, Hoi4Division> All => divisions;

        /// <summary>Equipment archetypes the divisions need (sorted): Hoi4Division.Need/Have and the stockpiles index them.</summary>
        public static string[] Archetypes { get; private set; } = new string[0];

        public Hoi4Division Get(ushort unitId) { Core.Systems.SimulationThread.CheckRead(); return divisions.TryGetValue(unitId, out var d) ? d : null; }

        public void Remove(ushort unitId) => divisions.Remove(unitId);

        // ---- templates (new divisions: Hoi4.Deployment) ---------------------------------------------------

        JObject subUnitData;
        readonly Dictionary<string, JObject> templatesByTag = new Dictionary<string, JObject>();
        readonly Dictionary<string, int> nextNumber = new Dictionary<string, int>(); // "TAG/template" -> next division number

        /// <summary>The country's division templates, in file order (none when it has no 1936 army).</summary>
        public IEnumerable<string> Templates(string tag)
        {
            if (tag == null || !templatesByTag.TryGetValue(tag, out var t)) yield break;
            foreach (var p in t.Properties()) yield return p.Name;
        }

        public bool HasTemplate(string tag, string template) =>
            tag != null && template != null && templatesByTag.TryGetValue(tag, out var t) && t[template] is JObject;

        public const int Reserve = 0, Normal = 1, Elite = 2;
        readonly Dictionary<string, int> templatePriority = new Dictionary<string, int>(); // "TAG/template" -> changed priority

        /// <summary>The template's reinforcement priority (HOI4 division template priority): 0 reserve, 1 normal,
        /// 2 elite. From the 1936 history (54 reserve templates, 12 elite), changed by SetTemplatePriority.</summary>
        public int TemplatePriority(string tag, string template)
        {
            if (tag == null || template == null) return Normal;
            if (templatePriority.TryGetValue(tag + "/" + template, out int p)) return p;
            return HasTemplate(tag, template) ? Mathf.Clamp((int?)templatesByTag[tag][template]["priority"] ?? Normal, Reserve, Elite) : Normal;
        }

        public void SetTemplatePriority(string tag, string template, int priority)
        {
            if (HasTemplate(tag, template)) templatePriority[tag + "/" + template] = Mathf.Clamp(priority, Reserve, Elite);
        }

        /// <summary>Remove a division template from the country (callers check nothing uses it: Hoi4Deployment.TemplateInUse).</summary>
        public void DeleteTemplate(string tag, string template)
        {
            if (!HasTemplate(tag, template)) return;
            templatesByTag[tag].Remove(template);
            templatePriority.Remove(tag + "/" + template);
        }

        readonly Dictionary<string, List<string>> subUnitsByTag = new Dictionary<string, List<string>>();

        /// <summary>A civil war's new country (Hoi4CivilWars): the original's division templates, with their priorities
        /// and the sub-units it can use. Part of the simulation.</summary>
        public void CloneTemplates(string fromTag, string toTag)
        {
            if (fromTag == null || toTag == null || fromTag == toTag) return;
            if (templatesByTag.TryGetValue(fromTag, out var t)) templatesByTag[toTag] = (JObject)t.DeepClone();
            if (subUnitsByTag.TryGetValue(fromTag, out var subs)) subUnitsByTag[toTag] = new List<string>(subs);
            string prefix = fromTag + "/";
            var copied = new List<KeyValuePair<string, int>>();
            foreach (var kv in templatePriority)
                if (kv.Key.StartsWith(prefix, System.StringComparison.Ordinal)) copied.Add(kv);
            foreach (var kv in copied) templatePriority[toTag + "/" + kv.Key.Substring(prefix.Length)] = kv.Value;
        }

        /// <summary>Give a division to another country (a civil war's split): the engine unit changes owner and the
        /// division its tag; its stats follow the new owner's bonuses. Part of the simulation.</summary>
        public void Transfer(GameState gameState, ushort unitId, ushort to)
        {
            if (!divisions.TryGetValue(unitId, out var d) || to == 0) return;
            gameState.Units.TransferUnit(unitId, to);
            d.Tag = gameState.Countries.GetCountryTag(to);
            RefreshStats(d);
        }

        /// <summary>A sub-unit's data (common/units: stats, group, need, name), null when unknown.</summary>
        public JObject SubUnit(string name) => name != null && subUnitData != null ? subUnitData[name] as JObject : null;

        /// <summary>A sub-unit's display name (HOI4 localisation).</summary>
        public string SubUnitName(string name) => (string)SubUnit(name)?["name"] ?? name;

        readonly Dictionary<string, string> groupNames = new Dictionary<string, string>();

        /// <summary>A sub-unit group's name (HOI4 group_*_title: "Infantry Battalions", "Support Companies").</summary>
        public string GroupName(string group) =>
            group != null && groupNames.TryGetValue(group, out var n) ? n : (group ?? "").Replace('_', ' ');

        /// <summary>A sub-unit's group: infantry, mobile, armor, combat_support... or support (support companies).</summary>
        public string SubUnitGroup(string name) => (string)SubUnit(name)?["group"] ?? "infantry";

        /// <summary>Sub-units the country's division designer offers (1936 technology and equipment).</summary>
        public IReadOnlyList<string> SubUnitsOf(string tag) =>
            tag != null && subUnitsByTag.TryGetValue(tag, out var l) ? l : (IReadOnlyList<string>)System.Array.Empty<string>();

        /// <summary>The template's layout for the division designer (null when it doesn't exist).</summary>
        public Hoi4TemplateDesign Design(string tag, string template)
        {
            if (!HasTemplate(tag, template)) return null;
            var tj = (JObject)templatesByTag[tag][template];
            var design = new Hoi4TemplateDesign { Name = template, Priority = TemplatePriority(tag, template) };
            var regiments = tj["regiments"] as JArray ?? new JArray();
            var grid = tj["grid"] as JArray;
            for (int i = 0; i < regiments.Count; i++)
            {
                // without positions (older data): three to a column, as HOI4's 1936 templates mostly are
                int x = grid != null && i < grid.Count ? (int)grid[i][0] : i / 3, y = grid != null && i < grid.Count ? (int)grid[i][1] : i % 3;
                while (design.RegimentAt(x, y) != null) y++; // history files sometimes stack two on one slot
                design.Regiments.Add(new Hoi4TemplateDesign.Slot((string)regiments[i], x, y));
            }
            var regimental = tj["regimental_support"] as JArray ?? new JArray();
            var columns = tj["regimental_grid"] as JArray;
            for (int i = 0; i < regimental.Count; i++)
            {
                int x = columns != null && i < columns.Count ? (int)columns[i] : i;
                if (design.RegimentalAt(x) == null) design.Regimental.Add(new Hoi4TemplateDesign.Slot((string)regimental[i], x, 0));
            }
            var support = tj["support"] as JArray ?? new JArray();
            var rows = tj["support_grid"] as JArray;
            for (int i = 0; i < support.Count; i++)
                design.Support.Add(new Hoi4TemplateDesign.Slot((string)support[i], 0, rows != null && i < rows.Count ? (int)rows[i] : i));
            // HOI4 data can stack two companies on one row: the designer shows one per row
            design.Support.Sort((a, b) => a.Y.CompareTo(b.Y));
            for (int i = 0; i < design.Support.Count; i++) design.Support[i] = new Hoi4TemplateDesign.Slot(design.Support[i].Type, 0, i);
            return design;
        }

        // HOI4 NDefines.NMilitary: the army experience a template change costs
        public const int BattalionChangeCost = 5;                                // BASE_DIVISION_BRIGADE_CHANGE_COST
        public const int BrigadeGroupCost = 20;                                  // BASE_DIVISION_BRIGADE_GROUP_COST
        public const int SupportChangeCost = 10;                                 // BASE_DIVISION_SUPPORT_SLOT_COST
        public const int RegimentalChangeCost = SupportChangeCost / 2;           // REGIMENTAL_SUPPORT_SLOT_COST_MULTIPLIER 0.5

        /// <summary>The army experience HOI4 charges for turning one layout into another: 5 per battalion slot added,
        /// removed or replaced, 20 per brigade whose group is new to that column (a new template's first brigade is
        /// free: `was` null or empty), 10 per support company slot changed, 5 per regimental company. Renaming and
        /// the reinforcement priority cost nothing.</summary>
        public int ExperienceCost(Hoi4TemplateDesign was, Hoi4TemplateDesign now)
        {
            if (now == null) return 0;
            was ??= new Hoi4TemplateDesign();
            bool fresh = was.Regiments.Count == 0;
            int cost = 0;
            for (int x = 0; x < Hoi4TemplateDesign.Columns; x++)
            {
                for (int y = 0; y < Hoi4TemplateDesign.Rows; y++)
                    if (now.RegimentAt(x, y) != was.RegimentAt(x, y)) cost += BattalionChangeCost;
                string group = GroupOf(now, x), before = GroupOf(was, x);
                if (group != null && group != before && !(fresh && x == 0)) cost += BrigadeGroupCost;
                if (now.RegimentalAt(x) != was.RegimentalAt(x)) cost += RegimentalChangeCost;
            }
            for (int y = 0; y < Hoi4TemplateDesign.SupportRows; y++)
                if (now.SupportAt(y) != was.SupportAt(y)) cost += SupportChangeCost;
            return cost;

            string GroupOf(Hoi4TemplateDesign d, int x)
            {
                foreach (var s in d.Regiments) if (s.X == x) return SubUnitGroup(s.Type);
                return null;
            }
        }

        /// <summary>Whether the country may save the design over the template (null: a new template). Sub-units must be
        /// ones it may use or already in the template; one group per brigade, battalions in the open rows (or where the
        /// template already had them), at most 5 support companies, one of each type; a unique name.</summary>
        public bool CanSave(string tag, string original, Hoi4TemplateDesign design, out string why)
        {
            why = null;
            if (design == null || !templatesByTag.ContainsKey(tag)) { why = "No templates"; return false; }
            string name = design.Name?.Trim();
            if (string.IsNullOrEmpty(name)) { why = "The template needs a name"; return false; }
            if (name != original && HasTemplate(tag, name)) { why = "Another template has this name"; return false; }
            if (design.Regiments.Count == 0) { why = "The template needs at least one battalion"; return false; }
            if (original != null && !HasTemplate(tag, original)) { why = "The template no longer exists"; return false; }
            var had = original != null ? Design(tag, original) : null;
            var allowed = new HashSet<string>(SubUnitsOf(tag));
            if (had != null)
            {
                foreach (var s in had.Regiments) allowed.Add(s.Type);
                foreach (var s in had.Support) allowed.Add(s.Type);
                foreach (var s in had.Regimental) allowed.Add(s.Type);
            }
            var groups = new Dictionary<int, string>();
            var seen = new HashSet<(int, int)>();
            foreach (var s in design.Regiments)
            {
                if (SubUnit(s.Type) == null || !allowed.Contains(s.Type) || SubUnitGroup(s.Type) == "support") { why = $"{s.Type} can't be used"; return false; }
                bool hadSlot = had != null && had.RegimentAt(s.X, s.Y) != null;
                if (s.X < 0 || s.X >= Hoi4TemplateDesign.Columns || s.Y < 0 || (s.Y >= Hoi4TemplateDesign.OpenRows && !hadSlot) || !seen.Add((s.X, s.Y)))
                { why = "A battalion is outside the open slots"; return false; }
                string g = SubUnitGroup(s.Type);
                if (groups.TryGetValue(s.X, out string other) && other != g) { why = "A brigade can only hold one kind of battalion"; return false; }
                groups[s.X] = g;
            }
            if (design.Support.Count > Hoi4TemplateDesign.SupportRows) { why = "At most 5 support companies"; return false; }
            var types = new HashSet<string>();
            foreach (var s in design.Support)
            {
                if (SubUnit(s.Type) == null || !allowed.Contains(s.Type) || !IsDivisionalSupport(s.Type)) { why = $"{SubUnitName(s.Type)} can't be divisional support"; return false; }
                if (!types.Add(s.Type)) { why = "Only one support company of each type"; return false; }
            }
            var under = new HashSet<int>();
            foreach (var s in design.Regimental)
            {
                if (SubUnit(s.Type) == null || !allowed.Contains(s.Type)) { why = $"{s.Type} can't be used"; return false; }
                if (!under.Add(s.X) || design.ColumnCount(s.X) < Hoi4TemplateDesign.RegimentalBattalions)
                { why = $"Regimental support needs a brigade of {Hoi4TemplateDesign.RegimentalBattalions} battalions"; return false; }
                if (!CanSupportBrigade(s.Type, groups.TryGetValue(s.X, out string g) ? g : null))
                { why = $"{SubUnitName(s.Type)} can't support that brigade"; return false; }
            }
            return true;
        }

        /// <summary>A support company for the divisional support column (not divisional = no).</summary>
        public bool IsDivisionalSupport(string name) => SubUnitGroup(name) == "support" && ((bool?)SubUnit(name)?["divisional"] ?? true);

        /// <summary>A regimental support company that may go under a brigade of the group (allowed_battalion_groups).</summary>
        public bool CanSupportBrigade(string name, string group)
        {
            var s = SubUnit(name);
            if (s == null || group == null || !((bool?)s["regimental"] ?? false)) return false;
            return s["battalion_groups"] is JArray groups && groups.Any(g => (string)g == group);
        }

        /// <summary>Raised after a template is saved: (tag, old name or null for a new one, new name).</summary>
        public event System.Action<string, string, string> TemplateSaved;

        /// <summary>Save a design (callers check CanSave): a new template, or over ORIGINAL (renaming it when the name
        /// changed). Divisions of the template take the new layout: equipment and men past what it needs go back to the
        /// stockpile and the manpower pool, strength and organisation stay at the same share of their new maximum.</summary>
        public void SaveTemplate(GameState gameState, ushort country, string original, Hoi4TemplateDesign design)
        {
            string tag = gameState.Countries.GetCountryTag(country);
            if (!templatesByTag.TryGetValue(tag, out var templates)) templatesByTag[tag] = templates = new JObject(); // no 1936 army
            string name = design.Name.Trim();
            var regiments = design.RegimentTypes();
            var support = design.SupportTypes();
            var regimentalOrdered = new List<Hoi4TemplateDesign.Slot>(design.Regimental);
            regimentalOrdered.Sort((a, b) => a.X.CompareTo(b.X));
            var ordered = new List<Hoi4TemplateDesign.Slot>(design.Regiments);
            ordered.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
            var supportOrdered = new List<Hoi4TemplateDesign.Slot>(design.Support);
            supportOrdered.Sort((a, b) => a.Y.CompareTo(b.Y));

            var tj = original != null && templates[original] is JObject old ? (JObject)old.DeepClone() : new JObject();
            tj["regiments"] = new JArray(regiments);
            tj["support"] = new JArray(support);
            tj["grid"] = new JArray(ordered.Select(s => new JArray(s.X, s.Y)));
            tj["support_grid"] = new JArray(supportOrdered.Select(s => s.Y));
            tj["regimental_support"] = new JArray(regimentalOrdered.Select(s => s.Type));
            tj["regimental_grid"] = new JArray(regimentalOrdered.Select(s => s.X));
            tj["main"] = MainOf(regiments, subUnitData);
            tj["priority"] = Mathf.Clamp(design.Priority, Reserve, Elite);
            if (tj["next_number"] == null) tj["next_number"] = 1;

            if (original != null && original != name)
            {
                // keep the template's place in the list under its new name
                var rebuilt = new JObject();
                foreach (var p in templates.Properties()) rebuilt[p.Name == original ? name : p.Name] = p.Name == original ? tj : p.Value;
                templates.RemoveAll();
                foreach (var p in rebuilt.Properties()) templates[p.Name] = p.Value;
                if (nextNumber.TryGetValue(tag + "/" + original, out int n)) { nextNumber.Remove(tag + "/" + original); nextNumber[tag + "/" + name] = n; }
            }
            else templates[name] = tj;
            templatePriority.Remove(tag + "/" + (original ?? name));
            templatePriority.Remove(tag + "/" + name);

            if (original != null)
                foreach (var d in divisions.Values)
                    if (d.Tag == tag && d.Template == original) Restructure(gameState, country, d, name, tj);
            TemplateSaved?.Invoke(tag, original, name);
            Core.Recording.SessionRecorder.Note("designer", original == null ? "template_new" : "template_saved", country, 0, 0, 0,
                $"{name}: {string.Join(" ", regiments)} | {string.Join(" ", support)} | {string.Join(" ", design.RegimentalTypes())}" + (original != null && original != name ? $" (was {original})" : ""));
        }

        /// <summary>A division (in the field or in training) takes its template's new layout.</summary>
        public void Restructure(GameState gameState, ushort country, Hoi4Division d, string template, JObject tj = null)
        {
            tj = tj ?? (HasTemplate(d.Tag, template) ? (JObject)templatesByTag[d.Tag][template] : null);
            if (tj == null) return;
            FP strengthShare = d.MaxStrength > FP.Zero ? d.Strength / d.MaxStrength : FP.One;
            FP orgShare = d.MaxOrganisation > FP.Zero ? d.Organisation / d.MaxOrganisation : FP.One;
            var oldHave = d.Have ?? new FP[0];
            d.Template = template;
            ApplyStructure(d, tj, subUnitData);
            var resources = gameState.Resources;
            d.Have = new FP[d.Need.Length];
            for (int a = 0; a < d.Need.Length; a++)
            {
                FP had = a < oldHave.Length ? oldHave[a] : FP.Zero;
                d.Have[a] = FP.Min(had, d.Need[a]);
                FP surplus = had - d.Have[a];
                if (surplus > FP.Zero) Hoi4Equipment.Return(gameState, country, d, a, surplus); // the same mix of versions
                if (d.Have[a] <= FP.Zero) d.Versions?[a]?.Clear();
            }
            RefreshStats(d);
            FP men = FP.FromInt(d.Manpower);
            if (d.Men > men)
            {
                resources.SetResource(country, Hoi4Manpower.ResourceId, resources.GetResource(country, Hoi4Manpower.ResourceId) + (d.Men - men));
                d.Men = men;
            }
            d.Strength = FP.Min(d.MaxStrength * strengthShare, d.FullStrength);
            d.Organisation = d.MaxOrganisation * orgShare;
        }

        /// <summary>The template's division name format ("%d Infantry Division"), null when it has none.</summary>
        public string NameFormat(string tag, string template) =>
            HasTemplate(tag, template) ? (string)templatesByTag[tag][template]["name_format"] : null;

        /// <summary>The template's main regiment type (HOI4 shows a division by it; its icon), null when unknown.</summary>
        public string TemplateMain(string tag, string template) =>
            HasTemplate(tag, template) ? (string)templatesByTag[tag][template]["main"] : null;

        /// <summary>Days a division of the template trains: its slowest sub-unit's training_time (HOI4).</summary>
        /// <summary>Men a division of the template has at full strength (0 when it doesn't exist).</summary>
        public int TemplateManpower(string tag, string template)
        {
            var d = Design(tag, template);
            return d == null ? 0 : Totals(d.RegimentTypes().ToList(), d.SupportTypes().ToList(), d.RegimentalTypes().ToList()).manpower;
        }

        // Manpower and training days by composition (regiments | support | regimental): the deployment AI asked for
        // them for every template and line every day, each a full Sum over the sub-units' JSON. Keyed by the
        // composition itself, so a template saved with new battalions finds its own entry (nothing goes stale)
        readonly Dictionary<string, (int manpower, int days)> totalsCache = new Dictionary<string, (int, int)>();

        (int manpower, int days) Totals(List<string> regiments, List<string> support, List<string> regimental)
        {
            string key = string.Join(",", regiments) + "|" + string.Join(",", support) + "|" + string.Join(",", regimental);
            if (totalsCache.TryGetValue(key, out var v)) return v;
            var st = Sum(regiments, support, regimental, subUnitData ?? new JObject());
            return totalsCache[key] = (st.Manpower, st.TrainingDays);
        }

        public int TrainingDays(string tag, string template)
        {
            if (!HasTemplate(tag, template) || subUnitData == null) return 0;
            var tj = (JObject)templatesByTag[tag][template];
            return Totals(tj["regiments"]?.Select(x => (string)x).ToList() ?? new List<string>(),
                          tj["support"]?.Select(x => (string)x).ToList() ?? new List<string>(),
                          tj["regimental_support"]?.Select(x => (string)x).ToList() ?? new List<string>()).days;
        }

        /// <summary>A new division of the template that isn't on the map yet (UnitId 0): full manpower, no equipment,
        /// named from the template's names group with its next number (HOI4 division_names_group).</summary>
        public Hoi4Division NewDivision(string tag, string template)
        {
            if (!HasTemplate(tag, template) || subUnitData == null) return null;
            var tj = (JObject)templatesByTag[tag][template];
            string key = tag + "/" + template;
            int n = nextNumber.TryGetValue(key, out int v) ? v : ((int?)tj["next_number"] ?? 1);
            nextNumber[key] = n + 1;
            string format = (string)tj["name_format"];
            string name = string.IsNullOrEmpty(format) ? $"{template} {n}" : FormatName(format, n);
            var d = new JObject { ["name"] = name, ["equipment"] = 0, ["experience"] = 0 };
            var division = Build(0, tag, d, template, tj, subUnitData);
            division.Strength = FP.Zero;
            return division;
        }

        /// <summary>A ready division of the template (HOI4's create_unit): full manpower, the share of its equipment
        /// (start_equipment_factor, free, of the country's newest versions) and experience given, not yet on the map
        /// (Deploy it).</summary>
        public Hoi4Division NewDivision(string tag, string template, FP equipment, FP experience)
        {
            if (!HasTemplate(tag, template) || subUnitData == null) return null;
            var tj = (JObject)templatesByTag[tag][template];
            string key = tag + "/" + template;
            int n = nextNumber.TryGetValue(key, out int v) ? v : ((int?)tj["next_number"] ?? 1);
            nextNumber[key] = n + 1;
            string format = (string)tj["name_format"];
            string name = string.IsNullOrEmpty(format) ? $"{template} {n}" : FormatName(format, n);
            var d = new JObject { ["name"] = name, ["equipment"] = equipment.ToDouble(), ["experience"] = experience.ToDouble() };
            return Build(0, tag, d, template, tj, subUnitData);
        }

        /// <summary>HOI4 name formats: %d / %s the number, %dth an English ordinal (Tools/hoi4_convert.py format_division_name).</summary>
        static string FormatName(string format, int n)
        {
            if (format.Contains("%dth"))
            {
                int h = n % 100, l = n % 10;
                string suffix = h >= 11 && h <= 13 ? "th" : l == 1 ? "st" : l == 2 ? "nd" : l == 3 ? "rd" : "th";
                format = format.Replace("%dth", n + suffix);
            }
            return format.Replace("%d", n.ToString()).Replace("%s", n.ToString());
        }

        /// <summary>Put a trained division on the map: an engine unit of its main type in the province, then it
        /// counts as a division (combat, plans, supply). Returns the unit id, 0 when the unit couldn't be made.</summary>
        public ushort Deploy(Hoi4Division division, ushort province, ushort country)
        {
            var gameState = Engine.ArchonEngine.Instance?.GameState;
            var unitTypes = StarterKit.Initializer.Instance?.UnitSystem;
            if (division == null || gameState == null || unitTypes == null || !gameState.Provinces.HasProvince(province)) return 0;
            var unitType = unitTypes.GetUnitType(division.MainType) ?? unitTypes.GetUnitType("infantry");
            if (unitType == null) return 0;
            ushort unitId = gameState.Units.CreateUnit(province, country, unitType.ID);
            if (unitId == 0) return 0;
            division.UnitId = unitId;
            divisions[unitId] = division;
            RefreshStats(division); // technologies researched while it trained
            return unitId;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            if (Instance != null) return;
            var go = new GameObject("Hoi4Divisions");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Divisions>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            Hoi4.SaveLoad.Hoi4Saves.Loaded -= OnLoaded;
            if (Hoi4.Research.Hoi4Research.Instance != null) Hoi4.Research.Hoi4Research.Instance.Researched -= OnResearched;
        }

        // per country the sub-units a technology unlocked that still lack their equipment
        readonly Dictionary<string, List<string>> waitingSubUnits = new Dictionary<string, List<string>>();

        /// <summary>
        /// A researched technology's enable_subunits join the country's division designer (and the army AI's choice,
        /// which reads the same list), as its 1936 ones do (Tools/hoi4_convert.py): a land designer sub-unit, once
        /// every equipment archetype it needs is buildable, stockpiled or unlocked by a technology it knows (rocket
        /// artillery comes with its own equipment technology). One still lacking equipment waits and is checked again
        /// at each of the country's later technologies. `units` `subunit` notes.
        /// </summary>
        void UnlockSubUnits(ushort country, Hoi4.Research.TechDef tech)
        {
            var gs = Engine.ArchonEngine.Instance?.GameState;
            string tag = gs?.Countries.GetCountryTag(country);
            if (tag == null || !subUnitsByTag.TryGetValue(tag, out var list)) return; // no army (no designer)
            if (!waitingSubUnits.TryGetValue(tag, out var waiting)) waitingSubUnits[tag] = waiting = new List<string>();
            foreach (string sub in tech.SubUnits)
                if (!list.Contains(sub) && !waiting.Contains(sub) && !sub.StartsWith("hq_")
                    && SubUnit(sub) is JObject su && ((bool?)su["land"] ?? false))
                    waiting.Add(sub);
            for (int i = 0; i < waiting.Count; i++)
            {
                string sub = waiting[i];
                if (!HasEquipmentFor(country, sub)) continue;
                int at = list.BinarySearch(sub, System.StringComparer.Ordinal);
                list.Insert(at < 0 ? ~at : at, sub); // sorted, as the converter writes them
                waiting.RemoveAt(i--);
                Core.Recording.SessionRecorder.Note("units", "subunit", country, 0, 0, 0, $"{sub} ({tech.Id})");
            }
        }

        /// <summary>Every equipment archetype the sub-unit needs is buildable, in the stockpile, or unlocked by a
        /// technology the country knows.</summary>
        bool HasEquipmentFor(ushort country, string sub)
        {
            if (!(SubUnit(sub)?["need"] is JObject need)) return true;
            var production = Hoi4.Production.Hoi4Production.Instance;
            var equipment = Hoi4Equipment.Instance;
            var research = Hoi4.Research.Hoi4Research.Instance;
            foreach (var n in need.Properties())
            {
                if (!archetypeIndex.TryGetValue(n.Name, out int a)) return false;
                if (production != null && production.TryGetBuildable(country, a, out _)) continue;
                if (equipment != null && equipment.Stock(country, a) > FP.Zero) continue;
                bool unlocked = false;
                if (research != null)
                    foreach (var t in research.Technologies)
                    {
                        if (!research.Known(country, t.Index)) continue;
                        foreach (string e in Hoi4.Production.Hoi4EquipmentCatalog.Unlocks(t.Id)) // tank chassis: their designs
                            if (Hoi4.Production.Hoi4EquipmentCatalog.Get(e)?.Archetype == n.Name) { unlocked = true; break; }
                        if (unlocked) break;
                    }
                if (!unlocked) return false;
            }
            return true;
        }

        /// <summary>Once research is up, every division takes its country's technology bonuses (the 1936 ones: German
        /// artillery has interwar artillery's +10%), then each researched technology with unit bonuses refreshes its
        /// country's divisions.</summary>
        IEnumerator FollowResearch()
        {
            while (Hoi4.Research.Hoi4Research.Instance == null || !Hoi4.Research.Hoi4Research.Instance.IsReady) yield return null;
            Hoi4UnitBonuses.ClearAll();
            // the equipment bonuses each country starts with: what its equipment so far was made with
            var gs = Engine.ArchonEngine.Instance?.GameState;
            if (gs != null) Hoi4.Production.Hoi4EquipmentBonuses.InitAll(gs);
            foreach (var d in divisions.Values) RefreshStats(d);
            Hoi4.Research.Hoi4Research.Instance.Researched += OnResearched;
            // an idea with equipment bonuses taken or removed (an industrial concern)
            Hoi4.Modifiers.Hoi4Modifiers.Changed += Hoi4.Production.Hoi4EquipmentBonuses.OnModifiersChanged;
        }

        void OnResearched(ushort country, int tech)
        {
            var t = Hoi4.Research.Hoi4Research.Instance?.Tech(tech);
            if (t == null) return;
            UnlockSubUnits(country, t);
            if (t.Bonuses == null) return;
            BonusesChanged(country, "tech_bonus", t.Id);
        }

        /// <summary>The country's unit bonuses changed (a technology, a doctrine): its divisions in the field work
        /// out their stats again (Hoi4UnitBonuses); those in training refresh when they deploy.</summary>
        public void BonusesChanged(ushort country, string kind, string why)
        {
            Hoi4UnitBonuses.Clear(country);
            var gs = Engine.ArchonEngine.Instance?.GameState;
            string tag = gs?.Countries.GetCountryTag(country);
            if (tag == null) return;
            int n = 0;
            FP before = FP.Zero, after = FP.Zero;
            var ids = new List<ushort>(divisions.Keys);
            ids.Sort();
            foreach (ushort id in ids)
            {
                var d = divisions[id];
                if (d.Tag != tag) continue;
                before += d.SoftAttack;
                RefreshStats(d);
                after += d.SoftAttack;
                n++;
            }
            if (n > 0)
                Core.Recording.SessionRecorder.Note("units", kind, country, 0, 0, 0,
                    $"{why}: {n} divisions, soft attack {before.ToFloat():0} -> {after.ToFloat():0}");
        }

        IEnumerator Start()
        {
            // Wait for the StarterKit: it creates the unit system and loads the unit types
            while (StarterKit.Initializer.Instance == null || !StarterKit.Initializer.Instance.IsInitialized)
                yield return null;

            var gameState = Engine.ArchonEngine.Instance != null ? Engine.ArchonEngine.Instance.GameState : null;
            var unitTypes = StarterKit.Initializer.Instance.UnitSystem;
            if (gameState == null || gameState.Units == null || unitTypes == null)
            {
                ArchonLogger.LogWarning("Hoi4Divisions: game state or unit system missing, no armies spawned", "game_units");
                yield break;
            }
            Hoi4.SaveLoad.Hoi4Saves.Register("divisions", SaveVersion, SaveSection, LoadSection,
                missing: () => ArchonLogger.LogWarning("Hoi4Divisions: the save has no divisions section; the divisions of the game before are kept", "game_units"));
            Hoi4.SaveLoad.Hoi4Saves.Loaded += OnLoaded;
            if (gameState.Units.GetUnitCount() > 0)
                yield break; // units already exist (loaded save)

            string path = DataFileResolver.Resolve(OobFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Divisions: {OobFile} not found (rerun Tools/hoi4_convert.py)", "game_units");
                yield break;
            }

            JObject root;
            try
            {
                root = Json5Loader.LoadJson5File(path);
            }
            catch (System.Exception e)
            {
                ArchonLogger.LogError($"Hoi4Divisions: failed to read {path}: {e.Message}", "game_units");
                yield break;
            }

            var subUnits = root["sub_units"] as JObject;
            var countries = root["countries"] as JObject;
            if (subUnits == null || countries == null)
                yield break;
            subUnitData = subUnits;
            if (root["sub_unit_groups"] is JObject groups)
                foreach (var g in groups.Properties()) groupNames[g.Name] = (string)g.Value;

            var archetypes = new SortedSet<string>(System.StringComparer.Ordinal);
            foreach (var s in subUnits.Properties())
                if (s.Value["need"] is JObject need)
                    foreach (var a in need.Properties()) archetypes.Add(a.Name);
            Archetypes = archetypes.ToArray();
            archetypeIndex = new Dictionary<string, int>();
            for (int i = 0; i < Archetypes.Length; i++) archetypeIndex[Archetypes[i]] = i;

            Hoi4.Production.Hoi4EquipmentCatalog.EnsureLoaded();
            fallbackEquipment = new Hoi4.Production.Hoi4EquipmentCatalog.Entry[Archetypes.Length];
            if (root["archetype_stats"] is JObject archStats)
                for (int i = 0; i < Archetypes.Length; i++)
                    if (archStats[Archetypes[i]] is JObject st)
                        fallbackEquipment[i] = Hoi4.Production.Hoi4EquipmentCatalog.Entry.FromStats(Archetypes[i], Archetypes[i], st);
            startVersions.Clear();
            foreach (var country in countries.Properties())
            {
                var start = new Hoi4.Production.Hoi4EquipmentCatalog.Entry[Archetypes.Length];
                var eq = country.Value["equipment"] as JObject;
                var held = country.Value["start_versions"] as JObject; // tanks: the design its divisions hold
                for (int i = 0; i < Archetypes.Length; i++)
                    start[i] = Hoi4.Production.Hoi4EquipmentCatalog.Get((string)held?[Archetypes[i]])
                               ?? Hoi4.Production.Hoi4EquipmentCatalog.Get((string)eq?[Archetypes[i]]?["equipment"])
                               ?? Hoi4.Production.Hoi4EquipmentCatalog.Oldest(Archetypes[i]); // none buildable (Finland's light tanks): the oldest design
                startVersions[country.Name] = start;
            }

            int created = 0, skipped = 0;
            var missingTags = new List<string>();
            foreach (var country in countries.Properties())
            {
                string tag = country.Name;
                ushort countryId = gameState.Countries.GetCountryIdFromTag(tag);
                if (countryId == 0)
                {
                    missingTags.Add(tag);
                    continue;
                }

                var templates = country.Value["templates"] as JObject;
                var list = country.Value["divisions"] as JArray;
                if (templates == null || list == null) continue;
                templatesByTag[tag] = templates;
                subUnitsByTag[tag] = (country.Value["sub_units"] as JArray)?.Select(x => (string)x).ToList() ?? new List<string>();

                foreach (var d in list)
                {
                    string templateName = (string)d["template"];
                    var template = templates[templateName] as JObject;
                    ushort province = (ushort)(int)d["location"];
                    if (template == null || !gameState.Provinces.HasProvince(province))
                    {
                        skipped++;
                        continue;
                    }

                    string main = (string)template["main"];
                    var unitType = unitTypes.GetUnitType(main) ?? unitTypes.GetUnitType("infantry");
                    if (unitType == null)
                    {
                        skipped++;
                        continue;
                    }

                    ushort unitId = gameState.Units.CreateUnit(province, countryId, unitType.ID);
                    if (unitId == 0)
                    {
                        skipped++;
                        continue;
                    }

                    var division = Build(unitId, tag, d, templateName, template, subUnits);
                    divisions[unitId] = division;
                    created++;
                }
            }

            IsLoaded = true;
            StartCoroutine(FollowResearch());
            ArchonLogger.Log($"Hoi4Divisions: spawned {created} divisions in {countries.Count - missingTags.Count} countries" +
                             (skipped > 0 ? $", skipped {skipped}" : "") +
                             (missingTags.Count > 0 ? $", unknown tags: {string.Join(", ", missingTags)}" : ""), "game_units");
        }

        /// <summary>A number from the data as fixed point (parsed as a double, which is exact and the same
        /// everywhere, then converted once; no float arithmetic on the way).</summary>
        static FP Num(JToken t) => t != null && t.Type != JTokenType.Null ? FP.FromDouble((double)t) : FP.Zero;
        static FP Val(JObject s, string key) => Num(s[key]);

        static readonly FP P3 = FP.FromFraction(3, 10), P4 = FP.FromFraction(4, 10), P6 = FP.FromFraction(6, 10), P7 = FP.FromFraction(7, 10);

        static Dictionary<string, int> archetypeIndex = new Dictionary<string, int>();
        // per country the version of each archetype its 1936 divisions and stockpile hold (its newest buildable)
        static readonly Dictionary<string, Hoi4.Production.Hoi4EquipmentCatalog.Entry[]> startVersions = new Dictionary<string, Hoi4.Production.Hoi4EquipmentCatalog.Entry[]>();
        // per archetype its newest 1936 design's stats: for archetypes no catalogue version covers (special projects)
        static Hoi4.Production.Hoi4EquipmentCatalog.Entry[] fallbackEquipment = new Hoi4.Production.Hoi4EquipmentCatalog.Entry[0];

        /// <summary>The version of an archetype the country started with (its newest buildable in 1936), null when
        /// none is known.</summary>
        public static Hoi4.Production.Hoi4EquipmentCatalog.Entry StartVersion(string tag, int archetype) =>
            tag != null && startVersions.TryGetValue(tag, out var v) && archetype >= 0 && archetype < v.Length ? v[archetype] : null;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            startVersions.Clear();
            fallbackEquipment = new Hoi4.Production.Hoi4EquipmentCatalog.Entry[0];
        }

        /// <summary>
        /// A division's attack, defence, breakthrough, hardness, armour, piercing and reliability from the equipment
        /// versions it holds, and its organisation and terrain modifiers, with its country's technologies: per
        /// archetype the versions' stats weighted by amount (no version held: its country's start version, else the
        /// archetype's 1936 design); per sub-unit its equipment's sum x (1 + its own factor + its technology bonuses,
        /// Hoi4UnitBonuses) for attack and defence, the highest hardness, the highest armour and piercing x (1 + own +
        /// technologies), the average reliability, its max_organisation + technologies; per division the sub-units'
        /// sums, hardness, reliability and organisation averaged, armour 30% best + 70% average, piercing 40% best +
        /// 60% average, terrain modifiers the template's plus the technologies' (battalions averaged, support companies
        /// in full), plus its army's commanders' terrain and unit bonuses (Hoi4CommanderEffects: Panzer Leader +16% armour
        /// attack, Hill Fighter +10% in hills). Without technologies and commanders and on the 1936 designs this is
        /// exactly Sum's template numbers.
        /// </summary>
        struct EquipmentStats
        {
            public bool Known, HasReliability;
            public FP Soft, Hard, Defense, Breakthrough, Hardness, Armor, Piercing, Reliability;
        }

        // RefreshStats' equipment of each archetype for the division at hand (stamp: which division); the simulation
        // runs on one thread
        static EquipmentStats[] eqCache = new EquipmentStats[0];
        static int[] eqStamp = new int[0];
        static int stamp;
        static ushort eqCountry;   // RefreshStats' division's country: its equipment bonuses (Hoi4EquipmentBonuses)

        /// <summary>An equipment's stats with the country's equipment bonuses (soft_attack 0.05: x 1.05), weight w.</summary>
        static void AddEquipment(ref EquipmentStats st, Hoi4.Production.Hoi4EquipmentCatalog.Entry e, FP w)
        {
            var b = Hoi4.Production.Hoi4EquipmentBonuses.For(eqCountry, e);
            FP F(string stat) => b.Count > 0 && b.TryGetValue(stat, out FP v) ? FP.One + v : FP.One;
            st.Soft += e.SoftAttack * F("soft_attack") * w; st.Hard += e.HardAttack * F("hard_attack") * w;
            st.Defense += e.Defense * F("defense") * w; st.Breakthrough += e.Breakthrough * F("breakthrough") * w;
            st.Hardness += e.Hardness * F("hardness") * w; st.Armor += e.ArmorValue * F("armor_value") * w;
            st.Piercing += e.ApAttack * F("ap_attack") * w; st.Reliability += e.Reliability * F("reliability") * w;
            st.HasReliability |= e.HasReliability;
        }

        /// <summary>The equipment stats of an archetype the division holds: its versions weighted by amount, else its
        /// country's start version, else the archetype's 1936 design (Known false: none).</summary>
        static EquipmentStats Equipment(Hoi4Division d, int a)
        {
            if (a < eqStamp.Length && eqStamp[a] == stamp) return eqCache[a];
            var st = new EquipmentStats();
            var mix = d.Versions != null && a < d.Versions.Length ? d.Versions[a] : null;
            if (mix != null && mix.Count > 0)
            {
                st.Known = true;
                for (int i = 0; i < mix.Count; i++)
                {
                    AddEquipment(ref st, mix.Entry(i), mix.Share(i));
                }
            }
            else
            {
                var e = StartVersion(d.Tag, a) ?? (a < fallbackEquipment.Length ? fallbackEquipment[a] : null);
                if (e != null)
                {
                    st.Known = true;
                    AddEquipment(ref st, e, FP.One);
                }
            }
            if (a < eqStamp.Length) { eqStamp[a] = stamp; eqCache[a] = st; }
            return st;
        }

        public static void RefreshStats(Hoi4Division d)
        {
            if (d?.Parts == null || d.Parts.Length == 0) return;
            var gs = Engine.ArchonEngine.Instance?.GameState;
            ushort country = gs != null && d.Tag != null ? gs.Countries.GetCountryIdFromTag(d.Tag) : (ushort)0;
            eqCountry = country;
            FP org = FP.Zero;
            int lines = 0;
            foreach (var p in d.Parts) if (p.Line) lines++;
            Dictionary<string, Hoi4TerrainModifier> terrain = null;
            if (eqStamp.Length != Archetypes.Length) { eqStamp = new int[Archetypes.Length]; eqCache = new EquipmentStats[Archetypes.Length]; }
            stamp++;
            string lastSub = null;
            Hoi4UnitBonuses.Bonus tb = null;
            // the army's commanders (Hoi4CommanderEffects): unit-type and sub-unit bonuses go on the sub-units'
            // factors like technologies', their terrain modifiers on the division's
            var le = Hoi4CommanderEffects.For(d.UnitId);
            Hoi4CommanderEffects.Baked(d.UnitId, le);
            FP la = FP.Zero, ld = FP.Zero, lo = FP.Zero;
            FP soft = FP.Zero, hard = FP.Zero, def = FP.Zero, bt = FP.Zero, hardness = FP.Zero, rel = FP.Zero;
            FP armorMax = FP.Zero, armorSum = FP.Zero, pierceMax = FP.Zero, pierceSum = FP.Zero;
            foreach (var p in d.Parts)
            {
                FP s = FP.Zero, h = FP.Zero, df = FP.Zero, b = FP.Zero, hd = FP.Zero, ar = FP.Zero, ap = FP.Zero, r = FP.Zero;
                int relN = 0;
                foreach (int a in p.Archetypes)
                {
                    var e = Equipment(d, a); // once per archetype a division: its battalions share it
                    if (!e.Known) continue;
                    s += e.Soft; h += e.Hard; df += e.Defense; b += e.Breakthrough;
                    hd = FP.Max(hd, e.Hardness); ar = FP.Max(ar, e.Armor); ap = FP.Max(ap, e.Piercing);
                    if (e.HasReliability) { r += e.Reliability; relN++; }
                }
                if (!ReferenceEquals(p.SubUnit, lastSub))
                {
                    lastSub = p.SubUnit;
                    tb = Hoi4UnitBonuses.For(country, p.SubUnit);
                    Hoi4CommanderEffects.UnitBonus(le, p.SubUnit, out la, out ld, out lo);
                }
                soft += s * (FP.One + p.SoftFactor + tb.SoftAttack + la);
                hard += h * (FP.One + p.HardFactor + tb.HardAttack + la);
                def += df * (FP.One + p.DefenseFactor + tb.Defense + ld);
                bt += b * (FP.One + p.BreakthroughFactor + tb.Breakthrough);
                ar *= FP.One + p.ArmorFactor + tb.Armor;
                ap *= FP.One + p.PiercingFactor + tb.Piercing;
                org += (p.Organisation + tb.Organisation) * (FP.One + lo);
                if (tb.Terrain != null)
                {
                    if (terrain == null) terrain = new Dictionary<string, Hoi4TerrainModifier>(d.BaseTerrain ?? new Dictionary<string, Hoi4TerrainModifier>());
                    FP share = p.Line ? FP.One / System.Math.Max(1, lines) : FP.One;
                    foreach (var kv in tb.Terrain)
                    {
                        terrain.TryGetValue(kv.Key, out var m);
                        m.Attack += kv.Value.Attack * share; m.Defence += kv.Value.Defence * share; m.Movement += kv.Value.Movement * share;
                        terrain[kv.Key] = m;
                    }
                }
                hardness += hd;
                armorMax = FP.Max(armorMax, ar); armorSum += ar;
                pierceMax = FP.Max(pierceMax, ap); pierceSum += ap;
                if (relN > 0) rel += r / relN;
            }
            FP n = FP.FromInt(d.Parts.Length);
            d.SoftAttack = soft; d.HardAttack = hard; d.Defense = def; d.Breakthrough = bt;
            d.Hardness = hardness / n;
            d.Armor = P3 * armorMax + P7 * armorSum / n;
            d.Piercing = P4 * pierceMax + P6 * pierceSum / n;
            d.Reliability = rel / n;
            d.MaxOrganisation = org / n;
            if (d.Organisation > d.MaxOrganisation) d.Organisation = d.MaxOrganisation;
            if (le.Terrain != null)
            {
                if (terrain == null) terrain = new Dictionary<string, Hoi4TerrainModifier>(d.BaseTerrain ?? new Dictionary<string, Hoi4TerrainModifier>());
                foreach (var kv in le.Terrain) // the whole division's: added in full
                {
                    terrain.TryGetValue(kv.Key, out var m);
                    m.Attack += kv.Value.Attack; m.Defence += kv.Value.Defence; m.Movement += kv.Value.Movement;
                    terrain[kv.Key] = m;
                }
            }
            d.Terrain = terrain ?? d.BaseTerrain;
            d.VersionsChanged = false;
        }

        static Hoi4Division Build(ushort unitId, string tag, JToken d, string templateName, JObject template, JObject subUnits)
        {
            var division = new Hoi4Division
            {
                UnitId = unitId,
                Tag = tag,
                Name = (string)d["name"],
                Template = templateName,
                Experience = Num(d["experience"]),
            };
            ApplyStructure(division, template, subUnits);
            FP equipment = FP.Clamp(d["equipment"] != null ? Num(d["equipment"]) : FP.One, FP.Zero, FP.One);
            division.Have = new FP[division.Need.Length];
            for (int i = 0; i < division.Need.Length; i++)
            {
                division.Have[i] = division.Need[i] * equipment; // HOI4 start_equipment_factor
                // of its country's newest version (a real 1936 German division holds infantry equipment I, artillery
                // I, support equipment I: what its technologies unlock)
                var v = StartVersion(tag, i);
                if (division.Have[i] > FP.Zero && v != null) division.Mix(i).Set(v);
            }
            RefreshStats(division);
            division.Men = FP.FromInt(division.Manpower); // HOI4 1936 divisions have their full manpower; equipment is what they lack
            division.Organisation = division.MaxOrganisation;
            division.Strength = division.FullStrength; // = max strength x start_equipment_factor
            return division;
        }

        /// <summary>A division's template-given numbers (sub-unit counts, main type, stats, equipment need and parts)
        /// from its template; what it has (equipment, men, strength, organisation) is left to the caller.</summary>
        static void ApplyStructure(Hoi4Division division, JObject template, JObject subUnits)
        {
            var regiments = template["regiments"]?.Select(x => (string)x).ToList() ?? new List<string>();
            var support = template["support"]?.Select(x => (string)x).ToList() ?? new List<string>();
            var regimental = template["regimental_support"]?.Select(x => (string)x).ToList() ?? new List<string>();
            var st = Sum(regiments, support, regimental, subUnits);
            division.MainType = (string)template["main"] ?? MainOf(regiments, subUnits);
            division.Regiments = regiments.Count;
            division.SupportCompanies = support.Count;
            division.MaxStrength = st.MaxStrength;
            division.Need = st.Need;
            division.Parts = st.Parts;
            division.MaxOrganisation = st.MaxOrganisation;
            division.Recovery = st.Recovery;
            division.SupplyUse = st.SupplyUse;
            division.Weight = st.Weight;
            division.Reliability = st.Reliability;
            division.CombatWidth = st.CombatWidth;
            division.SpeedKmh = st.SpeedKmh;
            division.Manpower = st.Manpower;
            division.SoftAttack = st.SoftAttack; division.HardAttack = st.HardAttack;
            division.Defense = st.Defense; division.Breakthrough = st.Breakthrough;
            division.Hardness = st.Hardness; division.Armor = st.Armor; division.Piercing = st.Piercing;
            division.Terrain = division.BaseTerrain = st.Terrain;
        }

        /// <summary>HOI4 shows a division by its highest-priority battalion (sub-unit `priority`).</summary>
        static string MainOf(List<string> regiments, JObject subUnits)
        {
            string main = null;
            int best = int.MinValue;
            foreach (string r in regiments)
            {
                int p = subUnits[r] is JObject s ? ((int?)s["priority"] ?? 0) : 0;
                if (main == null || p > best) { main = r; best = p; }
            }
            return main ?? "infantry";
        }

        /// <summary>What the sub-units add up to (Hoi4TemplateStats).</summary>
        public Hoi4TemplateStats Stats(IEnumerable<string> regiments, IEnumerable<string> support, IEnumerable<string> regimental) =>
            Sum(regiments.ToList(), support.ToList(), regimental.ToList(), subUnitData ?? new JObject());

        /// <summary>Regimental support companies count like support companies, except for speed (HOI4: they never
        /// affect it). How HOI4 scales them with their brigade's size isn't in the data; they count in full.
        /// Terrain modifiers (per terrain, river and amphibious): the line battalions' averaged, plus each support
        /// company's in full (a 1936 Panzer-Division's amphibious attack, 4 light tanks -0.4, 2 motorized -0.2 and
        /// engineers +0.15, is -0.183: with the -50% amphibious penalty the -68.33% a live HOI4 battle over a strait
        /// shows).</summary>
        static Hoi4TemplateStats Sum(List<string> regiments, List<string> support, List<string> regimental, JObject subUnits)
        {
            var st = new Hoi4TemplateStats { Need = new FP[Archetypes.Length] };
            var parts = new List<Hoi4Division.Part>();
            FP speed = FP.MaxValue, armorMax = FP.Zero, armorSum = FP.Zero, pierceMax = FP.Zero, pierceSum = FP.Zero;
            int index = -1;
            foreach (string name in regiments.Concat(support).Concat(regimental))
            {
                index++;
                if (!(subUnits[name] is JObject s)) continue;
                bool isRegimental = index >= regiments.Count + support.Count;
                var uses = new List<int>();
                if (s["need"] is JObject n)
                    foreach (var a in n.Properties())
                        if (archetypeIndex.TryGetValue(a.Name, out int i))
                        {
                            st.Need[i] += Num(a.Value);
                            uses.Add(i);
                        }
                var f = s["factors"] as JObject;
                parts.Add(new Hoi4Division.Part
                {
                    Weight = Val(s, "max_strength"), Archetypes = uses.ToArray(),
                    SoftFactor = f != null ? Val(f, "soft_attack") : FP.Zero, HardFactor = f != null ? Val(f, "hard_attack") : FP.Zero,
                    DefenseFactor = f != null ? Val(f, "defense") : FP.Zero, BreakthroughFactor = f != null ? Val(f, "breakthrough") : FP.Zero,
                    ArmorFactor = f != null ? Val(f, "armor_value") : FP.Zero, PiercingFactor = f != null ? Val(f, "ap_attack") : FP.Zero,
                    SubUnit = name, Line = index < regiments.Count, Organisation = Val(s, "max_organisation"),
                });
                st.MaxStrength += Val(s, "max_strength");
                st.MaxOrganisation += Val(s, "max_organisation");
                st.Recovery += Val(s, "recovery");
                st.Recon += Val(s, "recon");
                st.Suppression += Val(s, "suppression");
                st.Weight += Val(s, "weight");
                st.SupplyUse += Val(s, "supply_use");
                st.Reliability += Val(s, "reliability");
                st.Initiative += Val(s, "initiative");
                st.Entrenchment += Val(s, "entrenchment");
                st.Manpower += (int?)s["manpower"] ?? 0;
                st.TrainingDays = System.Math.Max(st.TrainingDays, (int?)s["training_time"] ?? 0);
                if (!isRegimental && ((bool?)s["affects_speed"] ?? true)) speed = FP.Min(speed, Val(s, "speed"));
                st.SoftAttack += Val(s, "soft_attack"); st.HardAttack += Val(s, "hard_attack");
                st.AirAttack += Val(s, "air_attack");
                st.Defense += Val(s, "defense"); st.Breakthrough += Val(s, "breakthrough");
                st.Hardness += Val(s, "hardness");
                armorMax = FP.Max(armorMax, Val(s, "armor")); armorSum += Val(s, "armor");
                pierceMax = FP.Max(pierceMax, Val(s, "piercing")); pierceSum += Val(s, "piercing");
                st.Count++;
            }
            var terrain = new SortedDictionary<string, Hoi4TerrainModifier>(System.StringComparer.Ordinal);
            void AddTerrain(JObject s, FP scale)
            {
                if (!(s["terrain"] is JObject mods)) return;
                foreach (var m in mods.Properties())
                {
                    if (!(m.Value is JObject v)) continue;
                    terrain.TryGetValue(m.Name, out var t);
                    t.Attack += Num(v["attack"]) * scale;
                    t.Defence += Num(v["defence"]) * scale;
                    t.Movement += Num(v["movement"]) * scale;
                    terrain[m.Name] = t;
                }
            }
            int lineCount = 0;
            foreach (string name in regiments)
                if (subUnits[name] is JObject s) { st.CombatWidth += Val(s, "combat_width"); lineCount++; }
            if (lineCount > 0)
            {
                FP share = FP.One / lineCount;
                foreach (string name in regiments) if (subUnits[name] is JObject s) AddTerrain(s, share);
            }
            foreach (string name in support.Concat(regimental))
                if (subUnits[name] is JObject s) AddTerrain(s, FP.One);
            st.Terrain = new Dictionary<string, Hoi4TerrainModifier>(terrain);
            st.Parts = parts.ToArray();
            st.SpeedKmh = speed == FP.MaxValue ? FP.FromInt(4) : speed;
            if (st.Count > 0)
            {
                FP n = FP.FromInt(st.Count);
                st.MaxOrganisation /= n; st.Recovery /= n; st.Reliability /= n; st.Initiative /= n; st.Hardness /= n;
                st.Armor = P3 * armorMax + P7 * armorSum / n;
                st.Piercing = P4 * pierceMax + P6 * pierceSum / n;
            }
            return st;
        }

        // ---- save and load (Docs/save-load.md) -------------------------------------------------------------

        const int SaveVersion = 1;

        // read divisions whose equipment versions wait for the catalogue (designs made in play load in their own
        // section, maybe after this one): resolved, and the divisions' stats rebuilt, once every section has loaded
        static readonly List<(Hoi4Division d, int archetype, byte[] bytes)> pendingMixes = new List<(Hoi4Division, int, byte[])>();
        static readonly List<Hoi4Division> readDivisions = new List<Hoi4Division>();

        /// <summary>Section "divisions": the templates of every country (the 1936 ones and those designed in play,
        /// with their priorities), the sub-units each may use and those waiting for equipment, the division numbering,
        /// and every division on the map (WriteDivision). What a division's template gives it (stats, need, parts) is
        /// built again from the template; its stats with technologies and commanders are refreshed after the load.</summary>
        void SaveSection(BinaryWriter w)
        {
            var tags = new List<string>(templatesByTag.Keys);
            tags.Sort(System.StringComparer.Ordinal);
            w.Write(tags.Count);
            foreach (string tag in tags)
            {
                w.Write(tag);
                w.Write(templatesByTag[tag].ToString(Newtonsoft.Json.Formatting.None)); // property order kept: the list's order
            }
            w.WriteMap(subUnitsByTag, Hoi4.SaveLoad.Hoi4SaveIO.Str, (ww, l) => ww.WriteStrings(l));
            w.WriteMap(waitingSubUnits, Hoi4.SaveLoad.Hoi4SaveIO.Str, (ww, l) => ww.WriteStrings(l));
            w.WriteMap(templatePriority, Hoi4.SaveLoad.Hoi4SaveIO.Str, Hoi4.SaveLoad.Hoi4SaveIO.I32);
            w.WriteMap(nextNumber, Hoi4.SaveLoad.Hoi4SaveIO.Str, Hoi4.SaveLoad.Hoi4SaveIO.I32);
            var ids = new List<ushort>(divisions.Keys);
            ids.Sort();
            w.Write(ids.Count);
            foreach (ushort id in ids) WriteDivision(w, divisions[id], inlineStructure: !HasTemplate(divisions[id].Tag, divisions[id].Template));
        }

        void LoadSection(BinaryReader r, int version)
        {
            templatesByTag.Clear();
            int nt = r.ReadInt32();
            for (int i = 0; i < nt; i++)
            {
                string tag = r.ReadString();
                templatesByTag[tag] = ParseObject(r.ReadString());
            }
            r.ReadMap(subUnitsByTag, Hoi4.SaveLoad.Hoi4SaveIO.ReadStr, rr => rr.ReadStrings());
            r.ReadMap(waitingSubUnits, Hoi4.SaveLoad.Hoi4SaveIO.ReadStr, rr => rr.ReadStrings());
            r.ReadMap(templatePriority, Hoi4.SaveLoad.Hoi4SaveIO.ReadStr, Hoi4.SaveLoad.Hoi4SaveIO.ReadI32);
            r.ReadMap(nextNumber, Hoi4.SaveLoad.Hoi4SaveIO.ReadStr, Hoi4.SaveLoad.Hoi4SaveIO.ReadI32);
            foreach (var kv in templatesByTag) // sub-units no longer in the data: their templates lose them
                foreach (var t in kv.Value.Properties())
                    foreach (string key in new[] { "regiments", "support", "regimental_support" })
                        if (t.Value[key] is JArray arr)
                            foreach (var s in arr)
                                if (SubUnit((string)s) == null)
                                    ArchonLogger.LogWarning($"Hoi4Divisions: {kv.Key}'s template {t.Name} has {(string)s}, no longer a sub-unit (left out)", "game_units");
            divisions.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var d = ReadDivision(r);
                if (d != null && d.UnitId != 0) divisions[d.UnitId] = d;
            }
        }

        static JObject ParseObject(string json)
        {
            using (var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(json)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None })
                return JObject.Load(reader);
        }

        /// <summary>One division's own state: unit id, country tag, name, template, strength, men, organisation,
        /// experience, planning, entrenchment, the equipment it holds per archetype and which versions (by name). Its
        /// structure comes from its template when it is read, or, with inlineStructure, from its sub-units written here
        /// (a division whose template a section of its own may not have loaded yet: divisions in training). Public for
        /// the systems that hold divisions not on the map (Hoi4Deployment's lines). Read with ReadDivision.</summary>
        public void WriteDivision(BinaryWriter w, Hoi4Division d, bool inlineStructure)
        {
            w.Write(d.UnitId);
            w.WriteStr(d.Tag);
            w.WriteStr(d.Name);
            w.WriteStr(d.Template);
            w.Write(inlineStructure);
            if (inlineStructure)
            {
                // from its parts: battalions, then support companies, then regimental support (HOI4's order)
                var regiments = new List<string>();
                var others = new List<string>();
                if (d.Parts != null)
                    foreach (var p in d.Parts) (p.Line ? regiments : others).Add(p.SubUnit);
                int support = System.Math.Min(d.SupportCompanies, others.Count);
                w.WriteStrings(regiments);
                w.WriteStrings(others.GetRange(0, support));
                w.WriteStrings(others.GetRange(support, others.Count - support));
                w.WriteStr(d.MainType);
            }
            w.WriteFP(d.Strength); w.WriteFP(d.Men); w.WriteFP(d.Organisation); w.WriteFP(d.Experience);
            w.WriteFP(d.Planning); w.WriteFP(d.Entrenchment);
            int held = 0;
            if (d.Have != null) foreach (FP v in d.Have) if (v != FP.Zero) held++;
            w.Write(held);
            if (d.Have != null)
                for (int a = 0; a < d.Have.Length; a++)
                    if (d.Have[a] != FP.Zero) { w.Write(a < Archetypes.Length ? Archetypes[a] : ""); w.WriteFP(d.Have[a]); }
            int mixes = 0;
            if (d.Versions != null) foreach (var m in d.Versions) if (m != null && m.Count > 0) mixes++;
            w.Write(mixes);
            if (d.Versions != null)
                for (int a = 0; a < d.Versions.Length; a++)
                {
                    var m = d.Versions[a];
                    if (m == null || m.Count == 0) continue;
                    w.Write(a < Archetypes.Length ? Archetypes[a] : "");
                    // the mix's own format, length first: read back after every section has loaded (OnLoaded)
                    using (var ms = new MemoryStream())
                    {
                        using (var mw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true)) m.Write(mw);
                        var bytes = ms.ToArray();
                        w.Write(bytes.Length);
                        w.Write(bytes);
                    }
                }
        }

        /// <summary>A division WriteDivision wrote (null when its structure can't be built: a template gone, logged).
        /// Its equipment versions are filled in, and its stats refreshed, once every section has loaded.</summary>
        public Hoi4Division ReadDivision(BinaryReader r)
        {
            var d = new Hoi4Division { UnitId = r.ReadUInt16(), Tag = r.ReadString(), Name = r.ReadString(), Template = r.ReadString() };
            JObject tj = null;
            if (r.ReadBoolean())
            {
                var regiments = r.ReadStrings();
                var support = r.ReadStrings();
                var regimental = r.ReadStrings();
                string main = r.ReadString();
                tj = new JObject
                {
                    ["regiments"] = new JArray(regiments), ["support"] = new JArray(support),
                    ["regimental_support"] = new JArray(regimental), ["main"] = main,
                };
            }
            else if (HasTemplate(d.Tag, d.Template)) tj = (JObject)templatesByTag[d.Tag][d.Template];
            d.Strength = r.ReadFP(); d.Men = r.ReadFP(); d.Organisation = r.ReadFP(); d.Experience = r.ReadFP();
            d.Planning = r.ReadFP(); d.Entrenchment = r.ReadFP();
            var have = new List<(string, FP)>();
            int nh = r.ReadInt32();
            for (int i = 0; i < nh; i++) have.Add((r.ReadString(), r.ReadFP()));
            var mixes = new List<(string archetype, byte[] bytes)>();
            int nm = r.ReadInt32();
            for (int i = 0; i < nm; i++)
            {
                string archetype = r.ReadString();
                mixes.Add((archetype, r.ReadBytes(r.ReadInt32())));
            }
            if (tj == null || subUnitData == null)
            {
                ArchonLogger.LogWarning($"Hoi4Divisions: the save's division {d.UnitId} ({d.Tag} {d.Name}) has no template {d.Template}: left out", "game_units");
                return null;
            }
            ApplyStructure(d, tj, subUnitData);
            d.Have = new FP[d.Need.Length];
            foreach (var (name, amount) in have)
            {
                if (archetypeIndex.TryGetValue(name, out int a) && a < d.Have.Length) d.Have[a] = amount;
                else ArchonLogger.LogWarning($"Hoi4Divisions: the save's equipment {name} of division {d.UnitId} is no longer an archetype (left out)", "game_units");
            }
            foreach (var (archetype, bytes) in mixes)
                if (archetypeIndex.TryGetValue(archetype, out int a) && a < d.Need.Length) pendingMixes.Add((d, a, bytes));
            readDivisions.Add(d);
            return d;
        }

        /// <summary>After every section has loaded: the divisions' equipment versions (the catalogue's designs made in
        /// play are back now), then every division's stats from its equipment, technologies, doctrines and commanders
        /// (the caches they come from dropped first).</summary>
        void OnLoaded()
        {
            foreach (var (d, a, bytes) in pendingMixes)
                using (var mr = new BinaryReader(new MemoryStream(bytes)))
                {
                    int dropped = d.Mix(a).Read(mr);
                    if (dropped > 0)
                        ArchonLogger.LogWarning($"Hoi4Divisions: {dropped} of the save's {Archetypes[a]} versions of division {d.UnitId} are no longer in the catalogue (left out)", "game_units");
                }
            pendingMixes.Clear();
            Hoi4UnitBonuses.DropCache();
            Hoi4CommanderEffects.DropCaches();
            var ids = new List<ushort>(divisions.Keys);
            ids.Sort();
            foreach (ushort id in ids) RefreshStats(divisions[id]);
            foreach (var d in readDivisions) if (d.UnitId == 0 || !divisions.ContainsKey(d.UnitId)) RefreshStats(d); // in training
            readDivisions.Clear();
            Hoi4UnitCounters.Instance?.MarkDirty();
        }
    }
}
