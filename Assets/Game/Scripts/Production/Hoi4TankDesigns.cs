using System.Collections.Generic;
using System.IO;
using Core;
using Core.Modding;
using Hoi4.SaveLoad;
using Hoi4.Research;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Production
{
    /// <summary>
    /// GAME: HOI4 tank designs (No Step Back; common/hoi4_tank_designs.json5, converter write_tank_designs; prototype
    /// Tools/prototypes/tanks/tank_designs.py, whose rules this ports):
    /// - A design is a chassis type (a tier of a role: light_tank_chassis_2, light_tank_destroyer_chassis_1), a module
    ///   per slot and upgrade levels. Stats: the type's, plus each module's add_stats x (1 + the chassis'
    ///   module_add_stats_multiplier) and each upgrade's add_stats x level, all x (1 + the modules' multiply_stats +
    ///   the upgrades' own stats x level). Matches the wiki's chassis table and, in the reference workspace, the real
    ///   designer's division attacks.
    /// - Slots in the chassis' order (turrets first: they widen the gun slot); anti-air guns and rockets not on a
    ///   plain tank; a role design needs a module that allows its role (a tank destroyer an anti-tank gun).
    /// - What a country may use: its technologies' chassis (enable_equipments) and modules (enable_equipment_modules);
    ///   upgrade levels up to 4, more with the engine / armour technologies.
    /// - The AI (host only, every country but the player's: the player keeps its history designs until there is a
    ///   designer screen): HOI4's own design groups (common/ai_equipment: generic and GER, SOV, ENG, USA, FRA, ITA, JAP,
    ///   HUN), per role the enabled design of the highest priority it can build, then match value. It adopts one
    ///   (CreateTankDesignCommand) when the role has no design, only a default one (no gun), an older chassis, or its
    ///   own earlier design that research has changed; a history design stays until a newer chassis (the Soviet BT-7
    ///   until its file's newer light tank has its guns). Production then builds it for new lines and the production
    ///   AI switches its lines (90% for another design of the same chassis). Each country is looked at when a
    ///   technology of its unlocks a chassis or module, and every 30 days (war, factories). No army experience.
    /// - The player designs in the tank designer screen (Hoi4TankDesigner, SaveTankDesignCommand): a new design made
    ///   from one of its own, for army experience (DesignXp). Its old design stays current equipment.
    /// Countries and designs go in id and file order: the same on every machine.
    /// </summary>
    public static class Hoi4TankDesigns
    {
        const string File_ = "common/hoi4_tank_designs.json5";
        const int CycleDays = 30;
        const int FirstDays = 7; // the first designs, spread over the first week (all on day one was a hitch)

        /// <summary>A design's make-up.</summary>
        public sealed class Design
        {
            public string Type;
            public readonly List<(string slot, string module)> Modules = new List<(string, string)>();
            public readonly List<(string upgrade, int level)> Upgrades = new List<(string, int)>();

            public Design Clone()
            {
                var d = new Design { Type = Type };
                d.Modules.AddRange(Modules);
                d.Upgrades.AddRange(Upgrades);
                return d;
            }

            /// <summary>The slot's module, null when empty.</summary>
            public string Module(string slot)
            {
                foreach (var (s, m) in Modules) if (s == slot) return m;
                return null;
            }

            public void SetModule(string slot, string module)
            {
                Modules.RemoveAll(x => x.slot == slot);
                if (module != null) Modules.Add((slot, module));
            }

            public int Level(string upgrade)
            {
                foreach (var (u, l) in Upgrades) if (u == upgrade) return l;
                return 0;
            }

            public void SetLevel(string upgrade, int level)
            {
                Upgrades.RemoveAll(x => x.upgrade == upgrade);
                if (level > 0) Upgrades.Add((upgrade, level));
            }

            public static Design FromJson(JObject o)
            {
                var d = new Design { Type = (string)o["type"] };
                if (o["modules"] is JObject m) foreach (var p in m.Properties()) d.Modules.Add((p.Name, (string)p.Value));
                if (o["upgrades"] is JObject u) foreach (var p in u.Properties()) d.Upgrades.Add((p.Name, (int)p.Value));
                return d;
            }

            public bool Same(Design o)
            {
                if (o == null || o.Type != Type || o.Modules.Count != Modules.Count || o.Upgrades.Count != Upgrades.Count) return false;
                var mine = new Dictionary<string, string>();
                foreach (var (s, m) in Modules) mine[s] = m;
                foreach (var (s, m) in o.Modules) if (!mine.TryGetValue(s, out var x) || x != m) return false;
                var ups = new Dictionary<string, int>();
                foreach (var (u, l) in Upgrades) ups[u] = l;
                foreach (var (u, l) in o.Upgrades) if (!ups.TryGetValue(u, out int x) || x != l) return false;
                return true;
            }

            /// <summary>Same chassis and modules as O, and some upgrade lower than O's: a design not worth a retool
            /// (HOI4's AI specs add armour levels at war: without this every peace would remake every role).</summary>
            public bool OnlyLowerUpgrades(Design o)
            {
                if (o == null || o.Type != Type || o.Modules.Count != Modules.Count) return false;
                var mine = new Dictionary<string, string>();
                foreach (var (s, m) in Modules) mine[s] = m;
                foreach (var (s, m) in o.Modules) if (!mine.TryGetValue(s, out var x) || x != m) return false;
                var ups = new Dictionary<string, int>();
                foreach (var (u, l) in Upgrades) ups[u] = l;
                foreach (var (u, l) in o.Upgrades) if ((ups.TryGetValue(u, out int x) ? x : 0) < l) return true;
                return false;
            }

            public string Describe()
            {
                var sb = new System.Text.StringBuilder(Type);
                foreach (var (_, m) in Modules) sb.Append(' ').Append(m);
                foreach (var (u, l) in Upgrades) sb.Append(' ').Append(u.Replace("tank_nsb_", "").Replace("_upgrade", "")).Append('=').Append(l);
                return sb.ToString();
            }
        }

        sealed class TypeDef
        {
            public string Name, Archetype, Parent, Family, Legacy, Label;
            public readonly Dictionary<string, int> Resources = new Dictionary<string, int>();
            public int Year;
            public Dictionary<string, FP> Stats, Boost;
            public HashSet<string> Roles;
        }

        sealed class ModuleDef
        {
            public string Name, Category, ForbidExact, Parent, Label;
            public int Xp = -1;      // army experience to fit it (-1: the defines' add / replace / convert cost)
            public string[] Forbid;  // roles it may not go on
            public Dictionary<string, FP> Add, Mult;
            public Dictionary<string, string[]> Widen;
            public Dictionary<string, string> ForbidExactCategory;
            public string[] Allows;
            public int Depth; // its parent chain's length: the newest of a category has the longest
        }

        sealed class UpgradeDef
        {
            public Dictionary<string, FP> Add, Mult;
            public int Max, Xp = 1;  // Xp: army experience per level changed
            public string Label;
            public List<(int level, Hoi4ResearchAI.Trigger need)> Levels;
        }

        sealed class AiDesign
        {
            public string Name, Type;
            public JObject Priority;
            public Hoi4ResearchAI.Trigger Enable;
            public double Match;
            public List<(string slot, string op, JToken want)> Modules;
            public List<(string upgrade, JObject spec)> Upgrades;
            public string[] Allowed;
        }

        sealed class AiGroup
        {
            public string Name;
            public string[] Roles;
            public HashSet<string> Blocked, Available;
            public JObject Priority;
            public List<AiDesign> Designs;
        }

        static readonly Dictionary<string, TypeDef> types = new Dictionary<string, TypeDef>();
        static readonly Dictionary<string, List<(string slot, bool required, string[] cats)>> slots =
            new Dictionary<string, List<(string, bool, string[])>>();
        static readonly Dictionary<string, ModuleDef> modules = new Dictionary<string, ModuleDef>();
        static readonly List<ModuleDef> moduleOrder = new List<ModuleDef>();
        static readonly Dictionary<string, UpgradeDef> upgrades = new Dictionary<string, UpgradeDef>();
        static readonly Dictionary<string, string[]> techModules = new Dictionary<string, string[]>();
        static readonly Dictionary<string, string> categoryNames = new Dictionary<string, string>(), slotNames = new Dictionary<string, string>(),
            archetypeNames = new Dictionary<string, string>();
        static readonly List<(int, int)> slotPositions = new List<(int, int)>(); // the designer's slot buttons, in slot order
        static readonly List<AiGroup> groups = new List<AiGroup>();
        static readonly Dictionary<JToken, Hoi4ResearchAI.Trigger> triggerCache = new Dictionary<JToken, Hoi4ResearchAI.Trigger>();
        static readonly HashSet<ushort> due = new HashSet<ushort>();      // a technology changed what it may use
        static readonly Dictionary<ushort, int> designCount = new Dictionary<ushort, int>();
        static bool loaded, compiled, subscribed;
        static readonly HashSet<ushort> designed = new HashSet<ushort>(); // countries past their first design day

        public static bool IsLoaded => loaded;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            types.Clear(); slots.Clear(); modules.Clear(); moduleOrder.Clear(); upgrades.Clear(); techModules.Clear();
            categoryNames.Clear(); slotNames.Clear(); archetypeNames.Clear(); slotPositions.Clear();
            groups.Clear(); triggerCache.Clear(); due.Clear(); designCount.Clear();
            loaded = compiled = subscribed = false;
            designed.Clear();
        }

        // the AI designer's memory: each country's design numbering, the countries past their first design day and
        // those a technology made due (the designs themselves are catalogue entries, "equipment_catalog")
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("tank_designs", 1, SaveState, LoadState,
                missing: () => { designCount.Clear(); designed.Clear(); due.Clear(); });
        }

        static void SaveState(BinaryWriter w)
        {
            w.WriteMap(designCount, Hoi4SaveIO.U16, Hoi4SaveIO.I32);
            w.WriteIds(designed);
            w.WriteIds(due);
        }

        static void LoadState(BinaryReader r, int version)
        {
            r.ReadMap(designCount, Hoi4SaveIO.ReadU16, Hoi4SaveIO.ReadI32);
            designed.Clear();
            r.ReadIds(designed);
            due.Clear();
            r.ReadIds(due);
        }

        static FP Num(JToken t) => t != null && t.Type != JTokenType.Null ? FP.FromDouble((double)t) : FP.Zero;

        static Dictionary<string, FP> Stats(JToken t)
        {
            var d = new Dictionary<string, FP>();
            if (t is JObject o) foreach (var p in o.Properties()) d[p.Name] = Num(p.Value);
            return d;
        }

        static string[] Strings(JToken t)
        {
            var l = new List<string>();
            if (t is JArray a) foreach (var x in a) l.Add((string)x);
            return l.ToArray();
        }

        /// <summary>Load once (Hoi4Production.Start). Bad data logs an error and leaves no designer; it never
        /// stops production starting.</summary>
        public static void EnsureLoaded()
        {
            if (loaded) return;
            loaded = true;
            try { Load(); }
            catch (System.Exception ex)
            {
                ArchonLogger.LogError($"Hoi4TankDesigns: {File_} failed to load, no tank designer: {ex}", "game_production");
                types.Clear(); groups.Clear();
            }
        }

        static void Load()
        {
            string path = DataFileResolver.Resolve(File_);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4TankDesigns: no {File_} (run Tools/hoi4_convert.py); no tank designer", "game_production");
                return;
            }
            string text = File.ReadAllText(path);
            var doc = JObject.Parse(text.Substring(text.IndexOf('{')));
            if (doc["types"] is JObject ts)
                foreach (var p in ts.Properties())
                {
                    var o = (JObject)p.Value;
                    var def = new TypeDef
                    {
                        Name = p.Name, Archetype = (string)o["archetype"], Parent = (string)o["parent"], Family = (string)o["family"],
                        Legacy = (string)o["legacy"], Year = (int?)o["year"] ?? 0, Stats = Stats(o["stats"]), Boost = Stats(o["boost"]),
                        Roles = new HashSet<string>(Strings(o["roles"])), Label = (string)o["name"],
                    };
                    if (o["resources"] is JObject res) foreach (var r in res.Properties()) def.Resources[r.Name] = (int)r.Value;
                    types[p.Name] = def;
                }
            if (doc["archetypes"] is JObject archs)
                foreach (var p in archs.Properties())
                {
                    var list = new List<(string, bool, string[])>();
                    if (p.Value["slots"] is JArray ss)
                        foreach (var s in ss) list.Add(((string)s[0], (bool)s[1], Strings(s[2])));
                    slots[p.Name] = list;
                }
            if (doc["modules"] is JObject ms)
                foreach (var p in ms.Properties())
                {
                    var o = (JObject)p.Value;
                    var m = new ModuleDef
                    {
                        Name = p.Name, Category = (string)o["category"], Forbid = Strings(o["forbid"]), ForbidExact = (string)o["forbid_exact"],
                        Parent = (string)o["parent"], Add = Stats(o["add"]), Mult = Stats(o["mult"]), Allows = Strings(o["allows"]),
                        Widen = new Dictionary<string, string[]>(), ForbidExactCategory = new Dictionary<string, string>(),
                        Label = (string)o["name"], Xp = o["xp"] != null && o["xp"].Type != JTokenType.Null ? (int)o["xp"] : -1,
                    };
                    if (o["widen"] is JObject w) foreach (var x in w.Properties()) m.Widen[x.Name] = Strings(x.Value);
                    if (o["forbid_exact_category"] is JObject f) foreach (var x in f.Properties()) m.ForbidExactCategory[x.Name] = (string)x.Value;
                    modules[p.Name] = m;
                    moduleOrder.Add(m);
                }
            foreach (var m in moduleOrder)
                for (var x = m; x?.Parent != null && m.Depth < 16; x = modules.TryGetValue(x.Parent, out var px) ? px : null) m.Depth++;
            if (doc["upgrades"] is JObject us)
                foreach (var p in us.Properties())
                    upgrades[p.Name] = new UpgradeDef
                    {
                        Add = Stats(p.Value["add"]), Mult = Stats(p.Value["mult"]), Max = (int?)p.Value["max"] ?? 20,
                        Xp = (int?)p.Value["xp"] ?? 1, Label = (string)p.Value["name"],
                    };
            void Names(JToken t, Dictionary<string, string> into)
            {
                if (t is JObject o) foreach (var p in o.Properties()) into[p.Name] = (string)p.Value;
            }
            Names(doc["categories"], categoryNames);
            Names(doc["slot_names"], slotNames);
            Names(doc["archetype_names"], archetypeNames);
            if (doc["slot_positions"] is JArray sp) foreach (var xy in sp) slotPositions.Add(((int)xy[0], (int)xy[1]));
            if (doc["tech_modules"] is JObject tm)
                foreach (var p in tm.Properties()) techModules[p.Name] = Strings(p.Value);
            if (doc["ai"] is JArray ai)
                foreach (var g in ai)
                {
                    var group = new AiGroup
                    {
                        Name = (string)g["group"], Roles = Strings(g["roles"]), Blocked = new HashSet<string>(Strings(g["blocked"])),
                        Available = new HashSet<string>(Strings(g["available"])), Priority = g["priority"] as JObject,
                        Designs = new List<AiDesign>(),
                    };
                    foreach (var d in (JArray)g["designs"])
                    {
                        var ad = new AiDesign
                        {
                            Name = (string)d["name"], Type = (string)d["type"], Priority = d["priority"] as JObject,
                            Match = (double?)d["match"] ?? 0, Allowed = Strings(d["allowed"]),
                            Modules = new List<(string, string, JToken)>(), Upgrades = new List<(string, JObject)>(),
                        };
                        ad.Enable = null; // compiled with the research AI (Compile)
                        if (d["modules"] is JArray mm) foreach (var x in mm) ad.Modules.Add(((string)x[0], (string)x[1], x[2]));
                        if (d["upgrades"] is JObject uu) foreach (var x in uu.Properties()) ad.Upgrades.Add((x.Name, x.Value as JObject));
                        group.Designs.Add(ad);
                        enables[ad] = d["enable"] as JArray;
                    }
                    groups.Add(group);
                }
            upgradeLevels = doc["upgrades"] as JObject;
            ArchonLogger.Log($"Hoi4TankDesigns: {types.Count} chassis types, {modules.Count} modules, {groups.Count} AI design groups", "game_production");
        }

        static readonly Dictionary<AiDesign, JArray> enables = new Dictionary<AiDesign, JArray>();
        static JObject upgradeLevels;

        /// <summary>Triggers compile against research's technologies, once it is ready.</summary>
        static void Compile()
        {
            compiled = true;
            foreach (var kv in enables) kv.Key.Enable = kv.Value != null ? Hoi4ResearchAI.CompileTrigger(kv.Value) : null;
            if (upgradeLevels != null)
                foreach (var p in upgradeLevels.Properties())
                {
                    var levels = new List<(int, Hoi4ResearchAI.Trigger)>();
                    if (p.Value["levels"] is JArray ls)
                        foreach (var l in ls) levels.Add(((int)l[0], Hoi4ResearchAI.CompileTrigger(l[1] as JArray)));
                    upgrades[p.Name].Levels = levels;
                }
        }

        // ---- one design ----------------------------------------------------------------------------------

        /// <summary>A design's stats (soft_attack, hard_attack, ap_attack, defense, breakthrough, armor_value,
        /// hardness, maximum_speed, reliability, build_cost_ic, ...); null for an unknown chassis type.</summary>
        public static Dictionary<string, FP> StatsOf(Design d)
        {
            if (d == null || !types.TryGetValue(d.Type, out var t)) return null;
            var st = new Dictionary<string, FP>(t.Stats);
            var mult = new Dictionary<string, FP>();
            void Add(Dictionary<string, FP> into, string k, FP v) => into[k] = (into.TryGetValue(k, out var x) ? x : FP.Zero) + v;
            foreach (var (_, name) in d.Modules)
            {
                if (!modules.TryGetValue(name, out var m)) continue;
                foreach (var kv in m.Add) Add(st, kv.Key, kv.Value * (FP.One + (t.Boost.TryGetValue(kv.Key, out var b) ? b : FP.Zero)));
                foreach (var kv in m.Mult) Add(mult, kv.Key, kv.Value);
            }
            foreach (var (name, level) in d.Upgrades)
            {
                if (!upgrades.TryGetValue(name, out var u)) continue;
                FP lv = FP.FromInt(level);
                foreach (var kv in u.Add) Add(st, kv.Key, kv.Value * lv);
                foreach (var kv in u.Mult) Add(mult, kv.Key, kv.Value * lv);
            }
            var outp = new Dictionary<string, FP>();
            foreach (var kv in st) outp[kv.Key] = kv.Value * (FP.One + (mult.TryGetValue(kv.Key, out var m2) ? m2 : FP.Zero));
            return outp;
        }

        static bool Fits(TypeDef t, string slot, ModuleDef m, Dictionary<string, string> chosen)
        {
            if (!slots.TryGetValue(t.Archetype, out var ss)) return false;
            string[] cats = null;
            foreach (var s in ss) if (s.slot == slot) { cats = s.cats; break; }
            if (cats == null) return false;
            bool allowed = System.Array.IndexOf(cats, m.Category) >= 0;
            foreach (var kv in chosen) // a turret widens the gun slot
            {
                if (allowed) break;
                if (kv.Key == slot || kv.Value == null || !modules.TryGetValue(kv.Value, out var other)) continue;
                if (other.Widen.TryGetValue(slot, out var w) && System.Array.IndexOf(w, m.Category) >= 0) allowed = true;
            }
            if (!allowed) return false;
            foreach (string f in m.Forbid) if (t.Roles.Contains(f)) return false;
            if (m.ForbidExact != null && t.Roles.Count == 1 && t.Roles.Contains(m.ForbidExact)) return false; // AA guns, rockets
            foreach (var kv in chosen) // gun categories some turrets bar on a plain tank
            {
                if (kv.Value == null || !modules.TryGetValue(kv.Value, out var other)) continue;
                if (other.ForbidExactCategory.TryGetValue(m.Category, out var role) && t.Roles.Count == 1 && t.Roles.Contains(role)) return false;
                if (m.ForbidExactCategory.TryGetValue(other.Category, out var role2) && t.Roles.Count == 1 && t.Roles.Contains(role2)) return false;
            }
            return true;
        }

        static bool HasRoleModule(TypeDef t, Dictionary<string, string> chosen)
        {
            bool needs = false;
            foreach (var r in t.Roles) if (r != "armor") needs = true;
            if (!needs) return true;
            foreach (var kv in chosen)
                if (kv.Value != null && modules.TryGetValue(kv.Value, out var m))
                    foreach (var a in m.Allows) if (a != "armor" && t.Roles.Contains(a)) return true;
            return false;
        }

        // ---- what a country may use --------------------------------------------------------------------

        static void Unlocked(ushort country, HashSet<string> outTypes, HashSet<string> outModules)
        {
            var research = Hoi4Research.Instance;
            foreach (var t in research.Technologies)
            {
                if (!research.Known(country, t.Index)) continue;
                foreach (string e in t.Equipment) if (types.ContainsKey(e)) outTypes.Add(e);
                if (techModules.TryGetValue(t.Id, out var ms)) foreach (string m in ms) outModules.Add(m);
            }
        }

        static int UpgradeCap(string name, ushort country, int day)
        {
            if (!upgrades.TryGetValue(name, out var u)) return 0;
            if (u.Levels != null)
                foreach (var (level, need) in u.Levels) // levels from an entry up need its technology
                    if (Hoi4ResearchAI.Evaluate(need, country, day) != 1) return System.Math.Min(u.Max, level - 1);
            return u.Max;
        }

        /// <summary>The design an AI design spec makes for the country, or null when it can't.</summary>
        static Design Build(AiDesign spec, ushort country, int day, HashSet<string> haveTypes, HashSet<string> haveModules)
        {
            string typeName = spec.Type;
            if (slots.ContainsKey(typeName)) // an archetype: its newest unlocked tier
            {
                TypeDef best = null;
                foreach (string n in haveTypes)
                    if (types[n].Archetype == typeName && (best == null || types[n].Year > best.Year
                            || (types[n].Year == best.Year && string.CompareOrdinal(n, best.Name) > 0))) best = types[n];
                typeName = best?.Name;
            }
            if (typeName == null || !haveTypes.Contains(typeName) || !types.TryGetValue(typeName, out var t)) return null;
            var ss = slots[t.Archetype];
            var chosen = new Dictionary<string, string>();
            var wants = new Dictionary<string, (string op, JToken want)>();
            foreach (var (slot, op, want) in spec.Modules) wants[slot] = (op, want);
            foreach (var (slot, required, _) in ss) // the chassis' order: turrets first
            {
                if (!wants.TryGetValue(slot, out var w)) continue;
                if (w.want.Type == JTokenType.String && (string)w.want == "empty" && w.op == "=") { chosen[slot] = null; continue; }
                var options = new List<string>();
                if (w.want is JObject wo)
                {
                    if (wo["any_of"] is JArray any) foreach (var x in any) options.Add((string)x);
                    else if (wo["module"] != null) options.Add((string)wo["module"]);
                }
                else options.Add((string)w.want);
                string pick = null;
                foreach (string o in options)
                {
                    if (modules.TryGetValue(o, out var m))
                    {
                        if (haveModules.Contains(o) && Fits(t, slot, m, chosen)) pick = o;
                    }
                    else // a category: its newest available module that fits
                    {
                        ModuleDef best = null;
                        foreach (var c in moduleOrder)
                            if (c.Category == o && haveModules.Contains(c.Name) && Fits(t, slot, c, chosen) && (best == null || c.Depth > best.Depth))
                                best = c;
                        pick = best?.Name;
                    }
                    if (pick != null) break;
                }
                if (pick == null)
                {
                    if (required) return null;
                    continue;
                }
                chosen[slot] = pick;
            }
            foreach (string name in spec.Allowed) // what's left, in the list's order
            {
                if (!haveModules.Contains(name) || !modules.TryGetValue(name, out var m)) continue;
                foreach (var (slot, _, _) in ss)
                    if (!chosen.ContainsKey(slot) && Fits(t, slot, m, chosen)) { chosen[slot] = name; break; }
            }
            foreach (var (slot, required, _) in ss)
                if (required && (!chosen.TryGetValue(slot, out var c) || c == null)) return null;
            if (!HasRoleModule(t, chosen)) return null;
            var d = new Design { Type = typeName };
            foreach (var (slot, _, _) in ss)
                if (chosen.TryGetValue(slot, out var c) && c != null) d.Modules.Add((slot, c));
            foreach (var (name, upSpec) in spec.Upgrades)
            {
                double level = (double?)upSpec?["base"] ?? 0;
                if (upSpec?["modifiers"] is JArray mods)
                    foreach (var mo in mods)
                    {
                        if (!triggerCache.TryGetValue(mo, out var trig)) triggerCache[mo] = trig = Hoi4ResearchAI.CompileTrigger(mo["if"] as JArray);
                        if (Hoi4ResearchAI.Evaluate(trig, country, day) == 1) level += (double?)mo["add"] ?? 0;
                    }
                int lv = System.Math.Min((int)level, UpgradeCap(name, country, day));
                if (lv > 0) d.Upgrades.Add((name, lv));
            }
            return d;
        }

        // ---- the AI --------------------------------------------------------------------------------------

        /// <summary>Daily, host only (Hoi4Simulation): each country but the player's when one of its technologies
        /// unlocked a chassis or module, and every 30 days.</summary>
        /// <summary>Compiles the AI designs' triggers at load instead of on the first day. From Hoi4Simulation once
        /// research is ready. It decides nothing: the first designs are still made on the first day.</summary>
        public static void Prepare()
        {
            var research = Hoi4Research.Instance;
            if (!loaded || compiled || types.Count == 0 || research == null || !research.IsReady) return;
            Compile();
        }

        public static void SimulateDay(int day, ushort player)
        {
            var research = Hoi4Research.Instance;
            var production = Hoi4Production.Instance;
            if (!loaded || types.Count == 0 || research == null || !research.IsReady || production == null || !production.IsReady) return;
            if (!compiled) Compile();
            if (!subscribed) { research.Researched += OnResearched; subscribed = true; }
            var gameState = Engine.ArchonEngine.Instance.GameState;
            var countries = new List<ushort>(production.Countries); // countries on the map (research lists every tag)
            countries.Sort();
            foreach (ushort c in countries)
            {
                if (c == player) continue;
                // the first time on the country's day of the first week: until then it keeps its history designs
                bool first = !designed.Contains(c) && c % FirstDays == day % FirstDays;
                if (first) designed.Add(c);
                if (first || due.Contains(c) || c % CycleDays == day % CycleDays) DesignFor(gameState, c, day);
            }
            due.Clear();
        }

        static void OnResearched(ushort country, int tech)
        {
            var t = Hoi4Research.Instance?.Tech(tech);
            if (t == null) return;
            bool matters = techModules.ContainsKey(t.Id);
            foreach (string e in t.Equipment) matters |= types.ContainsKey(e);
            if (matters) due.Add(country);
        }

        static void DesignFor(GameState gameState, ushort country, int day)
        {
            var haveTypes = new HashSet<string>();
            var haveModules = new HashSet<string>();
            Unlocked(country, haveTypes, haveModules);
            if (haveTypes.Count == 0) return;
            string tag = gameState.Countries.GetCountryTag(country);
            var best = new Dictionary<string, (double priority, double match, Design d, string name)>();
            var roleOrder = new List<string>();
            foreach (var g in groups)
            {
                if (g.Blocked.Contains(tag) || (g.Available.Count > 0 && !g.Available.Contains(tag))) continue;
                double gp = Hoi4ResearchAI.Weight(g.Priority, country, day, triggerCache);
                if (gp <= 0) continue;
                foreach (var spec in g.Designs)
                {
                    if (spec.Enable != null && Hoi4ResearchAI.Evaluate(spec.Enable, country, day) != 1) continue;
                    double p = gp * Hoi4ResearchAI.Weight(spec.Priority, country, day, triggerCache);
                    if (p <= 0) continue;
                    var d = Build(spec, country, day, haveTypes, haveModules);
                    if (d == null) continue;
                    foreach (string role in g.Roles)
                    {
                        if (!best.ContainsKey(role)) roleOrder.Add(role);
                        if (!best.TryGetValue(role, out var b) || p > b.priority || (p == b.priority && spec.Match > b.match))
                            best[role] = (p, spec.Match, d, spec.Name);
                    }
                }
            }
            foreach (string role in roleOrder)
            {
                var (_, _, d, name) = best[role];
                var t = types[d.Type];
                int a = System.Array.IndexOf(Hoi4.Units.Hoi4Divisions.Archetypes, t.Archetype);
                if (a < 0) continue; // an archetype no sub-unit uses
                Hoi4Production.Instance.TryGetBuildable(country, a, out var now);
                var cur = Hoi4EquipmentCatalog.Get(now.Equipment);
                if (cur != null && cur.IsDesign)
                {
                    if (cur.Design != null && (cur.Design.Same(d) || d.OnlyLowerUpgrades(cur.Design))) continue;
                    bool isDefault = cur.Name == cur.Owner + ":" + cur.Chassis;   // the archetype's default modules, no gun
                    bool ours = cur.Order > 100000 && cur.Owner == tag;          // an earlier AI design of its own
                    if (!isDefault && !ours && t.Year <= cur.Year) continue;      // a history design stays until a newer chassis
                    if (ours && t.Year < cur.Year) continue;
                }
                gameState.TryExecuteCommand(new CreateTankDesignCommand
                {
                    CountryId = country, Archetype = a, Spec = name, Type = d.Type,
                    Modules = Pack(d.Modules), Upgrades = PackUpgrades(d.Upgrades),
                }, out _);
            }
        }

        public static string Pack(List<(string slot, string module)> l)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var (s, m) in l) sb.Append(s).Append('=').Append(m).Append(';');
            return sb.ToString();
        }

        public static string PackUpgrades(List<(string upgrade, int level)> l)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var (u, v) in l) sb.Append(u).Append('=').Append(v).Append(';');
            return sb.ToString();
        }

        /// <summary>A design from the command's packed modules and upgrades.</summary>
        public static Design Unpack(string type, string mods, string ups)
        {
            var d = new Design { Type = type };
            foreach (var part in (mods ?? "").Split(';'))
            {
                int i = part.IndexOf('=');
                if (i > 0) d.Modules.Add((part.Substring(0, i), part.Substring(i + 1)));
            }
            foreach (var part in (ups ?? "").Split(';'))
            {
                int i = part.IndexOf('=');
                if (i > 0 && int.TryParse(part.Substring(i + 1), out int v)) d.Upgrades.Add((part.Substring(0, i), v));
            }
            return d;
        }

        public static bool IsKnownType(string type) => type != null && types.ContainsKey(type);

        // ---- the designer screen (Hoi4TankDesigner) ------------------------------------------------------
        // Rules checked against HOI4 in Tools/prototypes/tanks/render_designer.py.

        const int AddXp = 5, ReplaceXp = 6, ConvertXp = 3, RemoveXp = 1; // NDefines.NProduction EQUIPMENT_MODULE_*_XP_COST

        /// <summary>The roles the designer's dropdown offers, in HOI4's order ("armor": the plain tank).</summary>
        public static readonly string[] DesignerRoles = { "armor", "anti_tank", "artillery", "anti_air" };

        public static string TypeLabel(string type) => type != null && types.TryGetValue(type, out var t) ? t.Label ?? type : type;
        public static string ArchetypeOf(string type) => type != null && types.TryGetValue(type, out var t) ? t.Archetype : null;
        public static string ArchetypeLabel(string archetype) => archetype != null && archetypeNames.TryGetValue(archetype, out var n) ? n : archetype;
        public static IReadOnlyDictionary<string, int> TypeResources(string type) => type != null && types.TryGetValue(type, out var t) ? t.Resources : null;
        public static string ModuleLabel(string module) => module != null && modules.TryGetValue(module, out var m) ? m.Label ?? module : module;
        public static string ModuleCategory(string module) => module != null && modules.TryGetValue(module, out var m) ? m.Category : null;
        public static string CategoryLabel(string category) => category != null && categoryNames.TryGetValue(category, out var n) ? n : category;
        public static string SlotLabel(string slot) => slot != null && slotNames.TryGetValue(slot, out var n) ? n : slot;
        public static string UpgradeLabel(string upgrade) => upgrade != null && upgrades.TryGetValue(upgrade, out var u) ? u.Label ?? upgrade : upgrade;

        /// <summary>The upgrades of a tank design, the engine first (the designer's order).</summary>
        public static readonly string[] DesignerUpgrades = { "tank_nsb_engine_upgrade", "tank_nsb_armor_upgrade" };

        /// <summary>The type's module slots in the chassis' order, with where the designer draws each button.</summary>
        public static List<(string slot, bool required, int x, int y)> SlotsOf(string type)
        {
            var list = new List<(string, bool, int, int)>();
            if (type == null || !types.TryGetValue(type, out var t) || !slots.TryGetValue(t.Archetype, out var ss)) return list;
            for (int i = 0; i < ss.Count; i++)
            {
                var pos = i < slotPositions.Count ? slotPositions[i] : (0, 0);
                list.Add((ss[i].slot, ss[i].required, pos.Item1, pos.Item2));
            }
            return list;
        }

        /// <summary>The type's role: anti_tank, artillery, anti_air, flame, amphibious; "armor" for a plain tank.</summary>
        public static string RoleOf(string type)
        {
            if (type != null && types.TryGetValue(type, out var t))
                foreach (string r in t.Roles) if (r != "armor") return r;
            return "armor";
        }

        /// <summary>The chassis type of the same tier for another role (light_tank_chassis_2 as a tank destroyer:
        /// light_tank_destroyer_chassis_2); null when there is none.</summary>
        public static string RoleType(string type, string role)
        {
            if (type == null || !types.TryGetValue(type, out var t)) return null;
            string best = null;
            foreach (var kv in types) // the same on every machine: the smallest name
                if (kv.Value.Family == t.Family && RoleOf(kv.Key) == role && kv.Value.Roles.Count == (role == "armor" ? 1 : 2)
                    && (best == null || string.CompareOrdinal(kv.Key, best) < 0)) best = kv.Key;
            return best;
        }

        static Dictionary<string, string> Chosen(Design d, string without = null)
        {
            var chosen = new Dictionary<string, string>();
            foreach (var (s, m) in d.Modules) if (s != without) chosen[s] = m;
            return chosen;
        }

        /// <summary>The module may go in the slot beside the design's other modules.</summary>
        public static bool ModuleFits(Design d, string slot, string module) =>
            d != null && types.TryGetValue(d.Type, out var t) && module != null && modules.TryGetValue(module, out var m)
            && Fits(t, slot, m, Chosen(d, slot));

        /// <summary>The module categories a slot takes: the chassis', and what the other modules add (a turret
        /// widens the gun's).</summary>
        public static List<string> SlotCategories(Design d, string slot)
        {
            var cats = new List<string>();
            if (d == null || !types.TryGetValue(d.Type, out var t) || !slots.TryGetValue(t.Archetype, out var ss)) return cats;
            foreach (var s in ss) if (s.slot == slot) cats.AddRange(s.cats);
            foreach (var (other, name) in d.Modules)
                if (other != slot && modules.TryGetValue(name, out var m) && m.Widen.TryGetValue(slot, out var extra))
                    foreach (string c in extra) if (!cats.Contains(c)) cats.Add(c);
            return cats;
        }

        static bool TypeUnlocked(HashSet<string> haveTypes, string type) =>
            type != null && types.TryGetValue(type, out var t) && (haveTypes.Contains(type) || haveTypes.Contains(t.Family));

        /// <summary>The modules the country may use in the designer: researched, those on any tank design the
        /// country has, and those KEPT (the design being edited) has. HOI4 has no flag for it, but Germany's 1936
        /// designs carry the radio and the close support gun, whose technologies it only has in the 1939 start, and
        /// it may fit both on a brand new design: modules on the country's designs stay usable.</summary>
        static HashSet<string> Usable(ushort country, Design kept, HashSet<string> haveTypes = null)
        {
            var haveModules = new HashSet<string>();
            Unlocked(country, haveTypes ?? new HashSet<string>(), haveModules);
            string tag = Engine.ArchonEngine.Instance?.GameState?.Countries.GetCountryTag(country);
            if (tag != null)
                foreach (var e in Hoi4EquipmentCatalog.All)
                    if (e.Design != null && e.Owner == tag)
                        foreach (var (_, m) in e.Design.Modules) haveModules.Add(m);
            if (kept != null) foreach (var (_, m) in kept.Modules) haveModules.Add(m);
            return haveModules;
        }

        /// <summary>The module may go in the slot in some role of the design's chassis (an anti-air gun on a plain
        /// heavy tank: it fits the anti-air role). HOI4 lets the player pick it; the role then settles (SettleRole)
        /// and the design cannot be saved until a role takes it.</summary>
        public static bool ModuleFitsSomeRole(Design d, string slot, string module)
        {
            if (d == null || module == null || !modules.TryGetValue(module, out var m)) return false;
            var chosen = Chosen(d, slot);
            string current = RoleOf(d.Type);
            foreach (string role in DesignerRoles)
            {
                string type = role == current ? d.Type : RoleType(d.Type, role);
                if (type != null && types.TryGetValue(type, out var t) && Fits(t, slot, m, chosen)) return true;
            }
            return false;
        }

        /// <summary>After a module change: a role the design no longer qualifies for (a module does not fit it, or
        /// none allows it) falls back to the plain tank of the chassis, as in HOI4 (an anti-air gun in place of a
        /// heavy artillery tank's howitzer makes it a heavy tank). True when the type changed.</summary>
        public static bool SettleRole(Design d)
        {
            if (d == null || !types.TryGetValue(d.Type, out var t) || RoleOf(d.Type) == "armor") return false;
            bool ok = HasRoleModule(t, Chosen(d));
            foreach (var (slot, name) in d.Modules)
                if (!modules.TryGetValue(name, out var m) || !Fits(t, slot, m, Chosen(d, slot))) ok = false;
            if (ok) return false;
            string plain = RoleType(d.Type, "armor");
            if (plain == null) return false;
            d.Type = plain;
            return true;
        }

        /// <summary>The modules of a category the country may use (Usable), in the file's order, and whether each
        /// may be picked: it fits the slot in some role of the chassis (ModuleFitsSomeRole). HOI4 crosses out only
        /// what fits no role (a gun too big for the turret).</summary>
        public static List<(string module, bool fits)> ModulesFor(ushort country, Design d, string slot, string category, Design kept = null)
        {
            var list = new List<(string, bool)>();
            var haveModules = Usable(country, kept);
            foreach (var m in moduleOrder)
                if (m.Category == category && haveModules.Contains(m.Name)) list.Add((m.Name, ModuleFitsSomeRole(d, slot, m.Name)));
            return list;
        }

        /// <summary>The slot's categories that have a module the country may use (the module list hides the others).</summary>
        public static List<string> SlotCategoriesWithModules(ushort country, Design d, string slot, Design kept = null)
        {
            var haveModules = Usable(country, kept);
            var list = new List<string>();
            foreach (string c in SlotCategories(d, slot))
                foreach (var m in moduleOrder)
                    if (m.Category == c && haveModules.Contains(m.Name)) { list.Add(c); break; }
            return list;
        }

        /// <summary>The country may use the upgrade up to this level (its engine and armour technologies).</summary>
        public static int UpgradeCapFor(string upgrade, ushort country)
        {
            if (!compiled) Prepare();
            return UpgradeCap(upgrade, country, 0);
        }

        /// <summary>The design could take the role: the country has that chassis, the design's modules fit it and
        /// one of them allows the role (a howitzer or the close support gun for artillery).</summary>
        public static bool RoleOpen(ushort country, Design d, string role)
        {
            string type = RoleType(d?.Type, role);
            if (type == null) return false;
            var haveTypes = new HashSet<string>();
            Unlocked(country, haveTypes, new HashSet<string>());
            if (!TypeUnlocked(haveTypes, type)) return false;
            if (System.Array.IndexOf(Hoi4.Units.Hoi4Divisions.Archetypes, types[type].Archetype) < 0) return false; // no unit uses it
            var t = types[type];
            var chosen = Chosen(d);
            foreach (var (slot, name) in d.Modules)
                if (!modules.TryGetValue(name, out var m) || !Fits(t, slot, m, Chosen(d, slot))) return false;
            return HasRoleModule(t, chosen);
        }

        static bool Related(string a, string b)
        {
            bool InChain(string of, string find)
            {
                int guard = 0;
                for (string x = of; x != null && guard++ < 16; x = modules.TryGetValue(x, out var m) ? m.Parent : null)
                    if (x == find) return true;
                return false;
            }
            return InChain(a, b) || InChain(b, a);
        }

        /// <summary>Army experience to change a slot from one module to another (null: empty): the new module's own
        /// cost, else 5 into an empty slot, 3 from a module of its line, 6 otherwise; 1 to empty it.</summary>
        public static int ModuleXp(string from, string to)
        {
            if (from == to) return 0;
            if (to == null) return RemoveXp;
            if (modules.TryGetValue(to, out var m) && m.Xp >= 0) return m.Xp;
            return from == null ? AddXp : Related(from, to) ? ConvertXp : ReplaceXp;
        }

        /// <summary>Army experience to make AFTER out of BEFORE: its changed slots (ModuleXp) and the upgrades' cost
        /// per level changed (1).</summary>
        public static int DesignXp(Design before, Design after)
        {
            int cost = 0;
            var slotNamesSeen = new HashSet<string>();
            foreach (var (s, _) in before.Modules) slotNamesSeen.Add(s);
            foreach (var (s, _) in after.Modules) slotNamesSeen.Add(s);
            foreach (string s in slotNamesSeen) cost += ModuleXp(before.Module(s), after.Module(s));
            foreach (var kv in upgrades)
                cost += System.Math.Abs(after.Level(kv.Key) - before.Level(kv.Key)) * System.Math.Max(0, kv.Value.Xp);
            return cost;
        }

        /// <summary>Why the country cannot build the design (null: it can): a required slot is empty, a module is not
        /// researched (and not one KEPT, the design being edited, already has) or does not fit, the role lacks its
        /// module.</summary>
        public static string Problem(ushort country, Design d, Design kept = null)
        {
            if (d == null || !types.TryGetValue(d.Type, out var t)) return "Unknown chassis";
            if (System.Array.IndexOf(Hoi4.Units.Hoi4Divisions.Archetypes, t.Archetype) < 0) return "No unit uses this chassis";
            var haveTypes = new HashSet<string>();
            var haveModules = Usable(country, kept, haveTypes);
            if (!TypeUnlocked(haveTypes, d.Type)) return "The chassis is not researched";
            foreach (var (slot, required, _, _) in SlotsOf(d.Type))
                if (required && d.Module(slot) == null) return $"{SlotLabel(slot)} is empty";
            foreach (var (slot, name) in d.Modules)
            {
                if (!modules.TryGetValue(name, out var m) || !haveModules.Contains(name)) return $"{ModuleLabel(name)} is not researched";
                if (!Fits(t, slot, m, Chosen(d, slot))) return $"{ModuleLabel(name)} does not fit";
            }
            if (!HasRoleModule(t, Chosen(d))) return "No module allows this role";
            return null;
        }

        /// <summary>The country can save DESIGN as a new design made from the equipment BASE (its own tank design): it
        /// can build it, it differs, and it has the army experience.</summary>
        public static bool CanSave(ushort country, string baseEquipment, Design design)
        {
            var b = Hoi4EquipmentCatalog.Get(baseEquipment);
            if (country == 0 || b?.Design == null || design == null || Hoi4Production.Instance == null
                || Hoi4Production.Instance.ArchetypeOf(country, baseEquipment) < 0) return false;
            if (b.Design.Same(design) || Problem(country, design, b.Design) != null) return false;
            foreach (var (u, level) in design.Upgrades) // a level over what the technologies allow only where the old design had it
                if (level < 0 || (level > UpgradeCapFor(u, country) && level > b.Design.Level(u))) return false;
            return Hoi4.Units.Hoi4Experience.Of(country, Hoi4.Units.Hoi4Experience.Kind.Army) >= FP.FromInt(DesignXp(b.Design, design));
        }

        /// <summary>SaveTankDesignCommand: spend the experience and make the design (Create).</summary>
        public static void Save(GameState gameState, ushort country, string baseEquipment, string name, Design design)
        {
            var b = Hoi4EquipmentCatalog.Get(baseEquipment);
            int cost = DesignXp(b.Design, design);
            Hoi4.Units.Hoi4Experience.Add(country, Hoi4.Units.Hoi4Experience.Kind.Army, -FP.FromInt(cost));
            int archetype = System.Array.IndexOf(Hoi4.Units.Hoi4Divisions.Archetypes, types[design.Type].Archetype);
            name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
            Create(gameState, country, archetype, $"designer, {cost} army xp", design, name ?? Hoi4EquipmentCatalog.Name(b.Owner, baseEquipment), true);
        }

        /// <summary>A design a script gives the country (HOI4's create_equipment_variant: Germany's Sturmpanzer,
        /// Nashorn), named: modules in the chassis' slot order, free, the old design staying current as with the
        /// designer's. Nothing checks research (HOI4's effect doesn't either). False for a type that is no tank chassis.</summary>
        public static bool CreateNamed(GameState gameState, ushort country, string name, string type,
                                       IEnumerable<(string slot, string module)> moduleList, IEnumerable<(string upgrade, int level)> upgradeList)
        {
            EnsureLoaded();
            if (country == 0 || !IsKnownType(type) || Hoi4Production.Instance == null) return false;
            var d = new Design { Type = type };
            var given = new Dictionary<string, string>();
            foreach (var (slot, module) in moduleList) if (slot != null && modules.ContainsKey(module ?? "")) given[slot] = module;
            foreach (var (slot, _, _, _) in SlotsOf(type))
                if (given.TryGetValue(slot, out string m)) d.Modules.Add((slot, m));
            foreach (var (u, level) in upgradeList) if (u != null && level > 0) d.Upgrades.Add((u, level));
            int archetype = System.Array.IndexOf(Hoi4.Units.Hoi4Divisions.Archetypes, types[type].Archetype);
            if (archetype < 0) return false;
            Create(gameState, country, archetype, "script", d, string.IsNullOrWhiteSpace(name) ? null : name.Trim(), keepOld: true);
            return true;
        }

        /// <summary>Make the design the country's current one of the archetype (CreateTankDesignCommand): a catalogue
        /// entry "TAG:Light Tank II 3" (the fixed design of its chassis names it and gives its picture) for new
        /// lines; the production AI switches its lines to it. A design of the player's designer has its own name
        /// (DISPLAYNAME) and leaves the old design current (KEEPOLD).</summary>
        public static void Create(GameState gameState, ushort country, int archetype, string spec, Design d,
                                  string displayName = null, bool keepOld = false)
        {
            var t = types[d.Type];
            var st = StatsOf(d);
            string tag = gameState.Countries.GetCountryTag(country);
            designCount.TryGetValue(country, out int n);
            designCount[country] = ++n;
            var legacy = Hoi4EquipmentCatalog.Get(t.Legacy);
            string general = legacy?.General ?? d.Type;
            var e = new Hoi4EquipmentCatalog.Entry
            {
                Name = $"{tag}:{general} {n}", Archetype = t.Archetype, Year = t.Year,
                Cost = st.TryGetValue("build_cost_ic", out var cost) ? cost : FP.One,
                General = displayName != null ? general : $"{general} ({n})", DisplayName = displayName, ArchetypeName = legacy?.ArchetypeName, Sprite = Hoi4EquipmentCatalog.SpriteName(tag, t.Legacy) ?? legacy?.Sprite,
                Chassis = d.Type, Family = t.Family, ChassisParent = t.Parent, LegacyOf = t.Legacy, Owner = tag, Design = d,
            };
            foreach (string k in new[] { "soft_attack", "hard_attack", "defense", "breakthrough", "hardness", "armor_value", "ap_attack", "air_attack", "reliability", "maximum_speed" })
                e.Stats[k] = st.TryGetValue(k, out var v) ? v : FP.Zero;
            e.Resolve();
            Hoi4EquipmentCatalog.Register(e);
            Hoi4Production.Instance.SetBuildable(country, archetype, e.Name, $"tank design {spec}: {d.Describe()}", keepOld);
            Core.Recording.SessionRecorder.Note("tank_design", "new", country, 0, 0, 0,
                $"{e.Name} ({spec}): {d.Describe()} | soft {e.SoftAttack.ToFloat():0.0} hard {e.HardAttack.ToFloat():0.0} " +
                $"ap {e.ApAttack.ToFloat():0.0} armor {e.ArmorValue.ToFloat():0.0} bt {e.Breakthrough.ToFloat():0.0} cost {e.Cost.ToFloat():0.00}");
        }
    }

    /// <summary>The country saves a design made in the tank designer from one of its own tank designs (Base), under
    /// Name. Costs army experience (Hoi4TankDesigns.DesignXp).</summary>
    public sealed class SaveTankDesignCommand : Core.Commands.BaseCommand
    {
        public ushort CountryId;
        public string Base, Name, Type, Modules, Upgrades;

        public override bool Validate(GameState gameState) =>
            Hoi4TankDesigns.IsKnownType(Type) && Hoi4TankDesigns.CanSave(CountryId, Base, Hoi4TankDesigns.Unpack(Type, Modules, Upgrades));

        public override void Execute(GameState gameState) =>
            Hoi4TankDesigns.Save(gameState, CountryId, Base, Name, Hoi4TankDesigns.Unpack(Type, Modules, Upgrades));

        public override void Undo(GameState gameState) { }

        public override void Serialize(BinaryWriter w)
        {
            w.Write(CountryId); w.Write(Base ?? ""); w.Write(Name ?? ""); w.Write(Type ?? ""); w.Write(Modules ?? ""); w.Write(Upgrades ?? "");
        }

        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16(); Base = r.ReadString(); Name = r.ReadString(); Type = r.ReadString(); Modules = r.ReadString(); Upgrades = r.ReadString();
        }
    }

    /// <summary>The country adopts a tank design for an archetype (the AI designer, Hoi4TankDesigns): it becomes
    /// what new lines of the archetype build.</summary>
    public sealed class CreateTankDesignCommand : Core.Commands.BaseCommand
    {
        public ushort CountryId;
        public int Archetype;
        public string Spec, Type, Modules, Upgrades;

        public override bool Validate(GameState gameState) =>
            CountryId != 0 && Hoi4Production.Instance != null && Hoi4TankDesigns.IsKnownType(Type)
            && Archetype >= 0 && Archetype < Hoi4.Units.Hoi4Divisions.Archetypes.Length;

        public override void Execute(GameState gameState) =>
            Hoi4TankDesigns.Create(gameState, CountryId, Archetype, Spec, Hoi4TankDesigns.Unpack(Type, Modules, Upgrades));

        public override void Undo(GameState gameState) { }

        public override void Serialize(BinaryWriter w)
        {
            w.Write(CountryId); w.Write(Archetype); w.Write(Spec ?? ""); w.Write(Type ?? ""); w.Write(Modules ?? ""); w.Write(Upgrades ?? "");
        }

        public override void Deserialize(BinaryReader r)
        {
            CountryId = r.ReadUInt16(); Archetype = r.ReadInt32(); Spec = r.ReadString(); Type = r.ReadString(); Modules = r.ReadString(); Upgrades = r.ReadString();
        }
    }
}
