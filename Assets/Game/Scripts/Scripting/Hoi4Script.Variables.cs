using System.Collections.Generic;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    public static partial class Hoi4Script
    {
        // ---- variables ------------------------------------------------------------------------------------------
        //
        // HOI4's script variables (documentation/effects_documentation.md, triggers_documentation.md): numbers kept
        // on a country, a state or globally, by name. A name may carry its scope: GER.x (a country), 123.x (a state),
        // global.x, ROOT.x / THIS.x; var:x is the same as x. A variable that was never set reads 0. Temp variables
        // live for one script run (a trigger test, an effect) and are read before the scope's own when a value names
        // a variable. Values are numbers, variable names, or a small math table { value = x, add = 1, multiply = 2 }.
        // Kept in fixed point like the rest of the simulation (HOI4's are fixed point too). Not kept in Lua: the
        // methods below read and write this C# state. Saved with the flags (Hoi4Script.Save.cs).
        //
        // Not yet: arrays (x^num reads 0), script constants (@x), the game's own variables (num_of_factories...),
        // which read 0 and are reported once as unsupported.

        const long GlobalKey = 0;
        static readonly Dictionary<long, Dictionary<string, FP>> variables = new Dictionary<long, Dictionary<string, FP>>();
        static readonly Dictionary<string, FP> tempVariables = new Dictionary<string, FP>();

        static bool HasVariable(long key, string name) => variables.TryGetValue(key, out var vars) && vars.ContainsKey(name);

        /// <summary>has_variable in a trigger tree: a plain name (no scope, @ or array) of a country or a state;
        /// null (open) for the rest, and while a temp variable of the name is set (a trigger run sets them).</summary>
        internal static bool? TreeHasVariable(bool isState, int id, string name)
        {
            if (tempVariables.ContainsKey(name)) return null;
            if (name.StartsWith("var:", System.StringComparison.Ordinal)) name = name.Substring(4);
            if (name.IndexOf('.') >= 0 || name.IndexOf('@') >= 0 || name.IndexOf('^') >= 0) return null;
            return HasVariable(isState ? (2L << 32) | (uint)id : (1L << 32) | (uint)id, name);
        }

        static long KeyOf(ScriptObject scope) =>
            scope is CountryScope c ? (1L << 32) | c.Id : scope is StateScope s ? (2L << 32) | (uint)s.Id : GlobalKey;

        /// <summary>A country's variable (0 when never set): for game systems that read script variables
        /// (dynamic modifiers).</summary>
        public static FP CountryVariable(ushort country, string name) => Get((1L << 32) | country, name);

        /// <summary>The value a variable name reads for the country (JAP.x, var:x, x: the country's own): for game
        /// systems given a variable where a number goes (a decision's cost or days).</summary>
        public static double VariableOf(ushort country, string name) =>
            IsReady && name != null ? Read(Country(country), name).ToDouble() : 0;

        /// <summary>A table's number field, or the country's value of the variable it names (days = x_days_var).</summary>
        public static double NumberOf(ushort country, ScriptTable t, string field)
        {
            var v = t[field];
            if (v.Kind == ScriptValueKind.String && !double.TryParse(v.String, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                return VariableOf(country, v.String);
            return v.Number(0);
        }

        /// <summary>A variable a country's history sets at the start (start_variable): a number, or the value of a
        /// variable named (set above it).</summary>
        public static void StartVariable(string tag, string name, ScriptValue value)
        {
            var country = Country(tag);
            if (country.Id == 0 || name == null) return;
            Set((1L << 32) | country.Id, name, Value(country, value));
        }

        static FP Get(long key, string name) =>
            variables.TryGetValue(key, out var vars) && vars.TryGetValue(name, out var v) ? v : FP.Zero;

        static void Set(long key, string name, FP value)
        {
            if (!variables.TryGetValue(key, out var vars)) variables[key] = vars = new Dictionary<string, FP>();
            if (vars.TryGetValue(name, out var old) && old == value) return;
            vars[name] = value;
            variableVersion++;   // state dynamic modifiers may read it (StateModifier)
            if ((key >> 32) == 1) DynamicVariableChanged((ushort)(key & 0xFFFF));   // a country's: its dynamic modifiers
        }

        /// <summary>Temp variables are for one script run: cleared when a trigger test or an effect starts.</summary>
        static void FreshTempVariables()
        {
            if (tempVariables.Count > 0) tempVariables.Clear();
        }

        /// <summary>A variable name as (scope key, bare name): GER.x, 123.x, global.x, ROOT.x, THIS.x, var:x, x.</summary>
        static (long key, string name) Resolve(ScriptObject self, string name)
        {
            if (name.StartsWith("var:", System.StringComparison.Ordinal)) name = name.Substring(4);
            int dot = name.IndexOf('.');
            if (dot <= 0) return (KeyOf(self), name);
            string scope = name.Substring(0, dot), bare = name.Substring(dot + 1);
            switch (scope.ToUpperInvariant())
            {
                case "GLOBAL": return (GlobalKey, bare);
                case "THIS": return (KeyOf(self), bare);
                case "ROOT": return (EffectRoot != 0 ? (1L << 32) | EffectRoot : KeyOf(self), bare);
            }
            if (int.TryParse(scope, out int state)) return ((2L << 32) | (uint)state, bare);
            if (scope.Length == 3 && char.IsUpper(scope[0])) return ((1L << 32) | Country(scope).Id, bare);
            return (KeyOf(self), name);      // FROM.x, PREV.x, event targets: not known here
        }

        /// <summary>The value a variable name reads: a temp variable first, then the scope's own.</summary>
        static FP Read(ScriptObject self, string name)
        {
            if (string.IsNullOrEmpty(name)) return FP.Zero;
            if (name.IndexOf('@') > 0 && name.IndexOf('^') < 0 && GameVariable(self, name, out FP game)) return game;
            if (name[0] == '@' || name.IndexOf('^') >= 0 || name.IndexOf('@') > 0)
            {
                Engine.ReportUnsupported("variable", name[0] == '@' ? "@constant" : name.IndexOf('^') >= 0 ? "array" : "game variable " + name);
                return FP.Zero;
            }
            if (tempVariables.TryGetValue(name, out var t)) return t;
            var (key, bare) = Resolve(self, name);
            return Get(key, bare);
        }

        /// <summary>HOI4's built-in country variables with an argument ("party_popularity@fascism",
        /// "ROOT.party_popularity_100@ruling_party", "opinion@GER"): what the game knows, read live. False for one
        /// not supported (reported by the caller).</summary>
        static bool GameVariable(ScriptObject self, string name, out FP value)
        {
            value = FP.Zero;
            var (key, bare) = Resolve(self, name);
            if ((key >> 32) != 1) return false;                  // a country's only
            ushort country = (ushort)(key & 0xFFFF);
            int at = bare.IndexOf('@');
            if (at <= 0) return false;
            string what = bare.Substring(0, at), arg = bare.Substring(at + 1);
            switch (what)
            {
                case "party_popularity":
                case "party_popularity_100":
                {
                    if (!Hoi4.Modifiers.Hoi4Politics.IsReady) return false;
                    string ideology = arg == "ruling_party" ? Hoi4.Modifiers.Hoi4Politics.Ruling(country) : arg;
                    if (Hoi4.Modifiers.Hoi4Politics.Index(ideology) < 0) return false;
                    value = Hoi4.Modifiers.Hoi4Politics.Popularity(country, ideology);
                    if (what == "party_popularity_100") value *= 100;
                    return true;
                }
                case "opinion":
                {
                    ushort other = arg == "ROOT" ? EffectRoot : arg == "THIS" ? country
                                 : arg.Length == 3 && char.IsUpper(arg[0]) ? Country(arg).Id : (ushort)0;
                    if (other == 0) return false;
                    value = Hoi4.Diplomacy.Hoi4Diplomacy.Opinion(country, other);
                    return true;
                }
            }
            return false;
        }

        /// <summary>A value: a number, a variable name, or a math table ({ value = x, add = .., subtract, multiply,
        /// divide, min, max }, applied in that order).</summary>
        static FP Value(ScriptObject self, ScriptValue v)
        {
            if (v.TryNumber(out double n)) return FP.FromDouble(n);
            if (v.String != null) return Read(self, v.String);
            var t = v.Table;
            if (!t.IsValid) return FP.Zero;
            FP x = Value(self, t["value"]);
            if (t.Has("add")) x += Value(self, t["add"]);
            if (t.Has("subtract")) x -= Value(self, t["subtract"]);
            if (t.Has("multiply")) x *= Value(self, t["multiply"]);
            if (t.Has("divide")) { var d = Value(self, t["divide"]); if (d != FP.Zero) x /= d; }
            if (t.Has("min")) { var m = Value(self, t["min"]); if (x < m) x = m; }
            if (t.Has("max")) { var m = Value(self, t["max"]); if (x > m) x = m; }
            return x;
        }

        static readonly HashSet<string> OptionKeys = new HashSet<string> { "var", "value", "compare", "tooltip", "min", "max" };
        static readonly List<string> fieldNames = new List<string>();

        /// <summary>A variable block's parts: { name = value } or { var = name, value = value }, with its compare,
        /// tooltip, min and max. The value is the raw script value (a comparison { "op", value } in a trigger).</summary>
        static bool Parse(ScriptTable t, out string name, out ScriptValue value)
        {
            name = null;
            value = default;
            if (!t.IsValid) return false;
            if (t.Has("var")) { name = t.String("var"); value = t["value"]; return name != null; }
            fieldNames.Clear();
            t.FieldNames(fieldNames);
            foreach (string f in fieldNames)
                if (!OptionKeys.Contains(f)) { name = f; value = t[f]; return true; }
            return false;
        }

        enum Op { Set, Add, Subtract, Multiply, Divide, Modulo }

        static void Apply(ref ScriptCall call, Op op, bool temp)
        {
            var self = call.Self<ScriptObject>();
            var t = call.Table(1);
            if (!Parse(t, out string name, out var raw))
            {
                // the translator's form for a statement key it could not name: c:set_variable("key", { ... })
                if (call[1].String != null) Engine.ReportUnsupported("statement", call[1].String);
                return;
            }
            FP value = Value(self, raw);
            if (!temp && describing != null)
            {
                string tip = t.String("tooltip");
                if (tip != null) DescribeVariable(ref call, tip, value);
                return;                       // variables change no state while describing
            }
            FP old = temp ? (tempVariables.TryGetValue(name, out var tv) ? tv : FP.Zero) : Read(self, name);
            FP result;
            switch (op)
            {
                case Op.Add: result = old + value; break;
                case Op.Subtract: result = old - value; break;
                case Op.Multiply: result = old * value; break;
                case Op.Divide: result = value != FP.Zero ? old / value : old; break;
                case Op.Modulo: result = value != FP.Zero ? old % value : old; break;
                default: result = value; break;
            }
            if (temp) tempVariables[name] = result;
            else { var (key, bare) = Resolve(self, name); Set(key, bare, result); }
        }

        static void DescribeVariable(ref ScriptCall call, string tooltip, FP amount)
        {
            var self = call.Self<ScriptObject>();
            if (self is StateScope) DescribedOnState(ref call, "variable_tooltip", tooltip, amount.ToDouble());
            else if (self is CountryScope) DescribedOnCountry(ref call, "variable_tooltip", tooltip, amount.ToDouble());
        }

        static void Clamp(ref ScriptCall call, bool temp)
        {
            var self = call.Self<ScriptObject>();
            var t = call.Table(1);
            string name = t.String("var");
            if (name == null || (!temp && Silent)) return;
            FP x = temp ? (tempVariables.TryGetValue(name, out var tv) ? tv : FP.Zero) : Read(self, name);
            if (t.Has("max")) { var m = Value(self, t["max"]); if (x > m) x = m; }
            if (t.Has("min")) { var m = Value(self, t["min"]); if (x < m) x = m; }
            if (temp) tempVariables[name] = x;
            else { var (key, bare) = Resolve(self, name); Set(key, bare, x); }
        }

        static void Round(ref ScriptCall call, bool temp)
        {
            var self = call.Self<ScriptObject>();
            string name = call.String(1);
            if (name == null || (!temp && Silent)) return;
            FP x = temp ? (tempVariables.TryGetValue(name, out var tv) ? tv : FP.Zero) : Read(self, name);
            x = FP.FromDouble(System.Math.Round(x.ToDouble(), System.MidpointRounding.AwayFromZero));
            if (temp) tempVariables[name] = x;
            else { var (key, bare) = Resolve(self, name); Set(key, bare, x); }
        }

        /// <summary>check_variable: { name = value } (equals), { name = { "op", value } }, or { var, value, compare }.</summary>
        static bool Check(ref ScriptCall call)
        {
            var self = call.Self<ScriptObject>();
            var t = call.Table(1);
            if (!Parse(t, out string name, out var raw)) return false;
            string op = "=";
            var cmp = raw.Table;
            if (cmp.IsValid && cmp[1].String != null) { op = cmp[1].String; raw = cmp[2]; }
            else if (t.String("compare") is string named)
                op = named switch
                {
                    "less_than" => "<", "less_than_or_equals" => "<=", "greater_than" => ">",
                    "greater_than_or_equals" => ">=", "not_equals" => "!=", _ => "=",
                };
            return Compare(op, Read(self, name).ToDouble(), Value(self, raw).ToDouble());
        }

        /// <summary>The variable methods, on every scope type (country, state).</summary>
        static void VariableBindings(ScriptType t)
        {
            t.SetMethod("set_variable", (ref ScriptCall call) => { Apply(ref call, Op.Set, false); call.Return(true); });
            t.SetMethod("add_to_variable", (ref ScriptCall call) => { Apply(ref call, Op.Add, false); call.Return(true); });
            t.SetMethod("subtract_from_variable", (ref ScriptCall call) => { Apply(ref call, Op.Subtract, false); call.Return(true); });
            t.SetMethod("multiply_variable", (ref ScriptCall call) => { Apply(ref call, Op.Multiply, false); call.Return(true); });
            t.SetMethod("divide_variable", (ref ScriptCall call) => { Apply(ref call, Op.Divide, false); call.Return(true); });
            t.SetMethod("modulo_variable", (ref ScriptCall call) => { Apply(ref call, Op.Modulo, false); call.Return(true); });
            t.SetMethod("clamp_variable", (ref ScriptCall call) => { Clamp(ref call, false); call.Return(true); });
            t.SetMethod("round_variable", (ref ScriptCall call) => { Round(ref call, false); call.Return(true); });
            t.SetMethod("clear_variable", (ref ScriptCall call) =>
            {
                if (Silent || call.String(1) == null) return;
                var (key, bare) = Resolve(call.Self<ScriptObject>(), call.String(1));
                if (variables.TryGetValue(key, out var vars)) vars.Remove(bare);
            });
            t.SetMethod("set_temp_variable", (ref ScriptCall call) => { Apply(ref call, Op.Set, true); call.Return(true); });
            t.SetMethod("add_to_temp_variable", (ref ScriptCall call) => { Apply(ref call, Op.Add, true); call.Return(true); });
            t.SetMethod("subtract_from_temp_variable", (ref ScriptCall call) => { Apply(ref call, Op.Subtract, true); call.Return(true); });
            t.SetMethod("multiply_temp_variable", (ref ScriptCall call) => { Apply(ref call, Op.Multiply, true); call.Return(true); });
            t.SetMethod("divide_temp_variable", (ref ScriptCall call) => { Apply(ref call, Op.Divide, true); call.Return(true); });
            t.SetMethod("modulo_temp_variable", (ref ScriptCall call) => { Apply(ref call, Op.Modulo, true); call.Return(true); });
            t.SetMethod("clamp_temp_variable", (ref ScriptCall call) => { Clamp(ref call, true); call.Return(true); });
            t.SetMethod("round_temp_variable", (ref ScriptCall call) => { Round(ref call, true); call.Return(true); });
            // every statement above returns true: set_temp_variable and the like also run inside triggers' all(...)
            t.SetMethod("check_variable", (ref ScriptCall call) => call.Return(Check(ref call)));
            // a variable's value as a number (AI weights: add = var:SOV_paranoia); a number or math table works too
            t.SetMethod("variable", (ref ScriptCall call) => call.Return(Value(call.Self<ScriptObject>(), call[1]).ToDouble()));
            t.SetMethod("has_variable", (ref ScriptCall call) =>
            {
                string name = call.String(1);
                if (name == null) { call.Return(false); return; }
                if (tempVariables.ContainsKey(name)) { call.Return(true); return; }
                var (key, bare) = Resolve(call.Self<ScriptObject>(), name);
                call.Return(HasVariable(key, bare));
            });
        }
    }
}
