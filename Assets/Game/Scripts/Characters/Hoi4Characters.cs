using System.Collections.Generic;
using System.IO;
using Core;
using Core.Characters;
using Core.Loaders;
using Core.Modding;
using Hoi4.Modifiers;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Characters
{
    /// <summary>
    /// GAME: HOI4's characters on the engine's CharacterSystem (GameState.Characters), from
    /// common/hoi4_characters.json5 (Tools/hoi4_characters.py).
    ///
    /// Roles in the engine (interned names):
    /// - "country_leader": the country's leader holds it active (one at a time). The game keeps each character's
    ///   leader roles (one per ideology: Horthy is a regent under oligarchism and fascism) and which one they rule
    ///   under; the traits of that one are the role's traits in the engine. Their modifiers go to Hoi4Modifiers (a
    ///   custom source per country: LeaderSourceBase).
    /// - an advisor slot ("political_advisor", "army_chief", "theorist"...): hired when active. HOI4 hires an
    ///   advisor as their idea token, an idea in the slot carrying their traits' modifiers (hoi4_ideas.json5), so
    ///   hiring adds that idea and firing removes it.
    /// - "corps_commander", "field_marshal", "navy_leader": their skills and the armies they lead stay with
    ///   Hoi4Commanders and Hoi4Armies.
    ///
    /// At the start every character of the file is created (in key order: the same ids everywhere), those a
    /// country's history recruits join it, its ruling party's leader rules and history's advisors are hired.
    /// Change only from commands or the daily tick (scripts' effects run there).
    /// </summary>
    public static class Hoi4Characters
    {
        public const string File = "common/hoi4_characters.json5";
        const uint LeaderSourceBase = 0x03000000;    // Hoi4Modifiers custom source of the leader's traits (+0)

        public sealed class LeaderRole { public string Ideology, Group; public string[] Traits; public int Id = -1; }
        public sealed class AdvisorRole { public string Slot, Token, Ledger; public double Cost; public bool CanFire = true; public string[] Traits; }

        sealed class Info
        {
            public string Name;
            public readonly List<LeaderRole> Leader = new List<LeaderRole>();
            public int Ruling = -1;                             // the leader role they rule (or would) under
            public readonly Dictionary<string, AdvisorRole> Advisor = new Dictionary<string, AdvisorRole>();
        }

        static readonly Dictionary<int, Info> infos = new Dictionary<int, Info>();
        static readonly Dictionary<string, Dictionary<string, double>> traitModifiers = new Dictionary<string, Dictionary<string, double>>();
        static readonly Dictionary<string, int> traitSprites = new Dictionary<string, int>();
        static readonly HashSet<string> advisorSlots = new HashSet<string>();
        static readonly Dictionary<string, string> subIdeologies = new Dictionary<string, string>();   // nazism -> fascism
        static readonly Dictionary<string, string> texts = new Dictionary<string, string>();          // names: traits, sub-ideologies, slots
        static readonly Dictionary<string, int> byToken = new Dictionary<string, int>();
        static readonly List<int> scratch = new List<int>();
        // each country's party leaders by ideology group, made by promote_leader (create_country_leader too)
        static readonly Dictionary<(ushort, string), int> partyLeaders = new Dictionary<(ushort, string), int>();
        static CharacterSystem system;
        static GameState gameState;
        static int created;
        public static int LeaderRoleId { get; private set; }

        public static bool IsReady => system != null;
        public static CharacterSystem System => system;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            infos.Clear();
            traitModifiers.Clear();
            traitSprites.Clear();
            advisorSlots.Clear();
            subIdeologies.Clear();
            texts.Clear();
            byToken.Clear();
            partyLeaders.Clear();
            system = null;
            gameState = null;
            created = 0;
            LeaderRoleId = 0;
        }

        /// <summary>Load the characters and set up the start (after Hoi4Modifiers: leaders' traits go there).</summary>
        public static void Initialize(GameState state)
        {
            Reset();
            gameState = state;
            system = state.Characters;
            system.Clear();
            LeaderRoleId = system.Intern("country_leader");
            string path = DataFileResolver.Resolve(File);
            if (!global::System.IO.File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Characters: no {File} (run Tools/hoi4_convert.py); no characters", "game_characters");
                return;
            }
            var root = Json5Loader.LoadJson5File(path);
            if (root["traits"] is JObject traits)
                foreach (var t in traits.Properties())
                {
                    var mods = new Dictionary<string, double>();
                    if (t.Value["modifiers"] is JObject m)
                        foreach (var x in m.Properties()) mods[x.Name] = (double)x.Value;
                    traitModifiers[t.Name] = mods;
                    if (t.Value["name"] != null) texts["trait:" + t.Name] = (string)t.Value["name"];
                    if (t.Value["sprite"] != null) traitSprites[t.Name] = (int)t.Value["sprite"];
                }
            if (root["ideologies"] is JObject subs)
                foreach (var p in subs.Properties()) subIdeologies[p.Name] = (string)p.Value;
            if (root["ideology_names"] is JObject ins)
                foreach (var p in ins.Properties()) texts["ideology:" + p.Name] = (string)p.Value;
            if (root["slots"] is JObject sls)
                foreach (var p in sls.Properties()) texts["slot:" + p.Name] = (string)p.Value;
            if (root["characters"] is JObject chars)
                foreach (var p in chars.Properties())      // sorted by key in the file: the same ids everywhere
                {
                    int id = system.Create(p.Name);
                    var info = new Info { Name = (string)p.Value["name"] ?? p.Name };
                    infos[id] = info;
                    if (!(p.Value["roles"] is JArray roles)) continue;
                    foreach (var r in roles)
                    {
                        string kind = (string)r["role"];
                        string[] tr = Strings(r["traits"]);
                        if (kind == "country_leader")
                        {
                            info.Leader.Add(new LeaderRole { Ideology = (string)r["ideology"], Group = (string)r["group"], Traits = tr, Id = r["id"] != null ? (int)r["id"] : -1 });
                            system.AddRole(id, LeaderRoleId);
                        }
                        else if (kind == "advisor")
                        {
                            var a = new AdvisorRole
                            {
                                Slot = (string)r["slot"], Token = (string)r["token"], Ledger = (string)r["ledger"],
                                Cost = r["cost"] != null ? (double)r["cost"] : 150, CanFire = r["fire"] == null || (bool)r["fire"], Traits = tr,
                            };
                            if (string.IsNullOrEmpty(a.Slot)) continue;
                            info.Advisor[a.Slot] = a;
                            advisorSlots.Add(a.Slot);
                            if (!string.IsNullOrEmpty(a.Token) && !byToken.ContainsKey(a.Token)) byToken[a.Token] = id;
                            int role = system.Intern(a.Slot);
                            system.AddRole(id, role);
                            foreach (string t in tr) system.AddTrait(id, system.Intern(t), role);
                        }
                        else
                        {
                            int role = system.Intern(kind);
                            system.AddRole(id, role);
                            foreach (string t in tr) system.AddTrait(id, system.Intern(t), role);
                        }
                    }
                }
            int countries = 0;
            if (root["start"] is JObject start)
                foreach (var p in start.Properties())
                {
                    ushort country = state.Countries.GetCountryIdFromTag(p.Name);
                    if (country == 0) continue;
                    countries++;
                    foreach (string key in Strings(p.Value["recruited"])) system.SetCountry(system.Find(key), country);
                    string leader = (string)p.Value["leader"];
                    if (leader != null) Promote(country, system.Find(leader), null, quiet: true);
                    foreach (string key in Strings(p.Value["advisors"])) Hire(country, system.Find(key), null);
                }
            ArchonLogger.Log($"Hoi4Characters: {system.Count} characters, {countries} countries", "game_characters");
        }

        // ---- lookups ------------------------------------------------------------------------------------------

        /// <summary>A character by key (the data's id), 0 when none.</summary>
        public static int Find(string key) => system?.Find(key) ?? 0;

        /// <summary>The character whose advisor role has this idea token (HOI4's show_ideas_tooltip names them so).</summary>
        public static int ByToken(string token) => token != null && byToken.TryGetValue(token, out int id) ? id : 0;

        public static string Key(int id) => system?.Key(id);

        /// <summary>A character's name, its key when unknown.</summary>
        public static string Name(int id) => infos.TryGetValue(id, out var i) ? i.Name : system?.Key(id) ?? "";

        public static string NameOf(string key)
        {
            int id = Find(key);
            return id != 0 ? Name(id) : key ?? "";
        }

        public static ushort CountryOf(int id) => system?.Country(id) ?? 0;

        /// <summary>The country's leader, 0 when it has none.</summary>
        /// <summary>The country leader's name ("" without one): a breakdown's name for the leader's traits.</summary>
        static string LeaderName(ushort country) => Name(Leader(country));

        public static int Leader(ushort country) => system == null ? 0 : system.FirstActive(country, LeaderRoleId);

        public static bool IsLeader(int id) => system != null && system.IsActive(id, LeaderRoleId);

        /// <summary>The leader role a character rules (or would rule) under, null when they have none.</summary>
        public static LeaderRole LeaderRoleOf(int id) =>
            infos.TryGetValue(id, out var i) && i.Leader.Count > 0 ? i.Leader[i.Ruling >= 0 ? i.Ruling : 0] : null;

        public static IReadOnlyList<LeaderRole> LeaderRoles(int id) =>
            infos.TryGetValue(id, out var i) ? i.Leader : (IReadOnlyList<LeaderRole>)global::System.Array.Empty<LeaderRole>();

        public static AdvisorRole Advisor(int id, string slot) =>
            slot != null && infos.TryGetValue(id, out var i) && i.Advisor.TryGetValue(slot, out var a) ? a : null;

        public static IEnumerable<AdvisorRole> Advisors(int id) =>
            infos.TryGetValue(id, out var i) ? i.Advisor.Values : (IEnumerable<AdvisorRole>)global::System.Array.Empty<AdvisorRole>();

        public static bool IsAdvisorSlot(string slot) => slot != null && advisorSlots.Contains(slot);

        /// <summary>Whether the character is hired as an advisor (in any slot, or that one).</summary>
        public static bool IsHired(int id, string slot = null)
        {
            if (system == null || !infos.TryGetValue(id, out var i)) return false;
            foreach (var a in i.Advisor.Values)
                if ((slot == null || a.Slot == slot) && system.IsActive(id, system.NameId(a.Slot))) return true;
            return false;
        }

        public static bool HasRole(int id, string role) => system != null && system.HasRole(id, system.NameId(role));

        /// <summary>Whether the character has the trait (under any role, or that one).</summary>
        public static bool HasTrait(int id, string trait, string role = null) =>
            system != null && system.HasTrait(id, system.NameId(trait), role == null ? 0 : system.NameId(role));

        /// <summary>A trait's modifiers (common/country_leader), empty when it has none.</summary>
        public static IReadOnlyDictionary<string, double> TraitModifiers(string trait) =>
            trait != null && traitModifiers.TryGetValue(trait, out var m) ? m : (IReadOnlyDictionary<string, double>)new Dictionary<string, double>();

        // ---- changes ------------------------------------------------------------------------------------------

        /// <summary>Make the character the country's leader (HOI4's promote_character, a new leader): the leader role
        /// of the ideology (its group, the sub-ideology itself, or the ruling party's), the first otherwise. Recruits
        /// them; the old leader stays, out of office.</summary>
        public static bool Promote(ushort country, int id, string ideology, bool quiet = false)
        {
            if (system == null || country == 0 || !infos.TryGetValue(id, out var info) || !system.IsAlive(id)) return false;
            if (info.Leader.Count == 0) return false;
            string group = ideology != null ? GroupOf(ideology) : Hoi4Politics.Ruling(country);
            int pick = info.Leader.FindIndex(r => r.Ideology == ideology || r.Group == group);
            info.Ruling = pick >= 0 ? pick : 0;
            if (system.Country(id) != country) system.SetCountry(id, country);
            int old = Leader(country);
            if (old != 0 && old != id) system.SetActive(old, LeaderRoleId, false);
            SetLeaderTraits(id, info.Leader[info.Ruling].Traits);
            system.SetActive(id, LeaderRoleId, true);
            if (!quiet) Note(country, "leader", id, info.Leader[info.Ruling].Ideology);
            ApplyLeader(country);
            return true;
        }

        /// <summary>The ruling party changed: its leader takes over (the first of the country's characters with a
        /// leader role of the new ideology), unless the leader already has one of it.</summary>
        public static void RulingChanged(ushort country)
        {
            if (system == null) return;
            string group = Hoi4Politics.Ruling(country);
            int now = Leader(country);
            if (now != 0 && infos.TryGetValue(now, out var cur))
            {
                int has = cur.Leader.FindIndex(r => r.Group == group);
                if (has >= 0)
                {
                    if (has != cur.Ruling) { cur.Ruling = has; SetLeaderTraits(now, cur.Leader[has].Traits); ApplyLeader(country); }
                    return;
                }
            }
            // the party's own leader first (made so by promote_leader while out of power), then the first in id order
            if (partyLeaders.TryGetValue((country, group), out int chosen) && system.IsAlive(chosen) && system.Country(chosen) == country
                && infos.TryGetValue(chosen, out var ci) && ci.Leader.Exists(r => r.Group == group))
            {
                Promote(country, chosen, group);
                return;
            }
            system.WithRole(country, LeaderRoleId, false, scratch);
            foreach (int id in scratch)
                if (infos.TryGetValue(id, out var info) && info.Leader.Exists(r => r.Group == group))
                {
                    Promote(country, id, group);
                    return;
                }
            if (now != 0) { system.SetActive(now, LeaderRoleId, false); ApplyLeader(country); }
        }

        /// <summary>A revolter that won its civil war becomes the original (Hoi4CivilWars.TakeOver): its characters
        /// go over, and the leaders of its parties lead the original's.</summary>
        public static void TakeOver(ushort from, ushort to)
        {
            if (system == null || from == 0 || to == 0 || from == to) return;
            foreach (int id in new List<int>(system.Of(from)))
                if (system.IsAlive(id)) system.SetCountry(id, to);
            foreach (var kv in new List<KeyValuePair<(ushort, string), int>>(partyLeaders))
                if (kv.Key.Item1 == from) partyLeaders[(to, kv.Key.Item2)] = kv.Value;
            RulingChanged(to);
        }

        /// <summary>retire_ideology_leader: the leader of the ideology's party retires (the country's leader when it
        /// rules; else the one promoted to lead it, else the first character with a leader role of it).</summary>
        public static void RetirePartyLeader(ushort country, string ideology)
        {
            if (system == null || country == 0) return;
            string group = GroupOf(ideology);
            int pick = 0;
            if (Hoi4Politics.Ruling(country) == group) pick = Leader(country);
            if (pick == 0 && partyLeaders.TryGetValue((country, group), out int chosen) && system.IsAlive(chosen)
                && system.Country(chosen) == country)
                pick = chosen;
            if (pick == 0)
            {
                system.WithRole(country, LeaderRoleId, false, scratch);
                foreach (int id in scratch)
                    if (infos.TryGetValue(id, out var info) && info.Leader.Exists(r => r.Group == group)) { pick = id; break; }
            }
            if (pick != 0) Remove(pick, CharacterStatus.Retired);
        }

        /// <summary>A civil war's new country (Hoi4CivilWars) takes the revolting party's leader with it: the one
        /// promoted to lead it, else the first of the original's characters with a leader role of its ideology, not
        /// the original's leader. The new country's leader is then picked as for any change of government.</summary>
        public static void CivilWarLeader(ushort from, ushort to, string ideology)
        {
            if (system == null || from == 0 || to == 0) return;
            string group = GroupOf(ideology);
            int now = Leader(from), pick = 0;
            if (partyLeaders.TryGetValue((from, group), out int chosen) && chosen != now && system.IsAlive(chosen)
                && system.Country(chosen) == from)
                pick = chosen;
            if (pick == 0)
            {
                system.WithRole(from, LeaderRoleId, false, scratch);
                foreach (int id in scratch)
                    if (id != now && infos.TryGetValue(id, out var info) && info.Leader.Exists(r => r.Group == group)) { pick = id; break; }
            }
            if (pick != 0) { Recruit(to, pick); partyLeaders[(to, group)] = pick; }
            RulingChanged(to);
        }

        /// <summary>Give a character a leader role (add_country_leader_role). promote (promote_leader): they lead
        /// that ideology's party, and the country when the party rules (else when it comes to power).</summary>
        public static void AddLeaderRole(ushort country, int id, string ideology, string[] traits, bool promote)
        {
            if (system == null || !infos.TryGetValue(id, out var info)) return;
            string group = GroupOf(ideology);
            info.Leader.RemoveAll(r => r.Ideology == ideology);
            info.Leader.Add(new LeaderRole { Ideology = ideology, Group = group, Traits = traits ?? global::System.Array.Empty<string>() });
            system.AddRole(id, LeaderRoleId);
            if (country != 0 && system.Country(id) != country) system.SetCountry(id, country);
            if (promote) LeadParty(system.Country(id), id, ideology);
        }

        /// <summary>The character leads their ideology's party: the country's leader when it rules, else the one
        /// who takes over when it comes to power (RulingChanged).</summary>
        public static void LeadParty(ushort country, int id, string ideology)
        {
            if (country == 0) return;
            string group = GroupOf(ideology);
            partyLeaders[(country, group)] = id;
            if (group == Hoi4Politics.Ruling(country)) Promote(country, id, ideology);
        }

        /// <summary>Take a character's leader role of an ideology (all of them: null); a leader without one left
        /// leaves office.</summary>
        public static void RemoveLeaderRole(int id, string ideology)
        {
            if (system == null || !infos.TryGetValue(id, out var info)) return;
            info.Leader.RemoveAll(r => ideology == null || r.Ideology == ideology || r.Group == ideology);
            info.Ruling = -1;
            if (info.Leader.Count > 0) return;
            ushort country = system.Country(id);
            bool was = IsLeader(id);
            system.RemoveRole(id, LeaderRoleId);
            if (was) ApplyLeader(country);
        }

        /// <summary>Make a new character who leads their party (create_country_leader), and so the country when it
        /// rules. The key is
        /// TAG_created_leader_N (N in creation order: the same everywhere).</summary>
        public static int CreateLeader(ushort country, string name, string ideology, string[] traits)
        {
            if (system == null || country == 0) return 0;
            string tag = gameState.Countries.GetCountryTag(country);
            int id = system.Create($"{tag}_created_leader_{++created}", country);
            infos[id] = new Info { Name = name ?? tag };
            AddLeaderRole(country, id, ideology ?? Hoi4Politics.Ruling(country), traits, promote: true);
            return id;
        }

        /// <summary>Hire an advisor (activate_advisor): the slot's role (the first they have when null), and their
        /// idea. Recruits them.</summary>
        public static bool Hire(ushort country, int id, string slot)
        {
            if (system == null || country == 0 || !infos.TryGetValue(id, out var info) || !system.IsAlive(id)) return false;
            AdvisorRole a = null;
            if (slot != null) info.Advisor.TryGetValue(slot, out a);
            else foreach (var x in info.Advisor.Values) { a = x; break; }
            if (a == null) return false;
            if (system.Country(id) != country) system.SetCountry(id, country);
            system.SetActive(id, system.Intern(a.Slot), true);
            if (!string.IsNullOrEmpty(a.Token)) Hoi4Modifiers.AddIdea(country, a.Token);
            return true;
        }

        /// <summary>Fire an advisor (deactivate_advisor): every slot they are hired in, or that one.</summary>
        public static void Fire(int id, string slot = null)
        {
            if (system == null || !infos.TryGetValue(id, out var info)) return;
            ushort country = system.Country(id);
            foreach (var a in info.Advisor.Values)
            {
                if (slot != null && a.Slot != slot) continue;
                int role = system.NameId(a.Slot);
                if (!system.IsActive(id, role)) continue;
                system.SetActive(id, role, false);
                if (!string.IsNullOrEmpty(a.Token)) Hoi4Modifiers.RemoveIdea(country, a.Token);
            }
        }

        /// <summary>Give an advisor role (add_advisor_role), and hire them when activate.</summary>
        public static void AddAdvisorRole(ushort country, int id, AdvisorRole role, bool activate)
        {
            if (system == null || role?.Slot == null || !infos.TryGetValue(id, out var info)) return;
            info.Advisor[role.Slot] = role;
            advisorSlots.Add(role.Slot);
            if (!string.IsNullOrEmpty(role.Token) && !byToken.ContainsKey(role.Token)) byToken[role.Token] = id;
            int r = system.Intern(role.Slot);
            system.AddRole(id, r);
            foreach (string t in role.Traits ?? global::System.Array.Empty<string>()) system.AddTrait(id, system.Intern(t), r);
            if (country != 0 && system.Country(id) == 0) system.SetCountry(id, country);
            if (activate) Hire(country != 0 ? country : system.Country(id), id, role.Slot);
        }

        /// <summary>Take an advisor role (remove_advisor_role), firing them from it first.</summary>
        public static void RemoveAdvisorRole(int id, string slot)
        {
            if (system == null || slot == null || !infos.TryGetValue(id, out var info) || !info.Advisor.ContainsKey(slot)) return;
            Fire(id, slot);
            info.Advisor.Remove(slot);
            system.RemoveRole(id, system.NameId(slot));
        }

        /// <summary>Retire (retire_character) or kill: out of play, fired, out of office. A leader is followed by
        /// the ruling party's next.</summary>
        public static void Remove(int id, CharacterStatus status)
        {
            if (system == null || !system.IsAlive(id)) return;
            ushort country = system.Country(id);
            bool leader = IsLeader(id);
            Fire(id);
            system.SetStatus(id, status);
            Note(country, status == CharacterStatus.Dead ? "died" : "retired", id, "");
            if (leader) { RulingChanged(country); ApplyLeader(country); }
        }

        /// <summary>Recruit to a country (recruit_character), or move to another (set_nationality): fired and out
        /// of office in the old one.</summary>
        public static void Recruit(ushort country, int id)
        {
            if (system == null || country == 0 || !system.Exists(id)) return;
            ushort old = system.Country(id);
            if (old == country) return;
            bool leader = IsLeader(id);
            Fire(id);
            if (leader) system.SetActive(id, LeaderRoleId, false);
            system.SetCountry(id, country);
            if (leader && old != 0) { RulingChanged(old); ApplyLeader(old); }
        }

        /// <summary>Add a trait (add_trait, add_country_leader_trait: role "country_leader"); the leader's
        /// modifiers follow.</summary>
        public static void AddTrait(int id, string trait, string role)
        {
            if (system == null || trait == null) return;
            int r = role == null ? 0 : system.Intern(role);
            system.AddTrait(id, system.Intern(trait), r);
            if (r == LeaderRoleId && IsLeader(id)) ApplyLeader(system.Country(id));
        }

        public static void RemoveTrait(int id, string trait, string role)
        {
            if (system == null || trait == null) return;
            int r = role == null ? 0 : system.NameId(role);
            system.RemoveTrait(id, system.NameId(trait), r);
            if ((r == 0 || r == LeaderRoleId) && IsLeader(id)) ApplyLeader(system.Country(id));
        }

        public static void Rename(int id, string name)
        {
            if (infos.TryGetValue(id, out var info) && name != null) info.Name = name;
        }

        /// <summary>A trait's name (localised), its key when unknown.</summary>
        /// <summary>An advisor trait's category: its frame in HOI4's GFX_idea_traits_strip, 1-based
        /// (ADVISOR_CATEGORY_&lt;n&gt;: 13 Political, 10 Industry, 15 Intelligence...); 0 when it has none.</summary>
        public static int TraitSprite(string trait) => trait != null && traitSprites.TryGetValue(trait, out int s) ? s : 0;

        /// <summary>An advisor's category in a slot: their first trait's with one, 0 when none has.</summary>
        public static int AdvisorCategory(int id, string slot)
        {
            var role = Advisor(id, slot);
            if (role?.Traits == null) return 0;
            foreach (string t in role.Traits) { int s = TraitSprite(t); if (s > 0) return s; }
            return 0;
        }

        public static string TraitName(string trait) => trait != null && texts.TryGetValue("trait:" + trait, out string n) ? n : trait ?? "";

        /// <summary>A sub-ideology's name ("Nazism"); an ideology group's comes from Hoi4Politics.</summary>
        public static string IdeologyName(string ideology) =>
            ideology != null && texts.TryGetValue("ideology:" + ideology, out string n) ? n : Hoi4Politics.IdeologyName(ideology);

        /// <summary>An advisor slot's name ("Political Advisor").</summary>
        public static string SlotName(string slot) => slot != null && texts.TryGetValue("slot:" + slot, out string n) ? n : slot ?? "";

        /// <summary>Whether a leader role of the character has HOI4's leader id (has_country_leader = { id = 500 }).</summary>
        public static bool HasLeaderId(int id, int leaderId) =>
            infos.TryGetValue(id, out var i) && i.Leader.Exists(r => r.Id == leaderId);

        public static string GroupOf(string ideology)
        {
            if (ideology == null) return null;
            if (Hoi4Politics.Index(ideology) >= 0) return ideology;
            return subIdeologies.TryGetValue(ideology, out string g) ? g : ideology;
        }

        // ---- the leader's modifiers ---------------------------------------------------------------------------

        static void SetLeaderTraits(int id, string[] traits)
        {
            foreach (var (role, trait) in new List<(int, int)>(system.Traits(id)))
                if (role == LeaderRoleId) system.RemoveTrait(id, trait, LeaderRoleId);
            foreach (string t in traits) system.AddTrait(id, system.Intern(t), LeaderRoleId);
        }

        /// <summary>The country's leader's traits as one Hoi4Modifiers source (their sum; none without a leader).</summary>
        public static void ApplyLeader(ushort country)
        {
            if (system == null || country == 0 || !Hoi4Modifiers.IsReady) return;
            var values = LeaderValues(country);
            // a breakdown names the leader's traits by the leader ("Adolf Hitler: ...")
            Hoi4Modifiers.NameSource(Core.Modifiers.ModifierSource.SourceType.Custom, LeaderSourceBase, LeaderName);
            if (Hoi4Modifiers.SetSource(country, Core.Modifiers.ModifierSource.SourceType.Custom, LeaderSourceBase, values))
                Hoi4Modifiers.NotifyChanged(country);
        }

        /// <summary>The sum of the leader's traits' modifiers (null without a leader).</summary>
        static List<KeyValuePair<string, FP>> LeaderValues(ushort country)
        {
            int leader = Leader(country);
            if (leader == 0) return null;
            var sum = new SortedDictionary<string, double>(global::System.StringComparer.Ordinal);
            foreach (var (role, trait) in system.Traits(leader))
            {
                if (role != LeaderRoleId && role != 0) continue;
                foreach (var kv in TraitModifiers(system.Name(trait)))
                    sum[kv.Key] = (sum.TryGetValue(kv.Key, out double v) ? v : 0) + kv.Value;
            }
            var values = new List<KeyValuePair<string, FP>>(sum.Count);
            foreach (var kv in sum) values.Add(new KeyValuePair<string, FP>(kv.Key, FP.FromDouble(kv.Value)));
            return values;
        }

        // ---- save and load (Docs/save-load.md) ----------------------------------------------------------------
        // The engine saves the characters themselves (key, country, status, roles active or not, traits, flags), with
        // stable ids. Section "characters" adds what this layer keeps of them: every character's name, leader roles
        // (ideology, group, traits, HOI4 id) and the one they rule under, advisor roles (slot, idea token, cost,
        // can be fired, traits); each country's party leaders; the count of leaders made in play (their keys).
        // All of it, not only what changed in play: add_country_leader_role, create_country_leader, add_advisor_role,
        // set_character_name and civil wars change it, and characters made in play exist in no data file. The idea
        // tokens of hired advisors are ideas (the "ideas" section); the leader's modifier source is checked after the
        // load (AfterLoad).

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("characters", 1, Save, Load, missing: () =>
                ArchonLogger.LogWarning("Hoi4Characters: the save has no characters section; the roles before the load are kept", "game_saveload"));
        }

        static void Save(BinaryWriter w)
        {
            w.Write(created);
            var leaders = new List<(ushort country, string group)>(partyLeaders.Keys);
            leaders.Sort((a, b) => a.country != b.country ? a.country.CompareTo(b.country) : string.CompareOrdinal(a.group, b.group));
            w.Write(leaders.Count);
            foreach (var k in leaders) { w.Write(k.country); w.Write(k.group ?? ""); w.Write(partyLeaders[k]); }
            var ids = new List<int>(infos.Keys);
            ids.Sort();
            w.Write(ids.Count);
            foreach (int id in ids)
            {
                var info = infos[id];
                w.Write(id);
                w.Write(info.Name ?? "");
                w.Write(info.Ruling);
                w.Write(info.Leader.Count);
                foreach (var l in info.Leader)
                {
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, l.Ideology);
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, l.Group);
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteStrings(w, l.Traits ?? global::System.Array.Empty<string>());
                    w.Write(l.Id);
                }
                var slots = new List<string>(info.Advisor.Keys);
                slots.Sort(global::System.StringComparer.Ordinal);
                w.Write(slots.Count);
                foreach (string slot in slots)
                {
                    var a = info.Advisor[slot];
                    w.Write(slot);
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, a.Token);
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, a.Ledger);
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteFP(w, FP.FromDouble(a.Cost));
                    w.Write(a.CanFire);
                    Hoi4.SaveLoad.Hoi4SaveIO.WriteStrings(w, a.Traits ?? global::System.Array.Empty<string>());
                }
            }
        }

        static void Load(BinaryReader r, int version)
        {
            created = r.ReadInt32();
            partyLeaders.Clear();
            int n = r.ReadInt32();
            for (int k = 0; k < n; k++)
            {
                ushort country = r.ReadUInt16();
                string group = r.ReadString();
                partyLeaders[(country, group)] = r.ReadInt32();
            }
            infos.Clear();
            byToken.Clear();
            n = r.ReadInt32();
            for (int k = 0; k < n; k++)
            {
                int id = r.ReadInt32();
                var info = new Info { Name = r.ReadString(), Ruling = r.ReadInt32() };
                int roles = r.ReadInt32();
                for (int j = 0; j < roles; j++)
                    info.Leader.Add(new LeaderRole
                    {
                        Ideology = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r), Group = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r),
                        Traits = Hoi4.SaveLoad.Hoi4SaveIO.ReadStrings(r).ToArray(), Id = r.ReadInt32(),
                    });
                if (info.Ruling >= info.Leader.Count) info.Ruling = -1;
                int advisors = r.ReadInt32();
                for (int j = 0; j < advisors; j++)
                {
                    string slot = r.ReadString();
                    var a = new AdvisorRole
                    {
                        Slot = slot, Token = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r), Ledger = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r),
                        Cost = Hoi4.SaveLoad.Hoi4SaveIO.ReadFP(r).ToDouble(), CanFire = r.ReadBoolean(),
                        Traits = Hoi4.SaveLoad.Hoi4SaveIO.ReadStrings(r).ToArray(),
                    };
                    info.Advisor[slot] = a;
                    advisorSlots.Add(slot);
                }
                infos[id] = info;
            }
            // the token's character: the lowest id with it, as the start's set-up (key order) gives
            var sorted = new List<int>(infos.Keys);
            sorted.Sort();
            foreach (int id in sorted)
                foreach (var a in infos[id].Advisor.Values)
                    if (!string.IsNullOrEmpty(a.Token) && !byToken.ContainsKey(a.Token)) byToken[a.Token] = id;
        }

        /// <summary>After every section has loaded (Hoi4Modifiers.AfterLoad, after the ideas): each country's leader
        /// source made to match its leader's traits where the loaded engine state differs. Countries whose source
        /// changed go into changed.</summary>
        internal static void AfterLoad(ISet<ushort> changed, int countryCount)
        {
            if (system == null || !Hoi4Modifiers.IsReady) return;
            Hoi4Modifiers.NameSource(Core.Modifiers.ModifierSource.SourceType.Custom, LeaderSourceBase, LeaderName);
            for (int c = 1; c < countryCount; c++)
                if (Hoi4Modifiers.EnsureSource((ushort)c, Core.Modifiers.ModifierSource.SourceType.Custom, LeaderSourceBase, LeaderValues((ushort)c)))
                    changed.Add((ushort)c);
        }

        static void Note(ushort country, string kind, int id, string text) =>
            Core.Recording.SessionRecorder.Note("characters", kind, country, 0, 0, 0, $"{system.Key(id)} {text}".Trim());

        static string[] Strings(JToken t)
        {
            if (!(t is JArray a)) return global::System.Array.Empty<string>();
            var s = new string[a.Count];
            for (int i = 0; i < s.Length; i++) s[i] = (string)a[i];
            return s;
        }
    }
}
