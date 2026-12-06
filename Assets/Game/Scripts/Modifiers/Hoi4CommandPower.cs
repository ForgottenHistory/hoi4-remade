using System.Collections.Generic;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Modifiers
{
    /// <summary>
    /// GAME: HOI4 command power, per country (NDefines.NMilitary).
    /// - Every country starts at STARTING_COMMAND_POWER 0.
    /// - A day's gain: (BASE_COMMAND_POWER_GAIN 0.4 + command_power_gain) x (1 + command_power_gain_mult).
    /// - Kept up to the cap: (BASE_MAX_COMMAND_POWER 80 + max_command_power) x (1 + max_command_power_mult).
    /// - Spent on promoting a general to field marshal (PROMOTE_LEADER_CP_COST 40, PromoteCommanderCommand); scripts
    ///   add to it (add_command_power). Not yet: doctrines, traits, preferred tactics, air missions.
    /// Part of the simulation: Add, Spend and SimulateDay run from the daily tick and from commands only.
    /// </summary>
    public static class Hoi4CommandPower
    {
        public static readonly FP BaseGain = FP.FromDouble(0.4);  // BASE_COMMAND_POWER_GAIN
        public static readonly FP BaseCap = FP.FromInt(80);       // BASE_MAX_COMMAND_POWER
        public static readonly FP PromoteCost = FP.FromInt(40);   // PROMOTE_LEADER_CP_COST

        public const string Gain = "command_power_gain", GainMult = "command_power_gain_mult";
        public const string Cap = "max_command_power", CapMult = "max_command_power_mult";

        static readonly Dictionary<ushort, FP> power = new Dictionary<ushort, FP>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => power.Clear();

        // Section "command_power": each country's amount (a save without it: none, as a new game's start).
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("command_power", 1,
                w => Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, power, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.Fixed),
                (r, _) => Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, power, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadFixed),
                missing: () => power.Clear());
        }

        public static FP Of(ushort country) => power.TryGetValue(country, out FP p) ? p : FP.Zero;

        public static FP DailyGain(ushort country) =>
            (BaseGain + Hoi4Modifiers.Sum(country, Gain)) * (FP.One + Hoi4Modifiers.Sum(country, GainMult));

        public static FP MaxOf(ushort country) =>
            FP.Max(FP.Zero, (BaseCap + Hoi4Modifiers.Sum(country, Cap)) * (FP.One + Hoi4Modifiers.Sum(country, CapMult)));

        /// <summary>Add (or, negative, take) command power, within 0 and the cap.</summary>
        public static void Add(ushort country, FP amount)
        {
            if (country == 0) return;
            power[country] = FP.Clamp(Of(country) + amount, FP.Zero, MaxOf(country));
        }

        public static bool CanSpend(ushort country, FP amount) => Of(country) >= amount;

        /// <summary>Spend command power; false (nothing spent) when the country has too little.</summary>
        public static bool Spend(ushort country, FP amount)
        {
            if (!CanSpend(country, amount)) return false;
            power[country] = Of(country) - amount;
            return true;
        }

        /// <summary>Daily, from Hoi4Simulation: every country (in the given order) gains its day's command power.</summary>
        public static void SimulateDay(IEnumerable<ushort> countries)
        {
            if (!Hoi4Modifiers.IsReady) return;
            foreach (ushort c in countries) Add(c, DailyGain(c));
        }
    }
}
