using System.Collections.Generic;
using Hoi4.Modifiers;
using Hoi4.Scripts;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Politics
{
    /// <summary>
    /// GAME: HOI4's laws (conscription, trade, economy: the ideas of a law slot, common/ideas). Each country holds
    /// one law per slot (Hoi4Modifiers: its starting laws, else the slot's default) and changes it with
    /// ChangeLawCommand:
    /// - The law must be another of the slot's, allowed (asked once per country), visible and available
    ///   (Hoi4Choice: gates in C# first, the Lua last), and the country must have its political power cost.
    /// - Cost: the law's cost (150 for most), times the steps between it and the current law where both have a level
///   (conscription: limited to scraping the barrel is four, 600), x (1 + &lt;slot&gt;_cost_factor), at least 0.
    /// - Changing pays the cost, the old law's on_remove runs and the new one's on_add (Hoi4Script.SwapIdea), and
    ///   the manpower pool follows a new conscription at once (Hoi4Manpower.Refresh).
    /// - Optional slots (LawInfo.Optional: the industrial concern) start empty unless the history fills them, and
    ///   their idea can be removed for free (RemoveLawCommand; HOI4's removal_cost 0).
    /// - The Officer Corps' spirits (LawInfo.Xp: academy_spirit, army_spirit, naval_command_spirit...) are optional
    ///   slots too, paid with army, navy or air experience instead of political power (Funds), and only ever
    ///   replaced: HOI4's removal_cost -1.
    /// No cooldown (HOI4 has none). The AI's choice is Hoi4PoliticsAI.
    /// </summary>
    public static class Hoi4Laws
    {
        static readonly Dictionary<(ushort country, int law), bool> allowed = new Dictionary<(ushort, int), bool>();
        static readonly Dictionary<string, string> costFactorKeys = new Dictionary<string, string>(); // slot -> its cost modifier's key
        static readonly Dictionary<string, int> byId = new Dictionary<string, int>();
        static readonly Dictionary<string, List<int>> bySlot = new Dictionary<string, List<int>>();
        static readonly List<string> slots = new List<string>();
        static IReadOnlyList<LawInfo> laws;

        /// <summary>A country's laws changed.</summary>
        public static event System.Action<ushort> Changed;

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            allowed.Clear();
            byId.Clear();
            bySlot.Clear();
            slots.Clear();
            laws = null;
            Changed = null;
        }

        /// <summary>After a load (Hoi4Modifiers.AfterLoad): the allowed answers are asked again, for the loaded
        /// game's countries. Nothing of this is saved: the laws and advisors held are the ideas and characters'.</summary>
        internal static void ClearCache() => allowed.Clear();

        public static bool IsReady => Hoi4Modifiers.IsReady && Hoi4Script.IsReady;

        static void Index()
        {
            if (laws != null && laws == Hoi4Modifiers.Laws && laws.Count == byId.Count) return;
            laws = Hoi4Modifiers.Laws;
            byId.Clear();
            bySlot.Clear();
            slots.Clear();
            for (int i = 0; i < laws.Count; i++)
            {
                byId[laws[i].Id] = i;
                if (!bySlot.TryGetValue(laws[i].Slot, out var list)) { bySlot[laws[i].Slot] = list = new List<int>(); slots.Add(laws[i].Slot); }
                list.Add(i);
            }
            // the slot's list as HOI4 shows it: in its files' order
            foreach (var list in bySlot.Values)
                list.Sort((a, b) => laws[a].Order != laws[b].Order ? laws[a].Order.CompareTo(laws[b].Order) : a.CompareTo(b));
            // the slots in the political screen's order, then any other
            var order = new List<string>();
            foreach (var c in Hoi4IdeaCategories.Categories)
                foreach (var s in c.Slots)
                    if (!s.Character && bySlot.ContainsKey(s.Slot) && !order.Contains(s.Slot)) order.Add(s.Slot);
            foreach (var s in slots) if (!order.Contains(s)) order.Add(s);
            slots.Clear();
            slots.AddRange(order);
        }

        /// <summary>The law slots (mobilization_laws, trade_laws, economy), the political screen's first.</summary>
        public static IReadOnlyList<string> Slots { get { Index(); return slots; } }

        /// <summary>The slot's laws (indices), in HOI4's order.</summary>
        public static IReadOnlyList<int> LawsOf(string slot)
        {
            Index();
            return slot != null && bySlot.TryGetValue(slot, out var list) ? list : (IReadOnlyList<int>)System.Array.Empty<int>();
        }

        public static LawInfo Law(int law) { Index(); return law >= 0 && law < laws.Count ? laws[law] : null; }
        public static int Find(string id) { Index(); return id != null && byId.TryGetValue(id, out int i) ? i : -1; }

        /// <summary>The law the country holds in the slot, -1 when none.</summary>
        public static int Current(ushort country, string slot)
        {
            foreach (string idea in Hoi4Modifiers.Ideas(country))
                if (Hoi4Modifiers.IdeaCategory(idea) == slot)
                {
                    int i = Find(idea);
                    if (i >= 0) return i;
                }
            return -1;
        }

        /// <summary>Political power to enact it: its cost, times the level steps from the current law when both have
        /// one (HOI4's conscription ladder), x (1 + &lt;slot&gt;_cost_factor), at least 0.</summary>
        public static double Cost(ushort country, int law)
        {
            var l = Law(law);
            if (l == null) return 0;
            double cost = l.Cost;
            var current = Law(Current(country, l.Slot));
            if (l.Level > 0 && current != null && current.Level > 0 && current.Level != l.Level)
                cost *= System.Math.Abs(l.Level - current.Level);
            if (!costFactorKeys.TryGetValue(l.Slot, out string key)) costFactorKeys[l.Slot] = key = l.Slot + Hoi4Modifiers.CostFactorSuffix;
            double factor = Hoi4Modifiers.Sum(country, key).ToDouble();
            return System.Math.Max(0, System.Math.Round(cost * (1 + factor), 2));
        }

        /// <summary>What the country has of what the law is paid with: political power, or for a spirit its
        /// branch's experience.</summary>
        public static double Funds(ushort country, int law)
        {
            var l = Law(law);
            return l != null && l.Xp >= 0
                ? Hoi4.Units.Hoi4Experience.Of(country, (Hoi4.Units.Hoi4Experience.Kind)l.Xp).ToDouble()
                : Hoi4PoliticalPower.Of(country).ToDouble();
        }

        /// <summary>Whether the slot's ideas are spirits (paid with experience).</summary>
        public static bool IsSpiritSlot(string slot)
        {
            var list = LawsOf(slot);
            return list.Count > 0 && Law(list[0]).Xp >= 0;
        }

        /// <summary>Whether the country can enact any of the slot's laws now (a spirit plaque's glow). The cheapest
        /// cost is checked before any trigger.</summary>
        public static bool CanChangeAny(ushort country, string slot)
        {
            int current = Current(country, slot);
            foreach (int law in LawsOf(slot))
                if (law != current && Funds(country, law) >= Cost(country, law) && CanChange(country, law)) return true;
            return false;
        }

        /// <summary>Whether the country has the law at all (its allowed trigger, asked once).</summary>
        public static bool IsAllowed(ushort country, int law)
        {
            var l = Law(law);
            if (l == null || country == 0) return false;
            if (allowed.TryGetValue((country, law), out bool a)) return a;
            a = Hoi4Script.LawChoice(l.Id).IsAllowed(country);
            if (Hoi4Script.IsReady) allowed[(country, law)] = a; // before, every trigger answers false: not kept
            return a;
        }

        /// <summary>Whether the slot's list shows it to the country: allowed and visible.</summary>
        public static bool IsShown(ushort country, int law) =>
            IsAllowed(country, law) && Hoi4Script.LawChoice(Law(law).Id).IsVisible(country);

        /// <summary>Why the country can't enact the law now (null: it can). Cheap checks first, the Lua last.</summary>
        public static string WhyNot(ushort country, int law)
        {
            var l = Law(law);
            if (l == null || country == 0) return "no such law";
            if (Current(country, l.Slot) == law) return "already the law";
            if (Funds(country, law) < Cost(country, law)) return l.Xp >= 0 ? "not enough experience" : "not enough political power";
            if (!IsShown(country, law)) return "not allowed or not visible";
            if (!Hoi4Script.LawChoice(l.Id).IsAvailable(country)) return "not available";
            return null;
        }

        public static bool CanChange(ushort country, int law) => WhyNot(country, law) == null;

        /// <summary>Why the country can't remove the law (null: it can): only an optional slot's, the one it holds.</summary>
        public static string WhyNotRemove(ushort country, int law)
        {
            var l = Law(law);
            if (l == null || country == 0) return "no such law";
            if (!l.Optional) return "a law slot is never empty";
            if (l.Xp >= 0) return "a spirit is replaced, not removed";
            if (Current(country, l.Slot) != law) return "not held";
            return null;
        }

        /// <summary>RemoveLawCommand: the slot is left empty (on_remove runs).</summary>
        internal static void Remove(ushort country, int law)
        {
            var l = Law(law);
            Hoi4Script.SwapIdea(country, l.Id, null);
            Core.Recording.SessionRecorder.Note("politics", "law", country, 0, 0, 0, $"{l.Id} -> -");
            Changed?.Invoke(country);
        }

        /// <summary>ChangeLawCommand: pay, swap the slot's law (on_remove, on_add), manpower follows.</summary>
        internal static void Change(ushort country, int law)
        {
            var l = Law(law);
            int old = Current(country, l.Slot);
            double cost = Cost(country, law);
            if (cost != 0 && l.Xp >= 0) Hoi4.Units.Hoi4Experience.Add(country, (Hoi4.Units.Hoi4Experience.Kind)l.Xp, FP.FromDouble(-cost));
            else if (cost != 0) Hoi4PoliticalPower.Add(country, FP.FromDouble(-cost));
            Hoi4Script.SwapIdea(country, old >= 0 ? Law(old).Id : null, l.Id);
            Hoi4.Units.Hoi4Manpower.Instance?.Refresh(country);
            Core.Recording.SessionRecorder.Note("politics", "law", country, 0, 0, 0,
                $"{(old >= 0 ? Law(old).Id : "-")} -> {l.Id}, {cost:0.#} {(l.Xp >= 0 ? "experience" : "political power")}");
            Changed?.Invoke(country);
        }
    }
}
