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
        const string AdvisorScriptsFile = "common/advisors.lua";
        // what choosing a law (ideas.lua) or hiring an advisor (advisors.lua, by idea token) needs
        static readonly Dictionary<string, Hoi4Choice> lawChoices = new Dictionary<string, Hoi4Choice>();
        static readonly Dictionary<string, Hoi4Choice> advisorChoices = new Dictionary<string, Hoi4Choice>();
        // the ideas' on_add and on_remove effects (common/ideas.lua), by idea
        static readonly Dictionary<string, ScriptFunctionRef> ideaOnAdd = new Dictionary<string, ScriptFunctionRef>();
        static readonly Dictionary<string, ScriptFunctionRef> ideaOnRemove = new Dictionary<string, ScriptFunctionRef>();

        /// <summary>What choosing the law needs (Hoi4Laws); Hoi4Choice.Open when it has nothing.</summary>
        public static Hoi4Choice LawChoice(string law) =>
            law != null && lawChoices.TryGetValue(law, out var c) ? c : Hoi4Choice.Open;

        /// <summary>What hiring the advisor (their idea token) needs (Hoi4Advisors); Hoi4Choice.Open when nothing.</summary>
        /// <summary>Every law's and advisor's choice (checks: Hoi4Bridge `triggers`).</summary>
        public static IEnumerable<KeyValuePair<string, Hoi4Choice>> Choices()
        {
            foreach (var kv in lawChoices) yield return kv;
            foreach (var kv in advisorChoices) yield return kv;
        }

        public static Hoi4Choice AdvisorChoice(string token) =>
            token != null && advisorChoices.TryGetValue(token, out var c) ? c : Hoi4Choice.Open;

        /// <summary>A country's law changes (ChangeLawCommand): the old law's on_remove runs, then the new one's on_add.</summary>
        public static void SwapIdea(ushort country, string old, string idea)
        {
            if (old != null) TakeIdea(country, old);
            GiveIdea(country, idea, 0);
        }

        /// <summary>common/ideas.lua: idea_scripts(name, { on_add = function(c) ..., on_remove = ..., a law's
        /// choice (Hoi4Choice) }); common/advisors.lua: advisor(token, { an advisor's choice }).</summary>
        static void LoadIdeaScripts()
        {
            ideaOnAdd.Clear();
            ideaOnRemove.Clear();
            lawChoices.Clear();
            advisorChoices.Clear();
            Engine.SetFunction("advisor", (ref ScriptCall call) =>
            {
                string token = call.String(0);
                var t = call.Table(1);
                if (token != null && t.IsValid) advisorChoices[token] = Hoi4Choice.Read(t);
            });
            string advisors = DataFileResolver.Resolve(AdvisorScriptsFile);
            if (!File.Exists(advisors))
                ArchonLogger.LogWarning($"Hoi4Script: no {AdvisorScriptsFile} (run Tools/hoi4_convert.py); every advisor can be hired", Channel);
            else if (!Engine.RunFile(advisors)) ArchonLogger.LogError($"Hoi4Script: {AdvisorScriptsFile} failed: {Engine.LastError}", Channel);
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
                lawChoices[idea] = Hoi4Choice.Read(t);   // a law's (only laws are asked)
            });
            if (!Engine.RunFile(path)) ArchonLogger.LogError($"Hoi4Script: {IdeaScriptsFile} failed: {Engine.LastError}", Channel);
        }

        /// <summary>Give a country an idea from a script (add_idea, add_timed_idea, swap_ideas): its on_add runs
        /// when it is new; days > 0 makes it run out that many days from now (again: the new end counts). A law
        /// replaces the one the country holds in its slot, as in HOI4 (Germany's Prioritize Economic Growth adds
        /// civilian_economy over partial_economic_mobilisation; kept side by side, both laws' consumer goods counted).</summary>
        static void GiveIdea(ushort country, string idea, double days)
        {
            string slot = null;
            foreach (var l in Hoi4Modifiers.Laws) if (l.Id == idea) { slot = l.Slot; break; }
            if (slot != null && !Hoi4Modifiers.HasIdea(country, idea))
            {
                var held = new List<string>();
                foreach (var l in Hoi4Modifiers.Laws)
                    if (l.Slot == slot && l.Id != idea && Hoi4Modifiers.HasIdea(country, l.Id)) held.Add(l.Id);
                foreach (string old in held) TakeIdea(country, old);
            }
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
