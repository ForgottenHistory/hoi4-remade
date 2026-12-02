using System.Collections.Generic;
using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// What an effect would do, as Hoi4Script.Describe records it: one entry per effect call, in order, with the scope
    /// it was called on and its arguments (raw: ids, numbers). Turning entries into text is the UI's job
    /// (Hoi4EffectText), with HOI4's templates.
    /// </summary>
    public sealed class EffectDescription
    {
        public enum ScopeKind { Root, Country, State }

        public readonly struct Entry
        {
            public readonly ScopeKind Scope;
            public readonly int Id;            // the country or state (Root: the country described for)
            public readonly string Effect;     // HOI4's effect name (add_building), or "tooltip" (a text key)
            public readonly object[] Args;
            public Entry(ScopeKind scope, int id, string effect, object[] args) { Scope = scope; Id = id; Effect = effect; Args = args; }
        }

        public readonly ushort Root;
        public readonly List<Entry> Entries = new List<Entry>();
        public EffectDescription(ushort root) => Root = root;
    }

    public static partial class Hoi4Script
    {
        /// <summary>Set while Describe runs: effects record themselves here instead of changing anything.</summary>
        static EffectDescription describing;

        /// <summary>Whether effect calls are being described rather than run.</summary>
        public static bool IsDescribing => describing != null;

        /// <summary>
        /// HOI4's effect tooltip: run an effect function for a country in describe mode, where every effect records
        /// what it would do (EffectDescription) and changes nothing; hidden_effect blocks are skipped and
        /// effect_tooltip blocks (shown, never done) run. Triggers, loops and random picks run as usual (the picks
        /// from their own seed, so a description doesn't disturb the simulation's). Safe from the UI. Effects the
        /// game lacks are simply not listed. Null when the script world isn't ready.
        /// </summary>
        public static EffectDescription Describe(ScriptFunctionRef effect, ushort country, int seed) => Describe(effect, country, 0, seed);

        /// <summary>Describe for a script of two scopes (an event option: function(c, from)).</summary>
        public static EffectDescription Describe(ScriptFunctionRef effect, ushort country, ushort from, int seed)
        {
            if (!IsReady) return null;
            var d = new EffectDescription(country);
            if (!effect.IsValid) return d;
            uint keepSeed = randomSeed, keepCalls = randomCalls;
            randomSeed = (uint)(country * 7919 + seed * 31 + 1);
            randomCalls = 0;
            describing = d;
            FreshTempVariables();
            try { Engine.Call(effect, Country(country), Country(from), out _); }
            finally
            {
                describing = null;
                randomSeed = keepSeed;
                randomCalls = keepCalls;
            }
            return d;
        }

        /// <summary>In describe mode, record an effect called on a country and say so (the effect then returns
        /// without doing anything); false when effects run for real.</summary>
        static bool DescribedOnCountry(ref ScriptCall call, string effect, params object[] args)
        {
            if (describing == null) return false;
            ushort id = call.Self<CountryScope>().Id;
            var kind = id == describing.Root ? EffectDescription.ScopeKind.Root : EffectDescription.ScopeKind.Country;
            describing.Entries.Add(new EffectDescription.Entry(kind, id, effect, args));
            return true;
        }

        /// <summary>The same for an effect called on a state.</summary>
        static bool DescribedOnState(ref ScriptCall call, string effect, params object[] args)
        {
            if (describing == null) return false;
            describing.Entries.Add(new EffectDescription.Entry(EffectDescription.ScopeKind.State, call.Self<StateScope>().Id, effect, args));
            return true;
        }

        /// <summary>For effects that are not listed (flags): true in describe mode, so they return untouched.</summary>
        internal static bool Silent => describing != null;

        /// <summary>Content systems' effects (complete_national_focus) record themselves the same way.</summary>
        public static bool DescribeCountryEffect(ref ScriptCall call, string effect, params object[] args) =>
            DescribedOnCountry(ref call, effect, args);

        /// <summary>The describe-mode globals: describing() for the prelude, describe_text(key) for tooltip(key)
        /// (custom_effect_tooltip): the text is listed where it stands.</summary>
        static void DescribeBindings()
        {
            Engine.SetFunction("describing", (ref ScriptCall call) => call.Return(describing != null));
            Engine.SetFunction("describe_text", (ref ScriptCall call) =>
            {
                if (describing == null || call.String(0) == null) return;
                describing.Entries.Add(new EffectDescription.Entry(EffectDescription.ScopeKind.Root, describing.Root, "tooltip", new object[] { call.String(0) }));
            });
        }
    }
}
