using System.Collections.Generic;
using Hoi4.SaveLoad;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: HOI4 army, navy and air experience, per country: a stored number each, 0 to MAX_*_EXPERIENCE 500
    /// (NDefines.NCountry). Focus rewards add to it (add_army_experience ...) and scripts can ask for it; equipment
    /// variants and tank designs spend army experience (Hoi4EquipmentVariants, Hoi4TankDesigns).
    ///
    /// A day's gain (SimulateDay), each part times 1 + experience_gain_[kind]_factor:
    /// - Flat: the experience_gain_army / _navy / _air modifiers (advisors such as army chiefs, ideas, leader traits).
    /// - Army exercises: the experience the country's exercising divisions gained that day (Hoi4Training), times
    ///   TRAINING_EXPERIENCE_SCALE 62, over the army's size, at most TRAINING_MAX_DAILY_COUNTRY_EXP 0.08. The army's
    ///   size is its division count, followed up at once but down only slowly (ARMY_COUNT_DAILY_DECREASE_FOR_TRAINING_XP
    ///   0.1 a day plus ARMY_COUNT_DAILY_LERP_FOR_TRAINING_XP 0.2% of the gap), so a disbanded army doesn't make the
    ///   rest train faster at once. HOI4 keeps it the same way (a real game's num_armies_for_training).
    /// - Army combat: FIELD_EXPERIENCE_SCALE 0.0008 for each hour a division of the country spends in a battle
    ///   (Hoi4Combat), at most FIELD_EXPERIENCE_MAX_PER_DAY 1.2.
    /// Checked against real games' daily country blocks (Tools/reference/hoi4_experience.py): training gain per
    /// exercising division over the army's size, and Germany's first days in Poland (about 55 divisions fighting:
    /// near 0.9 a day on top of a flat 0.3, the 1.2 cap on the first day).
    /// - Navy combat: FIELD_EXPERIENCE_SCALE 0.075 (NNavy) for each day a ship of the country spends in a naval
    ///   battle (Hoi4Navy.Battles, counted in hours), at most FIELD_EXPERIENCE_MAX_PER_DAY 50. Ours: per ship-hour,
    ///   as the army's rule reads, a fortnight's battle of 16 ships gave 106 of the 500 most, so we take it per
    ///   ship-day (about 1 a day for 16 ships). Training is added by Hoi4Navy directly.
    /// Not yet: air gains, lend-lease, volunteers.
    /// Part of the simulation: Add is called from commands and the daily tick only; the hourly combat count and
    /// the exercise gains are collected by the simulation and settled in SimulateDay.
    /// </summary>
    public static class Hoi4Experience
    {
        public enum Kind { Army, Navy, Air }

        public static readonly FP Max = FP.FromInt(500);
        static readonly FP TrainingScale = FP.FromInt(62);                 // TRAINING_EXPERIENCE_SCALE
        static readonly FP TrainingMax = FP.FromDouble(0.08);              // TRAINING_MAX_DAILY_COUNTRY_EXP
        static readonly FP FieldScale = FP.FromDouble(0.0008);             // FIELD_EXPERIENCE_SCALE
        static readonly FP FieldMax = FP.FromDouble(1.2);                  // FIELD_EXPERIENCE_MAX_PER_DAY
        static readonly FP ArmyLerp = FP.FromDouble(0.002);                // ARMY_COUNT_DAILY_LERP_FOR_TRAINING_XP
        static readonly FP ArmyDecrease = FP.FromDouble(0.1);              // ARMY_COUNT_DAILY_DECREASE_FOR_TRAINING_XP

        /// <summary>The modifier keys: a flat daily gain and a factor on every gain, per kind.</summary>
        public static readonly string[] GainKeys = { "experience_gain_army", "experience_gain_navy", "experience_gain_air" };
        public static readonly string[] FactorKeys = { "experience_gain_army_factor", "experience_gain_navy_factor", "experience_gain_air_factor" };

        static readonly Dictionary<(ushort, Kind), FP> stored = new Dictionary<(ushort, Kind), FP>();
        // collected during the day, settled in SimulateDay
        static readonly Dictionary<ushort, int> combatHours = new Dictionary<ushort, int>();
        static readonly Dictionary<ushort, int> navalShipHours = new Dictionary<ushort, int>();
        static readonly FP NavalFieldScale = FP.FromDouble(0.075);         // NNavy.FIELD_EXPERIENCE_SCALE
        static readonly FP NavalFieldMax = FP.FromInt(50);                 // NNavy.FIELD_EXPERIENCE_MAX_PER_DAY
        static readonly Dictionary<ushort, FP> exercised = new Dictionary<ushort, FP>();
        // the army size the exercise gain divides by, per country
        static readonly Dictionary<ushort, FP> armySize = new Dictionary<ushort, FP>();
        // the last day's gain by source, for the top bar's tooltip
        static readonly Dictionary<ushort, (FP flat, FP training, FP combat)> lastArmyGain = new Dictionary<ushort, (FP, FP, FP)>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            stored.Clear();
            combatHours.Clear();
            navalShipHours.Clear();
            exercised.Clear();
            armySize.Clear();
            lastArmyGain.Clear();
        }

        // ---- save and load (Docs/save-load.md) -------------------------------------------------------------------

        /// <summary>Section "experience": every country's army, navy and air experience, the army size the exercise
        /// gain divides by (it falls slowly), what the day has collected so far (combat hours, ship hours, exercise
        /// gains: a save between two daily ticks), and yesterday's gain by source (the top bar's tooltip).</summary>
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("experience", 1, Save, Load, missing: Reset);
        }

        static void Save(System.IO.BinaryWriter w)
        {
            var keys = new List<(ushort, Kind)>(stored.Keys);
            keys.Sort((a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : a.Item2.CompareTo(b.Item2));
            w.Write(keys.Count);
            foreach (var k in keys) { w.Write(k.Item1); w.Write((byte)k.Item2); w.WriteFP(stored[k]); }
            w.WriteMap(armySize, Hoi4SaveIO.U16, Hoi4SaveIO.Fixed);
            w.WriteMap(combatHours, Hoi4SaveIO.U16, Hoi4SaveIO.I32);
            w.WriteMap(navalShipHours, Hoi4SaveIO.U16, Hoi4SaveIO.I32);
            w.WriteMap(exercised, Hoi4SaveIO.U16, Hoi4SaveIO.Fixed);
            w.WriteMap(lastArmyGain, Hoi4SaveIO.U16, (ww, g) => { ww.WriteFP(g.flat); ww.WriteFP(g.training); ww.WriteFP(g.combat); });
        }

        static void Load(System.IO.BinaryReader r, int version)
        {
            stored.Clear();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
            {
                ushort c = r.ReadUInt16();
                var kind = (Kind)r.ReadByte();
                stored[(c, kind)] = r.ReadFP();
            }
            r.ReadMap(armySize, Hoi4SaveIO.ReadU16, Hoi4SaveIO.ReadFixed);
            r.ReadMap(combatHours, Hoi4SaveIO.ReadU16, Hoi4SaveIO.ReadI32);
            r.ReadMap(navalShipHours, Hoi4SaveIO.ReadU16, Hoi4SaveIO.ReadI32);
            r.ReadMap(exercised, Hoi4SaveIO.ReadU16, Hoi4SaveIO.ReadFixed);
            r.ReadMap(lastArmyGain, Hoi4SaveIO.ReadU16, rr => (rr.ReadFP(), rr.ReadFP(), rr.ReadFP()));
        }

        public static FP Of(ushort country, Kind kind) => stored.TryGetValue((country, kind), out FP v) ? v : FP.Zero;

        public static void Add(ushort country, Kind kind, FP amount)
        {
            if (country != 0) stored[(country, kind)] = FP.Clamp(Of(country, kind) + amount, FP.Zero, Max);
        }

        /// <summary>From Hoi4Combat, every hour: one of the country's divisions fought this hour.</summary>
        public static void CombatHour(ushort country)
        {
            if (country == 0) return;
            combatHours.TryGetValue(country, out int h);
            combatHours[country] = h + 1;
        }

        /// <summary>From Hoi4Navy, every hour of a naval battle: the country's ships in it.</summary>
        public static void NavalCombatHour(ushort country, int ships)
        {
            if (country == 0 || ships <= 0) return;
            navalShipHours.TryGetValue(country, out int h);
            navalShipHours[country] = h + ships;
        }

        /// <summary>From Hoi4Training, daily: experience one of the country's divisions gained on exercise.</summary>
        public static void Exercised(ushort country, FP gained)
        {
            if (country == 0 || gained <= FP.Zero) return;
            exercised.TryGetValue(country, out FP g);
            exercised[country] = g + gained;
        }

        /// <summary>The multiplier on every gain of a kind: 1 + experience_gain_[kind]_factor.</summary>
        public static FP Factor(ushort country, Kind kind) =>
            FP.Max(FP.Zero, FP.One + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, FactorKeys[(int)kind]));

        /// <summary>The flat daily gain of a kind from modifiers, factor applied.</summary>
        public static FP FlatGain(ushort country, Kind kind) =>
            FP.Max(FP.Zero, Hoi4.Modifiers.Hoi4Modifiers.Sum(country, GainKeys[(int)kind])) * Factor(country, kind);

        /// <summary>Yesterday's army experience by source (flat, exercises, combat), factor applied.</summary>
        public static (FP flat, FP training, FP combat) LastArmyGain(ushort country) =>
            lastArmyGain.TryGetValue(country, out var g) ? g : (FP.Zero, FP.Zero, FP.Zero);

        /// <summary>Daily, from Hoi4Simulation, after combat and exercises: every country (in the given order) gains
        /// its day's experience; the day's combat hours and exercise gains are used up.</summary>
        public static void SimulateDay(IEnumerable<ushort> countries, Hoi4Divisions divisions)
        {
            if (!Hoi4.Modifiers.Hoi4Modifiers.IsReady) { combatHours.Clear(); navalShipHours.Clear(); exercised.Clear(); return; }
            // each country's division count (order-free: counting)
            var count = new Dictionary<ushort, int>();
            var units = Engine.ArchonEngine.Instance?.GameState?.Units;
            if (divisions != null && units != null)
                foreach (var d in divisions.All.Values)
                {
                    if (!units.HasUnit(d.UnitId)) continue;
                    ushort c = units.GetUnit(d.UnitId).countryID;
                    count.TryGetValue(c, out int n);
                    count[c] = n + 1;
                }

            foreach (ushort c in countries)
            {
                // the army size: up at once, down slowly
                count.TryGetValue(c, out int real);
                FP now = FP.FromInt(real);
                armySize.TryGetValue(c, out FP size);
                size = now >= size ? now : FP.Max(now, size - ArmyDecrease - (size - now) * ArmyLerp);
                armySize[c] = size;

                FP armyFactor = Factor(c, Kind.Army);
                exercised.TryGetValue(c, out FP gained);
                FP training = size > FP.Zero ? FP.Min(TrainingMax, gained * TrainingScale / size) * armyFactor : FP.Zero;
                combatHours.TryGetValue(c, out int hours);
                FP combat = FP.Min(FieldMax, FieldScale * FP.FromInt(hours)) * armyFactor;
                FP flat = FlatGain(c, Kind.Army);
                lastArmyGain[c] = (flat, training, combat);
                FP army = flat + training + combat;
                if (army > FP.Zero) Add(c, Kind.Army, army);

                navalShipHours.TryGetValue(c, out int shipHours);
                FP navy = FlatGain(c, Kind.Navy) + FP.Min(NavalFieldMax, NavalFieldScale * FP.FromInt(shipHours) / FP.FromInt(24)) * Factor(c, Kind.Navy);
                if (navy > FP.Zero) Add(c, Kind.Navy, navy);
                FP air = FlatGain(c, Kind.Air);
                if (air > FP.Zero) Add(c, Kind.Air, air);
            }
            combatHours.Clear();
            navalShipHours.Clear();
            exercised.Clear();
        }
    }
}
