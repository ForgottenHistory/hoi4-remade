using System.Collections.Generic;
using Hoi4.Research;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: ship designs made in the game (Docs/navy.md, phase 8), with the rules of Tools/hoi4_ships.py (its
    /// docstring has them and their uncertainties; the converter's designs come out the same):
    /// - A design is a hull with a module in each slot: the hull's default modules, then the design's own ("empty"
    ///   clears a slot); a module the hull has no slot for, or an unknown one, is dropped.
    /// - Stats: (hull's + the modules' add_stats) x (1 + the sum of their multiply_stats); an add_average_stats stat
    ///   adds the mean of the modules giving it.
    /// - Ship type: the sub-unit of the hull's archetype with the highest priority whose type is among the design's
    ///   (the hull's, plus each module's add_equipment_type) and, when it lists modules (battleship and battlecruiser
    ///   armour), that has one of them.
    /// - What a country may use: hulls and modules its technologies unlock (common/technologies' enable_equipments
    ///   and enable_equipment_modules), plus modules no technology or special project unlocks. A design made by a
    ///   script (create_equipment_variant) needs none of them, as in HOI4.
    /// Designs made in play are saved with the navy (they are what its ships and lines refer to).
    /// </summary>
    public static partial class Hoi4ShipDesigns
    {
        public sealed class HullDef
        {
            public string Id, Archetype, Name, Parent;
            public int Year;
            public FP Dominance;
            public readonly Dictionary<string, double> Stats = new Dictionary<string, double>();
            public readonly List<(string slot, bool required, string[] categories)> Slots = new List<(string, bool, string[])>();
            public readonly Dictionary<string, string> Default = new Dictionary<string, string>();
            public string[] Types = System.Array.Empty<string>();

            public string[] Categories(string slot)
            {
                foreach (var (s, _, c) in Slots) if (s == slot) return c;
                return null;
            }
        }

        public sealed class ModuleDef
        {
            public string Id, Category, Name;
            public readonly Dictionary<string, double> Add = new Dictionary<string, double>();
            public readonly Dictionary<string, double> Mult = new Dictionary<string, double>();
            public readonly Dictionary<string, double> Average = new Dictionary<string, double>();
            public string[] Types = System.Array.Empty<string>();
            public int Number;      // the name's tier (ship_anti_air_2: 2), -1 when it has none
        }

        sealed class NameGroup
        {
            public string Id, Fallback;
            public readonly List<(int n, string name)> Ordered = new List<(int, string)>();
            public string[] Types = System.Array.Empty<string>(), Countries = System.Array.Empty<string>();
        }

        // the stats a design keeps (Tools/hoi4_ships.py KEEP)
        static readonly string[] Keep = { "max_strength", "reliability", "naval_speed", "naval_range", "armor_value", "lg_attack",
            "lg_armor_piercing", "hg_attack", "hg_armor_piercing", "torpedo_attack", "sub_attack", "anti_air_attack",
            "surface_visibility", "sub_visibility", "surface_detection", "sub_detection", "carrier_size", "fuel_consumption",
            "build_cost_ic", "manpower", "mines_planting", "mines_sweeping", "naval_weather_penalty_factor",
            "naval_light_gun_hit_chance_factor", "naval_heavy_gun_hit_chance_factor", "naval_torpedo_hit_chance_factor",
            "naval_torpedo_damage_reduction_factor", "naval_torpedo_enemy_critical_chance_factor" };

        static readonly Dictionary<string, HullDef> hulls = new Dictionary<string, HullDef>();
        static readonly Dictionary<string, ModuleDef> modules = new Dictionary<string, ModuleDef>();
        static readonly Dictionary<string, string> hullTech = new Dictionary<string, string>();   // hull -> technology
        static readonly Dictionary<string, string> moduleTech = new Dictionary<string, string>(); // module -> technology
        static readonly HashSet<string> projectModules = new HashSet<string>();
        static readonly Dictionary<string, NameGroup> nameGroups = new Dictionary<string, NameGroup>();
        static readonly List<string> nameGroupOrder = new List<string>();
        static readonly Dictionary<string, string> archetypeNames = new Dictionary<string, string>();

        static void ResetParts()
        {
            hulls.Clear(); modules.Clear(); hullTech.Clear(); moduleTech.Clear(); projectModules.Clear();
            nameGroups.Clear(); nameGroupOrder.Clear(); archetypeNames.Clear();
            aiGroups.Clear(); aiCompiled = false; roleDesigns.Clear();
        }

        static string[] Strings(JToken t)
        {
            var l = new List<string>();
            if (t is JArray a) foreach (var x in a) l.Add((string)x);
            return l.ToArray();
        }

        static void Numbers(JToken t, Dictionary<string, double> into)
        {
            if (t is JObject o) foreach (var p in o.Properties()) into[p.Name] = (double)p.Value;
        }

        static int NameNumber(string name)
        {
            int i = name.LastIndexOf('_');
            return i >= 0 && int.TryParse(name.Substring(i + 1), out int n) ? n : -1;
        }

        static void LoadParts(JObject root)
        {
            if (root["hulls"] is JObject hs)
                foreach (var p in hs.Properties())
                {
                    var o = (JObject)p.Value;
                    var h = new HullDef
                    {
                        Id = p.Name, Archetype = (string)o["archetype"], Name = (string)o["name"] ?? p.Name,
                        Parent = (string)o["parent"], Year = (int?)o["year"] ?? 0, Dominance = Num(o["dominance"]),
                        Types = Strings(o["types"]),
                    };
                    Numbers(o["stats"], h.Stats);
                    if (o["slots"] is JArray sl)
                        foreach (JArray s in sl) h.Slots.Add(((string)s[0], (bool)s[1], Strings(s[2])));
                    if (o["default"] is JObject df) foreach (var d in df.Properties()) h.Default[d.Name] = (string)d.Value;
                    hulls[p.Name] = h;
                }
            if (root["modules"] is JObject ms)
                foreach (var p in ms.Properties())
                {
                    var o = (JObject)p.Value;
                    var m = new ModuleDef
                    {
                        Id = p.Name, Category = (string)o["category"], Name = (string)o["name"] ?? p.Name,
                        Types = Strings(o["types"]), Number = NameNumber(p.Name),
                    };
                    Numbers(o["add"], m.Add);
                    Numbers(o["mult"], m.Mult);
                    Numbers(o["average"], m.Average);
                    modules[p.Name] = m;
                }
            if (root["tech_hulls"] is JObject th)
                foreach (var p in th.Properties()) foreach (string h in Strings(p.Value)) if (!hullTech.ContainsKey(h)) hullTech[h] = p.Name;
            if (root["tech_modules"] is JObject tm)
                foreach (var p in tm.Properties()) foreach (string m in Strings(p.Value)) if (!moduleTech.ContainsKey(m)) moduleTech[m] = p.Name;
            foreach (string m in Strings(root["project_modules"])) projectModules.Add(m);
            if (root["archetype_names"] is JObject an) foreach (var p in an.Properties()) archetypeNames[p.Name] = (string)p.Value;
            if (root["name_groups"] is JObject ng)
                foreach (var p in ng.Properties())
                {
                    var o = (JObject)p.Value;
                    var g = new NameGroup { Id = p.Name, Fallback = (string)o["fallback"], Types = Strings(o["types"]), Countries = Strings(o["countries"]) };
                    if (o["ordered"] is JArray ord) foreach (JArray e in ord) g.Ordered.Add(((int)e[0], (string)e[1]));
                    nameGroups[p.Name] = g;
                    nameGroupOrder.Add(p.Name);
                }
            LoadAi(root["ai"] as JArray);
        }

        // ---- queries ------------------------------------------------------------------------------------

        public static HullDef Hull(string id)
        {
            EnsureLoaded();
            return id != null && hulls.TryGetValue(id, out var h) ? h : null;
        }

        public static ModuleDef Module(string id)
        {
            EnsureLoaded();
            return id != null && modules.TryGetValue(id, out var m) ? m : null;
        }

        public static IEnumerable<HullDef> Hulls { get { EnsureLoaded(); return hulls.Values; } }

        /// <summary>The archetype's name ("Light Hull"), the id when it has none.</summary>
        public static string ArchetypeName(string archetype) =>
            archetype != null && archetypeNames.TryGetValue(archetype, out var n) ? n : archetype;

        /// <summary>The designs of a country (its tag), in id order.</summary>
        public static List<Design> Of(string tag)
        {
            EnsureLoaded();
            var l = new List<Design>();
            foreach (var d in designs.Values) if (d.Tag == tag) l.Add(d);
            l.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            return l;
        }

        /// <summary>The design a script or history names: the creator's variant of that name, else (a name the
        /// history gives differently, "Type II Class" for "Type II") the creator's newest design of the hull, else the
        /// hull's default design for the creator (made when missing).</summary>
        public static Design Resolve(string creator, string version, string hull)
        {
            EnsureLoaded();
            if (creator == null || hull == null || !hulls.ContainsKey(hull)) return null;
            if (version != null && designs.TryGetValue(creator + ":" + version, out var d)) return d;
            Design best = null;
            foreach (var x in designs.Values)
                if (x.Tag == creator && x.Hull == hull && (best == null || string.CompareOrdinal(x.Id, best.Id) > 0)) best = x;
            if (best != null) return best;
            return Register(Make(creator, hull, hull, null));
        }

        /// <summary>Hulls and modules the country's technologies give it (plus the modules nothing unlocks).</summary>
        public static void Unlocked(ushort country, HashSet<string> outHulls, HashSet<string> outModules)
        {
            EnsureLoaded();
            var research = Hoi4Research.Instance;
            bool Knows(string tech)
            {
                var t = research?.Tech(tech);
                return t != null && research.Known(country, t.Index);
            }
            foreach (var h in hulls.Keys) if (!hullTech.TryGetValue(h, out var t) || Knows(t)) outHulls.Add(h);
            foreach (var m in modules.Keys)
                if (moduleTech.TryGetValue(m, out var t) ? Knows(t) : !projectModules.Contains(m)) outModules.Add(m);
        }

        /// <summary>The year of the technology that unlocks a module (0 when none does): which of two is newer.</summary>
        static int ModuleYear(string module)
        {
            if (!moduleTech.TryGetValue(module, out var t)) return 0;
            return Hoi4Research.Instance?.Tech(t)?.Year ?? 0;
        }

        /// <summary>a newer than b: the year of its technology, then its tier, then its name.</summary>
        public static bool Newer(string a, string b)
        {
            int ya = ModuleYear(a), yb = ModuleYear(b);
            if (ya != yb) return ya > yb;
            int na = modules[a].Number, nb = modules[b].Number;
            if (na != nb) return na > nb;
            return string.CompareOrdinal(a, b) > 0;
        }

        /// <summary>The module fits the hull's slot (its category is one the slot takes).</summary>
        public static bool Fits(HullDef hull, string slot, string module)
        {
            var cats = hull.Categories(slot);
            return cats != null && modules.TryGetValue(module, out var m) && System.Array.IndexOf(cats, m.Category) >= 0;
        }

        // ---- making a design ----------------------------------------------------------------------------

        /// <summary>A design of the hull with these modules (slot -> module; null for the hull's defaults), its stats
        /// and ship type worked out. Not registered (Register). Null for an unknown hull.</summary>
        public static Design Make(string tag, string name, string hull, IEnumerable<KeyValuePair<string, string>> own)
        {
            EnsureLoaded();
            if (hull == null || !hulls.TryGetValue(hull, out var h)) return null;
            var mods = new Dictionary<string, string>(h.Default);
            if (own != null)
                foreach (var kv in own)
                {
                    if (kv.Value == null || kv.Value == "empty") mods.Remove(kv.Key);
                    else mods[kv.Key] = kv.Value;
                }
            var d = new Design
            {
                Id = tag + ":" + name, Tag = tag, Name = name, Hull = hull, Archetype = h.Archetype, Year = h.Year,
                Dominance = h.Dominance,
            };
            foreach (var (slot, _, _) in h.Slots) // the hull's slot order, so the same modules give the same design
                if (mods.TryGetValue(slot, out var m) && modules.ContainsKey(m)) d.Modules[slot] = m;
            var st = new Dictionary<string, double>(h.Stats);
            var mult = new Dictionary<string, double>();
            var avg = new Dictionary<string, (double sum, int n)>();
            var kinds = new HashSet<string>(h.Types);
            foreach (var m in d.Modules.Values)
            {
                var md = modules[m];
                foreach (var kv in md.Add) st[kv.Key] = (st.TryGetValue(kv.Key, out var v) ? v : 0) + kv.Value;
                foreach (var kv in md.Mult) mult[kv.Key] = (mult.TryGetValue(kv.Key, out var v) ? v : 0) + kv.Value;
                foreach (var kv in md.Average)
                {
                    avg.TryGetValue(kv.Key, out var a);
                    avg[kv.Key] = (a.sum + kv.Value, a.n + 1);
                }
                foreach (var t in md.Types) kinds.Add(t);
            }
            foreach (var kv in avg) st[kv.Key] = (st.TryGetValue(kv.Key, out var v) ? v : 0) + kv.Value.sum / kv.Value.n;
            foreach (string k in Keep)
            {
                if (!st.TryGetValue(k, out var v)) continue;
                v *= 1 + (mult.TryGetValue(k, out var f) ? f : 0);
                if (v != 0) d.Stats[k] = FP.FromDouble(System.Math.Round(v, 4));
            }
            d.ShipType = ShipTypeOf(h.Archetype, kinds, d.Modules.Values);
            return d;
        }

        static string ShipTypeOf(string archetype, HashSet<string> kinds, IEnumerable<string> mods)
        {
            var have = new HashSet<string>(mods);
            ShipType best = null;
            foreach (var t in types.Values)
            {
                if (t.Hull != archetype) continue;
                bool kind = false;
                foreach (string k in t.Kinds) kind |= kinds.Contains(k);
                if (!kind) continue;
                if (t.Modules.Length > 0)
                {
                    bool any = false;
                    foreach (string m in t.Modules) any |= have.Contains(m);
                    if (!any) continue;
                }
                if (best == null || t.Priority > best.Priority) best = t;
            }
            return best?.Id;
        }

        /// <summary>Add a design made in the game (replacing one of the same id). Returns it.</summary>
        public static Design Register(Design d)
        {
            EnsureLoaded();
            if (d == null) return null;
            d.MadeInPlay = true;
            designs[d.Id] = d;
            return d;
        }

        /// <summary>Why the country can't make this design (null: it can): its hull and modules unlocked, a module in
        /// every required slot, each module fitting its slot, a ship type.</summary>
        public static string CheckDesign(ushort country, Design d)
        {
            if (d == null) return "no such hull";
            var h = hulls[d.Hull];
            var haveHulls = new HashSet<string>();
            var haveModules = new HashSet<string>();
            Unlocked(country, haveHulls, haveModules);
            if (!haveHulls.Contains(d.Hull)) return $"hull {d.Hull} not researched";
            foreach (var kv in d.Modules)
            {
                if (!haveModules.Contains(kv.Value)) return $"module {kv.Value} not researched";
                if (!Fits(h, kv.Key, kv.Value)) return $"module {kv.Value} doesn't fit {kv.Key}";
            }
            foreach (var (slot, required, _) in h.Slots)
                if (required && !d.Modules.ContainsKey(slot)) return $"slot {slot} needs a module";
            if (d.ShipType == null) return "no ship type takes it";
            return null;
        }

        // ---- saving (in the navy's section) -------------------------------------------------------------

        /// <summary>Drop the designs made in play (a load replaces them).</summary>
        public static void ClearMadeInPlay()
        {
            EnsureLoaded();
            var gone = new List<string>();
            foreach (var d in designs.Values) if (d.MadeInPlay) gone.Add(d.Id);
            foreach (string id in gone) designs.Remove(id);
        }

        /// <summary>The designs made in play, in id order: country, name, hull, modules, role, name group, outdated.
        /// Their stats are worked out again on load.</summary>
        public static void Save(System.IO.BinaryWriter w)
        {
            EnsureLoaded();
            var list = new List<Design>();
            foreach (var d in designs.Values) if (d.MadeInPlay) list.Add(d);
            list.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            w.Write(list.Count);
            foreach (var d in list)
            {
                w.Write(d.Tag ?? ""); w.Write(d.Name ?? ""); w.Write(d.Hull ?? ""); w.Write(Pack(d.Modules));
                w.Write(d.Role ?? ""); w.Write(d.NameGroup ?? ""); w.Write(d.Obsolete);
            }
        }

        public static void Load(System.IO.BinaryReader r)
        {
            ClearMadeInPlay();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                string tag = r.ReadString(), name = r.ReadString(), hull = r.ReadString(), mods = r.ReadString();
                string role = r.ReadString(), group = r.ReadString();
                bool obsolete = r.ReadBoolean();
                var d = Make(tag, name, hull, Unpack(mods));
                if (d == null) continue;
                d.Role = role.Length > 0 ? role : null;
                d.NameGroup = group.Length > 0 ? group : null;
                d.Obsolete = obsolete;
                Register(d);
            }
        }

        // ---- names --------------------------------------------------------------------------------------

        /// <summary>The name group for a new ship of the design: its own (create_equipment_variant's name_group),
        /// else the first of the country's groups (file order) for the ship type or the hull's archetype.</summary>
        static NameGroup GroupFor(Design d)
        {
            if (d.NameGroup != null && nameGroups.TryGetValue(d.NameGroup, out var own)) return own;
            foreach (string id in nameGroupOrder)
            {
                var g = nameGroups[id];
                if (System.Array.IndexOf(g.Countries, d.Tag) < 0) continue;
                if (System.Array.IndexOf(g.Types, d.ShipType) >= 0 || System.Array.IndexOf(g.Types, d.Archetype) >= 0) return g;
            }
            return null;
        }

        /// <summary>A name for a new ship of the design that none of the taken names has: the group's next ordered
        /// name, else its fallback with a number ("Schlachtschiff 12"), else the design's name with a number.</summary>
        public static string NewShipName(Design d, ISet<string> taken)
        {
            var g = GroupFor(d);
            int last = 0;
            if (g != null)
                foreach (var (i, name) in g.Ordered)
                {
                    string n = Numbered(name, i); // "Shch-%d": the entry's own number
                    if (!taken.Contains(n)) return n;
                    last = System.Math.Max(last, i);
                }
            string pattern = (g?.Fallback ?? d.Name + " %d").Trim();
            if (!pattern.Contains("%d") && !pattern.Contains("%s")) pattern += " %d";
            for (int i = last + 1; ; i++)
            {
                string n = Numbered(pattern, i);
                if (!taken.Contains(n)) return n;
            }
        }

        // HOI4's name templates number with %d or %s
        static string Numbered(string pattern, int i) => pattern.Replace("%d", i.ToString()).Replace("%s", i.ToString());
    }
}
