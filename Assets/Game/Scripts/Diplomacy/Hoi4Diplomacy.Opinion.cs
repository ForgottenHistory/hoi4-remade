using System.Collections.Generic;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Diplomacy
{
    public static partial class Hoi4Diplomacy
    {
        /// <summary>One opinion modifier one country has of another, of a type from common/opinion_modifiers.</summary>
        sealed class OpinionEntry
        {
            public string Type;
            public FP Value, Decay;   // decay: points a month towards 0
            public int Start, Expires; // days (Expires 0: not timed)
        }

        // (from, to) -> from's modifiers of to: HOI4's opinion is one-way (the engine's is one value per pair)
        static readonly SortedDictionary<(ushort from, ushort to), List<OpinionEntry>> opinions =
            new SortedDictionary<(ushort, ushort), List<OpinionEntry>>();

        static void ResetOpinion() => opinions.Clear();

        /// <summary>add_opinion_modifier: from's opinion of to gets the modifier (one of a type: added again, it
        /// starts over). An unknown type does nothing.</summary>
        public static void AddOpinion(ushort from, ushort to, string type)
        {
            var t = Hoi4DiplomacyRules.Opinion(type);
            if (t == null || from == 0 || to == 0 || from == to) return;
            if (!opinions.TryGetValue((from, to), out var list)) opinions[(from, to)] = list = new List<OpinionEntry>();
            list.RemoveAll(e => e.Type == type);
            int day = Day;
            list.Add(new OpinionEntry { Type = type, Value = t.Value, Decay = t.Decay, Start = day, Expires = t.Days > 0 ? day + t.Days : 0 });
        }

        /// <summary>remove_opinion_modifier.</summary>
        public static void RemoveOpinion(ushort from, ushort to, string type)
        {
            if (opinions.TryGetValue((from, to), out var list)) list.RemoveAll(e => e.Type == type);
        }

        /// <summary>has_opinion_modifier: from has the modifier of to (to 0: of anyone).</summary>
        public static bool HasOpinionModifier(ushort from, ushort to, string type)
        {
            int day = Day;
            foreach (var kv in opinions)
            {
                if (kv.Key.from != from || (to != 0 && kv.Key.to != to)) continue;
                foreach (var e in kv.Value) if (e.Type == type && Current(e, day) != FP.Zero) return true;
            }
            return false;
        }

        /// <summary>has_opinion: from's opinion of to, the sum of its modifiers, within MIN_OPINION_VALUE and
        /// MAX_OPINION_VALUE. HOI4's built-in opinion (same ideology, faction) isn't modelled.</summary>
        public static FP Opinion(ushort from, ushort to)
        {
            if (!opinions.TryGetValue((from, to), out var list)) return FP.Zero;
            int day = Day;
            FP sum = FP.Zero;
            foreach (var e in list) sum += Current(e, day);
            return FP.Clamp(sum, Hoi4DiplomacyRules.Define("MIN_OPINION_VALUE", -100), Hoi4DiplomacyRules.Define("MAX_OPINION_VALUE", 100));
        }

        /// <summary>A modifier's value on a day: a timed one is gone after its days; a decaying one moves towards 0
        /// by its decay a month.</summary>
        static FP Current(OpinionEntry e, int day)
        {
            if (e.Expires > 0 && day >= e.Expires) return FP.Zero;
            if (e.Decay <= FP.Zero) return e.Value;
            FP gone = e.Decay * (day - e.Start) / DaysPerMonth;
            if (gone >= FP.Abs(e.Value)) return FP.Zero;
            return e.Value > FP.Zero ? e.Value - gone : e.Value + gone;
        }

        /// <summary>Monthly: modifiers that are gone are dropped.</summary>
        static void OpinionDay(int day)
        {
            if (day % DaysPerMonth != 0) return;
            foreach (var kv in opinions) kv.Value.RemoveAll(e => Current(e, day) == FP.Zero);
        }
    }
}
