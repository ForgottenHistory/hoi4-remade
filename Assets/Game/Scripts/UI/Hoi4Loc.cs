using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Core;
using Core.Localization;
using Core.Modding;
using Hoi4.Modifiers;
using Hoi4.Map;
using Hoi4.Scripts;
using Scripting;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: fills the bracketed code HOI4's localisation leaves in a text, for the country it is shown to (ROOT)
    /// and the text's FROM (an event's sender, a decision's target), when the text is shown. The converter settles
    /// what it can (resolve_loc: names, ideology-only scripted texts) and leaves the rest to this:
    /// - scopes: ROOT/Root, THIS, FROM, a tag (GER), a state id, Capital (a country's capital state), Owner and
    ///   Controller (of a state), GetLeader (the country's leader, for GetName, GetHerHis...);
    /// - country commands: GetName, GetNameDef(Cap), GetAdjective, GetOldAdjective, GetNonIdeologyName,
    ///   GetNameWithFlag, GetTag, GetLeader, GetFactionName, GetRulingParty(Long), Get<Ideology>Party,
    ///   GetRulingIdeology, the leader's pronouns (GetHerHis...), GetFlag (no text);
    ///   state commands: GetName, GetCapitalVictoryPointName;
    /// - scripted texts (defined_text, common/scripted_loc.lua: Tools/hoi4_scripted_loc.py): the first text whose
    ///   trigger holds for the scope ([GER.GetTheUSSRName] asks with Germany), its own brackets filled in turn;
    /// - variables, [?scope.name@arg|format]: party_popularity@ideology, days_mission_timeout@mission (the format is
    ///   HOI4's: a colour letter, % for percent, a digit for the decimals; Hoi4Text.Format).
    /// What it can't fill (event targets, script variables the game lacks) shows nothing rather than code, and is
    /// noted once in the recording (a loc / missing note), like a script method the game lacks.
    /// </summary>
    public static class Hoi4Loc
    {
        const string ScriptFile = "common/scripted_loc.lua";
        const int MaxDepth = 4;
        static readonly Regex Bracket = new Regex(@"\[([^\[\]]+)\]", RegexOptions.Compiled);

        struct Text { public ScriptFunctionRef Trigger; public string Body; }
        static Dictionary<string, List<Text>> defined;
        static readonly HashSet<string> reported = new HashSet<string>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { defined = null; reported.Clear(); }

        /// <summary>The text for ROOT and FROM: the converter's {ROOT_...} and {FROM_...} name tokens, then the
        /// bracketed code. Keeps HOI4's colour markup (pass it to Hoi4Text.Rich).</summary>
        public static string Fill(string text, ushort root, ushort from = 0) => Fill(text, root, from, 0);

        static string Fill(string text, ushort root, ushort from, int depth)
        {
            if (string.IsNullOrEmpty(text)) return text;
            text = Hoi4Politics.FillCountry(text, root);
            if (text.IndexOf("{FROM_", StringComparison.Ordinal) >= 0)
                text = Hoi4Politics.FillCountry(text.Replace("{FROM_", "{ROOT_"), from);
            if (text.IndexOf('[') < 0 || depth > MaxDepth) return text;
            return Bracket.Replace(text, m => Code(m.Groups[1].Value, root, from, depth) ?? Missing(m.Value, root));
        }

        static string Missing(string code, ushort root)
        {
            if (reported.Add(code)) Core.Recording.SessionRecorder.Note("loc", "missing", root, 0, 0, 0, code);
            return "";
        }

        // ---- scopes -------------------------------------------------------------------------------------------

        enum Kind { None, Country, State, Leader }

        struct Scope
        {
            public Kind Kind;
            public ushort Country;   // Country and Leader: the country
            public int State;        // State: the state
            public ushort Province;  // State reached through Capital: the capital province (its victory point)
            public static Scope Of(ushort c) => c != 0 ? new Scope { Kind = Kind.Country, Country = c } : default;
        }

        static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        /// <summary>CODE without its brackets, or null when it can't be filled.</summary>
        static string Code(string code, ushort root, ushort from, int depth)
        {
            bool variable = code.StartsWith("?", StringComparison.Ordinal);
            if (variable) code = code.Substring(1);
            string format = null;
            int bar = code.IndexOf('|');
            if (bar >= 0) { format = code.Substring(bar + 1); code = code.Substring(0, bar); }
            var parts = code.Trim('.').Split('.');
            if (parts.Length == 0) return null;

            var scope = Scope.Of(root);
            bool fromUsed = false;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                scope = Step(scope, parts[i], root, from, i == 0, ref fromUsed);
                if (scope.Kind == Kind.None) return null;
            }
            string last = parts[parts.Length - 1];
            if (variable && !last.StartsWith("Get", StringComparison.OrdinalIgnoreCase))
                return Variable(scope, last, format);
            return Command(scope, last, root, from, depth);
        }

        static Scope Step(Scope scope, string part, ushort root, ushort from, bool first, ref bool fromUsed)
        {
            if (Is(part, "ROOT")) return Scope.Of(root);
            if (Is(part, "THIS")) return scope;
            if (Is(part, "FROM"))
            {
                if (fromUsed) return default;      // FROM.FROM: the sender's sender, not known here
                fromUsed = true;
                return Scope.Of(from);
            }
            if (Is(part, "Capital") && scope.Kind == Kind.Country)
            {
                ushort capital = Hoi4Regions.Capital(Hoi4Script.Country(scope.Country).Tag);
                return capital != 0 ? new Scope { Kind = Kind.State, State = Hoi4Regions.State(capital), Province = capital } : default;
            }
            if ((Is(part, "Owner") || Is(part, "Controller")) && scope.Kind == Kind.State)
                return Scope.Of(Is(part, "Owner") ? Hoi4Script.StateOwner(scope.State) : Hoi4Script.StateController(scope.State));
            if (Is(part, "GetLeader") && scope.Kind == Kind.Country)
                return new Scope { Kind = Kind.Leader, Country = scope.Country };
            if (part.Length == 3 && char.IsUpper(part[0]))
            {
                ushort c = Hoi4Script.Country(part).Id;
                return Scope.Of(c);
            }
            if (int.TryParse(part, out int state)) return new Scope { Kind = Kind.State, State = state };
            return default;                        // PREV, event targets, script variables
        }

        // ---- commands -----------------------------------------------------------------------------------------

        static string Command(Scope scope, string command, ushort root, ushort from, int depth)
        {
            switch (scope.Kind)
            {
                case Kind.Country: return CountryCommand(scope.Country, command, root, from, depth);
                case Kind.State:
                    if (Is(command, "GetName")) return StateName(scope.State);
                    if (Is(command, "GetCapitalVictoryPointName"))
                        return scope.Province != 0 ? ProvinceName(scope.Province) ?? StateName(scope.State) : StateName(scope.State);
                    return null;
                case Kind.Leader:
                    // the leader's own words: the 1936 leaders the game has are men (no gender in the data yet)
                    if (Is(command, "GetName")) return Hoi4Politics.Leader(scope.Country);
                    if (Is(command, "GetHerHis")) return "his";
                    if (Is(command, "GetHerHisCap")) return "His";
                    if (Is(command, "GetSheHe")) return "he";
                    if (Is(command, "GetSheHeCap")) return "He";
                    if (Is(command, "GetHerHim")) return "him";
                    if (Is(command, "GetHerselfHimself")) return "himself";
                    return null;
            }
            return null;
        }

        static string CountryCommand(ushort c, string command, ushort root, ushort from, int depth)
        {
            switch (command.ToLowerInvariant())
            {
                case "getname": case "getnamewithflag": return Hoi4Politics.FillCountry("{ROOT_NAME}", c);
                case "getnonideologyname": return Hoi4Politics.FillCountry("{ROOT_PLAIN}", c);
                case "getnamedef": return Hoi4Politics.FillCountry("{ROOT_DEF}", c);
                case "getnamedefcap": return Cap(Hoi4Politics.FillCountry("{ROOT_DEF}", c));
                case "getadjective": case "getoldadjective": return Hoi4Politics.FillCountry("{ROOT_ADJ}", c);
                case "gettag": return Hoi4Script.Country(c).Tag;
                case "getflag": return "";        // a flag picture in HOI4: no text
                case "getleader": return Hoi4Politics.Leader(c);
                case "getfactionname": return Hoi4Politics.Faction(c) ?? "";
                case "getrulingparty": return Hoi4Politics.PartyName(c, Hoi4Politics.Ruling(c));
                case "getrulingideology": return Hoi4Politics.IdeologyName(Hoi4Politics.Ruling(c));
                case "getrulingpartylong": return Hoi4Politics.PartyName(c, Hoi4Politics.Ruling(c));
                case "getdemocraticparty": return Hoi4Politics.PartyName(c, "democratic");
                case "getcommunistparty": return Hoi4Politics.PartyName(c, "communism");
                case "getfascistparty": return Hoi4Politics.PartyName(c, "fascism");
                case "getneutralparty": case "getneutralityparty": return Hoi4Politics.PartyName(c, "neutrality");
                // asked of a country, the pronouns are its leader's
                case "getherhis": case "getherhiscap": case "getshehe": case "getshehecap": case "getherhim":
                case "getherselfhimself":
                    return Command(new Scope { Kind = Kind.Leader, Country = c }, command, root, from, depth);
            }
            return Defined(command, c, root, from, depth);
        }

        static string Cap(string s) => string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);

        static string StateName(int state)
        {
            string key = $"STATE_{state}";
            string name = LocalizationManager.IsInitialized ? LocalizationManager.Get(key) : null;
            return string.IsNullOrEmpty(name) || name == key ? null : name;
        }

        static string ProvinceName(ushort province)
        {
            string key = $"PROV{province}";
            string name = LocalizationManager.IsInitialized ? LocalizationManager.Get(key) : null;
            return string.IsNullOrEmpty(name) || name == key || name.StartsWith("Province ", StringComparison.Ordinal) ? null : name;
        }

        // ---- variables ----------------------------------------------------------------------------------------

        static string Variable(Scope scope, string name, string format)
        {
            if (scope.Kind != Kind.Country) return null;
            string arg = null;
            int at = name.IndexOf('@');
            if (at >= 0) { arg = name.Substring(at + 1); name = name.Substring(0, at); }
            double? value = null;
            switch (name.ToLowerInvariant())
            {
                case "party_popularity":
                    if (Hoi4Politics.Index(arg) >= 0) value = Hoi4Politics.Popularity(scope.Country, arg).ToFloat();
                    break;
                case "days_mission_timeout":
                    value = MissionDaysLeft(scope.Country, arg);
                    break;
            }
            if (value == null) return null;
            return Hoi4Text.Format("$V|" + (format ?? "") + "$", ("V", value.Value));
        }

        /// <summary>Days until the country's mission times out: the running one's, else the mission's length.</summary>
        static double? MissionDaysLeft(ushort country, string mission)
        {
            var decisions = Hoi4.Decisions.Hoi4Decisions.Instance;
            if (decisions == null || !decisions.IsReady) return null;
            int d = decisions.Find(mission);
            var def = decisions.Decision(d);
            if (def == null) return null;
            var running = decisions.RunningOf(country, d, 0);
            var gs = Engine.ArchonEngine.Instance?.GameState;
            if (running == null || gs == null) return def.MissionDays;
            ulong now = gs.Time.CurrentTick;
            return running.End > now ? Math.Ceiling((running.End - now) / 24.0) : 0;
        }

        // ---- scripted texts -----------------------------------------------------------------------------------

        static string Defined(string name, ushort scope, ushort root, ushort from, int depth)
        {
            if (!Load() || !defined.TryGetValue(name, out var texts)) return null;
            foreach (var t in texts)
                if (!t.Trigger.IsValid || Hoi4Script.Test(t.Trigger, scope, from))
                    return Fill(t.Body, root, from, depth + 1);
            return "";
        }

        /// <summary>Run the scripted texts' file now (during loading), not when a screen first shows a text.</summary>
        public static void Preload() => Load();

        static bool Load()
        {
            if (defined != null) return true;
            if (!Hoi4Script.IsReady || !DataFileResolver.IsInitialized) return false;
            defined = new Dictionary<string, List<Text>>(StringComparer.OrdinalIgnoreCase);
            string path = DataFileResolver.Resolve(ScriptFile);
            if (!File.Exists(path))
            {
                ArchonLogger.LogWarning($"Hoi4Loc: no {ScriptFile} (run Tools/hoi4_convert.py); scripted texts show nothing", "game_ui");
                return true;
            }
            var engine = Hoi4Script.Engine;
            engine.SetFunction("defined_text", (ref ScriptCall call) =>
            {
                string name = call.String(0);
                var list = call.Table(1);
                var texts = new List<Text>(list.Length);
                for (int i = 1; i <= list.Length; i++)
                {
                    var t = list[i].Table;
                    texts.Add(new Text { Trigger = t.Function("trigger"), Body = t.String("text", "") });
                }
                if (name != null) defined[name] = texts;
            });
            if (!engine.RunFile(path)) ArchonLogger.LogWarning($"Hoi4Loc: {ScriptFile} failed to run", "game_ui");
            return true;
        }
    }
}
