using Hoi4.Map;
using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: renaming states and provinces (Hoi4Names): s:set_state_name("8_lux_name"), s:reset_state_name(),
    /// c:set_province_name { id = 9503, name = "Strassburg" } (on a state too), c:reset_province_name(3529).
    /// </summary>
    public static partial class Hoi4Script
    {
        static void NameBindings(ScriptType country, ScriptType state)
        {
            state.SetMethod("set_state_name", (ref ScriptCall call) =>
            {
                string name = call.String(1) ?? call.Table(1).String("name");
                if (DescribedOnState(ref call, "set_state_name", name ?? "")) return;
                if (name != null) Hoi4Names.SetState(call.Self<StateScope>().Id, name);
            });
            state.SetMethod("reset_state_name", (ref ScriptCall call) =>
            {
                if (DescribedOnState(ref call, "reset_state_name")) return;
                Hoi4Names.SetState(call.Self<StateScope>().Id, null);
            });
            country.SetMethod("set_province_name", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                if (DescribedOnCountry(ref call, "set_province_name", (int)t.Number("id"), t.String("name") ?? "")) return;
                SetProvinceName(t);
            });
            state.SetMethod("set_province_name", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                if (DescribedOnState(ref call, "set_province_name", (int)t.Number("id"), t.String("name") ?? "")) return;
                SetProvinceName(t);
            });
            country.SetMethod("reset_province_name", (ref ScriptCall call) =>
            {
                int id = ProvinceArg(ref call);
                if (DescribedOnCountry(ref call, "reset_province_name", id)) return;
                if (id > 0 && id <= ushort.MaxValue) Hoi4Names.SetProvince((ushort)id, null);
            });
            state.SetMethod("reset_province_name", (ref ScriptCall call) =>
            {
                int id = ProvinceArg(ref call);
                if (DescribedOnState(ref call, "reset_province_name", id)) return;
                if (id > 0 && id <= ushort.MaxValue) Hoi4Names.SetProvince((ushort)id, null);
            });
        }

        static void SetProvinceName(ScriptTable t)
        {
            int id = (int)t.Number("id");
            string name = t.String("name");
            if (id > 0 && id <= ushort.MaxValue && name != null) Hoi4Names.SetProvince((ushort)id, name);
        }

        // reset_province_name(3529) or { id = 3529 }
        static int ProvinceArg(ref ScriptCall call) =>
            call[1].Kind == ScriptValueKind.Table ? (int)call.Table(1).Number("id") : (int)call.Number(1);
    }
}
