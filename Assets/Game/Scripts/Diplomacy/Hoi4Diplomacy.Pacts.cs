using System.Collections.Generic;
using Hoi4.War;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Diplomacy
{
    public static partial class Hoi4Diplomacy
    {
        // non-aggression pacts: (lower id, higher id) -> the day signed (they expire after NAP_EXPIRY_MONTHS and can't
        // be broken in the first NAP_UNBREAKABLE_MONTHS)
        static readonly SortedDictionary<(ushort, ushort), int> pacts = new SortedDictionary<(ushort, ushort), int>();

        static void ResetPacts() => pacts.Clear();

        static (ushort, ushort) Key(ushort a, ushort b) => a < b ? (a, b) : (b, a);

        const int DaysPerMonth = 30;

        /// <summary>give_guarantee: the guarantor joins the guaranteed's defensive wars. TENSION_GUARANTEE (-5) when a
        /// democracy guarantees (can_lower_tension).</summary>
        public static void Guarantee(ushort guarantor, ushort guaranteed, bool quiet = false)
        {
            if (gameState == null || guarantor == 0 || guaranteed == 0 || guarantor == guaranteed) return;
            if (gameState.Diplomacy.IsGuaranteeing(guarantor, guaranteed)) return;
            gameState.Diplomacy.GuaranteeIndependence(guarantor, guaranteed, Tick);
            if (quiet) return;
            var rules = Rules(guarantor);
            if (rules != null && rules.Rule("can_lower_tension", false))
                Hoi4WorldTension.Add(guarantor, Hoi4DiplomacyRules.Define("TENSION_GUARANTEE", -5) * Hoi4WorldTension.TimeScale(),
                                     $"guaranteed {Tag(guaranteed)}");
            Note("guarantee", guarantor, guaranteed, $"{Tag(guarantor)} guarantees {Tag(guaranteed)}");
            Touch();
        }

        public static void RevokeGuarantee(ushort guarantor, ushort guaranteed, bool quiet = false)
        {
            if (gameState == null || !gameState.Diplomacy.IsGuaranteeing(guarantor, guaranteed)) return;
            gameState.Diplomacy.RevokeGuarantee(guarantor, guaranteed, Tick);
            if (quiet) return;
            Note("guarantee_end", guarantor, guaranteed, $"{Tag(guarantor)} no longer guarantees {Tag(guaranteed)}");
            Touch();
        }

        /// <summary>A non-aggression pact: neither may justify on or declare war on the other.</summary>
        public static void SignPact(ushort a, ushort b, bool quiet = false)
        {
            if (gameState == null || a == 0 || b == 0 || a == b || gameState.Diplomacy.HasNonAggressionPact(a, b)) return;
            gameState.Diplomacy.FormNonAggressionPact(a, b, Tick);
            pacts[Key(a, b)] = Day;
            if (quiet) return;
            Note("pact", a, b, $"{Tag(a)} and {Tag(b)} sign a non-aggression pact");
            Touch();
        }

        public static void BreakPact(ushort a, ushort b, bool quiet = false)
        {
            if (gameState == null || !gameState.Diplomacy.HasNonAggressionPact(a, b)) return;
            gameState.Diplomacy.BreakNonAggressionPact(a, b, Tick);
            pacts.Remove(Key(a, b));
            if (quiet) return;
            Note("pact_end", a, b, $"the non-aggression pact of {Tag(a)} and {Tag(b)} ends");
            Touch();
        }

        /// <summary>Whether a pact is still in its first NAP_UNBREAKABLE_MONTHS.</summary>
        public static bool PactUnbreakable(ushort a, ushort b) =>
            pacts.TryGetValue(Key(a, b), out int day)
            && Day - day < Hoi4DiplomacyRules.Define("NAP_UNBREAKABLE_MONTHS", 12).ToInt() * DaysPerMonth;

        /// <summary>give_military_access: the granter lets the recipient's divisions through.</summary>
        public static void GiveAccess(ushort granter, ushort recipient, bool quiet = false)
        {
            if (gameState == null || granter == 0 || recipient == 0 || granter == recipient
                || gameState.Diplomacy.HasMilitaryAccess(granter, recipient)) return;
            gameState.Diplomacy.GrantMilitaryAccess(granter, recipient, Tick);
            if (quiet) return;
            Note("access", granter, recipient, $"{Tag(granter)} gives {Tag(recipient)} military access");
            Touch();
        }

        public static void RevokeAccess(ushort granter, ushort recipient, bool quiet = false)
        {
            if (gameState == null || !gameState.Diplomacy.HasMilitaryAccess(granter, recipient)) return;
            gameState.Diplomacy.RevokeMilitaryAccess(granter, recipient, Tick);
            if (quiet) return;
            Note("access_end", granter, recipient, $"{Tag(granter)} withdraws {Tag(recipient)}'s military access");
            Touch();
        }

        /// <summary>A country that is gone loses its guarantees, pacts and access both ways.</summary>
        static void RemoveAllPacts(ushort country)
        {
            var d = gameState.Diplomacy;
            foreach (ushort g in d.GetGuaranteedBy(country)) RevokeGuarantee(g, country, quiet: true);
            foreach (ushort g in d.GetGuaranteeing(country)) RevokeGuarantee(country, g, quiet: true);
            foreach (var key in new List<(ushort, ushort)>(pacts.Keys))
                if (key.Item1 == country || key.Item2 == country) BreakPact(key.Item1, key.Item2, quiet: true);
            var ids = gameState.Countries.GetAllCountryIds(Core.Systems.TempMemory.Allocator);
            foreach (ushort c in ids)
            {
                if (d.HasMilitaryAccess(country, c)) RevokeAccess(country, c, quiet: true);
                if (d.HasMilitaryAccess(c, country)) RevokeAccess(c, country, quiet: true);
            }
            ids.Dispose();
        }

        /// <summary>Pacts end after NAP_EXPIRY_MONTHS.</summary>
        static void PactsDay(int day)
        {
            int expiry = Hoi4DiplomacyRules.Define("NAP_EXPIRY_MONTHS", 48).ToInt() * DaysPerMonth;
            List<(ushort, ushort)> ended = null;
            foreach (var kv in pacts)
                if (day - kv.Value >= expiry) (ended ?? (ended = new List<(ushort, ushort)>())).Add(kv.Key);
            if (ended != null) foreach (var k in ended) BreakPact(k.Item1, k.Item2);
        }
    }
}
