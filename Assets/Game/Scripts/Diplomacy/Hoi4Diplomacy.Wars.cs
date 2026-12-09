using System.Collections.Generic;
using Hoi4.War;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Diplomacy
{
    public static partial class Hoi4Diplomacy
    {
        /// <summary>A war: two sides, each with a leader, and the war goals it was fought over. Members in the order
        /// they joined (the leader first); when a leader leaves, the next member leads.</summary>
        public sealed class War
        {
            public int Id;
            public int StartDay;
            public readonly List<ushort> Attackers = new List<ushort>();
            public readonly List<ushort> Defenders = new List<ushort>();
            public readonly List<(ushort holder, ushort target, string type)> Goals = new List<(ushort, ushort, string)>();
            public ushort AttackerLeader => Attackers.Count > 0 ? Attackers[0] : (ushort)0;
            public ushort DefenderLeader => Defenders.Count > 0 ? Defenders[0] : (ushort)0;
            public bool Has(ushort c) => Attackers.Contains(c) || Defenders.Contains(c);
            /// <summary>The side a country is on (null: not in the war).</summary>
            public List<ushort> SideOf(ushort c) => Attackers.Contains(c) ? Attackers : Defenders.Contains(c) ? Defenders : null;
            public List<ushort> EnemiesOf(ushort c) => Attackers.Contains(c) ? Defenders : Defenders.Contains(c) ? Attackers : null;
        }

        static readonly List<War> wars = new List<War>();
        static readonly SortedSet<ushort> capitulated = new SortedSet<ushort>();
        static int nextWarId = 1;

        static void ResetWars()
        {
            wars.Clear();
            capitulated.Clear();
            nextWarId = 1;
        }

        /// <summary>Every war, oldest first.</summary>
        public static IReadOnlyList<War> Wars => wars;

        /// <summary>The wars a country is in, oldest first.</summary>
        public static List<War> WarsOf(ushort country)
        {
            var list = new List<War>();
            foreach (var w in wars) if (w.Has(country)) list.Add(w);
            return list;
        }

        /// <summary>has_defensive_war (with: against that country): on a war's defending side.</summary>
        public static bool HasDefensiveWar(ushort country, ushort against = 0)
        {
            foreach (var w in wars)
                if (w.Defenders.Contains(country) && (against == 0 || w.Attackers.Contains(against))) return true;
            return false;
        }

        /// <summary>has_offensive_war (with: against that country): on a war's attacking side.</summary>
        public static bool HasOffensiveWar(ushort country, ushort against = 0)
        {
            foreach (var w in wars)
                if (w.Attackers.Contains(country) && (against == 0 || w.Defenders.Contains(against))) return true;
            return false;
        }

        /// <summary>Whether two countries fight on the same side of some war.</summary>
        public static bool FightTogether(ushort a, ushort b)
        {
            foreach (var w in wars)
            {
                var side = w.SideOf(a);
                if (side != null && side.Contains(b)) return true;
            }
            return false;
        }

        /// <summary>A country that capitulated while its side fights on: its army is gone and its land occupied,
        /// it stays in the war until the war is decided (Hoi4War).</summary>
        public static bool HasCapitulated(ushort country) => capitulated.Contains(country);

        // ---- declaring and joining ----------------------------------------------------------------------------

        /// <summary>
        /// A new war of attacker on defender over a war goal of the type (null: none, a no-CB war). Who joins
        /// (Docs/diplomacy.md): both leaders' subjects; on the defending side the defender's overlord, its faction
        /// and its guarantors (not those also guaranteeing or allied with the attacker); the attacker's faction
        /// members get a call to arms. Tension: TENSION_CB_WAR with a goal (TENSION_NO_CB_WAR without) x the
        /// attacker's ideology's war impact (none for the wars history starts with). The attacker's guarantee of the
        /// defender ends, and so does a war goal it held on it (used). A civil war (Hoi4CivilWars) is the two alone:
        /// no subjects, guarantors or calls to arms, no on_declare_war, and TENSION_CIVIL_WAR_IMPACT of the tension.
        /// </summary>
        public static War DeclareWar(ushort attacker, ushort defender, string goalType, bool start = false, string why = null, bool civil = false)
        {
            if (gameState == null || attacker == 0 || defender == 0 || attacker == defender) return null;
            // HOI4 refuses a war on (or by) a country with no land: a German civil war event declared war on
            // Silesia, a releasable that doesn't exist, and the war stayed open for good
            if (!Exists(attacker) || !Exists(defender))
            {
                Note("war_refused", attacker, defender, $"{Tag(attacker)} can't declare war on {Tag(defender)}: " +
                     $"{(Exists(attacker) ? Tag(defender) : Tag(attacker))} doesn't exist" + (why != null ? $" ({why})" : ""));
                return null;
            }
            BreakPact(attacker, defender);   // declaring war ends a pact between them (PactBlocks allowed it)
            var w = new War { Id = nextWarId++, StartDay = Day };
            wars.Add(w);
            w.Attackers.Add(attacker);
            w.Defenders.Add(defender);
            bool cb = goalType != null;
            if (cb)
            {
                w.Goals.Add((attacker, defender, goalType));
                RemoveWarGoal(attacker, defender, null, quiet: true);
            }
            if (gameState.Diplomacy.IsGuaranteeing(attacker, defender)) RevokeGuarantee(attacker, defender, quiet: true);
            if (!civil)
            {
                foreach (ushort s in SubjectsOf(attacker)) Join(w, s, attackers: true, quiet: true);
                foreach (ushort s in SubjectsOf(defender)) Join(w, s, attackers: false, quiet: true);
                DefenceJoins(w, defender);
            }

            if (!start)
            {
                var rules = Rules(attacker);
                FP impact = civil ? Hoi4DiplomacyRules.Define("TENSION_CIVIL_WAR_IMPACT", 0.2) : rules != null ? rules.WarImpact : FP.One;
                FP amount = Hoi4DiplomacyRules.Define(cb ? "TENSION_CB_WAR" : "TENSION_NO_CB_WAR", cb ? 10 : 14) * impact;
                Hoi4WorldTension.WarDeclared(w.Id, attacker, defender, amount);
            }
            if (!start && !civil) Hoi4.Events.Hoi4OnActions.Queue("on_declare_war", attacker, defender); // ROOT declares, FROM the target
            Note("war", attacker, defender, $"{Tag(attacker)} declares war on {Tag(defender)} ({goalType ?? "no war goal"})" +
                 (why != null ? $": {why}" : "") + $"; attackers {List(w.Attackers)}, defenders {List(w.Defenders)}");
            SyncWars();
            // the attacker's faction: a call to arms each (after the war exists, so an AI answer can join it)
            var faction = FactionOf(attacker);
            if (faction != null && !start && !civil)
                foreach (ushort m in new List<ushort>(faction.Members))
                    if (!w.Has(m)) CallToArms(attacker, m, w);
            Touch();
            return w;
        }

        /// <summary>Who would defend if the attacker declared war on the defender now: the defender, its subjects and
        /// everyone DefenceJoins would bring in (the same rules, nothing changed). For the AI weighing a war.</summary>
        public static List<ushort> WouldDefend(ushort attacker, ushort defender)
        {
            var side = new List<ushort>();
            if (gameState == null || defender == 0) return side;
            var attackers = new HashSet<ushort> { attacker };
            foreach (ushort s in SubjectsOf(attacker)) attackers.Add(s);
            var queue = new Queue<ushort>();
            queue.Enqueue(defender);
            foreach (ushort s in SubjectsOf(defender)) queue.Enqueue(s);
            var seen = new HashSet<ushort>();
            while (queue.Count > 0)
            {
                ushort d = queue.Dequeue();
                if (attackers.Contains(d) || !seen.Add(d)) continue;
                side.Add(d);
                var candidates = new List<ushort>();
                ushort overlord = OverlordOf(d);
                if (overlord != 0) candidates.Add(overlord);
                var faction = FactionOf(d);
                if (faction != null) candidates.AddRange(faction.Members);
                var guarantors = gameState.Diplomacy.GetGuaranteedBy(d);
                guarantors.Sort();
                foreach (ushort g in guarantors)
                {
                    bool bothSides = false;
                    foreach (ushort a in attackers)
                        if (gameState.Diplomacy.IsGuaranteeing(g, a) || SameFaction(g, a) || OverlordOf(a) == g) { bothSides = true; break; }
                    if (!bothSides) candidates.Add(g);
                }
                foreach (ushort c in candidates)
                {
                    queue.Enqueue(c);
                    foreach (ushort s in SubjectsOf(c)) queue.Enqueue(s);
                }
            }
            return side;
        }

        /// <summary>The defending side fills up: the defender's overlord, the faction of anyone on it, guarantors
        /// of anyone on it (a guarantor that also guarantees or is allied with an attacker stays out), and their
        /// subjects; until nobody more joins.</summary>
        static void DefenceJoins(War w, ushort defender)
        {
            var queue = new Queue<ushort>();
            queue.Enqueue(defender);
            foreach (ushort d in new List<ushort>(w.Defenders)) if (d != defender) queue.Enqueue(d);
            var seen = new HashSet<ushort>();
            while (queue.Count > 0)
            {
                ushort d = queue.Dequeue();
                if (!seen.Add(d)) continue;
                var candidates = new List<ushort>();
                ushort overlord = OverlordOf(d);
                if (overlord != 0) candidates.Add(overlord);
                var faction = FactionOf(d);
                if (faction != null) candidates.AddRange(faction.Members);
                var guarantors = gameState.Diplomacy.GetGuaranteedBy(d);
                guarantors.Sort();
                foreach (ushort g in guarantors)
                {
                    bool bothSides = false;
                    foreach (ushort a in w.Attackers)
                        if (gameState.Diplomacy.IsGuaranteeing(g, a) || SameFaction(g, a) || OverlordOf(a) == g) { bothSides = true; break; }
                    if (!bothSides) candidates.Add(g);
                }
                foreach (ushort c in candidates)
                {
                    if (w.Has(c)) continue;
                    Join(w, c, attackers: false, quiet: true);
                    queue.Enqueue(c);
                    foreach (ushort s in SubjectsOf(c)) queue.Enqueue(s);
                }
            }
        }

        /// <summary>A country joins a war on one side (with its subjects; on the defending side its faction and
        /// guarantors follow too). Joining the attackers adds TENSION_JOIN_ATTACKER x its ideology's war impact.
        /// False when it is in the war already.</summary>
        public static bool JoinWar(War w, ushort country, bool attackers, string why = null)
        {
            if (w == null || country == 0 || w.Has(country) || !wars.Contains(w)) return false;
            Join(w, country, attackers, quiet: false);
            if (!attackers) DefenceJoins(w, country);
            else
            {
                var rules = Rules(country);
                Hoi4WorldTension.Add(country, Hoi4DiplomacyRules.Define("TENSION_JOIN_ATTACKER", 2) * (rules != null ? rules.WarImpact : FP.One)
                                     * Hoi4WorldTension.TimeScale(), $"joined the war on {Tag(w.DefenderLeader)}");
            }
            Note("join_war", country, attackers ? w.DefenderLeader : w.AttackerLeader,
                 $"{Tag(country)} joins the {(attackers ? "attackers" : "defenders")} of war {w.Id}" + (why != null ? $" ({why})" : ""));
            SyncWars();
            Touch();
            return true;
        }

        static void Join(War w, ushort country, bool attackers, bool quiet)
        {
            if (w.Has(country)) return;
            (attackers ? w.Attackers : w.Defenders).Add(country);
            capitulated.Remove(country);
            foreach (ushort s in SubjectsOf(country)) Join(w, s, attackers, quiet);
            if (!quiet) Touch();
        }

        // ---- leaving and peace --------------------------------------------------------------------------------

        /// <summary>A country leaves one war (peace for it); the next member leads its side if it led. A side left
        /// empty ends the war.</summary>
        public static void LeaveWar(War w, ushort country, string why = null)
        {
            var side = w?.SideOf(country);
            if (side == null) return;
            side.Remove(country);
            capitulated.Remove(country);
            Note("leave_war", country, 0, $"{Tag(country)} leaves war {w.Id}" + (why != null ? $" ({why})" : ""));
            if (w.Attackers.Count == 0 || w.Defenders.Count == 0) EndWar(w, why);
            else SyncWars();
            Touch();
        }

        /// <summary>A country leaves every war it is in (a peace conference about it, its annexation).</summary>
        public static void LeaveWars(ushort country, string why = null)
        {
            foreach (var w in WarsOf(country)) LeaveWar(w, country, why);
        }

        /// <summary>A war ends: everyone in it is at peace with the other side (unless another war keeps them at war).</summary>
        public static void EndWar(War w, string why = null)
        {
            if (!wars.Remove(w)) return;
            foreach (ushort c in w.Attackers) capitulated.Remove(c);
            foreach (ushort c in w.Defenders) capitulated.Remove(c);
            Hoi4WorldTension.WarEnded(w.Id);
            Note("war_end", w.AttackerLeader, w.DefenderLeader, $"war {w.Id} ends" + (why != null ? $" ({why})" : ""));
            SyncWars();
            Touch();
        }

        /// <summary>white_peace: the two stop fighting. In each war with them on opposite sides, a side's leader
        /// making peace ends the war; otherwise the other one (not a leader) leaves it.</summary>
        public static void WhitePeace(ushort a, ushort b)
        {
            foreach (var w in new List<War>(wars))
            {
                var enemies = w.EnemiesOf(a);
                if (enemies == null || !enemies.Contains(b)) continue;
                if (w.AttackerLeader == a || w.DefenderLeader == a || w.AttackerLeader == b || w.DefenderLeader == b)
                {
                    bool leaders = (w.AttackerLeader == a || w.DefenderLeader == a) && (w.AttackerLeader == b || w.DefenderLeader == b);
                    if (leaders) EndWar(w, "white peace");
                    else LeaveWar(w, w.AttackerLeader == a || w.DefenderLeader == a ? b : a, "white peace");
                }
                else LeaveWar(w, b, "white peace");
            }
        }

        /// <summary>The war system: a country capitulated while its side fights on (it stays in the war).</summary>
        public static void MarkCapitulated(ushort country)
        {
            if (country != 0 && capitulated.Add(country)) Touch();
        }

        /// <summary>
        /// Whether a capitulating country's side fights on without it: some war it is in has a major or its faction's
        /// leader on its side that hasn't capitulated (HOI4: a country fighting alongside majors surrenders only once
        /// all of them have). The faction leader holds a faction of minors as a major would: the Chinese united
        /// front (China and the warlords, all minors) capitulated whole, 59 Chinese divisions with it, when Shanxi
        /// lost its capital (1938-03-16). False when it fights alone or only beside other minors: it then gets its
        /// peace conference at once, and a faction falls with its leader.
        /// </summary>
        public static bool SideFightsOn(ushort country)
        {
            ushort leader = FactionLeaderOf(country);
            foreach (var w in wars)
            {
                var side = w.SideOf(country);
                if (side == null) continue;
                foreach (ushort m in side)
                    if (m != country && !capitulated.Contains(m) && (IsMajor(m) || m == leader) && Exists(m)) return true;
            }
            return false;
        }

        /// <summary>The members of a country's sides who haven't capitulated, in id order.</summary>
        public static List<ushort> FightingAllies(ushort country)
        {
            var set = new SortedSet<ushort>();
            foreach (var w in wars)
            {
                var side = w.SideOf(country);
                if (side == null) continue;
                foreach (ushort m in side) if (m != country && !capitulated.Contains(m)) set.Add(m);
            }
            return new List<ushort>(set);
        }

        // ---- engine pairs -------------------------------------------------------------------------------------

        /// <summary>The engine's war pairs follow the wars: a pair is at war while any war has the two on
        /// opposite sides. New pairs first, then the peace of pairs no war holds; both in id order.</summary>
        static void SyncWars()
        {
            if (gameState == null) return;
            var want = new SortedSet<(ushort, ushort)>();
            foreach (var w in wars)
                foreach (ushort a in w.Attackers)
                    foreach (ushort d in w.Defenders)
                        if (a != d) want.Add(a < d ? (a, d) : (d, a));
            var diplomacy = gameState.Diplomacy;
            var have = new SortedSet<(ushort, ushort)>();
            foreach (var (a, b) in diplomacy.GetAllWars()) have.Add(a < b ? (a, b) : (b, a));
            int tick = Tick;
            // on_actions: on_war_relation_added for each new pair (ROOT the attacking side's), on_war for a country at
            // peace until now, on_peace for one no war holds any more
            var before = new SortedSet<ushort>();
            foreach (var (a, b) in have) { before.Add(a); before.Add(b); }
            var after = new SortedSet<ushort>();
            foreach (var (a, b) in want) { after.Add(a); after.Add(b); }
            foreach (var p in want)
                if (!have.Contains(p))
                {
                    var (att, def) = AttackerFirst(p.Item1, p.Item2);
                    Hoi4.Events.Hoi4OnActions.Queue("on_war_relation_added", att, def);
                }
            foreach (ushort c in after) if (!before.Contains(c)) Hoi4.Events.Hoi4OnActions.Queue("on_war", c);
            foreach (ushort c in before) if (!after.Contains(c)) Hoi4.Events.Hoi4OnActions.Queue("on_peace", c);
            foreach (var p in want)
                if (!have.Contains(p))
                {
                    // allies can't be at engine war: a pair on opposite sides is no longer allied (the factions
                    // and subjects that made it so changed, or a script put allies against each other)
                    if (diplomacy.AreAllied(p.Item1, p.Item2)) diplomacy.BreakAlliance(p.Item1, p.Item2, tick);
                    diplomacy.DeclareWar(p.Item1, p.Item2, tick);
                }
            foreach (var p in have)
                if (!want.Contains(p)) diplomacy.MakePeace(p.Item1, p.Item2, tick);
        }

        /// <summary>The pair with the one on an attacking side first (as a war has them).</summary>
        static (ushort, ushort) AttackerFirst(ushort a, ushort b)
        {
            foreach (var w in wars)
            {
                if (w.Attackers.Contains(a) && w.Defenders.Contains(b)) return (a, b);
                if (w.Attackers.Contains(b) && w.Defenders.Contains(a)) return (b, a);
            }
            return (a, b);
        }

        static string List(List<ushort> countries)
        {
            var tags = new List<string>();
            foreach (ushort c in countries) tags.Add(Tag(c));
            return string.Join(" ", tags);
        }
    }
}
