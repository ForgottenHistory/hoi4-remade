using System.Collections.Generic;
using Hoi4.Characters;
using Hoi4.Modifiers;
using Hoi4.Scripts;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Politics
{
    /// <summary>
    /// GAME: hiring and firing advisors (political advisors, theorists, chiefs, high command) on the political
    /// screen, by HireAdvisorCommand and FireAdvisorCommand. An advisor is a character of the country with an
    /// advisor role in the slot (Hoi4Characters); hiring adds their idea token, which carries their traits.
    /// - Slots: as many of a kind as the political screen's categories list (three political advisors, three
    ///   high command, one of each other).
    /// - Hire: alive, the country's, not hired in any slot yet (HOI4: one advisor role at a time), a free slot of
    ///   the kind, allowed (asked once per country), visible and available (Hoi4Choice, common/advisors.lua), and
    ///   the political power: the role's cost (150 for most) x (1 + &lt;slot&gt;_cost_factor), at least 0.
    /// - Fire: hired, and firable (can_be_fired); free (HOI4's removal_cost 0).
    /// - Replace (the advisor window opened from a hired advisor's slot, HOI4's "Replace X?"): hiring in their
    ///   place fires them first, so the slot needn't be free; they must be firable.
    /// Not modelled: not_already_hired_except_as (one character in two slots).
    /// </summary>
    public static class Hoi4Advisors
    {
        static readonly Dictionary<(ushort country, int id), bool> allowed = new Dictionary<(ushort, int), bool>();
        static readonly Dictionary<string, int> slotCount = new Dictionary<string, int>();
        static readonly List<string> slots = new List<string>();
        static readonly List<int> scratch = new List<int>();

        /// <summary>A country's advisors changed.</summary>
        public static event System.Action<ushort> Changed;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            allowed.Clear();
            slotCount.Clear();
            slots.Clear();
            Changed = null;
        }

        /// <summary>After a load (Hoi4Modifiers.AfterLoad): the allowed answers are asked again, for the loaded
        /// game's countries. Nothing of this is saved: the laws and advisors held are the ideas and characters'.</summary>
        internal static void ClearCache() => allowed.Clear();

        public static bool IsReady => Hoi4Characters.IsReady && Hoi4Script.IsReady;

        static void Index()
        {
            if (slots.Count > 0) return;
            foreach (var c in Hoi4IdeaCategories.Categories)
                foreach (var s in c.Slots)
                {
                    if (!s.Character) continue;
                    if (!slotCount.ContainsKey(s.Slot)) { slotCount[s.Slot] = 0; slots.Add(s.Slot); }
                    slotCount[s.Slot]++;
                }
        }

        /// <summary>The advisor slots, in the political screen's order.</summary>
        public static IReadOnlyList<string> Slots { get { Index(); return slots; } }

        /// <summary>How many advisors of the kind a country can have at once.</summary>
        public static int SlotCount(string slot) { Index(); return slot != null && slotCount.TryGetValue(slot, out int n) ? n : 0; }

        /// <summary>The country's advisors hired in the slot.</summary>
        public static List<int> Hired(ushort country, string slot)
        {
            var list = new List<int>();
            var system = Hoi4Characters.System;
            if (system != null) system.WithRole(country, system.NameId(slot), true, list);
            return list;
        }

        /// <summary>The country's characters it could hire in the slot and is shown: not hired, allowed and visible
        /// (available or not, affordable or not).</summary>
        public static List<int> Candidates(ushort country, string slot)
        {
            var list = new List<int>();
            var system = Hoi4Characters.System;
            if (system == null) return list;
            system.WithRole(country, system.NameId(slot), false, scratch);
            foreach (int id in scratch)
                if (!Hoi4Characters.IsHired(id) && IsShown(country, id, slot)) list.Add(id);
            return list;
        }

        /// <summary>Political power to hire them: the role's cost x (1 + &lt;slot&gt;_cost_factor), at least 0.</summary>
        public static double Cost(ushort country, int id, string slot)
        {
            var role = Hoi4Characters.Advisor(id, slot);
            if (role == null) return 0;
            double factor = Hoi4Modifiers.Sum(country, slot + Hoi4Modifiers.CostFactorSuffix).ToDouble();
            return System.Math.Max(0, System.Math.Round(role.Cost * (1 + factor), 2));
        }

        static Hoi4Choice Choice(int id, string slot) => Hoi4Script.AdvisorChoice(Hoi4Characters.Advisor(id, slot)?.Token);

        /// <summary>Allowed (asked once per country) and visible.</summary>
        public static bool IsShown(ushort country, int id, string slot)
        {
            if (Hoi4Characters.Advisor(id, slot) == null) return false;
            var choice = Choice(id, slot);
            if (!allowed.TryGetValue((country, id), out bool a)) allowed[(country, id)] = a = choice.IsAllowed(country);
            return a && choice.IsVisible(country);
        }

        /// <summary>Why the country can't hire them in the slot now (null: it can), in place of `replace` when it is
        /// one of its hired advisors there. Cheap checks first, the Lua last.</summary>
        public static string WhyNotHire(ushort country, int id, string slot, int replace = 0)
        {
            var system = Hoi4Characters.System;
            if (system == null || country == 0 || Hoi4Characters.Advisor(id, slot) == null) return "no such advisor";
            if (!system.IsAlive(id) || Hoi4Characters.CountryOf(id) != country) return "not the country's";
            if (Hoi4Characters.IsHired(id)) return "already hired";
            if (replace != 0)
            {
                if (replace == id) return "already hired";
                if (WhyNotFire(country, replace, slot) is string whyNot) return "can't replace: " + whyNot;
            }
            else if (Hired(country, slot).Count >= SlotCount(slot)) return "no free slot";
            if (Hoi4PoliticalPower.Of(country).ToDouble() < Cost(country, id, slot)) return "not enough political power";
            if (!IsShown(country, id, slot)) return "not allowed or not visible";
            if (!Choice(id, slot).IsAvailable(country)) return "not available";
            return null;
        }

        public static bool CanHire(ushort country, int id, string slot, int replace = 0) =>
            WhyNotHire(country, id, slot, replace) == null;

        /// <summary>Available (the trigger only: not the political power or a free slot), for the advisor window's
        /// red cross and grey portrait.</summary>
        public static bool IsAvailable(ushort country, int id, string slot) => Choice(id, slot).IsAvailable(country);

        /// <summary>Their available trigger as data, for the tooltip's ticked lines (null: none).</summary>
        public static global::Scripting.ScriptTable AvailableTree(int id, string slot) => Choice(id, slot).AvailableTree;

        /// <summary>Why the country can't fire them from the slot (null: it can).</summary>
        public static string WhyNotFire(ushort country, int id, string slot)
        {
            var role = Hoi4Characters.Advisor(id, slot);
            if (role == null || country == 0 || Hoi4Characters.CountryOf(id) != country) return "no such advisor";
            if (!Hoi4Characters.IsHired(id, slot)) return "not hired";
            if (!role.CanFire) return "can't be fired";
            return null;
        }

        /// <summary>HireAdvisorCommand: pay and hire (their idea's modifiers apply), in place of `replace` (fired first)
        /// when not 0.</summary>
        internal static void Hire(ushort country, int id, string slot, int replace = 0)
        {
            if (replace != 0) Fire(country, replace, slot);
            double cost = Cost(country, id, slot);
            if (cost != 0) Hoi4PoliticalPower.Add(country, FP.FromDouble(-cost));
            Hoi4Characters.Hire(country, id, slot);
            Core.Recording.SessionRecorder.Note("politics", "hire", country, 0, 0, 0,
                $"{Hoi4Characters.Key(id)} as {slot}, {cost:0.#} political power");
            Changed?.Invoke(country);
        }

        /// <summary>FireAdvisorCommand.</summary>
        internal static void Fire(ushort country, int id, string slot)
        {
            Hoi4Characters.Fire(id, slot);
            Core.Recording.SessionRecorder.Note("politics", "fire", country, 0, 0, 0, $"{Hoi4Characters.Key(id)} as {slot}");
            Changed?.Invoke(country);
        }
    }
}
