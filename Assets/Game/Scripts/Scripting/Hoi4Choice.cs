using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: what choosing something needs, for a law (common/ideas.lua) or an advisor (common/advisors.lua): the
    /// converter's law_fields. allowed (whether the country has the choice at all; HOI4 asks it once), visible,
    /// available, each with its C# gate (Hoi4ScriptGate, checked first; a trigger the gate covers has no function)
    /// and its tree (Hoi4Trigger: C# answers before the function),
    /// available_tt (its lines for the tooltip, Hoi4TriggerText) and ai (ai_will_do: a number or a function).
    /// A missing trigger holds.
    /// </summary>
    public sealed class Hoi4Choice
    {
        public Hoi4Trigger Allowed, Visible, Available;
        public ScriptFunctionRef Ai;
        public Hoi4ScriptGate AllowedGate, VisibleGate, AvailableGate;
        public ScriptTable AvailableTree;
        public double AiBase = 1;

        /// <summary>The choice with nothing to check: always allowed, visible and available, AI weight 1.</summary>
        public static readonly Hoi4Choice Open = new Hoi4Choice();

        public static Hoi4Choice Read(ScriptTable t)
        {
            var c = new Hoi4Choice
            {
                Allowed = Hoi4Trigger.Read(t, "allowed"), Visible = Hoi4Trigger.Read(t, "visible"), Available = Hoi4Trigger.Read(t, "available"),
                AllowedGate = Hoi4ScriptGate.Read(t.Table("allowed_gate")),
                VisibleGate = Hoi4ScriptGate.Read(t.Table("visible_gate")),
                AvailableGate = Hoi4ScriptGate.Read(t.Table("available_gate")),
                AvailableTree = t.Table("available_tt"),
            };
            var ai = t["ai"];
            if (ai.Kind == ScriptValueKind.Function) c.Ai = ai.Function;
            else c.AiBase = ai.Number(1);
            return c;
        }

        public bool IsAllowed(ushort country) => Check(AllowedGate, Allowed, country);
        public bool IsVisible(ushort country) => Check(VisibleGate, Visible, country);
        public bool IsAvailable(ushort country) => Check(AvailableGate, Available, country);

        /// <summary>The AI's weight for it (ai_will_do); 0 or less: never.</summary>
        public double AiWeight(ushort country) => Ai.IsValid ? Hoi4Script.Number(Ai, country, 1) : AiBase;

        // the C# gate first, the Lua last
        static bool Check(Hoi4ScriptGate gate, Hoi4Trigger f, ushort country) =>
            (gate == null || gate.Passes(country)) && Hoi4Script.Test(f, country);
    }
}
