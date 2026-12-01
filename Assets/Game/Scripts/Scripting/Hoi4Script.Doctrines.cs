using Hoi4.Doctrines;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: HOI4's doctrine effects and triggers (common/doctrines/_documentation.md) on Hoi4Doctrines:
    /// set_grand_doctrine, set_sub_doctrine (free, their effects run), add_mastery, add_daily_mastery,
    /// add_mastery_bonus, add_doctrine_cost_reduction; has_doctrine, has_completed_subdoctrine, has_completed_track,
    /// has_subdoctrine_in_track, has_mastery, has_mastery_level.
    /// </summary>
    public static partial class Hoi4Script
    {
        static void DoctrineBindings(ScriptType country)
        {
            country.SetMethod("set_grand_doctrine", (ref ScriptCall call) =>
            {
                string g = call.String(1) ?? call.Table(1).String("grand_doctrine");
                if (DescribedOnCountry(ref call, "set_grand_doctrine", g ?? "")) return;
                Hoi4Doctrines.SetGrand(call.Self<CountryScope>().Id, g, runEffects: true, quiet: false);
            });
            country.SetMethod("set_sub_doctrine", (ref ScriptCall call) =>
            {
                string s = call.String(1) ?? call.Table(1).String("sub_doctrine");
                if (DescribedOnCountry(ref call, "set_sub_doctrine", s ?? "")) return;
                Hoi4Doctrines.SetSub(call.Self<CountryScope>().Id, s, null, runEffects: true, quiet: false);
            });
            country.SetMethod("add_mastery", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                double amount = t.Number("amount");
                if (DescribedOnCountry(ref call, "add_mastery", amount, Filter(t))) return;
                Hoi4Doctrines.AddMastery(call.Self<CountryScope>().Id, FP.FromDouble(amount), t.String("folder"), t.String("grand_doctrine"),
                    t.String("sub_doctrine"), t.String("track"), t.Has("index") ? (int)t.Number("index") : -1);
            });
            country.SetMethod("add_daily_mastery", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                double amount = t.Number("amount");
                int days = (int)t.Number("days");
                if (DescribedOnCountry(ref call, "add_daily_mastery", amount, days, Filter(t))) return;
                Hoi4Doctrines.AddDailyMastery(call.Self<CountryScope>().Id, FP.FromDouble(amount), days, t.String("name"),
                    t.String("folder"), t.String("grand_doctrine"), t.String("sub_doctrine"), t.String("track"));
            });
            country.SetMethod("add_mastery_bonus", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                double bonus = t.Number("bonus");
                int days = (int)t.Number("days");
                if (DescribedOnCountry(ref call, "add_mastery_bonus", bonus, days, Filter(t))) return;
                Hoi4Doctrines.AddMasteryBonus(call.Self<CountryScope>().Id, FP.FromDouble(bonus), days, t.String("name"),
                    t.String("folder"), t.String("grand_doctrine"), t.String("sub_doctrine"), t.String("track"));
            });
            country.SetMethod("add_doctrine_cost_reduction", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                double reduction = t.Number("cost_reduction");
                int uses = (int)t.Number("uses", 1);
                string category = t.String("category") ?? "";
                if (DescribedOnCountry(ref call, "add_doctrine_cost_reduction", reduction, uses, category)) return;
                Hoi4Doctrines.AddCostReduction(call.Self<CountryScope>().Id, t.String("name"), category, FP.FromDouble(reduction), uses);
            });

            country.SetMethod("has_doctrine", (ref ScriptCall call) =>
                call.Return(Hoi4Doctrines.Has(call.Self<CountryScope>().Id, call.String(1))));
            country.SetMethod("has_completed_subdoctrine", (ref ScriptCall call) =>
                call.Return(Hoi4Doctrines.HasCompletedSub(call.Self<CountryScope>().Id, call.String(1))));
            country.SetMethod("has_completed_track", (ref ScriptCall call) =>
                call.Return(Hoi4Doctrines.HasCompletedTrack(call.Self<CountryScope>().Id, call.String(1))));
            country.SetMethod("has_subdoctrine_in_track", (ref ScriptCall call) =>
                call.Return(Hoi4Doctrines.HasSubInTrack(call.Self<CountryScope>().Id, call.String(1))));
            country.SetMethod("has_mastery", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                call.Return(Hoi4Doctrines.MasteryOf(call.Self<CountryScope>().Id, t.String("track")).ToDouble() >= t.Number("amount"));
            });
            country.SetMethod("has_mastery_level", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                call.Return(Hoi4Doctrines.MasteryLevel(call.Self<CountryScope>().Id, t.String("sub_doctrine")) >= (int)t.Number("amount"));
            });
        }

        /// <summary>A mastery effect's filter as one name for its text: the subdoctrine, track, grand doctrine or folder
        /// named ("" for every track).</summary>
        static string Filter(ScriptTable t) =>
            t.String("sub_doctrine") ?? t.String("track") ?? t.String("grand_doctrine") ?? t.String("folder") ?? "";
    }
}
