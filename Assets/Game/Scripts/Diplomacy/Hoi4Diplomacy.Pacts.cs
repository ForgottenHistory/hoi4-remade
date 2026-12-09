using System.Collections.Generic;
using Hoi4.Map;
using Hoi4.Units;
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

        /// <summary>
        /// Why the pact keeps ATTACKER from declaring war on TARGET (null: no pact, or it may be broken). HOI4: never
        /// in its first NAP_UNBREAKABLE_MONTHS; then when the attacker's battalions along the shared border are at
        /// least NAP_BREAK_FORCE_BALANCE_1 (2) times the target's, after NAP_FORCE_BALANCE_RULE_MONTHS (6) more
        /// _2 (1), then _3 (0.5). Blocking for the pact's whole 48 months, Germany held its war goal on the Soviet
        /// Union from June 1941 and never used it. A pact signed before our records (the start) breaks by the last.
        /// </summary>
        public static string PactBlocks(ushort attacker, ushort target)
        {
            if (gameState == null || !gameState.Diplomacy.HasNonAggressionPact(attacker, target)) return null;
            if (PactUnbreakable(attacker, target)) return "non-aggression pact (unbreakable for its first months)";
            int unbreakable = Hoi4DiplomacyRules.Define("NAP_UNBREAKABLE_MONTHS", 12).ToInt() * DaysPerMonth;
            int step = Hoi4DiplomacyRules.Define("NAP_FORCE_BALANCE_RULE_MONTHS", 6).ToInt() * DaysPerMonth;
            int since = pacts.TryGetValue(Key(attacker, target), out int day) ? Day - day - unbreakable : int.MaxValue;
            int stage = step > 0 ? System.Math.Min(2, since / step) : 2;
            FP need = Hoi4DiplomacyRules.Define($"NAP_BREAK_FORCE_BALANCE_{stage + 1}", stage == 0 ? 2.0 : stage == 1 ? 1.0 : 0.5);
            var (ours, theirs) = BorderBattalions(attacker, target);
            if (ours > 0 && FP.FromInt(ours) >= need * FP.FromInt(theirs)) return null;
            return $"non-aggression pact: {ours} battalions on the border against {theirs}, breaking it needs {need.ToFloat():0.#} to 1";
        }

        /// <summary>The battalions each side has on land it controls next to land the other controls.</summary>
        static (int ours, int theirs) BorderBattalions(ushort a, ushort b)
        {
            var units = gameState.Units;
            var divisions = Hoi4Divisions.Instance;
            int Count(ushort side, ushort other)
            {
                int sum = 0;
                var list = units.GetCountryUnits(side);
                foreach (ushort u in list)
                {
                    ushort p = units.GetUnit(u).provinceID;
                    if (Hoi4Regions.IsWater(p) || Hoi4Occupation.ControllerOf(gameState, p) != side) continue;
                    var n = gameState.Adjacencies.GetNeighbors(p, Core.Systems.TempMemory.Allocator);
                    bool border = false;
                    foreach (ushort q in n) if (!Hoi4Regions.IsWater(q) && Hoi4Occupation.ControllerOf(gameState, q) == other) { border = true; break; }
                    n.Dispose();
                    if (border) sum += System.Math.Max(1, divisions?.Get(u)?.Regiments ?? 1);
                }
                return sum;
            }
            return (Count(a, b), Count(b, a));
        }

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
