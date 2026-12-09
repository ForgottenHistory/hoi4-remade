using System.Collections.Generic;
using Core;
using Hoi4.Modifiers;
using Hoi4.War;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Diplomacy
{
    public static partial class Hoi4Diplomacy
    {
        /// <summary>A faction: name, leader (first of the members) and members in the order they joined.</summary>
        public sealed class Faction
        {
            public int Id;
            public string Name, Template;
            public readonly List<ushort> Members = new List<ushort>();
            public int Created;
            public ushort Leader => Members.Count > 0 ? Members[0] : (ushort)0;
        }

        static readonly List<Faction> factions = new List<Faction>();
        static readonly Dictionary<ushort, Faction> factionOf = new Dictionary<ushort, Faction>();
        static readonly Dictionary<(int faction, ushort country), int> kicked = new Dictionary<(int, ushort), int>(); // -> day
        static int nextFactionId = 1;

        static void ResetFactions()
        {
            factions.Clear();
            factionOf.Clear();
            kicked.Clear();
            nextFactionId = 1;
            countryRules.Clear();
        }

        public static IReadOnlyList<Faction> Factions => factions;

        /// <summary>The country's faction (null: none).</summary>
        public static Faction FactionOf(ushort country) => country != 0 && factionOf.TryGetValue(country, out var f) ? f : null;

        /// <summary>The country's faction's name (null: none), for the political screen.</summary>
        public static string FactionName(ushort country) => FactionOf(country)?.Name;

        /// <summary>The leader of the country's faction (0: none).</summary>
        public static ushort FactionLeaderOf(ushort country) => FactionOf(country)?.Leader ?? 0;

        public static bool IsFactionLeader(ushort country) => country != 0 && FactionLeaderOf(country) == country;

        /// <summary>is_in_faction_with: the same faction (a country is in faction with itself when it has one).</summary>
        public static bool SameFaction(ushort a, ushort b)
        {
            var f = FactionOf(a);
            return f != null && f == FactionOf(b);
        }

        /// <summary>A new faction led by the country (it leaves its old one first), with its subjects in it. The
        /// name: the template's, else the given one, else one of its ideology's generic names.</summary>
        public static Faction CreateFaction(ushort leader, string name, string template = null, bool quiet = false)
        {
            if (gameState == null || leader == 0) return null;
            if (FactionOf(leader) != null) RemoveFromFaction(leader, quiet: true);
            string shown = Hoi4DiplomacyRules.TemplateName(template) ?? name ?? GenericFactionName(leader);
            var f = new Faction { Id = nextFactionId++, Name = shown, Template = template, Created = Day };
            factions.Add(f);
            f.Members.Add(leader);
            factionOf[leader] = f;
            foreach (ushort s in SubjectsOf(leader)) AddToFaction(f, s, quiet: true);
            if (!quiet)
            {
                Note("faction_create", leader, 0, $"{Tag(leader)} creates {f.Name}");
                Hoi4.Events.Hoi4OnActions.Queue("on_create_faction", leader, leader);   // FROM: the one joining, the creator
                SyncAlliances();
                Touch();
            }
            return f;
        }

        static string GenericFactionName(ushort leader)
        {
            var rules = Rules(leader);
            string adj = Hoi4Politics.FillCountry("{ROOT_ADJ}", leader);
            if (rules != null)
                foreach (string n in rules.FactionNames)
                    if (n.IndexOf("$CONTINENT", System.StringComparison.Ordinal) < 0)
                        return n.Replace("$LEADER_COUNTRY_ADJ$", adj).Replace("$LEADER_COUNTRY$", Hoi4Politics.FillCountry("{ROOT_NAME}", leader));
            return $"{adj} Pact";
        }

        /// <summary>
        /// A country joins a faction (leaving its old one), with its subjects. It joins the wars the faction's
        /// leader fights, on the leader's side. Tension: TENSION_FACTION_JOIN x its ideology's faction impact x the
        /// time scale (none at the start).
        /// </summary>
        public static void AddToFaction(Faction f, ushort country, bool quiet = false)
        {
            if (f == null || country == 0 || f.Members.Contains(country) || !factions.Contains(f)) return;
            if (!Exists(country)) return;   // annexed: a country without land joins nothing (its leftover script could)
            if (FactionOf(country) != null) RemoveFromFaction(country, quiet: true);
            f.Members.Add(country);
            factionOf[country] = f;
            foreach (ushort s in SubjectsOf(country)) if (FactionOf(s) != f) AddToFaction(f, s, quiet: true);
            // on_offer_join_faction fires whenever a country actually joins (add_to_faction too): ROOT the leader
            Hoi4.Events.Hoi4OnActions.Queue("on_offer_join_faction", f.Leader, country);
            if (quiet) return;
            var rules = Rules(country);
            Hoi4WorldTension.Add(country, Hoi4DiplomacyRules.Define("TENSION_FACTION_JOIN", 4) * (rules != null ? rules.FactionImpact : FP.One)
                                 * Hoi4WorldTension.TimeScale(), $"joined {f.Name}");
            foreach (var w in new List<War>(wars))
                if (w.Has(f.Leader) && !w.Has(country)) Join(w, country, w.Attackers.Contains(f.Leader), quiet: true);
            Note("faction_join", country, f.Leader, $"{Tag(country)} joins {f.Name}");
            SyncAlliances();
            SyncWars();
            Touch();
        }

        /// <summary>A country leaves its faction (with its subjects in it). A leader leaving hands the faction to the
        /// largest member left (most factories; ties the lower id); a faction left empty is gone. Kicked: it can't
        /// rejoin for NUM_DAYS_TO_ENABLE_REINVITE_KICKED_NATIONS.</summary>
        public static void RemoveFromFaction(ushort country, bool kick = false, bool quiet = false)
        {
            var f = FactionOf(country);
            if (f == null) return;
            bool wasLeader = f.Leader == country;
            f.Members.Remove(country);
            factionOf.Remove(country);
            foreach (ushort s in SubjectsOf(country)) if (FactionOf(s) == f) RemoveFromFaction(s, quiet: true);
            if (kick) kicked[(f.Id, country)] = Day;
            if (f.Members.Count == 0) factions.Remove(f);
            else if (wasLeader) SetLeader(f, Largest(f.Members));
            if (f.Members.Count > 0) Hoi4.Events.Hoi4OnActions.Queue("on_leave_faction", country, f.Leader);
            if (!quiet)
            {
                Note(kick ? "faction_kick" : "faction_leave", country, f.Leader, $"{Tag(country)} {(kick ? "kicked from" : "leaves")} {f.Name}");
                Touch();
            }
            SyncAlliances();
        }

        /// <summary>dismantle_faction: every member leaves.</summary>
        public static void DismantleFaction(Faction f)
        {
            if (f == null) return;
            Note("faction_dismantle", f.Leader, 0, $"{f.Name} dismantled");
            foreach (ushort m in new List<ushort>(f.Members)) { factionOf.Remove(m); }
            f.Members.Clear();
            factions.Remove(f);
            SyncAlliances();
            Touch();
        }

        /// <summary>set_faction_leader: the country leads its faction.</summary>
        public static void SetLeader(Faction f, ushort country)
        {
            if (f == null || !f.Members.Remove(country)) return;
            f.Members.Insert(0, country);
            Touch();
        }

        public static void SetFactionName(Faction f, string name)
        {
            if (f == null || string.IsNullOrEmpty(name)) return;
            f.Name = name;
            Touch();
        }

        /// <summary>Whether the country was kicked from the faction less than NUM_DAYS_TO_ENABLE_REINVITE_KICKED_NATIONS ago.</summary>
        public static bool RecentlyKicked(Faction f, ushort country) =>
            f != null && kicked.TryGetValue((f.Id, country), out int day)
            && Day - day < (int)Hoi4DiplomacyRules.Define("NUM_DAYS_TO_ENABLE_REINVITE_KICKED_NATIONS", 90).ToInt();

        static ushort Largest(List<ushort> members)
        {
            ushort best = 0;
            int most = -1;
            foreach (ushort m in members)
            {
                int n = Factories(m);
                if (n > most || (n == most && m < best)) { most = n; best = m; }
            }
            return best;
        }

        /// <summary>
        /// The engine's alliances follow factions and subjects: two countries are allied while they share a faction
        /// or one is the other's subject (or both are the same overlord's). Pairs on opposite sides of a war stay
        /// unallied. New pairs, then the broken ones, in id order.
        /// </summary>
        static void SyncAlliances()
        {
            if (gameState == null) return;
            var diplomacy = gameState.Diplomacy;
            var want = new SortedSet<(ushort, ushort)>();
            foreach (var f in factions)
                for (int i = 0; i < f.Members.Count; i++)
                    for (int j = i + 1; j < f.Members.Count; j++) Pair(want, f.Members[i], f.Members[j]);
            foreach (var kv in subjects)
            {
                Pair(want, kv.Key, kv.Value.Overlord);
                foreach (var other in subjects)
                    if (other.Key != kv.Key && other.Value.Overlord == kv.Value.Overlord) Pair(want, kv.Key, other.Key);
            }
            var opposed = new HashSet<(ushort, ushort)>();
            foreach (var w in wars)
                foreach (ushort a in w.Attackers)
                    foreach (ushort d in w.Defenders) opposed.Add(a < d ? (a, d) : (d, a));
            want.ExceptWith(opposed);

            var have = new SortedSet<(ushort, ushort)>();
            var ids = gameState.Countries.GetAllCountryIds(Core.Systems.TempMemory.Allocator);
            foreach (ushort c in ids)
                foreach (ushort a in diplomacy.GetAllies(c)) if (c < a) have.Add((c, a));
            ids.Dispose();
            int tick = Tick;
            foreach (var p in want)
                if (!have.Contains(p) && !diplomacy.IsAtWar(p.Item1, p.Item2)) diplomacy.FormAlliance(p.Item1, p.Item2, tick);
            foreach (var p in have)
                if (!want.Contains(p)) diplomacy.BreakAlliance(p.Item1, p.Item2, tick);
        }

        static void Pair(SortedSet<(ushort, ushort)> set, ushort a, ushort b)
        {
            if (a != 0 && b != 0 && a != b) set.Add(a < b ? (a, b) : (b, a));
        }
    }
}
