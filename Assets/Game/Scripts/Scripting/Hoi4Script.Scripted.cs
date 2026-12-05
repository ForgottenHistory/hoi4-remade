using System.IO;
using Core;
using Core.Modding;
using Scripting;

namespace Hoi4.Scripts
{
    public static partial class Hoi4Script
    {
        const string ScriptedFile = "common/scripted.lua";

        /// <summary>
        /// HOI4's scripted effects and triggers (common/scripted.lua, Tools/hoi4_scripted.py): named blocks content
        /// calls like built-ins (c:ger_modify_industrial_modifier()). Each becomes a method of the country and state
        /// types, unless the game has a built-in of that name (C# answers it, and a content system registering one
        /// later replaces the scripted one the same way). The method runs the Lua function with the scope it is
        /// called on; FROM is not passed on (the no-country object). A trigger called with false (`= no`) answers
        /// the opposite; an effect runs in describe mode like any other, so its own effects describe themselves.
        /// A trigger's tree (its third argument) is inlined where a trigger tree calls it (Hoi4Trigger), with ROOT the
        /// scope it is called on and no FROM, as the method runs the function.
        /// </summary>
        static void LoadScripted()
        {
            string path = DataFileResolver.Resolve(ScriptedFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Script: no {ScriptedFile} (run Tools/hoi4_convert.py); scripted effects and triggers are missing", Channel);
                return;
            }
            int effects = 0, triggers = 0;
            scriptedTriggers.Clear();
            Engine.SetFunction("scripted_effect", (ref ScriptCall call) => { if (RegisterScripted(call.String(0), call.Function(1), false)) effects++; });
            // a trigger's third argument: its tree as data, inlined where a trigger tree calls it (Hoi4Trigger)
            Engine.SetFunction("scripted_trigger", (ref ScriptCall call) =>
            {
                bool onCountry = !countryType.HasMethod(call.String(0) ?? ""), onState = !stateType.HasMethod(call.String(0) ?? "");
                if (!RegisterScripted(call.String(0), call.Function(1), true)) return;
                triggers++;
                AddScriptedTree(call.String(0), call.Table(2), onCountry, onState);
            });
            if (!Engine.RunFile(path)) ArchonLogger.LogError($"Hoi4Script: {ScriptedFile} failed: {Engine.LastError}", Channel);
            ArchonLogger.Log($"Hoi4Script: {effects} scripted effects, {triggers} scripted triggers", Channel);
        }

        static bool RegisterScripted(string name, ScriptFunctionRef function, bool trigger)
        {
            if (name == null || !function.IsValid) return false;
            bool any = false;
            foreach (var type in new[] { countryType, stateType })
            {
                if (type.HasMethod(name)) continue;
                any = true;
                if (trigger)
                    type.SetMethod(name, (ref ScriptCall call) =>
                    {
                        bool holds = call.Engine.Call(function, call[0], Country(0), out var r) && r.Truthy;
                        call.Return(call.Bool(1) ? holds : !holds);      // = no: the opposite
                    });
                else
                    type.SetMethod(name, (ref ScriptCall call) =>
                    {
                        call.Engine.Call(function, call[0], Country(0), out _);
                        call.Return(true);
                    });
            }
            return any;
        }
    }
}
