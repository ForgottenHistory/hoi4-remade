using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Engine;
using Hoi4.Decisions;
using Hoi4.Focus;
using Hoi4.Map;
using Hoi4.Modifiers;
using Hoi4.Scripts;
using Hoi4.UI;
using Hoi4.War;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Bridge
{
    /// <summary>
    /// GAME: the HOI4 commands of the engine's debug bridge (Engine.DebugBridge), for testing the game while it plays:
    /// `python Assets/Archon-Engine/Tools~/bridge/bridge.py "lua c:has_war()" "tooltip decision GER_cancel_mefos"`.
    /// Commands act for the player's country unless one starts with a tag as `@GER`. Texts come back as plain text
    /// (colour codes and rich text tags taken out). Effects run between ticks like a player's input; they don't go
    /// through commands (a debug tool, not for multiplayer). The commands are listed by `help`.
    /// </summary>
    public static class Hoi4Bridge
    {
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Register()
        {
            if (!Hoi4Scenes.Active) return;
            DebugBridge.AdvanceSpeed = 50;     // HOI4's top speed (Hoi4TopBar)
            DebugBridge.Start();

            DebugBridge.Register("lua", "[@TAG] code: an expression's value (c is the country), or statements run as an effect", Lua);
            DebugBridge.Register("describe", "[@TAG] statements: an effect's tooltip text, without doing it", Describe);
            DebugBridge.Register("tooltip", "decision ID [TARGET] | focus ID: the tooltip or detail text the player sees", Tooltip);
            DebugBridge.Register("focus", "[@TAG] ID: complete a focus (its reward runs)", r =>
                RunStatements(r, $"c:complete_national_focus(\"{Rest(r)}\")"));
            DebugBridge.Register("decision", "[@TAG] ID [TARGET]: take a decision through its command", TakeDecision);
            DebugBridge.Register("event", "[@TAG] ID: fire a country event", r =>
            {
                ushort c = Who(r, out string[] w);
                if (w.Length == 0) { r.Fail("event [@TAG] ID"); return; }
                Hoi4.Events.Hoi4Events.Instance?.Fire(w[0], c, 0, default);
                r.Reply($"{w[0]} fired for {Tag(c)}");
            });
            DebugBridge.Register("pp", "[@TAG] N: add political power", r =>
            {
                ushort c = Who(r, out string[] w);
                if (w.Length == 0 || !double.TryParse(w[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double n)) { r.Fail("pp [@TAG] N"); return; }
                Hoi4PoliticalPower.Add(c, FP.FromDouble(n));
                r.Reply($"{Tag(c)} political power {Hoi4PoliticalPower.Of(c).ToDouble():0.##}");
            });
            DebugBridge.Register("xp", "[@TAG] N [army|navy|air]: add experience (army when not said)", r =>
            {
                ushort c = Who(r, out string[] w);
                if (w.Length == 0 || !double.TryParse(w[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double n)) { r.Fail("xp [@TAG] N [army|navy|air]"); return; }
                var kind = w.Length > 1 && w[1] == "navy" ? Hoi4.Units.Hoi4Experience.Kind.Navy
                         : w.Length > 1 && w[1] == "air" ? Hoi4.Units.Hoi4Experience.Kind.Air : Hoi4.Units.Hoi4Experience.Kind.Army;
                Hoi4.Units.Hoi4Experience.Add(c, kind, FP.FromDouble(n));
                r.Reply($"{Tag(c)} {kind} experience {Hoi4.Units.Hoi4Experience.Of(c, kind).ToDouble():0.##}");
            });
            DebugBridge.Register("save", "[NAME]: save the game (the default name: TAG_YYYY_MM_DD_HH)", r =>
            {
                if (!Hoi4.SaveLoad.Hoi4Saves.Ready) { r.Fail("saves not set up yet"); return; }
                string name = r.Args.Length > 0 ? r.Args.Trim() : Hoi4.SaveLoad.Hoi4Saves.DefaultName();
                if (!Hoi4.SaveLoad.Hoi4Saves.Save(name)) { r.Fail($"save {name} failed (log)"); return; }
                r.Reply(Hoi4.SaveLoad.Hoi4Saves.Manager.GetSavePath(Hoi4.SaveLoad.Hoi4Saves.CleanName(name)));
            });
            DebugBridge.Register("load", "NAME: load a save (paused after)", r =>
            {
                if (!Hoi4.SaveLoad.Hoi4Saves.Ready) { r.Fail("saves not set up yet"); return; }
                if (r.Args.Length == 0) { r.Fail("load NAME"); return; }
                if (!Hoi4.SaveLoad.Hoi4Saves.Load(r.Args.Trim())) { r.Fail($"load {r.Args.Trim()} failed (log)"); return; }
                var t = Engine.ArchonEngine.Instance.GameState.Time;
                r.Reply($"loaded {r.Args.Trim()}: {t.GetFormattedDate()} {t.CurrentHour}:00, tick {t.CurrentTick}");
            });
            DebugBridge.Register("savecheck", ": save, load it at once, save again; the sections that differ between the two files", r =>
            {
                string report = Hoi4.SaveLoad.Hoi4Saves.Check(out bool ok);
                if (ok) r.Reply(report); else r.Fail(report);
            });
            DebugBridge.Register("savecompare", "A B: two saves compared section by section (the sections that differ)", r =>
            {
                var w = r.Args.Split((char[])null, System.StringSplitOptions.RemoveEmptyEntries);
                if (w.Length != 2) { r.Fail("savecompare A B"); return; }
                if (!Hoi4.SaveLoad.Hoi4Saves.Ready) { r.Fail("saves not set up yet"); return; }
                string diff = Hoi4.SaveLoad.Hoi4Saves.Compare(w[0], w[1], out int differ, out int count, out _);
                if (differ == 0) r.Reply($"the same: {count} sections");
                else r.Fail($"{differ} of {count} sections differ\n{diff}");
            });
            DebugBridge.Register("saves", ": the saves, newest first (name, player, game date)", r =>
            {
                if (!Hoi4.SaveLoad.Hoi4Saves.Ready) { r.Fail("saves not set up yet"); return; }
                var sb = new System.Text.StringBuilder();
                foreach (var (name, meta) in Hoi4.SaveLoad.Hoi4Saves.List())
                {
                    var m = meta;
                    string date = m.HasValue && m.Value.gameTimeHours > 0
                        ? Core.Systems.GameTime.FromTotalHours(m.Value.gameTimeHours).ToString() : "?";
                    sb.Append(name).Append("  ").Append(m?.playerTag).Append("  ").Append(date).AppendLine();
                }
                r.Reply(sb.Length > 0 ? sb.ToString() : "no saves");
            });
            DebugBridge.Register("wars", "[@TAG]: the AI's war strategies on, war goals held and being justified, wars", r =>
            {
                ushort c = Who(r, out _);
                var sb = new System.Text.StringBuilder();
                sb.Append("strategies: ").Append(string.Join(", ", Hoi4.Diplomacy.Hoi4DiplomacyAI.ActiveStrategies(c))).Append('\n');
                sb.Append("war goals:");
                foreach (var g in Hoi4.Diplomacy.Hoi4Diplomacy.Goals) if (g.Holder == c) sb.Append($" {Tag(g.Target)} ({g.Type})");
                sb.Append("\njustifying:");
                foreach (var j in Hoi4.Diplomacy.Hoi4Diplomacy.Justifications)
                    if (j.Holder == c) sb.Append($" {Tag(j.Target)} ({j.Type}, {j.Done}/{j.Days} days)");
                sb.Append("\nat war with:");
                foreach (var w in Hoi4.Diplomacy.Hoi4Diplomacy.WarsOf(c)) sb.Append($" [{string.Join(" ", w.Attackers.ConvertAll(Tag))} vs {string.Join(" ", w.Defenders.ConvertAll(Tag))}]");
                r.Reply(sb.ToString());
            });
            DebugBridge.Register("navy", "[@TAG] [ships]: fleets (home base), task forces (unit, province and sea region, mission, ships by type, HP, organisation, speed, range, distance to a friendly base, where it sails, ships repairing); with ships, each ship's design and stats", Navy);
            DebugBridge.Register("navymove", "[@TAG] TASKFORCE PROVINCE|stop: sail a task force (MoveTaskForceCommand: a way by sea, in range)", NavyMove);
            DebugBridge.Register("navymission", "[@TAG] TF[,TF...] MISSION|- [engage=0..4] [repair=0..3] [max|regular]: set task forces' mission (hold, patrol, strike_force, convoy_raiding, convoy_escort, training, reserve_fleet) and rules (NavalMissionCommand)", NavyMission);
            DebugBridge.Register("navyregions", "[@TAG] FLEET REGION[,REGION...]|none: the strategic sea regions a fleet's missions cover (SetFleetRegionsCommand)", NavyRegions);
            DebugBridge.Register("navybattles", ": every naval battle, its sides, their task forces and ships", NavyBattles);
            DebugBridge.Register("navalai", "[@TAG] [TAG,TAG...]: the naval AI's sea region scores (patrol, strike, raid, escort) and fight area against the country's enemies, or the ones named", NavalAI);
            DebugBridge.Register("naval", "[@TAG] [add DESIGN DOCKYARDS [AMOUNT] | set LINE DOCKYARDS | remove LINE]: naval production (dockyards, lines, the AI's design per role), or change it (AddNavalLineCommand, SetNavalLineCommand); DESIGN with _ for spaces, or convoy", Naval);
            DebugBridge.Register("shipdesign", "[@TAG] [DESIGN | hulls | make NAME HULL [slot=module,...]]: the country's ship designs, one design's modules and stats, the hulls and modules it has researched, or a new design (CreateShipDesignCommand)", ShipDesign);
            DebugBridge.Register("dominance","[REGION | @TAG]: naval dominance: a region's countries (current, target) and who controls it; with @TAG the regions where TAG has dominance", Dominance);
            DebugBridge.Register("invasion", "[@TAG] [plan PORT TARGET DIV,DIV... | launch ID | cancel ID | ready ID]: naval invasion plans (divisions, preparation, state), or make, launch or cancel one (PlanInvasionCommand, LaunchInvasionCommand); ready: prepared at once (test aid)", Invasion);
            DebugBridge.Register("convoys", "[@TAG]: convoys (pool, efficiency, lost), divisions at sea, sea supply routes (regions, supply carried, need, assigned)", Convoys);
            DebugBridge.Register("navydamage", "[@TAG] TASKFORCE SHARE: test aid, each ship's HP and organisation to SHARE (0..1) of its most", NavyDamage);
            DebugBridge.Register("country", "[TAG]: ruling party, political power, ideas, focus, flags, variables, dynamic modifiers", Country);
            DebugBridge.Register("state", "ID: owner, controller, cores, claims, continent, category, shared slots, dynamic modifiers", State);
            DebugBridge.Register("supply", "PROVINCE: its controller's hub supply (each source, its flow, hub province and owner), state supply, the divisions there and their ratio", Supply);
            DebugBridge.Register("modifier", "[@TAG] KEY: a modifier's total for the country (Hoi4Modifiers: every idea, technology, dynamic modifier...)", r =>
            {
                ushort c = Who(r, out string[] w);
                if (w.Length == 0) { r.Fail("modifier [@TAG] KEY"); return; }
                r.Reply($"{Tag(c)} {w[0]} = {Hoi4Modifiers.Sum(c, w[0]).ToDouble().ToString("0.####", CultureInfo.InvariantCulture)}");
            });
            DebugBridge.Register("character", "KEY | @TAG: a character (country, status, roles, traits, flags), or a country's leader and hired advisors", Character);
            DebugBridge.Register("doctrines", "[@TAG]: grand doctrines, tracks (subdoctrine, mastery, rewards, bank), what each costs now", r =>
            {
                ushort c = Who(r, out _);
                var sb = new System.Text.StringBuilder($"{Tag(c)} doctrines\n");
                foreach (string folder in Hoi4.Doctrines.Hoi4Doctrines.Folders)
                {
                    string g = Hoi4.Doctrines.Hoi4Doctrines.GrandOf(c, folder);
                    sb.Append(folder).Append(": ").Append(g ?? "-").Append('\n');
                    var tracks = Hoi4.Doctrines.Hoi4Doctrines.TracksOf(c, folder);
                    for (int i = 0; i < tracks.Count; i++)
                    {
                        var t = tracks[i];
                        var sub = Hoi4.Doctrines.Hoi4Doctrines.Sub(t.Sub);
                        sb.Append($"  {i} {t.Track}: {t.Sub ?? "-"}");
                        if (sub != null) sb.Append($" mastery {t.Mastery.ToDouble():0.##}, rewards {t.Rewards}/{sub.Rewards.Length}{(t.Complete ? " complete" : "")}");
                        if (t.Banked > FP.Zero) sb.Append($", banked {t.Banked.ToDouble():0.##}");
                        sb.Append('\n');
                    }
                }
                r.Reply(sb.ToString().TrimEnd());
            });
            DebugBridge.Register("doctrine", "[@TAG] ID [TRACK]: buy a grand doctrine or subdoctrine (the command: experience, cost reductions)", r =>
            {
                ushort c = Who(r, out string[] w);
                if (w.Length == 0) { r.Fail("doctrine [@TAG] ID [TRACK]"); return; }
                int track = w.Length > 1 && int.TryParse(w[1], out int k) ? k : -1;
                int cost = Hoi4.Doctrines.Hoi4Doctrines.Cost(c, w[0], out var kind);
                if (!Hoi4.Doctrines.Hoi4Doctrines.CanBuy(c, w[0], track, out string why)) { r.Reply($"can't: {why} (costs {cost} {kind})"); return; }
                bool ok = Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(
                    new Hoi4.Doctrines.BuyDoctrineCommand { CountryId = c, Doctrine = w[0], TrackIndex = track }, out _);
                r.Reply(ok ? $"{Tag(c)} bought {w[0]} for {cost} {kind} experience" : "refused");
            });
            DebugBridge.Register("law", "[@TAG] [LAW]: the law slots (current law, each law: cost, why not), or enact a law through the command", Law);
            DebugBridge.Register("advisor", "[@TAG] [hire|fire KEY SLOT]: the advisor slots (hired, candidates: cost, why not), or hire / fire through the command", Advisor);
            DebugBridge.Register("research","[@TAG] [SLOT TECH|-]: the slots (tech, progress / cost, daily rate, sharing bonus, finish day), or put a tech in a slot through the command", r =>
            {
                ushort c = Who(r, out string[] w);
                var research = Hoi4.Research.Hoi4Research.Instance;
                if (research == null || !research.IsReady) { r.Fail("research is not up"); return; }
                if (w.Length >= 2)
                {
                    int tech = w[1] == "-" ? -1 : research.Tech(w[1])?.Index ?? -2;
                    if (tech == -2 || !int.TryParse(w[0], out int slot)) { r.Fail("research [@TAG] SLOT TECH|-"); return; }
                    bool ok = Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(
                        new Hoi4.Research.SetResearchCommand { CountryId = c, Slot = slot - 1, Tech = tech }, out _);
                    if (!ok) { r.Reply("refused"); return; }
                }
                var sb = new System.Text.StringBuilder($"{Tag(c)} research, speed {research.Speed(c).ToDouble():+0.##;-0.##;0}\n");
                var slots = research.Slots(c);
                for (int i = 0; i < slots.Count; i++)
                {
                    var s = slots[i];
                    if (s.Empty) { sb.Append($"  {i + 1}: -\n"); continue; }
                    var t = research.Tech(s.Technology);
                    sb.Append($"  {i + 1}: {t.Id} {research.Progress(c, s.Technology).ToDouble():0.#} / {research.Cost(c, s.Technology).ToDouble():0.#}, "
                              + $"{research.DailyRate(c, s.Technology).ToDouble():0.###} a day, sharing +{research.SharedBonus(c, s.Technology).ToDouble():0.##}, "
                              + $"finishes day {s.FinishDay}\n");
                }
                r.Reply(sb.ToString().TrimEnd());
            });
            DebugBridge.Register("exercise","[@TAG] on|off: every division of the country starts (or stops) an exercise, through the command", r =>
            {
                ushort c = Who(r, out string[] w);
                bool on = w.Length == 0 || w[0] != "off";
                var gs = Engine.ArchonEngine.Instance.GameState;
                var ids = new List<ushort>();
                var divisions = Hoi4.Units.Hoi4Divisions.Instance;
                if (divisions != null)
                    foreach (ushort id in divisions.All.Keys)
                        if (gs.Units.HasUnit(id) && gs.Units.GetUnit(id).countryID == c) ids.Add(id);
                ids.Sort();
                bool ok = ids.Count > 0 && gs.TryExecuteCommand(new Hoi4.Units.SetTrainingCommand { CountryId = c, UnitIds = ids, On = on }, out _);
                r.Reply(ok ? $"{Tag(c)}: {ids.Count} divisions {(on ? "exercising" : "stopped")}" : "refused");
            });
            DebugBridge.Register("triggers", "[N]: every decision's and category's trigger trees against their functions, for every country (and target): answers, mismatches (N listed), the share C# answered", Triggers);
            DebugBridge.Register("missing", "[N]: script calls the game lacks, as reported so far", r =>
            {
                int n = r.Words.Length > 0 && int.TryParse(r.Words[0], out int k) ? k : 50;
                var list = new List<string>();
                foreach (var (type, member) in Hoi4Script.Engine.Missing) list.Add(type == null ? member : $"{type}:{member}");
                list.Sort(System.StringComparer.Ordinal);
                r.Reply($"{list.Count} missing" + (list.Count == 0 ? "" : ":\n" + string.Join("\n", list.GetRange(0, System.Math.Min(n, list.Count)))));
            });
            DebugBridge.Register("ai", "[@TAG] | defines | set global|@TAG KEY VALUE | clear global|@TAG [KEY]: the AI's values (Docs/ai-settings.md): " +
                "a country's that differ from the tuning file, with the overrides behind them; the file's that differ from the built-in ones; " +
                "set or clear one for every country or one (SetAIValueCommand; KEY Section.Field, VALUE as JSON)", AIValues);
            DebugBridge.Register("rule", "[all | NAME [OPTION]]: the game rules the scripts ask and their options in force (all: every rule); " +
                "a rule's options; or choose one (SetGameRuleCommand)", GameRule);
            DebugBridge.Register("plans", "[@TAG | all]: the AI strategy plans on for a country (its course: the focus " +
                "each offers next), or every country's", StrategyPlans);
        }

        // ---- AI strategy plans --------------------------------------------------------------------------------------

        static void StrategyPlans(DebugBridge.Request r)
        {
            var plans = Hoi4.AI.Hoi4StrategyPlans.All;
            var focus = Hoi4.Focus.Hoi4Focus.Instance;
            var sb = new System.Text.StringBuilder();
            if (r.Words.Length > 0 && r.Words[0] == "all")
            {
                foreach (ushort c in Hoi4Script.ExistingCountries())
                {
                    var on = Hoi4.AI.Hoi4StrategyPlans.On(c);
                    if (on.Count == 0) continue;
                    var names = new List<string>();
                    foreach (int i in on) names.Add(plans[i].Name);
                    sb.Append($"{Tag(c)}: {string.Join(", ", names)}\n");
                }
                r.Reply(sb.Length == 0 ? "no plans on (they are checked weekly, on each country's focus day)" : sb.ToString());
                return;
            }
            ushort country = Who(r, out _);
            if (country == 0) { r.Fail("no such country"); return; }
            foreach (int i in Hoi4.AI.Hoi4StrategyPlans.On(country))
            {
                var p = plans[i];
                string next = "-";
                int done = 0;
                if (focus != null)
                {
                    foreach (string id in p.Focuses)
                    {
                        int f = focus.FocusIndex(country, id);
                        if (f >= 0 && focus.IsDone(country, f)) { done++; continue; }
                        if (next == "-" && f >= 0 && focus.CanSelect(country, f)) next = id;
                    }
                }
                sb.Append($"{p.Name}: weight {Hoi4.AI.Hoi4StrategyPlans.WeightOf(p, country):0.##}, {done}/{p.Focuses.Length} listed focuses done, " +
                          $"next it offers {next}, {p.FocusFactors.Count} focus factors, {p.Strategies.Count} war strategies\n");
            }
            r.Reply(sb.Length == 0 ? $"{Tag(country)}: no plans on" : sb.ToString());
        }

        // ---- game rules ---------------------------------------------------------------------------------------------

        static void GameRule(DebugBridge.Request r)
        {
            var w = r.Words;
            if (w.Length == 0 || w[0] == "all")
            {
                bool all = w.Length > 0;
                var sb = new System.Text.StringBuilder();
                int shown = 0;
                foreach (var rule in Hoi4.Rules.Hoi4GameRules.All)
                {
                    if (!all && rule.Uses == 0) continue;
                    string now = Hoi4.Rules.Hoi4GameRules.OptionOf(rule.Key);
                    sb.Append($"{rule.Key} = {now}{(now == rule.Default ? "" : $" (default {rule.Default})")}  [{(rule.Uses == 0 ? "nothing behind it yet" : rule.Uses + " uses")}]\n");
                    shown++;
                }
                r.Reply($"{shown} rules{(all ? "" : " the scripts ask (rule all: every rule)")}:\n" + sb);
                return;
            }
            var found = Hoi4.Rules.Hoi4GameRules.Get(w[0]);
            if (found == null) { r.Fail($"no game rule {w[0]}"); return; }
            if (w.Length == 1)
            {
                string now = Hoi4.Rules.Hoi4GameRules.OptionOf(found.Key);
                var sb = new System.Text.StringBuilder($"{found.Key}: {found.Name} ({string.Join(", ", found.Groups)}), asked {found.Uses} times\n");
                if (!string.IsNullOrEmpty(found.Desc) && found.Desc != found.Key) sb.Append(found.Desc).Append('\n');
                foreach (var o in found.Options)
                    sb.Append($"{(o.Name == now ? ">" : " ")} {o.Name}{(o.Name == found.Default ? " (default)" : "")}: {o.Text}" +
                              $"{(o.Owned ? "" : $" [needs {o.Dlc}]")} - {o.Desc}\n");
                r.Reply(sb.ToString());
                return;
            }
            string why = Hoi4.Rules.Hoi4GameRules.WhyNot(found.Key, w[1]);
            if (why != null) { r.Fail(why); return; }
            var gs = Engine.ArchonEngine.Instance.GameState;
            if (!gs.TryExecuteCommand(new Hoi4.Rules.SetGameRuleCommand { Rule = found.Key, Option = w[1] }, out string message)) { r.Fail($"refused: {message}"); return; }
            r.Reply($"{found.Key} = {Hoi4.Rules.Hoi4GameRules.OptionOf(found.Key)}");
        }

        // ---- AI values ----------------------------------------------------------------------------------------------

        static void AIValues(DebugBridge.Request r)
        {
            var w = r.Words;
            if (w.Length > 0 && w[0] == "defines")
            {
                var diff = Hoi4.AI.Hoi4AIDefines.FileDifferences();
                r.Reply(diff.Count == 0 ? "all AI defines at their built-in values"
                                        : $"{diff.Count} AI defines differ (value (built-in)):\n" + string.Join("\n", diff));
                return;
            }
            if (w.Length > 0 && (w[0] == "set" || w[0] == "clear"))
            {
                bool set = w[0] == "set";
                if (w.Length < 2 || (w[1] != "global" && !w[1].StartsWith("@")) || (set && w.Length < 4))
                { r.Fail("usage: ai set global|@TAG KEY VALUE | ai clear global|@TAG [KEY]"); return; }
                ushort who = w[1] == "global" ? (ushort)0 : Hoi4Script.Country(w[1].Substring(1)).Id;
                if (w[1] != "global" && who == 0) { r.Fail($"no country {w[1]}"); return; }
                var cmd = new Hoi4.AI.SetAIValueCommand
                {
                    Country = who,
                    Path = w.Length > 2 ? w[2] : "",
                    Value = set ? string.Join(" ", w, 3, w.Length - 3) : "",
                };
                if (cmd.Path.Length > 0)
                {
                    string why = Hoi4.AI.Hoi4AISettings.WhyNot(cmd.Path, set ? Core.AI.AIProfiles<Hoi4.AI.Hoi4AIDefines>.ParseValue(cmd.Value) : null);
                    if (why != null) { r.Fail(why); return; }
                }
                var gs = Engine.ArchonEngine.Instance.GameState;
                if (!gs.TryExecuteCommand(cmd, out string message)) { r.Fail($"refused: {message}"); return; }
                r.Reply($"{(set ? "set" : "cleared")} {(who == 0 ? "global" : Tag(who))} {(cmd.Path.Length > 0 ? cmd.Path : "(all)")}{(set ? " = " + cmd.Value : "")}");
                return;
            }
            ushort c = Who(r, out _);
            var p = Hoi4.AI.Hoi4AIDefines.Profiles;
            var sb = new System.Text.StringBuilder();
            foreach (string layer in p.LayerNames) sb.Append($"layer {layer}: {p.Layer(layer).ToString(Newtonsoft.Json.Formatting.None)}\n");
            var own = p.CountryOverrides(c);
            sb.Append($"{Tag(c)} overrides: {(own == null ? "none" : own.ToString(Newtonsoft.Json.Formatting.None))}\n");
            var d = Hoi4.AI.Hoi4AIDefines.CountryDifferences(c);
            sb.Append(d.Count == 0 ? $"{Tag(c)}: every value as the tuning file"
                                   : $"{Tag(c)}: {d.Count} values differ from the tuning file (value (file)):\n" + string.Join("\n", d));
            r.Reply(sb.ToString());
        }

        // ---- triggers ---------------------------------------------------------------------------------------------

        // Hoi4Trigger: a tree's yes or no must be its function's. Asks every tree of every law, advisor, decision and category for
        // every existing country (targeted decisions: for every existing country as the target), and the function
        // beside each answer. Trees are pure, so nothing changes.
        static void Triggers(DebugBridge.Request r)
        {
            var decisions = Hoi4.Decisions.Hoi4Decisions.Instance;
            if (decisions == null || !Hoi4Script.IsReady) { r.Fail("decisions not loaded"); return; }
            int show = r.Words.Length > 0 && int.TryParse(r.Words[0], out int k) ? k : 20;
            var countries = new List<ushort>(Hoi4Script.ExistingCountries());
            long answered = 0, open = 0, mismatches = 0;
            var lines = new List<string>();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            double treeMs = 0, luaMs = 0;
            Hoi4Script.OpenReasons = new Dictionary<string, long>();
            void Check(string what, Hoi4Trigger t, ushort c, ushort from, bool oneScope)
            {
                if (!t.IsValid || !t.HasTree) return;
                var w = System.Diagnostics.Stopwatch.StartNew();
                bool? tree = Hoi4Script.TreeAnswer(t, c, from);
                treeMs += w.Elapsed.TotalMilliseconds;
                w.Restart();
                bool lua = oneScope ? Hoi4Script.Test(t.Function, c) : Hoi4Script.Test(t.Function, c, from);
                luaMs += w.Elapsed.TotalMilliseconds;
                if (tree == null) { open++; return; }
                answered++;
                if (tree.Value == lua) return;
                mismatches++;
                if (lines.Count < show) lines.Add($"{what} {Tag(c)}{(from != 0 ? " -> " + Tag(from) : "")}: tree {tree.Value}, function {lua}");
            }
            for (int i = 0; i < decisions.CategoryCount; i++)
            {
                var cat = decisions.Category(i);
                foreach (ushort c in countries)
                {
                    Check("category " + cat.Id + " allowed", cat.Allowed, c, 0, true);
                    Check("category " + cat.Id + " visible", cat.Visible, c, 0, true);
                }
            }
            foreach (var kv in Hoi4Script.Choices())     // laws and advisors
                foreach (ushort c in countries)
                {
                    Check(kv.Key + " allowed", kv.Value.Allowed, c, 0, true);
                    Check(kv.Key + " visible", kv.Value.Visible, c, 0, true);
                    Check(kv.Key + " available", kv.Value.Available, c, 0, true);
                }
            var focus = Hoi4.Focus.Hoi4Focus.Instance;     // each country's own tree
            if (focus != null && focus.IsReady)
                foreach (ushort c in countries)
                {
                    var tree = focus.Tree(c);
                    if (tree == null) continue;
                    foreach (int i in tree.Focuses)
                    {
                        var f = focus.Focus(i);
                        Check("focus " + f.Id + " available", f.Available, c, 0, true);
                        Check("focus " + f.Id + " allow_branch", f.AllowBranch, c, 0, true);
                        Check("focus " + f.Id + " bypass", f.Bypass, c, 0, true);
                    }
                }
            for (int i = 0; i < decisions.DecisionCount; i++)
            {
                var d = decisions.Decision(i);
                if (d.StateTarget) continue;
                foreach (ushort c in countries)
                {
                    Check(d.Id + " allowed", d.Allowed, c, 0, false);
                    Check(d.Id + " target_root_trigger", d.TargetRootTrigger, c, 0, false);
                    var targets = d.Targeted ? countries : new List<ushort> { 0 };
                    foreach (ushort from in targets)
                    {
                        if (from == c) continue;
                        Check(d.Id + " visible", d.Visible, c, from, false);
                        Check(d.Id + " available", d.Available, c, from, false);
                        Check(d.Id + " target_trigger", d.TargetTrigger, c, from, false);
                        Check(d.Id + " custom_cost_trigger", d.CustomCostTrigger, c, from, false);
                        Check(d.Id + " activation", d.Activation, c, from, false);
                    }
                }
            }
            var reasons = new List<KeyValuePair<string, long>>(Hoi4Script.OpenReasons);
            Hoi4Script.OpenReasons = null;
            reasons.Sort((a, b) => b.Value.CompareTo(a.Value));
            lines.Add("left open by (nodes reached):");
            for (int i = 0; i < System.Math.Min(show, reasons.Count); i++) lines.Add($"  {reasons[i].Key} {reasons[i].Value}");
            long all = answered + open;
            r.Reply($"{all} checks in {watch.Elapsed.TotalSeconds:0.0} s: the tree answered {answered} ({(all > 0 ? 100.0 * answered / all : 0):0.#}%), "
                    + $"open {open}; {mismatches} mismatches. Trees {treeMs:0} ms, functions {luaMs:0} ms"
                    + (lines.Count > 0 ? ":\n" + string.Join("\n", lines) : ""));
        }

        // ---- lua ------------------------------------------------------------------------------------------------

        static int calls;

        static void Lua(DebugBridge.Request r)
        {
            ushort c = Who(r, out _);
            string code = Rest(r);
            if (code.Length == 0) { r.Fail("lua [@TAG] code"); return; }
            // an expression first; else statements, run as an effect
            if (Compile($"return {code}", out var fn, out _, quiet: true))
            {
                if (!Hoi4Script.Engine.Call(fn, Hoi4Script.Country(c), default, out var value)) { r.Fail(Hoi4Script.Engine.LastError); return; }
                r.Reply(Show(value));
                return;
            }
            RunStatements(r, code);
        }

        static void RunStatements(DebugBridge.Request r, string code)
        {
            ushort c = Who(r, out _);
            if (!Compile(code, out var fn, out string error)) { r.Fail(error); return; }
            long missingBefore = Hoi4Script.Engine.MissingCalls;
            if (!Hoi4Script.RunEffect(fn, c, ++calls)) { r.Fail(Hoi4Script.Engine.LastError); return; }
            long missing = Hoi4Script.Engine.MissingCalls - missingBefore;
            r.Reply("done" + (missing > 0 ? $" ({missing} calls the game lacks: missing lists them)" : ""));
        }

        static void Describe(DebugBridge.Request r)
        {
            ushort c = Who(r, out _);
            if (!Compile(Rest(r), out var fn, out string error)) { r.Fail(error); return; }
            string text = Hoi4EffectText.Render(Hoi4Script.Describe(fn, c, ++calls));
            r.Reply(Plain(text.Length == 0 ? "(lists nothing)" : text));
        }

        // a chunk as a function of the country (c) and FROM
        static bool Compile(string body, out ScriptFunctionRef fn, out string error, bool quiet = false)
        {
            fn = default;
            error = null;
            if (!Hoi4Script.Engine.Run($"__bridge = function(c, from)\n{body}\nend", "bridge", quiet))
            {
                error = Hoi4Script.Engine.LastError;
                return false;
            }
            fn = Hoi4Script.Engine.GetGlobal("__bridge").Function;
            return fn.IsValid;
        }

        static string Show(ScriptValue v)
        {
            switch (v.Kind)
            {
                case ScriptValueKind.Nil: return "nil";
                case ScriptValueKind.Boolean: return v.Truthy ? "true" : "false";
                case ScriptValueKind.Number: return v.Number().ToString("0.######", CultureInfo.InvariantCulture);
                case ScriptValueKind.String: return v.String;
                case ScriptValueKind.Object:
                    if (v.Object<CountryScope>() is CountryScope cs) return $"country {cs.Tag}";
                    if (v.Object<StateScope>() is StateScope ss) return $"state {ss.Id} ({Hoi4StatePresenter.StateName(ss.Id)})";
                    if (v.Object<CharacterScope>() is CharacterScope ch) return $"character {ch.Name}";
                    return v.ToString();
                case ScriptValueKind.Table:
                {
                    var t = v.Table;
                    var parts = new List<string>();
                    for (int i = 1; i <= t.Length && i <= 50; i++) parts.Add(Show(t[i]));
                    var names = new List<string>();
                    t.FieldNames(names);
                    foreach (string n in names) parts.Add(n + " = " + Show(t[n]));
                    return "{ " + string.Join(", ", parts) + (t.Length > 50 ? ", ..." : "") + " }";
                }
            }
            return v.ToString();
        }

        // ---- tooltips and actions ----------------------------------------------------------------------------

        static void Tooltip(DebugBridge.Request r)
        {
            var w = r.Words;
            if (w.Length < 2) { r.Fail("tooltip decision ID [TARGET] | focus ID"); return; }
            ushort player = Player;
            string text = null;
            if (w[0] == "decision")
            {
                if (Hoi4DecisionPanel.Instance == null) { r.Fail("no decision panel in the scene"); return; }
                ushort target = w.Length > 2 ? Hoi4Script.Country(w[2]).Id : (ushort)0;
                text = Hoi4DecisionPanel.Instance.TooltipText(player, w[1], target);
            }
            else if (w[0] == "focus")
            {
                if (Hoi4FocusPanel.Instance == null) { r.Fail("no focus panel in the scene"); return; }
                text = Hoi4FocusPanel.Instance.DetailText(w[1]);
            }
            else { r.Fail("tooltip decision ID [TARGET] | focus ID"); return; }
            if (text == null) r.Fail($"no {w[0]} {w[1]}");
            else r.Reply(Plain(text));
        }

        static void TakeDecision(DebugBridge.Request r)
        {
            ushort c = Who(r, out string[] w);
            var decisions = Hoi4Decisions.Instance;
            if (w.Length == 0 || decisions == null) { r.Fail("decision [@TAG] ID [TARGET]"); return; }
            int index = decisions.Find(w[0]);
            if (index < 0) { r.Fail($"no decision {w[0]}"); return; }
            ushort target = w.Length > 1 ? Hoi4Script.Country(w[1]).Id : (ushort)0;
            var gs = Engine.ArchonEngine.Instance.GameState;
            bool ok = gs.TryExecuteCommand(new TakeDecisionCommand { CountryId = c, Decision = index, Target = target }, out string message);
            if (ok) r.Reply($"{w[0]} taken by {Tag(c)}");
            else r.Fail($"{w[0]} not taken: {message}");
        }

        static void Law(DebugBridge.Request r)
        {
            ushort c = Who(r, out string[] w);
            if (!Hoi4.Politics.Hoi4Laws.IsReady) { r.Fail("laws are not up"); return; }
            var gs = Engine.ArchonEngine.Instance.GameState;
            var sb = new StringBuilder();
            if (w.Length > 0)
            {
                int law = Hoi4.Politics.Hoi4Laws.Find(w[0]);
                if (law < 0) { r.Fail($"no law {w[0]}"); return; }
                string why = Hoi4.Politics.Hoi4Laws.WhyNot(c, law);
                if (why != null) { r.Reply($"can't: {why}"); return; }
                if (!gs.TryExecuteCommand(new Hoi4.Politics.ChangeLawCommand { CountryId = c, Law = law }, out string message)) { r.Fail($"refused: {message}"); return; }
                sb.Append($"{Tag(c)} enacted {w[0]}\n");
            }
            var manpower = Hoi4.Units.Hoi4Manpower.Instance;
            sb.Append($"{Tag(c)} political power {Hoi4PoliticalPower.Of(c).ToDouble():0.##}");
            if (manpower != null) sb.Append($", recruitable {manpower.Recruitable(c).ToInt()}, manpower {manpower.Available(c).ToInt()}");
            sb.Append('\n');
            foreach (string slot in Hoi4.Politics.Hoi4Laws.Slots)
            {
                int current = Hoi4.Politics.Hoi4Laws.Current(c, slot);
                sb.Append(slot).Append(":\n");
                foreach (int law in Hoi4.Politics.Hoi4Laws.LawsOf(slot))
                {
                    if (law != current && !Hoi4.Politics.Hoi4Laws.IsShown(c, law)) continue;
                    var l = Hoi4.Politics.Hoi4Laws.Law(law);
                    string state = law == current ? "* current" : Hoi4.Politics.Hoi4Laws.WhyNot(c, law) ?? "can enact";
                    double ai = Hoi4Script.LawChoice(l.Id).AiWeight(c);
                    sb.Append($"  {l.Id} ({Hoi4Modifiers.IdeaName(l.Id)}): {Hoi4.Politics.Hoi4Laws.Cost(c, law):0.#} {(l.Xp >= 0 ? "xp" : "pp")}, ai {ai:0.##}, {state}\n");
                }
            }
            r.Reply(sb.ToString().TrimEnd());
        }

        static void Advisor(DebugBridge.Request r)
        {
            ushort c = Who(r, out string[] w);
            if (!Hoi4.Politics.Hoi4Advisors.IsReady) { r.Fail("advisors are not up"); return; }
            var gs = Engine.ArchonEngine.Instance.GameState;
            var sb = new StringBuilder();
            if (w.Length > 0)
            {
                if (w.Length < 3 || (w[0] != "hire" && w[0] != "fire")) { r.Fail("advisor [@TAG] [hire|fire KEY SLOT]"); return; }
                int id = Hoi4.Characters.Hoi4Characters.Find(w[1]);
                if (id == 0) id = Hoi4.Characters.Hoi4Characters.ByToken(w[1]);
                if (id == 0) { r.Fail($"no character {w[1]}"); return; }
                bool hire = w[0] == "hire";
                string why = hire ? Hoi4.Politics.Hoi4Advisors.WhyNotHire(c, id, w[2]) : Hoi4.Politics.Hoi4Advisors.WhyNotFire(c, id, w[2]);
                if (why != null) { r.Reply($"can't: {why}"); return; }
                Core.Commands.BaseCommand cmd = hire
                    ? new Hoi4.Politics.HireAdvisorCommand { CountryId = c, Character = id, Slot = w[2] }
                    : (Core.Commands.BaseCommand)new Hoi4.Politics.FireAdvisorCommand { CountryId = c, Character = id, Slot = w[2] };
                if (!gs.TryExecuteCommand(cmd, out string message)) { r.Fail($"refused: {message}"); return; }
                sb.Append($"{Tag(c)} {(hire ? "hired" : "fired")} {w[1]}\n");
            }
            sb.Append($"{Tag(c)} political power {Hoi4PoliticalPower.Of(c).ToDouble():0.##}\n");
            foreach (string slot in Hoi4.Politics.Hoi4Advisors.Slots)
            {
                var hired = Hoi4.Politics.Hoi4Advisors.Hired(c, slot);
                var candidates = Hoi4.Politics.Hoi4Advisors.Candidates(c, slot);
                if (hired.Count == 0 && candidates.Count == 0) continue;
                sb.Append($"{slot} ({hired.Count}/{Hoi4.Politics.Hoi4Advisors.SlotCount(slot)}):\n");
                foreach (int id in hired)
                    sb.Append($"  * {Hoi4.Characters.Hoi4Characters.Key(id)} ({Hoi4.Characters.Hoi4Characters.Name(id)}) hired\n");
                foreach (int id in candidates)
                {
                    var role = Hoi4.Characters.Hoi4Characters.Advisor(id, slot);
                    double ai = Hoi4Script.AdvisorChoice(role.Token).AiWeight(c);
                    sb.Append($"  {Hoi4.Characters.Hoi4Characters.Key(id)} ({Hoi4.Characters.Hoi4Characters.Name(id)}): "
                              + $"{Hoi4.Politics.Hoi4Advisors.Cost(c, id, slot):0.#} pp, ai {ai:0.##}, {Hoi4.Politics.Hoi4Advisors.WhyNotHire(c, id, slot) ?? "can hire"}\n");
                }
            }
            r.Reply(sb.ToString().TrimEnd());
        }

        // ---- queries ------------------------------------------------------------------------------------------

        static void Country(DebugBridge.Request r)
        {
            ushort c = r.Words.Length > 0 ? Hoi4Script.Country(r.Words[0].TrimStart('@')).Id : Player;
            if (c == 0) { r.Fail("no such country"); return; }
            var sb = new StringBuilder();
            sb.Append(Tag(c)).Append(" ").Append(Hoi4Politics.CountryName(c)).Append('\n');
            sb.Append("ruling party: ").Append(Hoi4Politics.Ruling(c)).Append('\n');
            sb.Append("political power: ").Append(Hoi4PoliticalPower.Of(c).ToDouble().ToString("0.##", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("command power: ").Append(Hoi4CommandPower.Of(c).ToDouble().ToString("0.##", CultureInfo.InvariantCulture))
              .Append(" / ").Append(Hoi4CommandPower.MaxOf(c).ToDouble().ToString("0.##", CultureInfo.InvariantCulture))
              .Append(" (+").Append(Hoi4CommandPower.DailyGain(c).ToDouble().ToString("0.###", CultureInfo.InvariantCulture)).Append(" a day)\n");
            var gain = Hoi4.Units.Hoi4Experience.LastArmyGain(c);
            sb.Append("experience: army ").Append(Hoi4.Units.Hoi4Experience.Of(c, Hoi4.Units.Hoi4Experience.Kind.Army).ToDouble().ToString("0.###", CultureInfo.InvariantCulture))
              .Append(" (last day: modifiers +").Append(gain.flat.ToDouble().ToString("0.###", CultureInfo.InvariantCulture))
              .Append(", exercises +").Append(gain.training.ToDouble().ToString("0.####", CultureInfo.InvariantCulture))
              .Append(", combat +").Append(gain.combat.ToDouble().ToString("0.###", CultureInfo.InvariantCulture))
              .Append("), navy ").Append(Hoi4.Units.Hoi4Experience.Of(c, Hoi4.Units.Hoi4Experience.Kind.Navy).ToDouble().ToString("0.###", CultureInfo.InvariantCulture))
              .Append(", air ").Append(Hoi4.Units.Hoi4Experience.Of(c, Hoi4.Units.Hoi4Experience.Kind.Air).ToDouble().ToString("0.###", CultureInfo.InvariantCulture)).Append('\n');
            var ideas = new List<string>(Hoi4Modifiers.Ideas(c));
            sb.Append("ideas: ").Append(ideas.Count == 0 ? "-" : string.Join(", ", ideas)).Append('\n');
            var focus = Hoi4Focus.Instance;
            if (focus != null)
            {
                int current = focus.Current(c);
                sb.Append("focus: ").Append(current >= 0 ? $"{focus.Focus(current).Id} ({focus.DaysLeft(c)} days left)" : "-")
                  .Append(", ").Append(focus.DoneCount(c)).Append(" done\n");
            }
            sb.Append(Hoi4Script.ScriptStateText(c));
            r.Reply(sb.ToString());
        }

        static void Supply(DebugBridge.Request r)
        {
            if (r.Words.Length == 0 || !ushort.TryParse(r.Words[0], out ushort p)) { r.Fail("supply PROVINCE"); return; }
            var gs = Engine.ArchonEngine.Instance.GameState;
            var sb = new StringBuilder();
            sb.AppendLine($"{p} controller {Tag(Hoi4.Units.Hoi4Occupation.ControllerOf(gs, p))}, state {Hoi4Regions.State(p)}");
            sb.AppendLine($"hub supply {Hoi4.Supply.Hoi4Supply.HubSupplyClear(p).ToFloat():0.00} (after weather {Hoi4.Supply.Hoi4Supply.HubSupply(p).ToFloat():0.00})");
            for (int k = 0; Hoi4.Supply.Hoi4Supply.TryGetSource(p, k, out ushort src, out FP flow); k++)
                sb.AppendLine($"  source {src} ({Tag(gs.Provinces.GetProvinceController(src))}, state {Hoi4Regions.State(src)}): {flow.ToFloat():0.00}");
            sb.AppendLine($"state supply {Hoi4.Supply.Hoi4Supply.StateSupply(gs, p).ToFloat():0.00}");
            var units = gs.Units;
            foreach (ushort id in units.GetUnitsInProvince(p))
                sb.AppendLine($"  division {id} {Tag(units.GetUnit(id).countryID)}: ratio {Hoi4.Supply.Hoi4Supply.Ratio(id).ToFloat():0.00}, target {Hoi4.Supply.Hoi4Supply.TargetRatio(id).ToFloat():0.00}");
            r.Reply(sb.ToString().TrimEnd());
        }

        static void State(DebugBridge.Request r)
        {
            if (r.Words.Length == 0 || !int.TryParse(r.Words[0], out int id)) { r.Fail("state ID"); return; }
            var info = Hoi4StateData.Get(id);
            if (info == null) { r.Fail($"no state {id}"); return; }
            var provinces = Engine.ArchonEngine.Instance.GameState.Provinces;
            var owners = new SortedSet<string>();
            var controllers = new SortedSet<string>();
            foreach (ushort p in Hoi4Regions.ProvincesOf(id))
            {
                owners.Add(Tag(provinces.GetProvinceOwner(p)));
                controllers.Add(Tag(provinces.GetProvinceController(p)));
            }
            var claims = new List<string>(Hoi4Territory.ClaimsOn(id));
            claims.Sort(System.StringComparer.Ordinal);
            r.Reply($"{id} {Hoi4StatePresenter.StateName(id)}\n"
                    + $"owner: {string.Join(", ", owners)}; controller: {string.Join(", ", controllers)}\n"
                    + $"cores: {(info.Cores.Count == 0 ? "-" : string.Join(", ", info.Cores))}; claims: {(claims.Count == 0 ? "-" : string.Join(", ", claims))}\n"
                    + $"continent: {info.Continent}; category: {info.Category}; shared slots: {Hoi4.Construction.Hoi4Buildings.SharedSlots(id)}\n"
                    + $"dynamic modifiers: {DynamicLine(id)}");
        }

        static string DynamicLine(int state)
        {
            var names = Hoi4.Scripts.Hoi4Script.StateDynamicModifiers(state);
            if (names.Count == 0) return "-";
            var parts = new List<string>();
            foreach (string n in names)
            {
                var keys = new List<string>();
                foreach (string k in new[] { "state_production_speed_buildings_factor", "state_resources_factor", "local_building_slots",
                                             "local_building_slots_factor", "local_supplies" })
                {
                    var v = Hoi4.Scripts.Hoi4Script.StateModifier(state, k);
                    if (v != Core.Data.FixedPoint64.Zero) keys.Add($"{k} {v.ToDouble():0.##}");
                }
                parts.Add(n);
                if (parts.Count == names.Count && keys.Count > 0) parts.Add("(sums: " + string.Join(", ", keys) + ")");
            }
            return string.Join(", ", parts);
        }

        static void Character(DebugBridge.Request r)
        {
            var cs = Hoi4.Characters.Hoi4Characters.System;
            if (cs == null) { r.Fail("no characters loaded"); return; }
            if (r.Words.Length == 0 || r.Words[0].StartsWith("@"))
            {
                ushort c = Who(r, out _);
                var sb = new StringBuilder();
                int leader = Hoi4.Characters.Hoi4Characters.Leader(c);
                sb.Append(Tag(c)).Append(" leader: ").Append(leader == 0 ? "-" : Describe(cs, leader)).Append('\n');
                int recruited = 0;
                foreach (int id in cs.Of(c))
                {
                    if (!cs.IsAlive(id)) continue;
                    recruited++;
                    if (Hoi4.Characters.Hoi4Characters.IsHired(id)) sb.Append("advisor: ").Append(Describe(cs, id)).Append('\n');
                }
                sb.Append(recruited).Append(" characters in play");
                r.Reply(sb.ToString());
                return;
            }
            int ch = cs.Find(r.Words[0]);
            if (ch == 0) { r.Fail($"no character {r.Words[0]}"); return; }
            r.Reply(Describe(cs, ch));
        }

        static string Describe(Core.Characters.CharacterSystem cs, int id)
        {
            var sb = new StringBuilder();
            sb.Append(Hoi4.Characters.Hoi4Characters.Name(id)).Append(" (").Append(cs.Key(id)).Append("), ")
              .Append(Tag(cs.Country(id))).Append(", ").Append(cs.Status(id).ToString().ToLowerInvariant());
            var roles = new List<string>();
            foreach (var (role, active) in cs.Roles(id))
            {
                string name = cs.Name(role);
                if (role == Hoi4.Characters.Hoi4Characters.LeaderRoleId && Hoi4.Characters.Hoi4Characters.LeaderRoleOf(id) is var lr && lr != null)
                    name += " (" + lr.Ideology + ")";
                roles.Add(active ? name + " [active]" : name);
            }
            sb.Append("; roles: ").Append(roles.Count == 0 ? "-" : string.Join(", ", roles));
            var traits = new List<string>();
            foreach (var (role, trait) in cs.Traits(id)) traits.Add(role == 0 ? cs.Name(trait) : $"{cs.Name(trait)} ({cs.Name(role)})");
            sb.Append("; traits: ").Append(traits.Count == 0 ? "-" : string.Join(", ", traits));
            return sb.ToString();
        }

        // ---- helpers -----------------------------------------------------------------------------------------

        static ushort Player
        {
            get
            {
                var p = StarterKit.Initializer.Instance?.PlayerState;
                return p != null && p.HasPlayerCountry ? p.PlayerCountryId : (ushort)0;
            }
        }

        static void Navy(DebugBridge.Request r)
        {
            ushort c = Who(r, out var rest);
            var navy = Hoi4.Navy.Hoi4Navy.Instance;
            if (navy == null || !navy.IsLoaded) { r.Reply("navy not loaded"); return; }
            bool ships = rest.Length > 0 && rest[0] == "ships";
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder();
            int total = 0;
            foreach (var f in navy.FleetsOf(c))
            {
                sb.Append($"fleet {f.Id} {f.Name} (home {f.HomeBase})");
                if (f.Regions.Count > 0) sb.Append(" regions " + string.Join(", ", System.Linq.Enumerable.Select(f.Regions, g => $"{g} {RegionName(g)}")));
                sb.Append('\n');
                foreach (ushort u in f.TaskForces)
                {
                    var tf = navy.TaskForce(u);
                    if (tf == null) continue;
                    var unit = navy.Units.GetUnit(u);
                    var kinds = new SortedDictionary<string, int>();
                    FP hp = FP.Zero, maxHp = FP.Zero, org = FP.Zero, maxOrg = FP.Zero;
                    foreach (var s in tf.Ships)
                    {
                        kinds[s.Type ?? "?"] = kinds.TryGetValue(s.Type ?? "?", out int n) ? n + 1 : 1;
                        hp += s.Strength; maxHp += s.MaxStrength; org += s.Organisation; maxOrg += s.MaxOrganisation;
                    }
                    total += tf.Ships.Count;
                    sb.Append($"  task force {u} {tf.Name} @ {unit.provinceID} ({SeaRegion(unit.provinceID)}) {tf.Mission}: ");
                    sb.Append(string.Join(", ", System.Linq.Enumerable.Select(kinds, k => $"{k.Value} {k.Key}")));
                    sb.Append($"; HP {hp.ToFloat().ToString("0", inv)}/{maxHp.ToFloat().ToString("0", inv)}, org {org.ToFloat().ToString("0", inv)}/{maxOrg.ToFloat().ToString("0", inv)}");
                    long toBase = navy.Sea.DistanceToBase(c, unit.provinceID, out ushort nearBase);
                    sb.Append($"; speed {navy.SpeedKmh(tf).ToInt()} km/h, range {navy.RangePixels(tf).ToInt()} px");
                    sb.Append(navy.InPort(u) ? ", in port" : toBase >= 0 ? $", {toBase} px from base {nearBase}" : ", no friendly base on these waters");
                    var q = navy.Units.MovementQueue;
                    if (q.IsUnitMoving(u))
                    {
                        var rem = q.GetRemainingPath(u);
                        int left = q.TryGetMovementState(u, out var ms) ? ms.ticksRemaining : 0;
                        if (rem != null) for (int i = 1; i < rem.Count; i++) left += navy.LegHours(u, rem[i - 1], rem[i]);
                        sb.Append($"; sailing to {q.GetFinalDestination(u)}, ~{left} h");
                    }
                    int repairing = 0;
                    foreach (var s in tf.Ships) if (navy.RepairingToday.Contains(s.Id)) repairing++;
                    if (repairing > 0) sb.Append($"; {repairing} repairing");
                    sb.Append($"; engage {Hoi4.Navy.Hoi4Navy.EngagementNames[tf.Engagement]}, repair {Hoi4.Navy.Hoi4Navy.RepairNames[tf.RepairPriority]}");
                    if (tf.Mission == Hoi4.Navy.Hoi4Navy.Training) sb.Append(tf.ExerciseToMax ? ", until max" : ", until regular");
                    if (tf.Station != 0) sb.Append($", station {SeaRegion(navy.RegionSpot(tf.Station))}");
                    if (tf.Repairing) sb.Append(", back for repair");
                    var (spotTarget, spotProgress) = navy.SpottingOf(u);
                    if (spotTarget != 0) sb.Append($"; spotting {spotTarget} ({Tag(navy.CountryOf(spotTarget))}) {spotProgress.ToFloat().ToString("0.#", inv)}%");
                    if (tf.Target != 0) sb.Append($"; intercepting {tf.Target} ({Tag(navy.CountryOf(tf.Target))})");
                    var battle = navy.BattleOf(u);
                    if (battle != null) sb.Append($"; in battle {battle.Id}, hour {battle.Hours}" + (battle.Retreating.Contains(u) ? ", retreating" : ""));
                    sb.Append('\n');
                    if (!ships) continue;
                    foreach (var s in tf.Ships)
                    {
                        var d = s.DesignData;
                        sb.Append($"    {s.Id} {s.Name} ({s.Type}, {s.Design}{(s.Pride ? ", pride of the fleet" : "")}) HP {s.Strength.ToFloat().ToString("0.#", inv)}"
                                  + $" org {s.Organisation.ToFloat().ToString("0.#", inv)} xp {s.Experience.ToFloat().ToString("0.##", inv)}");
                        if (d != null)
                            sb.Append($" | speed {d.Stat("naval_speed").ToFloat().ToString("0.#", inv)} range {d.Stat("naval_range").ToFloat().ToString("0", inv)}"
                                      + $" armour {d.Stat("armor_value").ToFloat().ToString("0.#", inv)} light {d.Stat("lg_attack").ToFloat().ToString("0.#", inv)}/{d.Stat("lg_armor_piercing").ToFloat().ToString("0.#", inv)}"
                                      + $" heavy {d.Stat("hg_attack").ToFloat().ToString("0.#", inv)}/{d.Stat("hg_armor_piercing").ToFloat().ToString("0.#", inv)}"
                                      + $" torpedo {d.Stat("torpedo_attack").ToFloat().ToString("0.#", inv)} dc {d.Stat("sub_attack").ToFloat().ToString("0.#", inv)}"
                                      + $" aa {d.Stat("anti_air_attack").ToFloat().ToString("0.#", inv)}");
                        sb.Append('\n');
                    }
                }
            }
            r.Reply(total == 0 ? $"{Tag(c)} has no ships" : $"{Tag(c)}: {total} ships\n" + sb);
        }

        // a province's strategic region: its id and HOI4 name
        static string SeaRegion(ushort province)
        {
            int region = Hoi4.Map.Hoi4Regions.Region(province);
            if (region < 0) return "no region";
            string key = "STRATEGICREGION_" + region;
            return Hoi4.UI.Hoi4Text.Has(key) ? $"{Hoi4.UI.Hoi4Text.Get(key)}, region {region}" : $"region {region}";
        }

        static string RegionName(int region) =>
            Hoi4.UI.Hoi4Text.Has("STRATEGICREGION_" + region) ? Hoi4.UI.Hoi4Text.Get("STRATEGICREGION_" + region) : "";

        // convoys: a country's convoys, divisions at sea, sea supply routes
        static void Convoys(DebugBridge.Request r)
        {
            var navy = Hoi4.Navy.Hoi4Navy.Instance;
            if (navy == null) { r.Reply("no navy"); return; }
            ushort c = Who(r, out _);
            var sb = new System.Text.StringBuilder();
            sb.Append($"{Tag(c)} convoys {navy.Convoys(c)}, efficiency {(navy.ConvoyEfficiency(c) * FP.FromInt(100)).ToInt()}%, lost {navy.ConvoysLost(c)}\n");
            foreach (var (d, n) in navy.TransfersOf(c)) sb.Append($"  at sea: division {d} on {n} convoys\n");
            int need = 0, assigned = 0;
            foreach (var rt in navy.RoutesOf(c))
            {
                need += rt.Need; assigned += rt.Assigned;
                sb.Append($"  route {rt.From} -> {rt.To}: regions {string.Join(",", rt.Regions)}, supply {rt.Drawn.ToFloat():0.0}, convoys {rt.Assigned}/{rt.Need}" +
                          $", throughput x{(Hoi4.Navy.Hoi4Navy.SupplyFactor(rt.To) * FP.FromInt(100)).ToInt()}%\n");
            }
            sb.Append($"  sea supply: {assigned} of {need} convoys needed, {navy.TransferConvoys(c)} carrying divisions");
            foreach (var rt in navy.RoutesOf(c))
                if (rt.Blocked > 0) sb.Append($"\n  route to {rt.To} blocked: region {rt.Blocked} {RegionName(rt.Blocked)} is controlled by the enemy");
            r.Reply(sb.ToString());
        }

        // dominance [REGION | @TAG]: through Hoi4Navy.Dominance
        static void Dominance(DebugBridge.Request r)
        {
            var navy = Hoi4.Navy.Hoi4Navy.Instance;
            if (navy == null) { r.Reply("no navy"); return; }
            var sb = new System.Text.StringBuilder();
            bool byTag = r.Words.Length > 0 && r.Words[0].StartsWith("@");
            ushort tag = byTag ? Who(r, out _) : (ushort)0;
            var regions = navy.DominanceRegions();
            if (r.Words.Length > 0 && !byTag)
            {
                if (!int.TryParse(r.Words[0], out int one)) { r.Reply("usage: dominance [REGION | @TAG]"); return; }
                regions = new List<int> { one };
            }
            foreach (int region in regions)
            {
                var list = navy.DominanceOf(region);
                if (byTag)
                {
                    bool has = false;
                    foreach (var (c, _) in list) if (c == tag) has = true;
                    if (!has) continue;
                }
                sb.Append($"region {region} {RegionName(region)}:");
                if (list.Count == 0) sb.Append(" nobody");
                foreach (var (c, v) in list)
                {
                    string ctl = navy.HasNavalControl(c, region) ? " controls" : navy.EnemyControls(c, region) ? " (enemy controls)" : "";
                    sb.Append($" {Tag(c)} {v.ToInt()} (target {navy.DominanceTarget(region, c).ToInt()}){ctl};");
                }
                sb.Append('\n');
            }
            r.Reply(sb.Length > 0 ? sb.ToString().TrimEnd() : "no dominance anywhere");
        }

        // invasion [@TAG] [plan PORT TARGET DIV,DIV... | launch ID | cancel ID]: through the invasion commands
        // a design id or name typed with _ for spaces (GER:Type_II -> "GER:Type II")
        static string Spaced(string s) => s?.Replace('_', ' ');

        static void Naval(DebugBridge.Request r)
        {
            var production = Hoi4.Production.Hoi4Production.Instance;
            if (production == null || !production.IsReady) { r.Reply("no production"); return; }
            ushort c = Who(r, out var rest);
            var gs = Engine.ArchonEngine.Instance.GameState;
            const string usage = "usage: naval [@TAG] [add DESIGN DOCKYARDS [AMOUNT] | set LINE DOCKYARDS | remove LINE]";
            if (rest.Length >= 3 && rest[0] == "add")
            {
                string design = rest[1] == "convoy" ? "convoy" : Spaced(rest[1]);
                if (!int.TryParse(rest[2], out int n)) { r.Reply(usage); return; }
                int amount = rest.Length >= 4 && int.TryParse(rest[3], out int a) ? a : 0;
                var cmd = new Hoi4.Production.AddNavalLineCommand { CountryId = c, Design = design, Dockyards = n, Amount = amount };
                bool ok = gs.TryExecuteCommand(cmd, out _);
                r.Reply(ok ? $"naval line {cmd.LineId} added" : $"refused: {cmd.Refusal ?? "?"}");
                return;
            }
            if (rest.Length >= 2 && (rest[0] == "set" || rest[0] == "remove"))
            {
                if (!int.TryParse(rest[1], out int id)) { r.Reply(usage); return; }
                var cmd = new Hoi4.Production.SetNavalLineCommand { CountryId = c, LineId = id, Remove = rest[0] == "remove" };
                if (rest[0] == "set" && (rest.Length < 3 || !int.TryParse(rest[2], out cmd.Dockyards))) { r.Reply(usage); return; }
                r.Reply(gs.TryExecuteCommand(cmd, out _) ? $"naval line {id} {rest[0]}" : "refused");
                return;
            }
            if (rest.Length > 0) { r.Reply(usage); return; }
            var sb = new System.Text.StringBuilder();
            var navy = Hoi4.Navy.Hoi4Navy.Instance;
            sb.AppendLine($"{gs.Countries.GetCountryTag(c)}: {production.Dockyards(c)} dockyards ({production.DockyardsRequested(c)} asked for) x " +
                          $"{production.DockyardRate(c).ToFloat():0.000} IC; deployment base {navy?.DeploymentBase(c) ?? 0}; convoys {navy?.Convoys(c) ?? 0}");
            foreach (var l in production.NavalLines(c))
            {
                var d = Hoi4.Navy.Hoi4ShipDesigns.Get(l.Design);
                var cost = Hoi4.Production.Hoi4Production.ShipCost(l.Design);
                sb.AppendLine($"  line {l.Id}: {l.Design} ({d?.ShipType ?? "?"}) {l.Active}/{l.Requested} dockyards, " +
                              $"{l.Progress.ToFloat():0}/{cost.ToFloat():0} IC, {(l.Amount < 0 ? "until removed" : l.Amount + " to build")}" +
                              (l.NextName != null ? $", next: {l.NextName}" : "") + (l.WaitingForMen ? ", waiting for men" : ""));
            }
            foreach (string role in Hoi4.Navy.Hoi4ShipDesigns.Roles(c))
            {
                var d = Hoi4.Navy.Hoi4ShipDesigns.RoleDesign(c, role);
                sb.AppendLine($"  AI {role}: {d.Id} ({d.ShipType}, {d.Cost.ToFloat():0} IC)");
            }
            r.Reply(sb.ToString().TrimEnd());
        }

        static void ShipDesign(DebugBridge.Request r)
        {
            ushort c = Who(r, out var rest);
            var gs = Engine.ArchonEngine.Instance.GameState;
            string tag = gs.Countries.GetCountryTag(c);
            const string usage = "usage: shipdesign [@TAG] [DESIGN | hulls | make NAME HULL [slot=module,...]]";
            var sb = new System.Text.StringBuilder();
            if (rest.Length >= 3 && rest[0] == "make")
            {
                string mods = rest.Length >= 4 ? rest[3].Replace(',', ';') : "";
                var cmd = new Hoi4.Navy.CreateShipDesignCommand { CountryId = c, Name = Spaced(rest[1]), Hull = rest[2], Modules = mods };
                bool ok = gs.TryExecuteCommand(cmd, out _);
                r.Reply(ok ? $"design {cmd.DesignId} made" : $"refused: {cmd.Refusal ?? "?"}");
                return;
            }
            if (rest.Length == 1 && rest[0] == "hulls")
            {
                var hulls = new HashSet<string>();
                var mods = new HashSet<string>();
                Hoi4.Navy.Hoi4ShipDesigns.Unlocked(c, hulls, mods);
                var hl = new List<string>(hulls);
                hl.Sort(System.StringComparer.Ordinal);
                sb.AppendLine($"{tag}: hulls {string.Join(", ", hl)}");
                var ml = new List<string>(mods);
                ml.Sort(System.StringComparer.Ordinal);
                sb.AppendLine($"modules {string.Join(", ", ml)}");
                r.Reply(sb.ToString().TrimEnd());
                return;
            }
            if (rest.Length == 1)
            {
                var d = Hoi4.Navy.Hoi4ShipDesigns.Get(Spaced(rest[0]));
                if (d == null) { r.Reply("no such design (" + usage + ")"); return; }
                sb.AppendLine($"{d.Id}: {d.Hull} ({d.Archetype}), {d.ShipType}, year {d.Year}, dominance {d.Dominance.ToFloat():0}" +
                              (d.Role != null ? $", AI {d.Role}" : "") + (d.MadeInPlay ? ", made in play" : ""));
                foreach (var kv in d.Modules) sb.AppendLine($"  {kv.Key}: {kv.Value}");
                var keys = new List<string>(d.Stats.Keys);
                keys.Sort(System.StringComparer.Ordinal);
                foreach (string k in keys) sb.Append($"{k} {d.Stats[k].ToFloat():0.###}; ");
                r.Reply(sb.ToString().TrimEnd());
                return;
            }
            if (rest.Length > 0) { r.Reply(usage); return; }
            foreach (var d in Hoi4.Navy.Hoi4ShipDesigns.Of(tag))
                sb.AppendLine($"{d.Id}: {d.Hull}, {d.ShipType}, {d.Cost.ToFloat():0} IC" + (d.Role != null ? $", AI {d.Role}" : "") +
                              (d.Obsolete ? ", outdated" : "") + (d.MadeInPlay ? ", made in play" : ""));
            r.Reply(sb.Length > 0 ? sb.ToString().TrimEnd() : $"{tag}: no ship designs");
        }

        // navalai [@TAG] [TAG,TAG...]: the naval AI's region scores and fight area against its enemies (or the given ones)
        static void NavalAI(DebugBridge.Request r)
        {
            ushort c = Who(r, out var rest);
            var gs = Engine.ArchonEngine.Instance.GameState;
            var enemies = new List<ushort>();
            if (rest.Length > 0)
                foreach (string t in rest[0].Split(','))
                {
                    ushort id = gs.Countries.GetCountryIdFromTag(t);
                    if (id != 0) enemies.Add(id);
                }
            else if (gs.Diplomacy != null) enemies.AddRange(gs.Diplomacy.GetEnemies(c));
            if (enemies.Count == 0) { r.Reply("not at war: name the enemies (navalai @TAG TAG,TAG)"); return; }
            r.Reply(Hoi4.Navy.Hoi4NavalAI.Explain(c, enemies));
        }

        static void Invasion(DebugBridge.Request r)
        {
            var navy = Hoi4.Navy.Hoi4Navy.Instance;
            if (navy == null) { r.Reply("no navy"); return; }
            ushort c = Who(r, out var rest);
            var gs = Engine.ArchonEngine.Instance.GameState;
            const string usage = "usage: invasion [@TAG] [plan PORT TARGET DIV,DIV... | launch ID | cancel ID]";
            if (rest.Length >= 4 && rest[0] == "plan")
            {
                var ids = new List<ushort>();
                foreach (var part in rest[3].Split(',')) if (ushort.TryParse(part, out ushort id)) ids.Add(id); else { r.Reply(usage); return; }
                if (!ushort.TryParse(rest[1], out ushort port) || !ushort.TryParse(rest[2], out ushort target)) { r.Reply(usage); return; }
                var cmd = new Hoi4.Navy.PlanInvasionCommand { CountryId = c, Port = port, Target = target, Divisions = ids };
                bool ok = gs.TryExecuteCommand(cmd, out _);
                r.Reply(ok ? $"invasion {cmd.InvasionId} planned" : $"refused: {cmd.Refusal ?? "?"}");
                return;
            }
            if (rest.Length >= 2 && rest[0] == "ready" && int.TryParse(rest[1], out int ready)) // test aid
            {
                navy.PrepareNow(ready);
                r.Reply($"invasion {ready} prepared (test aid)");
                return;
            }
            if (rest.Length >= 2 && (rest[0] == "launch" || rest[0] == "cancel"))
            {
                if (!int.TryParse(rest[1], out int id)) { r.Reply(usage); return; }
                var cmd = new Hoi4.Navy.LaunchInvasionCommand { CountryId = c, InvasionId = id, Cancel = rest[0] == "cancel" };
                bool ok = gs.TryExecuteCommand(cmd, out _);
                r.Reply(ok ? $"invasion {id} {(cmd.Cancel ? "cancelled" : "launched")}" : $"refused: {cmd.Refusal ?? "?"}");
                return;
            }
            if (rest.Length > 0) { r.Reply(usage); return; }
            var sb = new System.Text.StringBuilder();
            sb.Append($"{Tag(c)}: up to {Hoi4.Navy.Hoi4Navy.PlanCap(c)} plans of {Hoi4.Navy.Hoi4Navy.DivisionCap(c)} divisions, " +
                      $"{Hoi4.Navy.Hoi4Navy.PrepareDays(c)} days to prepare, landing {Hoi4.Navy.Hoi4Navy.LandingHoursOf(c)} h");
            foreach (var inv in navy.Invasions)
            {
                if (inv.Country != c) continue;
                sb.Append($"\n  invasion {inv.Id}: port {inv.Port} -> {inv.Target} (landing from {inv.Landing}, region {Hoi4.Map.Hoi4Regions.Region(inv.Landing)}), " +
                          $"{(inv.Launched ? "launched" : $"prepared {inv.Prepared.ToInt()}/{Hoi4.Navy.Hoi4Navy.PrepareDays(c)} days")}, landed {inv.Landed}, back {inv.Returned}");
                foreach (ushort u in inv.Divisions)
                {
                    if (!gs.Units.HasUnit(u)) continue;
                    ushort at = gs.Units.GetUnit(u).provinceID;
                    Hoi4.Navy.Hoi4Navy.InvasionScales(u, out FP atk, out FP def);
                    string why = inv.Launched ? null : navy.CheckLaunch(inv, out _);
                    sb.Append($"\n    division {u} at {at}{(Hoi4.Map.Hoi4Regions.IsWater(at) ? " (at sea)" : "")}{(gs.Units.MovementQueue.IsUnitMoving(u) ? " moving" : "")}" +
                              $"{(Hoi4.Units.Hoi4Combat.IsFighting(u) ? " fighting" : "")}{(atk < FP.One ? $", landing: attack x{atk.ToFloat():0.00}, defence x{def.ToFloat():0.00}" : "")}");
                }
                if (!inv.Launched) sb.Append($"\n    launch: {navy.CheckLaunch(inv, out _) ?? "ready"}");
            }
            r.Reply(sb.ToString());
        }

        // navybattles: every naval battle, its sides and their ships
        static void NavyBattles(DebugBridge.Request r)
        {
            var navy = Hoi4.Navy.Hoi4Navy.Instance;
            if (navy == null) { r.Reply("no navy"); return; }
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder();
            foreach (var b in navy.Battles)
            {
                sb.Append($"battle {b.Id} @ {b.Province} ({SeaRegion(b.Province)}), hour {b.Hours}\n");
                for (int side = 0; side < 2; side++)
                {
                    sb.Append($"  side {side} {Tag(b.Country[side])}: sunk {b.Sunk[side]}, escaped {b.Escaped[side]}, HP lost {b.HpLost[side].ToFloat().ToString("0", inv)}\n");
                    foreach (ushort u in b.Sides[side])
                    {
                        var tf = navy.TaskForce(u);
                        if (tf == null) continue;
                        sb.Append($"    task force {u} {tf.Name}{(b.Retreating.Contains(u) ? " (retreating)" : "")}: ");
                        sb.Append(string.Join(", ", System.Linq.Enumerable.Select(tf.Ships, s =>
                            $"{s.Name} {s.Type} {s.Strength.ToFloat().ToString("0", inv)}/{s.MaxStrength.ToFloat().ToString("0", inv)} org {s.Organisation.ToFloat().ToString("0", inv)}"
                            + (navy.IsEscaping(s.Id) ? " escaping" : ""))));
                        sb.Append('\n');
                    }
                }
            }
            r.Reply(sb.Length > 0 ? sb.ToString() : "no naval battles");
        }

        // navymission [@TAG] TF[,TF...] MISSION|- [engage=0..4] [repair=0..3] [max|regular]: through NavalMissionCommand
        static void NavyMission(DebugBridge.Request r)
        {
            ushort c = Who(r, out var rest);
            const string usage = "usage: navymission [@TAG] TF[,TF...] MISSION|- [engage=0..4] [repair=0..3] [max|regular]";
            if (Hoi4.Navy.Hoi4Navy.Instance == null || rest.Length < 2) { r.Reply(usage); return; }
            var ids = new List<ushort>();
            foreach (var part in rest[0].Split(','))
                if (ushort.TryParse(part, out ushort id)) ids.Add(id); else { r.Reply(usage); return; }
            var cmd = new Hoi4.Navy.NavalMissionCommand { CountryId = c, TaskForces = ids, Mission = rest[1] == "-" ? null : rest[1] };
            for (int i = 2; i < rest.Length; i++)
            {
                if (rest[i].StartsWith("engage=") && int.TryParse(rest[i].Substring(7), out int e)) cmd.Engagement = e;
                else if (rest[i].StartsWith("repair=") && int.TryParse(rest[i].Substring(7), out int p)) cmd.Repair = p;
                else if (rest[i] == "max") cmd.ExerciseToMax = 1;
                else if (rest[i] == "regular") cmd.ExerciseToMax = 0;
                else { r.Reply(usage); return; }
            }
            bool ok = Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(cmd, out _);
            r.Reply(ok ? $"{ids.Count} task force(s): {cmd.Mission ?? "mission unchanged"}" : $"refused: {cmd.Refusal ?? "?"}");
        }

        // navyregions [@TAG] FLEET REGION[,REGION...]|none: through SetFleetRegionsCommand
        static void NavyRegions(DebugBridge.Request r)
        {
            ushort c = Who(r, out var rest);
            const string usage = "usage: navyregions [@TAG] FLEET REGION[,REGION...]|none";
            if (Hoi4.Navy.Hoi4Navy.Instance == null || rest.Length < 2 || !int.TryParse(rest[0], out int fleet)) { r.Reply(usage); return; }
            var regions = new List<int>();
            if (rest[1] != "none")
                foreach (var part in rest[1].Split(','))
                    if (int.TryParse(part, out int g)) regions.Add(g); else { r.Reply(usage); return; }
            var cmd = new Hoi4.Navy.SetFleetRegionsCommand { CountryId = c, Fleet = fleet, Regions = regions };
            bool ok = Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(cmd, out _);
            r.Reply(ok ? $"fleet {fleet}: " + (regions.Count == 0 ? "no regions" : string.Join(", ", System.Linq.Enumerable.Select(regions, g => $"{g} {RegionName(g)}")))
                       : $"refused: {cmd.Refusal ?? "?"}");
        }

        // navymove [@TAG] TASKFORCE PROVINCE|stop: through MoveTaskForceCommand
        static void NavyMove(DebugBridge.Request r)
        {
            ushort c = Who(r, out var rest);
            var navy = Hoi4.Navy.Hoi4Navy.Instance;
            if (navy == null || !navy.IsLoaded) { r.Reply("navy not loaded"); return; }
            if (rest.Length < 2 || !ushort.TryParse(rest[0], out ushort tf)) { r.Reply("usage: navymove [@TAG] TASKFORCE PROVINCE|stop"); return; }
            ushort to = 0;
            if (rest[1] != "stop" && !ushort.TryParse(rest[1], out to)) { r.Reply("usage: navymove [@TAG] TASKFORCE PROVINCE|stop"); return; }
            var cmd = new Hoi4.Navy.MoveTaskForceCommand { CountryId = c, TaskForce = tf, Destination = to };
            var gs = Engine.ArchonEngine.Instance.GameState;
            string plan = to != 0 ? navy.PlanSail(tf, to, out var path, out int hours) == null ? $"{path.Count - 1} legs, ~{hours} h" : null : "stop";
            bool ok = gs.TryExecuteCommand(cmd, out _);
            r.Reply(ok ? $"task force {tf}: {plan}" : $"refused: {cmd.Refusal ?? "?"}");
        }

        // navydamage [@TAG] TASKFORCE SHARE: a test aid until there are battles; each ship's HP and organisation set to SHARE of its most
        static void NavyDamage(DebugBridge.Request r)
        {
            ushort c = Who(r, out var rest);
            var navy = Hoi4.Navy.Hoi4Navy.Instance;
            if (navy == null || !navy.IsLoaded) { r.Reply("navy not loaded"); return; }
            if (rest.Length < 2 || !ushort.TryParse(rest[0], out ushort u) || !double.TryParse(rest[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double share))
            { r.Reply("usage: navydamage [@TAG] TASKFORCE SHARE (0..1)"); return; }
            var tf = navy.TaskForce(u);
            if (tf == null || navy.CountryOf(u) != c) { r.Reply("not this country's task force"); return; }
            FP f = FP.Clamp(FP.FromDouble(share), FP.Zero, FP.One);
            foreach (var s in tf.Ships)
            {
                s.Strength = FP.Max(FP.FromFraction(1, 100), s.MaxStrength * f);
                s.Organisation = s.MaxOrganisation * f;
            }
            r.Reply($"task force {u}: {tf.Ships.Count} ships at {share:0.##} of their HP and organisation");
        }

        // the country a command acts for (@TAG first, else the player's) and the words after it
        static ushort Who(DebugBridge.Request r, out string[] rest)
        {
            var w = r.Words;
            if (w.Length > 0 && w[0].StartsWith("@"))
            {
                rest = w.Length > 1 ? w[1..] : System.Array.Empty<string>();
                return Hoi4Script.Country(w[0].Substring(1)).Id;
            }
            rest = w;
            return Player;
        }

        // the arguments without a leading @TAG
        static string Rest(DebugBridge.Request r) =>
            r.Args.StartsWith("@") ? (r.Args.IndexOf(' ') is int i && i > 0 ? r.Args.Substring(i + 1).Trim() : "") : r.Args;

        static string Tag(ushort c) => c == 0 ? "-" : Engine.ArchonEngine.Instance.GameState.Countries.GetCountryTag(c);

        static readonly Regex Tags = new Regex("<[^>]*>", RegexOptions.Compiled);
        static readonly Regex Codes = new Regex("§.", RegexOptions.Compiled);

        /// <summary>Text without colour codes and rich text tags; HOI4's \n as line breaks.</summary>
        static string Plain(string s) =>
            s == null ? "" : Codes.Replace(Tags.Replace(s.Replace("<noparse><</noparse>", "\u0001"), ""), "").Replace("\u0001", "<").Replace("\\n", "\n");
    }
}
