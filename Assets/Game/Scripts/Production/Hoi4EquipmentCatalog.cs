using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Core;
using Core.Modding;
using Hoi4.SaveLoad;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Production
{
    /// <summary>
    /// GAME: every buildable land equipment research can unlock (common/hoi4_equipment.json5, converter
    /// write_equipment_catalog): archetype, parent, year, build cost, combat stats, names and pictures, and which
    /// technologies unlock what. Also HOI4's production efficiency retention when a line changes equipment.
    /// Tanks are designs (No Step Back): each country's history and default designs come from the file ("GER:Panzer
    /// II": chassis type, family, parent chassis, modules, upgrades), the AI's new ones are registered at runtime
    /// (Hoi4TankDesigns); the fixed tank designs (light_tank_equipment_N) are Legacy, only names and pictures.
    /// Variants (Hoi4EquipmentVariants) are entries made during the game too: VariantOf names the file equipment they
    /// upgrade, Levels their upgrade levels. The file's `upgrades` block has the upgrades (UpgradeDef) and an
    /// equipment's own list says which ones a variant of it can have (armoured cars, mechanized).
    /// </summary>
    public static class Hoi4EquipmentCatalog
    {
        const string File_ = "common/hoi4_equipment.json5";
        const string PictureDir = "gfx/interface/production/equipment/";

        public sealed class Entry
        {
            public string Name;            // infantry_equipment_2
            public string Archetype;       // infantry_equipment
            public string Parent;          // infantry_equipment_1 (null: none)
            public int Year;
            public FP Cost;                // build_cost_ic
            public string General, ArchetypeName, Sprite;
            public readonly Dictionary<string, FP> Stats = new Dictionary<string, FP>();
            /// <summary>What each factory building it uses (steel 2). Shown only: resources are not modelled.</summary>
            public readonly Dictionary<string, int> Resources = new Dictionary<string, int>();
            public int Order;              // tank designs: creation order (a later design of the same chassis is newer)
            public string Chassis, Family, ChassisParent; // tank designs: light_tank_chassis_2, its base tier, its parent
            public bool Legacy, Obsolete;  // a fixed tank design (no longer built) / a history design marked obsolete
            public string LegacyOf;        // tank designs: the fixed design of their chassis (names, pictures)
            public string Owner;           // tank designs: the country that made it
            public Hoi4TankDesigns.Design Design; // tank designs: type, modules, upgrades
            public bool IsDesign => Chassis != null;
            public string[] Upgrades = System.Array.Empty<string>(); // the upgrades a variant of it can have
            public string VariantOf;       // variants: the file equipment they upgrade
            public int[] Levels;           // variants: a level per upgrade of Upgrades
            public string DisplayName;     // variants: the name the country gave it
            public FP Speed => Stats.TryGetValue("maximum_speed", out var v) ? v : FP.Zero;
            // the combat stats a division takes from it (Hoi4Divisions.RefreshStats)
            public FP SoftAttack, HardAttack, Defense, Breakthrough, Hardness, ArmorValue, ApAttack, Reliability;
            public bool HasReliability;

            /// <summary>Fill the combat fields from Stats.</summary>
            public Entry Resolve()
            {
                FP S(string k) => Stats.TryGetValue(k, out var v) ? v : FP.Zero;
                SoftAttack = S("soft_attack"); HardAttack = S("hard_attack"); Defense = S("defense");
                Breakthrough = S("breakthrough"); Hardness = S("hardness"); ArmorValue = S("armor_value");
                ApAttack = S("ap_attack"); Reliability = S("reliability");
                HasReliability = Stats.ContainsKey("reliability");
                return this;
            }

            /// <summary>An entry of the stats in a JSON object ({"soft_attack": 3, ...}).</summary>
            public static Entry FromStats(string name, string archetype, JObject stats)
            {
                var e = new Entry { Name = name, Archetype = archetype, General = name };
                if (stats != null) foreach (var s in stats.Properties()) e.Stats[s.Name] = FP.FromDouble((double)s.Value);
                return e.Resolve();
            }
        }

        /// <summary>An upgrade of the Create Variant window (HOI4's legacy upgrades): each level changes the stats
        /// by a share of the equipment's own value (reliability -0.05: 80% -> 76%). Slot and Line are where HOI4's
        /// window draws it and the line from it to the picture.</summary>
        public sealed class UpgradeDef
        {
            public string Id, Label, Line; // Line: tl, bl, tr, br (the line sprite), null for none
            public int Max, SlotX, SlotY, LineX, LineY;
            public readonly Dictionary<string, FP> Stats = new Dictionary<string, FP>();
        }

        static readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>();
        static readonly Dictionary<string, UpgradeDef> upgrades = new Dictionary<string, UpgradeDef>();
        static readonly Dictionary<string, Dictionary<string, string>> shortNames = new Dictionary<string, Dictionary<string, string>>();
        static readonly Dictionary<string, string[]> unlocks = new Dictionary<string, string[]>();
        static readonly Dictionary<string, Dictionary<string, string>> names = new Dictionary<string, Dictionary<string, string>>();
        static readonly Dictionary<string, Dictionary<string, string>> sprites = new Dictionary<string, Dictionary<string, string>>();
        // HOI4's equipment types by archetype and chassis (artillery_equipment: artillery, infantry), the equipment
        // groups (common/equipment_groups: group -> the archetypes and types it covers), and what each archetype /
        // chassis answers to in an equipment bonus (BonusKeys)
        static readonly Dictionary<string, string[]> types = new Dictionary<string, string[]>();
        static readonly Dictionary<string, string[]> groups = new Dictionary<string, string[]>();
        static readonly Dictionary<string, string[]> bonusKeys = new Dictionary<string, string[]>();
        static readonly HashSet<string> unlockable = new HashSet<string>();   // equipment some technology unlocks
        // made in play (saved, section "equipment_catalog"): the entries registered (variants, tank designs), in the
        // order they came, and the names countries gave equipment (tag -> equipment -> name)
        static readonly List<string> runtime = new List<string>();
        static readonly Dictionary<string, Dictionary<string, string>> renamed = new Dictionary<string, Dictionary<string, string>>();

        public static bool IsLoaded { get; private set; }

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            entries.Clear(); unlocks.Clear(); names.Clear(); sprites.Clear(); upgrades.Clear(); shortNames.Clear();
            types.Clear(); groups.Clear(); bonusKeys.Clear(); unlockable.Clear();
            runtime.Clear(); renamed.Clear(); registered = RuntimeOrder;
            IsLoaded = false;
        }

        /// <summary>Load once (divisions and production both need it).</summary>
        public static void EnsureLoaded()
        {
            if (!IsLoaded) Load();
        }

        public static void Load()
        {
            Reset();
            string path = DataFileResolver.Resolve(File_);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4EquipmentCatalog: no {File_} (run Tools/hoi4_convert.py); research unlocks no equipment", "game_production");
                return;
            }
            string text = File.ReadAllText(path);
            var doc = JObject.Parse(text.Substring(text.IndexOf('{'))); // after the comment line
            if (doc["equipment"] is JObject eq)
                foreach (var p in eq.Properties())
                {
                    var o = (JObject)p.Value;
                    var e = new Entry
                    {
                        Name = p.Name, Archetype = (string)o["archetype"], Parent = (string)o["parent"],
                        Year = (int?)o["year"] ?? 0, Cost = FP.FromDouble((double?)o["cost"] ?? 0),
                        General = (string)o["general"] ?? p.Name, ArchetypeName = (string)o["archetype_name"],
                        Sprite = (string)o["sprite"], Order = (int?)o["order"] ?? 0,
                        Chassis = (string)o["chassis"], Family = (string)o["family"], ChassisParent = (string)o["chassis_parent"],
                        Legacy = (bool?)o["legacy"] ?? false, Obsolete = (bool?)o["obsolete"] ?? false, LegacyOf = (string)o["legacy_of"],
                    };
                    if (o["design"] is JObject d)
                    {
                        e.Design = Hoi4TankDesigns.Design.FromJson(d);
                        e.Owner = p.Name.Contains(":") ? p.Name.Substring(0, p.Name.IndexOf(':')) : null;
                    }
                    if (o["upgrades"] is JArray ups)
                    {
                        var list = new List<string>();
                        foreach (var u in ups) list.Add((string)u);
                        e.Upgrades = list.ToArray();
                    }
                    if (o["resources"] is JObject res) foreach (var r in res.Properties()) e.Resources[r.Name] = (int)r.Value;
                    if (o["stats"] is JObject st) foreach (var s in st.Properties()) e.Stats[s.Name] = FP.FromDouble((double)s.Value);
                    if (o["types"] is JArray ts)
                    {
                        var list = ts.ToObject<string[]>();
                        if (e.Archetype != null) types[e.Archetype] = list;
                        if (e.Chassis != null) types[e.Chassis] = list;
                    }
                    entries[p.Name] = e.Resolve();
                }
            if (doc["unlocks"] is JObject un)
                foreach (var p in un.Properties())
                {
                    var list = new List<string>();
                    foreach (var v in (JArray)p.Value) { list.Add((string)v); unlockable.Add((string)v); }
                    unlocks[p.Name] = list.ToArray();
                }
            void PerCountry(JToken t, Dictionary<string, Dictionary<string, string>> into)
            {
                if (!(t is JObject o)) return;
                foreach (var c in o.Properties())
                {
                    var own = new Dictionary<string, string>();
                    foreach (var x in ((JObject)c.Value).Properties()) own[x.Name] = (string)x.Value;
                    into[c.Name] = own;
                }
            }
            PerCountry(doc["names"], names);
            PerCountry(doc["sprites"], sprites);
            PerCountry(doc["short_names"], shortNames);
            if (doc["upgrades"] is JObject defs)
                foreach (var p in defs.Properties())
                {
                    var o = (JObject)p.Value;
                    var u = new UpgradeDef { Id = p.Name, Label = (string)o["name"] ?? p.Name, Max = (int?)o["max"] ?? 5 };
                    if (o["slot"] is JArray slot) { u.SlotX = (int)slot[0]; u.SlotY = (int)slot[1]; }
                    if (o["line"] is JArray line) { u.Line = (string)line[0]; u.LineX = (int)line[1]; u.LineY = (int)line[2]; }
                    if (o["stats"] is JObject st) foreach (var s in st.Properties()) u.Stats[s.Name] = FP.FromDouble((double)s.Value);
                    upgrades[p.Name] = u;
                }
            if (doc["groups"] is JObject gs)
                foreach (var p in gs.Properties()) groups[p.Name] = ((JArray)p.Value).ToObject<string[]>();
            IsLoaded = true;
            ArchonLogger.Log($"Hoi4EquipmentCatalog: {entries.Count} equipment, {unlocks.Count} unlocking technologies", "game_production");
        }

        public static Entry Get(string equipment) => equipment != null && entries.TryGetValue(equipment, out var e) ? e : null;

        /// <summary>Whether a technology unlocks the equipment (infantry_equipment_2): a country without that
        /// technology has not made it yet.</summary>
        public static bool IsUnlockable(string equipment) => equipment != null && unlockable.Contains(equipment);

        /// <summary>What an equipment answers to in an equipment bonus (Hoi4EquipmentBonuses): its archetype, its tank
        /// chassis, their HOI4 types (artillery, armor) and the equipment groups that cover any of those. Variants and
        /// designs made during the game share their archetype's.</summary>
        public static IReadOnlyList<string> BonusKeys(Entry e)
        {
            if (e == null) return System.Array.Empty<string>();
            string id = e.Archetype + "|" + e.Chassis;
            if (bonusKeys.TryGetValue(id, out var keys)) return keys;
            var set = new List<string>();
            void Add(string k) { if (k != null && !set.Contains(k)) set.Add(k); }
            Add(e.Archetype);
            Add(e.Chassis);
            foreach (string k in new[] { e.Archetype, e.Chassis })
                if (k != null && types.TryGetValue(k, out var ts)) foreach (string t in ts) Add(t);
            int own = set.Count;
            var sorted = new List<string>(groups.Keys);
            sorted.Sort(string.CompareOrdinal);
            foreach (string g in sorted)
                foreach (string m in groups[g])
                    if (set.IndexOf(m) >= 0 && set.IndexOf(m) < own) { Add(g); break; }
            return bonusKeys[id] = set.ToArray();
        }

        /// <summary>An upgrade of the Create Variant window, null when the file has none of that name.</summary>
        public static UpgradeDef Upgrade(string id) => id != null && upgrades.TryGetValue(id, out var u) ? u : null;

        /// <summary>The file equipment a variant upgrades; the equipment itself when it is no variant.</summary>
        public static string Root(string equipment) => Get(equipment)?.VariantOf ?? equipment;

        /// <summary>The country's short name ("Sdkfz 222"), else its design name: what a new variant is called.</summary>
        public static string ShortName(string tag, string equipment) =>
            tag != null && renamed.TryGetValue(tag, out var re) && re.ContainsKey(equipment) ? Name(tag, equipment) // the new name is the name
            : tag != null && shortNames.TryGetValue(tag, out var own) && own.TryGetValue(equipment, out var n) ? n : Name(tag, equipment);

        /// <summary>Every entry (no fixed order: sort before anything that must be the same on every machine).</summary>
        public static IEnumerable<Entry> All => entries.Values;

        const int RuntimeOrder = 100000;
        static int registered = RuntimeOrder; // runtime designs come after every file entry

        /// <summary>A design made during the game (Hoi4TankDesigns): it gets the next order, so it is newer than any
        /// other design of its chassis.</summary>
        public static void Register(Entry e)
        {
            e.Order = ++registered;
            entries[e.Name] = e;
            runtime.Add(e.Name);
        }

        /// <summary>The archetype's oldest design (earliest year, then cheapest), null when it has none.</summary>
        public static Entry Oldest(string archetype)
        {
            Entry best = null;
            foreach (var e in entries.Values)
                if (e.Archetype == archetype && !e.Legacy && e.VariantOf == null && (best == null || e.Year < best.Year || (e.Year == best.Year
                        && (e.Cost < best.Cost || (e.Cost == best.Cost && string.CompareOrdinal(e.Name, best.Name) < 0)))))
                    best = e;
            return best;
        }

        /// <summary>The equipment a technology makes buildable (empty: none).</summary>
        public static IReadOnlyList<string> Unlocks(string technology) =>
            technology != null && unlocks.TryGetValue(technology, out var u) ? u : System.Array.Empty<string>();

        /// <summary>Newer: later year, then a later design, then dearer (the converter's start rule).</summary>
        public static bool IsNewer(string candidate, string than)
        {
            var a = Get(candidate);
            // a variant is as old as the equipment it upgrades: research of the same year still replaces it
            var b = Get(a != null && a.VariantOf == null ? Root(than) : than);
            if (a == null) return false;
            if (b == null) return true;
            return Compare(a, b) > 0;
        }

        /// <summary>Order of age: year, then creation order (designs), then cost, then name (the same on every machine).
        /// Positive when A is newer.</summary>
        public static int Compare(Entry a, Entry b)
        {
            if (a.Year != b.Year) return a.Year.CompareTo(b.Year);
            if (a.Order != b.Order) return a.Order.CompareTo(b.Order);
            if (a.Cost != b.Cost) return a.Cost > b.Cost ? 1 : -1;
            return string.CompareOrdinal(b.Name, a.Name);
        }

        /// <summary>The country's design name ("MAS-36"), else the general one.</summary>
        public static string Name(string tag, string equipment) =>
            Get(equipment)?.DisplayName
            ?? (tag != null && renamed.TryGetValue(tag, out var re) && re.TryGetValue(equipment, out var r) ? r : null)
            ?? (tag != null && names.TryGetValue(tag, out var own) && own.TryGetValue(equipment, out var n) ? n : Get(equipment)?.General ?? equipment);

        /// <summary>The country's own name for the equipment ("7,5 cm PaK 40" for Germany's anti_tank_equipment_2): one it
        /// gave it, else its localised one; null when it has neither (the general name is not its own).</summary>
        public static string OwnName(string tag, string equipment) =>
            tag == null || equipment == null ? null
            : renamed.TryGetValue(tag, out var re) && re.TryGetValue(equipment, out var r) ? r
            : names.TryGetValue(tag, out var own) && own.TryGetValue(equipment, out var n) ? n : null;

        /// <summary>The country calls the equipment NAME from now on (RenameEquipmentCommand): its own entry (a
        /// variant, its tank design) takes the name, shared equipment gets it as the country's design name.</summary>
        public static void Rename(string tag, string equipment, string name)
        {
            var e = Get(equipment);
            if (e == null || tag == null) return;
            if (!renamed.TryGetValue(tag, out var own)) renamed[tag] = own = new Dictionary<string, string>();
            own[equipment] = name; // the file's names stay as they are: a load puts them back
            if (e.Owner == tag) e.DisplayName = name;
        }

        /// <summary>The production picture's sprite name (the country's own first), null when none.</summary>
        public static string SpriteName(string tag, string equipment) =>
            equipment == null ? null
            : tag != null && sprites.TryGetValue(tag, out var own) && own.TryGetValue(equipment, out var x) ? x : Get(equipment)?.Sprite;

        /// <summary>The production picture's data-directory path (the country's own first).</summary>
        public static string Picture(string tag, string equipment)
        {
            string s = tag != null && sprites.TryGetValue(tag, out var own) && own.TryGetValue(equipment, out var x) ? x : Get(equipment)?.Sprite;
            return string.IsNullOrEmpty(s) ? null : PictureDir + s + ".png";
        }

        // ---- saves (Docs/save-load.md) ----------------------------------------------------------------------

        // registered as early as possible: divisions, stockpiles and lines name equipment made in play, so its
        // entries must be back before their sections load (sections load in registration order)
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("equipment_catalog", 1, Save, Load, missing: () => { EnsureLoaded(); ClearPlay(); });
        }

        /// <summary>Back to the file's catalogue: the entries made in play gone, no names given.</summary>
        static void ClearPlay()
        {
            foreach (string n in runtime) entries.Remove(n);
            runtime.Clear();
            foreach (var e in entries.Values) e.DisplayName = null; // only a rename gives a file entry one
            renamed.Clear();
            registered = RuntimeOrder;
        }

        static void Save(BinaryWriter w)
        {
            w.Write(registered);
            w.Write(runtime.Count);
            foreach (string n in runtime) WriteEntry(w, entries[n]);
            w.WriteMap(renamed, Hoi4SaveIO.Str, (bw, own) => bw.WriteMap(own, Hoi4SaveIO.Str, Hoi4SaveIO.Str));
        }

        static void Load(BinaryReader r, int version)
        {
            EnsureLoaded();
            ClearPlay();
            int savedRegistered = r.ReadInt32();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                var e = ReadEntry(r);
                if (entries.ContainsKey(e.Name))
                {
                    ArchonLogger.LogWarning($"Hoi4EquipmentCatalog: the save's equipment {e.Name} is now a file entry; the file's kept", "game_production");
                    continue;
                }
                entries[e.Name] = e.Resolve();
                runtime.Add(e.Name);
            }
            registered = savedRegistered;
            var names = new Dictionary<string, Dictionary<string, string>>();
            r.ReadMap(names, Hoi4SaveIO.ReadStr, br => { var own = new Dictionary<string, string>(); br.ReadMap(own, Hoi4SaveIO.ReadStr, Hoi4SaveIO.ReadStr); return own; });
            foreach (var kv in names)
                foreach (var x in kv.Value)
                {
                    if (Get(x.Key) == null)
                    {
                        ArchonLogger.LogWarning($"Hoi4EquipmentCatalog: the save renames {x.Key}, no longer equipment", "game_production");
                        continue;
                    }
                    Rename(kv.Key, x.Key, x.Value);
                }
        }

        static void WriteEntry(BinaryWriter w, Entry e)
        {
            w.Write(e.Name);
            w.WriteNullable(e.Archetype); w.WriteNullable(e.Parent);
            w.Write(e.Year); w.WriteFP(e.Cost);
            w.WriteNullable(e.General); w.WriteNullable(e.ArchetypeName); w.WriteNullable(e.Sprite);
            w.WriteMap(e.Stats, Hoi4SaveIO.Str, Hoi4SaveIO.Fixed);
            w.WriteMap(e.Resources, Hoi4SaveIO.Str, Hoi4SaveIO.I32);
            w.Write(e.Order);
            w.WriteNullable(e.Chassis); w.WriteNullable(e.Family); w.WriteNullable(e.ChassisParent);
            w.Write(e.Legacy); w.Write(e.Obsolete);
            w.WriteNullable(e.LegacyOf); w.WriteNullable(e.Owner);
            w.Write(e.Design != null);
            if (e.Design != null)
            {
                w.WriteStr(e.Design.Type);
                w.Write(e.Design.Modules.Count);
                foreach (var (slot, module) in e.Design.Modules) { w.WriteStr(slot); w.WriteStr(module); }
                w.Write(e.Design.Upgrades.Count);
                foreach (var (upgrade, level) in e.Design.Upgrades) { w.WriteStr(upgrade); w.Write(level); }
            }
            w.WriteStrings(e.Upgrades);
            w.WriteNullable(e.VariantOf);
            w.Write(e.Levels != null);
            if (e.Levels != null) { w.Write(e.Levels.Length); foreach (int l in e.Levels) w.Write(l); }
            w.WriteNullable(e.DisplayName);
        }

        static Entry ReadEntry(BinaryReader r)
        {
            var e = new Entry { Name = r.ReadString() };
            e.Archetype = r.ReadNullable(); e.Parent = r.ReadNullable();
            e.Year = r.ReadInt32(); e.Cost = r.ReadFP();
            e.General = r.ReadNullable(); e.ArchetypeName = r.ReadNullable(); e.Sprite = r.ReadNullable();
            var stats = new Dictionary<string, FP>();
            r.ReadMap(stats, Hoi4SaveIO.ReadStr, Hoi4SaveIO.ReadFixed);
            foreach (var kv in stats) e.Stats[kv.Key] = kv.Value;
            var res = new Dictionary<string, int>();
            r.ReadMap(res, Hoi4SaveIO.ReadStr, Hoi4SaveIO.ReadI32);
            foreach (var kv in res) e.Resources[kv.Key] = kv.Value;
            e.Order = r.ReadInt32();
            e.Chassis = r.ReadNullable(); e.Family = r.ReadNullable(); e.ChassisParent = r.ReadNullable();
            e.Legacy = r.ReadBoolean(); e.Obsolete = r.ReadBoolean();
            e.LegacyOf = r.ReadNullable(); e.Owner = r.ReadNullable();
            if (r.ReadBoolean())
            {
                var d = new Hoi4TankDesigns.Design { Type = r.ReadString() };
                int m = r.ReadInt32();
                for (int i = 0; i < m; i++) d.Modules.Add((r.ReadString(), r.ReadString()));
                int u = r.ReadInt32();
                for (int i = 0; i < u; i++) d.Upgrades.Add((r.ReadString(), r.ReadInt32()));
                e.Design = d;
                if (!Hoi4TankDesigns.IsKnownType(d.Type))
                    ArchonLogger.LogWarning($"Hoi4EquipmentCatalog: the save's design {e.Name} is of {d.Type}, no longer a tank chassis", "game_production");
            }
            e.Upgrades = r.ReadStrings().ToArray();
            e.VariantOf = r.ReadNullable();
            if (r.ReadBoolean())
            {
                int k = r.ReadInt32();
                e.Levels = new int[k];
                for (int i = 0; i < k; i++) e.Levels[i] = r.ReadInt32();
            }
            e.DisplayName = r.ReadNullable();
            return e;
        }

        // ---- retention ----------------------------------------------------------------------------------

        static readonly FP Variant = FP.FromFraction(90, 100);     // ..._VARIANT_CHANGE_FACTOR: another design, same chassis
        static readonly FP Family = FP.FromFraction(70, 100);      // ..._FAMILY_CHANGE_FACTOR: same chassis, other model
        static readonly FP ParentChild = FP.FromFraction(30, 100); // ..._PARENT_CHANGE_FACTOR: direct up/downgrade
        static readonly FP SameArchetype = FP.FromFraction(20, 100); // ..._ARCHETYPE_CHANGE_FACTOR: indirect
        static readonly FP Other = FP.FromFraction(10, 100);       // any other change (wiki)
        static readonly Regex TankModel = new Regex(@"^(\w+?_tank)_(?:\w+_)?equipment_(\d+)$");

        /// <summary>Share of a line's efficiency kept when it switches from one equipment to another, before the
        /// retention bonus (HOI4 BASE_FACTORY_EFFICIENCY_*_CHANGE_FACTOR, wiki "Production efficiency retention").</summary>
        public static FP BaseRetention(string from, string to)
        {
            if (from == to) return FP.One;
            if (Root(from) == Root(to)) return Variant; // a variant and its base, or two variants of one equipment
            from = Root(from); // else a variant changes like the equipment it upgrades
            to = Root(to);
            var a = Get(from);
            var b = Get(to);
            if (a == null || b == null) return Other;
            if (a.IsDesign && b.IsDesign) // tank designs: by chassis
            {
                if (a.Chassis == b.Chassis) return Variant;
                if (a.Family == b.Family) return Family;                 // light tank I -> light tank destroyer I
                if (a.Archetype == b.Archetype)
                    return a.ChassisParent == b.Chassis || b.ChassisParent == a.Chassis ? ParentChild : SameArchetype;
                return Other;
            }
            if (a.Archetype == b.Archetype)
                return a.Parent == to || b.Parent == from ? ParentChild : SameArchetype;
            // tanks: another model of the same chassis (light tank I -> light tank destroyer I)
            var ma = TankModel.Match(from);
            var mb = TankModel.Match(to);
            if (ma.Success && mb.Success && ma.Groups[1].Value == mb.Groups[1].Value && ma.Groups[2].Value == mb.Groups[2].Value)
                return Family;
            return Other;
        }

        /// <summary>Retention with the country's bonus (line_change_production_efficiency_factor): RET + (1 - RET) x
        /// bonus, at most 1. Measured on a real game: a 30% switch with +20% kept 44%, floored at the start
        /// efficiency (Tools/reference: production line switches in the daily country blocks).</summary>
        public static FP Retention(string from, string to, FP bonus)
        {
            FP r = BaseRetention(from, to);
            if (r == Variant) return r; // another variant always loses 10% (wiki): the retention bonus doesn't apply
            return FP.Min(FP.One, r + (FP.One - r) * FP.Max(FP.Zero, bonus));
        }
    }
}
