using System.Collections.Generic;
using Core;
using Hoi4.Research;
using Newtonsoft.Json.Linq;

namespace Hoi4.Navy
{
    /// <summary>
    /// GAME: the AI's ship designs, from common/ai_equipment's naval groups (Tools/prototypes/navy/naval_production.py
    /// checks the rules against the designs the real AI made in recorded games: 55% the same module categories, 36%
    /// module for module; most of the rest is research timing):
    /// - Per role (naval_screen, naval_submarine, naval_capital_bb...), the enabled design of the highest priority
    ///   (group priority x design priority, their modifiers' triggers) that the country can build, then match value.
    /// - A design spec's hull must be unlocked. Each slot of its target takes: a module named (when unlocked, else the
    ///   newest of its category), a category's newest unlocked module, nothing ("empty"), any_of's first that fits;
    ///   "&gt; m" the newest of m's category newer than m, "&lt; m" one older. A required slot left empty, or a
    ///   requirements module missing, and the spec can't be built. The slots the target leaves out stay empty (filling
    ///   them from allowed_modules matched the real AI less: 91 against 155).
    /// - A role's design is made (CreateShipDesignCommand) when the role has none or its best differs from the one it
    ///   has; the production AI builds each role's design (Hoi4ProductionAI). Countries without dockyards are
    ///   skipped. Each country is looked at in its slot of the first week, when a technology of its unlocks a hull
    ///   or module, and every 30 days. The player designs its own (the designer screen comes with the UI).
    /// Countries and specs go in id and file order: the same on every machine.
    /// </summary>
    public static partial class Hoi4ShipDesigns
    {
        static int CycleDays => Hoi4.AI.Hoi4AIDefines.Acting.Designs.CycleDays;
        static int FirstDays => Hoi4.AI.Hoi4AIDefines.Acting.Designs.FirstDays;

        sealed class AiSpec
        {
            public string Name, Hull;
            public double Match;
            public JObject Priority;
            public JArray EnableJson;
            public Hoi4ResearchAI.Trigger Enable;
            public readonly List<(string slot, string op, JToken want)> Modules = new List<(string, string, JToken)>();
            public string[] Requires;
        }

        sealed class AiGroup
        {
            public string Name;
            public string[] Roles, Blocked, Available;
            public JObject Priority;
            public readonly List<AiSpec> Specs = new List<AiSpec>();
        }

        static readonly List<AiGroup> aiGroups = new List<AiGroup>();
        static bool aiCompiled, subscribed;
        static readonly Dictionary<JToken, Hoi4ResearchAI.Trigger> aiTriggers = new Dictionary<JToken, Hoi4ResearchAI.Trigger>();
        static readonly Dictionary<ushort, Dictionary<string, string>> roleDesigns = new Dictionary<ushort, Dictionary<string, string>>();
        static readonly HashSet<ushort> designed = new HashSet<ushort>(), due = new HashSet<ushort>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetAi() { aiTriggers.Clear(); designed.Clear(); due.Clear(); subscribed = false; }

        static void LoadAi(JArray groups)
        {
            if (groups == null) return;
            foreach (JObject g in groups)
            {
                var group = new AiGroup
                {
                    Name = (string)g["group"], Roles = Strings(g["roles"]), Blocked = Strings(g["blocked"]),
                    Available = Strings(g["available"]), Priority = g["priority"] as JObject,
                };
                if (g["designs"] is JArray ds)
                    foreach (JObject d in ds)
                    {
                        var spec = new AiSpec
                        {
                            Name = (string)d["name"], Hull = (string)d["type"], Match = (double?)d["match"] ?? 0,
                            Priority = d["priority"] as JObject, EnableJson = d["enable"] as JArray, Requires = Strings(d["requires"]),
                        };
                        if (d["modules"] is JArray ms) foreach (JArray m in ms) spec.Modules.Add(((string)m[0], (string)m[1], m[2]));
                        group.Specs.Add(spec);
                    }
                aiGroups.Add(group);
            }
        }

        /// <summary>The design the country builds for an AI role (null: none yet).</summary>
        public static Design RoleDesign(ushort country, string role)
        {
            EnsureLoaded();
            return roleDesigns.TryGetValue(country, out var r) && r.TryGetValue(role, out var id) ? Get(id) : null;
        }

        /// <summary>The roles the country has a design for, in name order.</summary>
        public static List<string> Roles(ushort country)
        {
            var l = new List<string>();
            if (roleDesigns.TryGetValue(country, out var r)) l.AddRange(r.Keys);
            l.Sort(System.StringComparer.Ordinal);
            return l;
        }

        /// <summary>A design was made for a role (CreateShipDesignCommand): the role builds it from now on.</summary>
        public static void SetRole(ushort country, string role, string design)
        {
            if (!roleDesigns.TryGetValue(country, out var r)) roleDesigns[country] = r = new Dictionary<string, string>();
            r[role] = design;
        }

        /// <summary>After a load: the roles from the saved designs (each design keeps the role it was made for).</summary>
        public static void RebuildRoles(GameState gameState)
        {
            roleDesigns.Clear();
            var list = new List<Design>(designs.Values);
            list.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
            foreach (var d in list)
            {
                if (d.Role == null || d.Tag == null) continue;
                ushort c = gameState.Countries.GetCountryIdFromTag(d.Tag);
                if (c != 0) SetRole(c, d.Role, d.Id);
            }
        }

        static void CompileAi()
        {
            if (aiCompiled) return;
            aiCompiled = true;
            foreach (var g in aiGroups)
                foreach (var s in g.Specs)
                    s.Enable = s.EnableJson != null ? Hoi4ResearchAI.CompileTrigger(s.EnableJson) : null;
        }

        /// <summary>Daily, host only (Hoi4Simulation, with the tank designs): each country but the player's that has
        /// dockyards, in its slot of the first week, when research unlocked a hull or module, and every 30 days.</summary>
        public static void SimulateDay(int day, ushort player)
        {
            var research = Hoi4Research.Instance;
            var production = Hoi4.Production.Hoi4Production.Instance;
            EnsureLoaded();
            if (aiGroups.Count == 0 || research == null || !research.IsReady || production == null || !production.IsReady) return;
            CompileAi();
            if (!subscribed) { research.Researched += OnResearched; subscribed = true; }
            var gameState = Engine.ArchonEngine.Instance.GameState;
            var countries = new List<ushort>(production.Countries);
            countries.Sort();
            foreach (ushort c in countries)
            {
                if (c == player || production.Dockyards(c) == 0) continue;
                bool first = !designed.Contains(c) && c % Hoi4.AI.Hoi4AIDefines.For(c).Designs.FirstDays == day % Hoi4.AI.Hoi4AIDefines.For(c).Designs.FirstDays;
                if (first) designed.Add(c);
                if (first || due.Contains(c) || c % Hoi4.AI.Hoi4AIDefines.For(c).Designs.CycleDays == day % Hoi4.AI.Hoi4AIDefines.For(c).Designs.CycleDays) DesignFor(gameState, c, day);
            }
            due.Clear();
        }

        static void OnResearched(ushort country, int tech)
        {
            var t = Hoi4Research.Instance?.Tech(tech);
            if (t == null) return;
            foreach (var kv in hullTech) if (kv.Value == t.Id) { due.Add(country); return; }
            foreach (var kv in moduleTech) if (kv.Value == t.Id) { due.Add(country); return; }
        }

        /// <summary>Per role, the best design the country can build now; made when the role's differs.</summary>
        static void DesignFor(GameState gameState, ushort country, int day)
        {
            using var acting = Hoi4.AI.Hoi4AIDefines.Act(country); // the AI values of this country's turn
            var haveHulls = new HashSet<string>();
            var haveModules = new HashSet<string>();
            Unlocked(country, haveHulls, haveModules);
            string tag = gameState.Countries.GetCountryTag(country);
            var best = new Dictionary<string, (double priority, double match, string hull, Dictionary<string, string> mods)>();
            var order = new List<string>();
            foreach (var g in aiGroups)
            {
                if (System.Array.IndexOf(g.Blocked, tag) >= 0 || (g.Available.Length > 0 && System.Array.IndexOf(g.Available, tag) < 0)) continue;
                double gp = Hoi4ResearchAI.Weight(g.Priority, country, day, aiTriggers);
                if (gp <= 0) continue;
                foreach (var spec in g.Specs)
                {
                    if (spec.Enable != null && Hoi4ResearchAI.Evaluate(spec.Enable, country, day) != 1) continue;
                    double p = gp * Hoi4ResearchAI.Weight(spec.Priority, country, day, aiTriggers);
                    if (p <= 0) continue;
                    var mods = Build(spec, haveHulls, haveModules);
                    if (mods == null) continue;
                    foreach (string role in g.Roles)
                    {
                        if (!best.ContainsKey(role)) order.Add(role);
                        if (!best.TryGetValue(role, out var b) || p > b.priority || (p == b.priority && spec.Match > b.match))
                            best[role] = (p, spec.Match, spec.Hull, mods);
                    }
                }
            }
            foreach (string role in order)
            {
                var (_, _, hull, mods) = best[role];
                var have = RoleDesign(country, role);
                if (have != null && have.Hull == hull && Same(have.Modules, mods)) continue;
                gameState.TryExecuteCommand(new CreateShipDesignCommand
                {
                    CountryId = country, Name = NewDesignName(tag, hull, mods), Hull = hull, Modules = Pack(mods), Role = role,
                }, out _);
            }
        }

        static bool Same(Dictionary<string, string> a, Dictionary<string, string> b)
        {
            if (a.Count != b.Count) return false;
            foreach (var kv in a) if (!b.TryGetValue(kv.Key, out var v) || v != kv.Value) return false;
            return true;
        }

        /// <summary>The hull's name ("Basic Destroyer", as HOI4's AI names its designs), numbered when the country
        /// already has a different design of that name.</summary>
        static string NewDesignName(string tag, string hull, Dictionary<string, string> mods)
        {
            string name = hulls[hull].Name.Trim();
            for (int i = 1; ; i++)
            {
                string n = i == 1 ? name : name + " " + i;
                if (!designs.TryGetValue(tag + ":" + n, out var d) || (d.Hull == hull && Same(d.Modules, mods))) return n;
            }
        }

        /// <summary>The modules an AI spec gives the hull (slot -> module), null when it can't be built.</summary>
        static Dictionary<string, string> Build(AiSpec spec, HashSet<string> haveHulls, HashSet<string> haveModules)
        {
            if (spec.Hull == null || !haveHulls.Contains(spec.Hull) || !hulls.TryGetValue(spec.Hull, out var h)) return null;
            var chosen = new Dictionary<string, string>();
            foreach (var (slot, required, _) in h.Slots)
            {
                (string op, JToken want) w = default;
                bool found = false;
                foreach (var (s, op, want) in spec.Modules)
                    if (s == slot) { w = (op, want); found = true; }
                if (!found) continue;
                if (w.want.Type == JTokenType.String && (string)w.want == "empty" && w.op == "=") continue;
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
                        string cat = m.Category;
                        if (w.op == ">") pick = BestOf(cat, h, slot, haveModules, x => Newer(x, o));
                        else if (w.op == "<") pick = BestOf(cat, h, slot, haveModules, x => Newer(o, x));
                        else if (haveModules.Contains(o) && Fits(h, slot, o)) pick = o;
                        else pick = BestOf(cat, h, slot, haveModules, null);
                    }
                    else pick = BestOf(o, h, slot, haveModules, null); // a category
                    if (pick != null) break;
                }
                if (pick == null)
                {
                    if (required) return null;
                    continue;
                }
                chosen[slot] = pick;
            }
            foreach (var (slot, required, _) in h.Slots)
                if (required && !chosen.ContainsKey(slot)) return null;
            foreach (string need in spec.Requires)
                if (!chosen.ContainsValue(need)) return null;
            return chosen;
        }

        static string BestOf(string category, HullDef h, string slot, HashSet<string> have, System.Func<string, bool> keep)
        {
            string best = null;
            foreach (var m in modules.Values) // file order, then the newest wins
                if (m.Category == category && have.Contains(m.Id) && Fits(h, slot, m.Id) && (keep == null || keep(m.Id))
                    && (best == null || Newer(m.Id, best))) best = m.Id;
            return best;
        }

        public static string Pack(IEnumerable<KeyValuePair<string, string>> mods)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in mods) sb.Append(kv.Key).Append('=').Append(kv.Value).Append(';');
            return sb.ToString();
        }

        public static List<KeyValuePair<string, string>> Unpack(string packed)
        {
            var l = new List<KeyValuePair<string, string>>();
            foreach (var part in (packed ?? "").Split(';'))
            {
                int i = part.IndexOf('=');
                if (i > 0) l.Add(new KeyValuePair<string, string>(part.Substring(0, i), part.Substring(i + 1)));
            }
            return l;
        }
    }
}
