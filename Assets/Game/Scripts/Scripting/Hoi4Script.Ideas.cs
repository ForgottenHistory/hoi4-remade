using System.Collections.Generic;
using System.IO;
using Core;
using Core.Modding;
using Hoi4.Modifiers;
using Scripting;

namespace Hoi4.Scripts
{
    public static partial class Hoi4Script
    {
        const string IdeaScriptsFile = "common/ideas.lua";
        // the ideas' on_add and on_remove effects (common/ideas.lua), by idea
        static readonly Dictionary<string, ScriptFunctionRef> ideaOnAdd = new Dictionary<string, ScriptFunctionRef>();
        static readonly Dictionary<string, ScriptFunctionRef> ideaOnRemove = new Dictionary<string, ScriptFunctionRef>();

        /// <summary>common/ideas.lua: idea_scripts(name, { on_add = function(c) ..., on_remove = ... }).</summary>
        static void LoadIdeaScripts()
        {
            ideaOnAdd.Clear();
            ideaOnRemove.Clear();
            string path = DataFileResolver.Resolve(IdeaScriptsFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Script: no {IdeaScriptsFile} (run Tools/hoi4_convert.py); ideas' on_add and on_remove do nothing", Channel);
                return;
            }
            Engine.SetFunction("idea_scripts", (ref ScriptCall call) =>
            {
                string idea = call.String(0);
                var t = call.Table(1);
                if (idea == null || !t.IsValid) return;
                var add = t.Function("on_add");
                var remove = t.Function("on_remove");
                if (add.IsValid) ideaOnAdd[idea] = add;
                if (remove.IsValid) ideaOnRemove[idea] = remove;
            });
            if (!Engine.RunFile(path)) ArchonLogger.LogError($"Hoi4Script: {IdeaScriptsFile} failed: {Engine.LastError}", Channel);
        }

        /// <summary>Give a country an idea from a script (add_idea, add_timed_idea, swap_ideas): its on_add runs
        /// when it is new; days > 0 makes it run out that many days from now (again: the new end counts).</summary>
        static void GiveIdea(ushort country, string idea, double days)
        {
            if (Hoi4Modifiers.AddIdea(country, idea) && ideaOnAdd.TryGetValue(idea, out var f)) RunIdeaScript(f, country, idea);
            if (days > 0 && gameState != null)
                Hoi4Modifiers.SetExpiry(country, idea, gameState.Time.CurrentTick + (ulong)System.Math.Round(days * 24));
        }

        /// <summary>Take an idea from a country (remove_ideas, swap_ideas, a timed one running out): its on_remove
        /// runs when it had it.</summary>
        static void TakeIdea(ushort country, string idea)
        {
            if (Hoi4Modifiers.RemoveIdea(country, idea) && ideaOnRemove.TryGetValue(idea, out var f)) RunIdeaScript(f, country, idea);
        }

        // inside a running effect (a focus reward taking an idea), on in its run; otherwise a run of its own
        static void RunIdeaScript(ScriptFunctionRef f, ushort country, string idea)
        {
            if (EffectRoot != 0) Engine.Call(f, Country(country), Country(0), out _);
            else
            {
                int seed = 0;
                foreach (char ch in idea) seed = seed * 31 + ch;   // string.GetHashCode differs between runs
                RunEffect(f, country, seed);
            }
        }

        /// <summary>The day's timed ideas that ran out are taken (on_remove runs: MEFO Bills Payments ending crashes
        /// consumer goods). From the daily simulation.</summary>
        public static void SimulateIdeasDay()
        {
            if (!IsReady) return;
            foreach (var (country, idea) in Hoi4Modifiers.Expired(gameState.Time.CurrentTick)) TakeIdea(country, idea);
        }
    }
}
