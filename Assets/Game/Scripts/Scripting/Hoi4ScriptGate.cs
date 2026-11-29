using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: cheap facts a Lua trigger requires, checked in C# before running it (Lua is slower than C#: a
    /// trigger whose gate fails is false without calling into Lua). The converter writes them next to the trigger
    /// from its top-level conditions (HOI4's implicit AND; Tools/hoi4_decisions.py gate): `visible_gate = { tags =
    /// { "ARG" }, owned = { 512 }, controlled = { 512 }, focus = { ... }, flags = { ... }, no_flags = { ... } }`.
    /// Each is a necessary condition of the trigger, checked with the same lookups its Lua methods use
    /// (is_original_tag, owns_state, controls_state, has_completed_focus, has_country_flag), so a passing gate
    /// changes nothing: the trigger still decides. Decisions use it for visible and available.
    /// </summary>
    public sealed class Hoi4ScriptGate
    {
        ushort[] tags;   // the country must be each (HOI4 lists one)
        string[] tagNames;
        int[] owned, controlled;
        string[] focus, flags, noFlags;

        /// <summary>The gate in a script table field, or null when it has none.</summary>
        public static Hoi4ScriptGate Read(ScriptTable t)
        {
            if (!t.IsValid) return null;
            var g = new Hoi4ScriptGate
            {
                tagNames = Strings(t.Table("tags")), owned = Ints(t.Table("owned")), controlled = Ints(t.Table("controlled")),
                focus = Strings(t.Table("focus")), flags = Strings(t.Table("flags")), noFlags = Strings(t.Table("no_flags")),
            };
            return g.tagNames == null && g.owned == null && g.controlled == null && g.focus == null && g.flags == null && g.noFlags == null ? null : g;
        }

        /// <summary>False when the country fails one of the facts (the trigger is then false); true: run the trigger.</summary>
        public bool Passes(ushort country)
        {
            if (country == 0) return false;
            if (tagNames != null)
            {
                if (tags == null) // tags exist once the script world is up: resolved on first use
                {
                    tags = new ushort[tagNames.Length];
                    for (int i = 0; i < tagNames.Length; i++) tags[i] = Hoi4Script.Country(tagNames[i]).Id;
                }
                foreach (ushort t in tags) if (t != country) return false; // every tag condition must hold
            }
            if (owned != null) foreach (int s in owned) if (Hoi4Script.StateOwner(s) != country) return false;
            if (controlled != null) foreach (int s in controlled) if (Hoi4Script.StateController(s) != country) return false;
            if (flags != null) foreach (string f in flags) if (!Hoi4Script.HasFlag(country, f)) return false;
            if (noFlags != null) foreach (string f in noFlags) if (Hoi4Script.HasFlag(country, f)) return false;
            if (focus != null)
            {
                var focuses = Hoi4.Focus.Hoi4Focus.Instance;
                if (focuses != null) foreach (string f in focus) if (!focuses.HasCompleted(country, f)) return false;
            }
            return true;
        }

        static string[] Strings(ScriptTable t)
        {
            if (!t.IsValid || t.Length == 0) return null;
            var a = new string[t.Length];
            for (int i = 0; i < a.Length; i++) a[i] = t[i + 1].String ?? "";
            return a;
        }

        static int[] Ints(ScriptTable t)
        {
            if (!t.IsValid || t.Length == 0) return null;
            var a = new int[t.Length];
            for (int i = 0; i < a.Length; i++) a[i] = (int)t[i + 1].Number(0);
            return a;
        }
    }
}
