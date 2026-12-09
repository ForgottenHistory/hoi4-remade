using System.Collections.Generic;
using Hoi4.Modifiers;
using Hoi4.War;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Diplomacy
{
    public static partial class Hoi4Diplomacy
    {
        public enum RequestKind : byte
        {
            FactionInvite,      // From (a faction leader) invites To into its faction
            JoinFaction,        // From asks To (a faction leader) to let it in
            CallToArms,         // From calls To (a faction member) into war War
            NonAggressionPact,  // From offers To a pact
            AskAccess,          // From asks To for military access
            OfferAccess,        // From offers To military access
        }

        /// <summary>A request waiting for the player's answer (the AI answers its own at once).</summary>
        public sealed class Request
        {
            public RequestKind Kind;
            public ushort From, To;
            public int War;     // CallToArms: the war's id
            public int Day;
        }

        const int RequestDays = 30;   // a request the player leaves unanswered lapses (declined) after this many days
        static readonly List<Request> requests = new List<Request>();

        static void ResetRequests() => requests.Clear();

        /// <summary>Requests waiting for the player's answer, oldest first.</summary>
        public static IReadOnlyList<Request> Requests => requests;

        public static event System.Action<Request> RequestReceived;

        // ---- the checks (null: allowed; else why not) ---------------------------------------------------------

        /// <summary>Declaring war: a war goal on the target (or, unchecked, no-CB for the stress test), not allies,
        /// no pact, not a subject, not at war already.</summary>
        public static string CanDeclareWar(ushort attacker, ushort target, bool needGoal = true)
        {
            if (gameState == null) return "not ready";
            if (attacker == 0 || target == 0 || attacker == target || !Exists(attacker) || !Exists(target)) return "no such country";
            var d = gameState.Diplomacy;
            if (d.IsAtWar(attacker, target)) return "already at war";
            if (HasCapitulated(attacker)) return "capitulated";
            if (SameFaction(attacker, target) || OverlordOf(attacker) == target || OverlordOf(target) == attacker) return "allies";
            if (OverlordOf(attacker) != 0) return "a subject";
            if (Rule(attacker, "can_not_declare_war", false)) return "may not declare war";
            if (needGoal && !HasWarGoal(attacker, target)) return "no war goal";
            string pact = PactBlocks(attacker, target);
            if (pact != null) return pact;
            return null;
        }

        /// <summary>Creating a faction: not in one, the country rule (can_create_factions: majors by default).</summary>
        public static string CanCreateFaction(ushort leader)
        {
            if (gameState == null || leader == 0) return "not ready";
            if (FactionOf(leader) != null) return "already in a faction";
            if (OverlordOf(leader) != 0) return "a subject";
            if (!Rule(leader, "can_create_factions", IsMajor(leader))) return "may not create factions";
            return null;
        }

        /// <summary>Whether a country may join a faction at all: its rules, not a subject of someone outside it, not at
        /// war with a member, not recently kicked, world tension at least its join_faction_tension (at most
        /// JOIN_FACTION_LIMIT_CHANGE_AT_WAR in a defensive war).</summary>
        public static string CanJoin(ushort country, Faction f)
        {
            if (gameState == null || f == null || country == 0) return "not ready";
            if (f.Members.Contains(country)) return "already a member";
            if (!Rule(country, "can_join_factions", true)) return "may not join factions";
            ushort overlord = OverlordOf(country);
            if (overlord != 0 && !f.Members.Contains(overlord)) return "a subject";
            foreach (ushort m in f.Members) if (gameState.Diplomacy.IsAtWar(country, m)) return "at war with a member";
            if (RecentlyKicked(f, country)) return "kicked recently";
            FP limit = TensionThreshold(country, "join_faction_tension");
            if (HasDefensiveWar(country)) limit = FP.Min(limit, Hoi4DiplomacyRules.Define("JOIN_FACTION_LIMIT_CHANGE_AT_WAR", 0.5));
            if (Hoi4WorldTension.Share < limit) return "world tension too low";
            return null;
        }

        /// <summary>Inviting: the inviter leads a faction, the target may join it, and the faction leader's ideology
        /// is popular enough there (IDEOLOGY_JOIN_FACTION_MIN_LEVEL).</summary>
        public static string CanInvite(ushort leader, ushort target)
        {
            if (!IsFactionLeader(leader)) return "not a faction leader";
            string why = CanJoin(target, FactionOf(leader));
            if (why != null) return why;
            if (Hoi4Politics.Popularity(target, Ideology(leader)) < Hoi4DiplomacyRules.Define("IDEOLOGY_JOIN_FACTION_MIN_LEVEL", 0.3)
                && Ideology(target) != Ideology(leader)) return "our ideology is not popular enough there";
            return null;
        }

        /// <summary>Asking to join: the target leads a faction and the country may join it, not in one already.</summary>
        public static string CanAskToJoin(ushort country, ushort leader)
        {
            if (!IsFactionLeader(leader)) return "not a faction leader";
            if (FactionOf(country) != null) return "already in a faction";
            return CanJoin(country, FactionOf(leader));
        }

        /// <summary>Leaving: in a faction, not fighting a war alongside another member.</summary>
        public static string CanLeave(ushort country)
        {
            var f = FactionOf(country);
            if (f == null) return "not in a faction";
            foreach (ushort m in f.Members) if (m != country && FightTogether(country, m)) return "at war with the faction";
            return null;
        }

        /// <summary>Kicking: the faction's leader, a member that joined at least
        /// NUM_DAYS_TO_ENABLE_KICKING_NEW_MEMBERS_OF_FACTION days ago is not tracked, so any member but itself.</summary>
        public static string CanKick(ushort leader, ushort member)
        {
            if (!IsFactionLeader(leader)) return "not a faction leader";
            if (member == leader || FactionOf(member) != FactionOf(leader)) return "not a member";
            if (OverlordOf(member) == leader) return "our subject";
            return null;
        }

        /// <summary>Guaranteeing: not a subject or ally of it, world tension at least guarantee_tension, the ideology
        /// rule (can_guarantee_other_ideologies), the political power (GUARANTEE_COST x (1 + guarantees held)).</summary>
        public static string CanGuarantee(ushort guarantor, ushort target)
        {
            if (gameState == null || guarantor == 0 || target == 0 || guarantor == target || !Exists(target)) return "no such country";
            var d = gameState.Diplomacy;
            if (d.IsGuaranteeing(guarantor, target)) return "already guaranteed";
            if (d.IsAtWar(guarantor, target)) return "at war";
            if (SameFaction(guarantor, target) || OverlordOf(target) == guarantor) return "allies";
            if (OverlordOf(guarantor) != 0) return "a subject";
            var rules = Rules(guarantor);
            if (rules != null && !rules.Rule("can_guarantee_other_ideologies") && Ideology(guarantor) != Ideology(target)) return "other ideology";
            if (Hoi4WorldTension.Share < TensionThreshold(guarantor, "guarantee_tension")) return "world tension too low";
            if (Hoi4PoliticalPower.Of(guarantor) < GuaranteeCost(guarantor)) return "not enough political power";
            return null;
        }

        public static FP GuaranteeCost(ushort guarantor) =>
            Hoi4DiplomacyRules.Define("GUARANTEE_COST", 15) * (1 + (gameState != null ? gameState.Diplomacy.GetGuaranteeing(guarantor).Count : 0));

        /// <summary>A call to arms: both in one faction, the caller in the war, the member not.</summary>
        public static string CanCallToArms(ushort caller, ushort member, War w)
        {
            if (w == null || !wars.Contains(w) || !w.Has(caller)) return "not in that war";
            if (w.Has(member)) return "already in it";
            if (!SameFaction(caller, member)) return "not in our faction";
            return null;
        }

        public static string CanOfferPact(ushort from, ushort to)
        {
            if (gameState == null || from == 0 || to == 0 || from == to || !Exists(to)) return "no such country";
            var d = gameState.Diplomacy;
            if (d.HasNonAggressionPact(from, to)) return "already a pact";
            if (d.IsAtWar(from, to)) return "at war";
            if (SameFaction(from, to)) return "allies";
            return null;
        }

        public static string CanAskAccess(ushort from, ushort to)
        {
            if (gameState == null || from == 0 || to == 0 || from == to || !Exists(to)) return "no such country";
            var d = gameState.Diplomacy;
            if (d.HasMilitaryAccess(to, from) || d.AreAllied(from, to)) return "already has access";
            if (d.IsAtWar(from, to)) return "at war";
            return null;
        }

        // ---- asking ---------------------------------------------------------------------------------------------

        /// <summary>A country asks another: the AI answers now (AiAccepts), the player's answer waits (Answer). True
        /// when it was accepted now.</summary>
        public static bool Ask(RequestKind kind, ushort from, ushort to, War w = null)
        {
            if (IsPlayer(to))
            {
                if (requests.Exists(r => r.Kind == kind && r.From == from && r.To == to)) return false;
                var r = new Request { Kind = kind, From = from, To = to, War = w?.Id ?? 0, Day = Day };
                requests.Add(r);
                Note("request", from, to, $"{Tag(from)} asks {Tag(to)}: {kind}");
                RequestReceived?.Invoke(r);
                Touch();
                return false;
            }
            bool yes = AiAccepts(kind, from, to, w, out string why);
            Note(yes ? "accepted" : "declined", to, from, $"{Tag(to)} {(yes ? "accepts" : "declines")} {kind} from {Tag(from)}: {why}");
            if (yes) Carry(kind, from, to, w);
            return yes;
        }

        /// <summary>The player's answer to a waiting request (AnswerRequestCommand).</summary>
        public static void Answer(int index, bool accept)
        {
            if (index < 0 || index >= requests.Count) return;
            var r = requests[index];
            requests.RemoveAt(index);
            Note(accept ? "accepted" : "declined", r.To, r.From, $"{Tag(r.To)} {(accept ? "accepts" : "declines")} {r.Kind} from {Tag(r.From)}");
            if (accept && StillValid(r)) Carry(r.Kind, r.From, r.To, WarById(r.War));
            Touch();
        }

        static War WarById(int id)
        {
            foreach (var w in wars) if (w.Id == id) return w;
            return null;
        }

        static bool StillValid(Request r)
        {
            switch (r.Kind)
            {
                case RequestKind.FactionInvite: return CanInvite(r.From, r.To) == null;
                case RequestKind.JoinFaction: return CanAskToJoin(r.From, r.To) == null;
                case RequestKind.CallToArms: return CanCallToArms(r.From, r.To, WarById(r.War)) == null;
                case RequestKind.NonAggressionPact: return CanOfferPact(r.From, r.To) == null;
                case RequestKind.AskAccess: return CanAskAccess(r.From, r.To) == null;
                case RequestKind.OfferAccess: return CanAskAccess(r.To, r.From) == null;
            }
            return false;
        }

        static void Carry(RequestKind kind, ushort from, ushort to, War w)
        {
            switch (kind)
            {
                // on_join_faction: joins through a request only (ROOT the joiner, FROM the leader); on_call_allies:
                // ROOT the caller, FROM the one that joined
                case RequestKind.FactionInvite:
                    AddToFaction(FactionOf(from), to);
                    if (FactionOf(to) != null && FactionOf(to) == FactionOf(from)) Hoi4.Events.Hoi4OnActions.Queue("on_join_faction", to, from);
                    break;
                case RequestKind.JoinFaction:
                    AddToFaction(FactionOf(to), from);
                    if (FactionOf(from) != null && FactionOf(from) == FactionOf(to)) Hoi4.Events.Hoi4OnActions.Queue("on_join_faction", from, FactionOf(to).Leader);
                    break;
                case RequestKind.CallToArms:
                    if (w != null && JoinWar(w, to, w.Attackers.Contains(from), $"called by {Tag(from)}")) Hoi4.Events.Hoi4OnActions.Queue("on_call_allies", from, to);
                    break;
                case RequestKind.NonAggressionPact: SignPact(from, to); break;
                case RequestKind.AskAccess: GiveAccess(to, from); break;
                case RequestKind.OfferAccess: GiveAccess(from, to); break;
            }
        }

        /// <summary>A faction member called into a war (the attacker's faction on a declaration, or a CallToArmsCommand).</summary>
        static void CallToArms(ushort caller, ushort member, War w)
        {
            if (CanCallToArms(caller, member, w) != null) return;
            Ask(RequestKind.CallToArms, caller, member, w);
        }

        static void RequestsDay(int day)
        {
            int lapsed = requests.RemoveAll(r => day - r.Day >= RequestDays || !StillValid(r));
            if (lapsed > 0) Touch();
        }

        // ---- the AI's answers -----------------------------------------------------------------------------------

        /// <summary>
        /// How an AI country answers (Docs/diplomacy.md). Faction questions score like HOI4's AI defines
        /// (NDefines.NAI.DIPLOMACY_FACTION_*): a different ideology -60 (neutral countries -50 instead, not wanting
        /// to get involved), a major of the same ideology +10, world tension in percent x 0.2 less the tension the
        /// faction's leader caused x 0.2, -50 for a faction fighting wars it doesn't share, +20 when the player asks,
        /// its opinion of the asker, +30 when it is in a defensive war; it agrees above 0. A call to arms is
        /// accepted unless it has a pact with, guarantees or is allied to someone on the other side. A pact: no war
        /// goal either way and its opinion at least -25. Access: the same ideology or opinion at least 25, and no
        /// war goal on it; an offered one when its opinion is at least 0.
        /// </summary>
        static bool AiAccepts(RequestKind kind, ushort from, ushort to, War w, out string why)
        {
            var d = gameState.Diplomacy;
            switch (kind)
            {
                case RequestKind.FactionInvite:
                case RequestKind.JoinFaction:
                {
                    if (kind == RequestKind.FactionInvite ? CanInvite(from, to) != null : CanAskToJoin(from, to) != null) { why = "not allowed"; return false; }
                    // the one deciding: the invited country, or the faction leader asked
                    ushort decider = to, other = from;
                    ushort leader = kind == RequestKind.FactionInvite ? from : to;
                    FP score = FactionScore(decider, other, leader);
                    why = $"score {score.ToDouble():0}";
                    return score > FP.Zero;
                }
                case RequestKind.CallToArms:
                {
                    if (w == null || CanCallToArms(from, to, w) != null) { why = "not allowed"; return false; }
                    var enemies = w.EnemiesOf(from);
                    foreach (ushort e in enemies)
                        if (d.HasNonAggressionPact(to, e) || d.IsGuaranteeing(to, e) || OverlordOf(e) == to) { why = $"ties to {Tag(e)}"; return false; }
                    why = "faction";
                    return true;
                }
                case RequestKind.NonAggressionPact:
                {
                    if (CanOfferPact(from, to) != null) { why = "not allowed"; return false; }
                    if (HasWarGoal(to, from) || IsJustifying(to, from)) { why = "we have designs on them"; return false; }
                    FP op = Opinion(to, from);
                    why = $"opinion {op.ToDouble():0}";
                    return op >= FP.FromInt(-25);
                }
                case RequestKind.AskAccess:
                {
                    if (CanAskAccess(from, to) != null) { why = "not allowed"; return false; }
                    if (HasWarGoal(from, to) || IsJustifying(from, to)) { why = "they have designs on us"; return false; }
                    FP op = Opinion(to, from);
                    why = $"opinion {op.ToDouble():0}";
                    return Ideology(from) == Ideology(to) || op >= FP.FromInt(25);
                }
                case RequestKind.OfferAccess:
                {
                    FP op = Opinion(to, from);
                    why = $"opinion {op.ToDouble():0}";
                    return CanAskAccess(to, from) == null && op >= FP.Zero;
                }
            }
            why = "unknown";
            return false;
        }

        /// <summary>The faction score of the deciding country about joining with the other (Docs/diplomacy.md).</summary>
        static FP FactionScore(ushort decider, ushort other, ushort leader)
        {
            FP score = FP.Zero;
            string mine = Ideology(decider), theirs = Ideology(other);
            if (mine != theirs)
                score -= mine == "neutrality" ? Hoi4DiplomacyRules.Define("DIPLOMACY_FACTION_NEUTRALITY_PENALTY", 50)
                                              : Hoi4DiplomacyRules.Define("DIPLOMACY_FACTION_WRONG_IDEOLOGY_PENALTY", 60);
            else if (IsMajor(other)) score += Hoi4DiplomacyRules.Define("DIPLOMACY_FACTION_SAME_IDEOLOGY_MAJOR", 10);
            FP tensionFactor = Hoi4DiplomacyRules.Define("DIPLOMACY_FACTION_GLOBAL_TENSION_FACTOR", 0.2);
            score += (Hoi4WorldTension.Percent - Hoi4WorldTension.GeneratedBy(leader)) * tensionFactor;
            if (gameState.Diplomacy.IsAtWar(leader) && !FightTogether(decider, leader) && decider != leader)
                score += Hoi4DiplomacyRules.Define("DIPLOMACY_FACTION_WAR_RELUCTANCE", -50);
            if (gameState.Diplomacy.IsAtWar(other) && !FightTogether(decider, other) && decider == leader)
                score += Hoi4DiplomacyRules.Define("DIPLOMACY_FACTION_WAR_RELUCTANCE", -50);
            if (IsPlayer(other)) score += Hoi4DiplomacyRules.Define("DIPLOMACY_FACTION_PLAYER_JOIN", 20);
            if (HasDefensiveWar(decider)) score += FP.FromInt(30);
            score += Opinion(decider, other);
            return score;
        }
    }
}
