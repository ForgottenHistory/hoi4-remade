using System.Collections.Generic;
using System.IO;
using Core;
using Core.Modding;
using Hoi4.Diplomacy;
using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: HOI4's tag aliases (common/country_tag_aliases, converted by Tools/hoi4_tag_aliases.py to
    /// common/tag_aliases.lua). An alias is a tag naming whichever country fits when it is used: SPA is the country of
    /// original tag SPR with the Nationalist flag, SPD the Republican one; VIC France's Vichy; SB1 what a variable
    /// holds. Country(tag) resolves one when the tag is no country's, so scopes (SPA = { }), tag arguments
    /// (owner = SPA) and triggers all follow it. Candidates are the countries that exist and the dynamic countries
    /// (Hoi4CivilWars), which may own nothing yet: Spain's history makes its civil war sides that way.
    /// </summary>
    public static partial class Hoi4Script
    {
        const string AliasFile = "common/tag_aliases.lua";

        sealed class TagAlias
        {
            public string OriginalTag, Variable, EventTarget;
            public List<string> Targets;
            public ScriptFunctionRef Trigger, Score;
        }

        static readonly Dictionary<string, TagAlias> aliases = new Dictionary<string, TagAlias>();
        static bool resolvingAlias;   // an alias's trigger naming an alias: none (HOI4 doesn't chain them)

        static void LoadAliases()
        {
            aliases.Clear();
            string path = DataFileResolver.Resolve(AliasFile);
            if (!File.Exists(path)) return;
            Engine.SetFunction("tag_alias", (ref ScriptCall call) =>
            {
                string name = call.String(0);
                var t = call.Table(1);
                if (name == null || !t.IsValid) return;
                var a = new TagAlias
                {
                    OriginalTag = t.String("original_tag"),
                    Variable = t.String("variable"),
                    EventTarget = t.String("event_target") ?? t.String("global_event_target"),
                    Trigger = t.Function("trigger"),
                    Score = t.Function("score"),
                };
                var targets = t["targets"].Table;
                if (targets.IsValid) a.Targets = Strings(targets);
                aliases[name] = a;
            });
            if (!Engine.RunFile(path)) ArchonLogger.LogError($"Hoi4Script: {AliasFile} failed: {Engine.LastError}", Channel);
            ArchonLogger.Log($"Hoi4Script: {aliases.Count} tag aliases", Channel);
        }

        /// <summary>Whether a tag is an alias (SPA, SPD, VIC...), not a country's own.</summary>
        public static bool IsAlias(string tag) => tag != null && aliases.ContainsKey(tag);

        /// <summary>The country an alias names now: the "no country" object when none fits (or the tag is no alias).</summary>
        static CountryScope Alias(string tag)
        {
            if (resolvingAlias || !IsReady || !aliases.TryGetValue(tag, out var a)) return noCountry;
            resolvingAlias = true;
            try
            {
                if (a.Variable != null) return Country((ushort)Read(noCountry, a.Variable).ToInt());
                if (a.EventTarget != null)
                    return eventTargets.TryGetValue(a.EventTarget, out var o) && o is CountryScope target ? target : noCountry;
                IEnumerable<ushort> candidates;
                if (a.OriginalTag != null) candidates = Hoi4CivilWars.WithOriginal(Country(a.OriginalTag).Id);
                else if (a.Targets != null) candidates = TargetIds(a.Targets);
                else candidates = countries.Keys;
                CountryScope best = noCountry;
                double bestScore = 0;
                foreach (ushort id in candidates)
                {
                    if (id == 0 || !(Exists(id) || Hoi4CivilWars.IsDynamic(id))) continue;
                    var c = Country(id);
                    if (a.Trigger.IsValid && !Engine.CallBool(a.Trigger, c, onError: false)) continue;
                    if (!a.Score.IsValid) return c;            // the first that fits
                    double s = Engine.CallNumber(a.Score, c, 0);
                    if (s > bestScore) { bestScore = s; best = c; }
                }
                return best;
            }
            finally { resolvingAlias = false; }
        }

        static IEnumerable<ushort> TargetIds(List<string> tags)
        {
            foreach (string t in tags) yield return Country(t).Id;
        }
    }
}
