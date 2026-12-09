using System.Collections.Generic;
using Hoi4.Diplomacy;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: what scripts can ask of and do to a country's diplomacy (Hoi4Diplomacy, Docs/diplomacy.md).
    /// Triggers: is_in_faction, is_in_faction_with, is_faction_leader, num_faction_members, has_faction_template;
    /// is_subject, is_puppet, is_subject_of, is_puppet_of, has_subject (no argument: any), num_subjects,
    /// has_autonomy_state; has_wargoal_against, is_justifying_wargoal_against; has_defensive_war, has_offensive_war
    /// and their _with forms; has_opinion ({ target, value = { op, v } }: this country's opinion of the target),
    /// has_opinion_modifier (of anyone); has_capitulated (also a country that capitulated beside allies).
    /// Scopes: faction_leader(), overlord() (no country when there is none).
    /// Effects: declare_war_on, create_wargoal, remove_wargoal, add_to_war, white_peace, create_faction,
    /// create_faction_from_template, add_to_faction, remove_from_faction, leave_faction, dismantle_faction,
    /// set_faction_name, set_faction_leader, puppet, set_autonomy, end_puppet, annex_country, give_guarantee,
    /// give_military_access, diplomatic_relation, add_opinion_modifier (this country's opinion of the target),
    /// reverse_add_opinion_modifier (the target's of this one), remove_opinion_modifier, set_rule.
    /// A country argument in a block (target = ...) is a tag or a country object; one the translator couldn't
    /// resolve ("PREV.owner") is no country, and the effect does nothing.
    /// </summary>
    public static partial class Hoi4Script
    {
        /// <summary>has_opinion: the country's opinion of OTHER against a value (no OTHER: an opinion of 0).</summary>
        static bool OpinionHolds(ushort country, ushort other, string op, double value) =>
            Compare(op, other != 0 ? Hoi4Diplomacy.Opinion(country, other).ToDouble() : 0, value);

        static void DiplomacyBindings(ScriptType t)
        {
            // ---- factions
            t.SetMethod("is_in_faction", (ref ScriptCall call) =>
                call.Return((Hoi4Diplomacy.FactionOf(call.Self<CountryScope>().Id) != null) == call.Bool(1)));
            t.SetMethod("is_in_faction_with", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id, other = CountryArg(ref call, 1).Id;
                call.Return(id != 0 && other != 0 && Hoi4Diplomacy.SameFaction(id, other));
            });
            t.SetMethod("is_faction_leader", (ref ScriptCall call) =>
                call.Return(Hoi4Diplomacy.IsFactionLeader(call.Self<CountryScope>().Id) == call.Bool(1)));
            t.SetMethod("num_faction_members", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, Hoi4Diplomacy.FactionOf(call.Self<CountryScope>().Id)?.Members.Count ?? 0)));
            t.SetMethod("has_faction_template", (ref ScriptCall call) =>
                call.Return(Hoi4Diplomacy.FactionOf(call.Self<CountryScope>().Id)?.Template == call.String(1)));
            t.SetMethod("faction_leader", (ref ScriptCall call) =>
                call.Return(CountryOrNone(Hoi4Diplomacy.FactionLeaderOf(call.Self<CountryScope>().Id))));

            // ---- subjects
            t.SetMethod("is_subject", (ref ScriptCall call) =>
                call.Return((Hoi4Diplomacy.OverlordOf(call.Self<CountryScope>().Id) != 0) == call.Bool(1)));
            t.SetMethod("is_puppet", (ref ScriptCall call) =>
                call.Return(Hoi4Diplomacy.IsPuppet(call.Self<CountryScope>().Id) == call.Bool(1)));
            t.SetMethod("is_subject_of", (ref ScriptCall call) =>
            {
                ushort other = CountryArg(ref call, 1).Id;
                call.Return(other != 0 && Hoi4Diplomacy.OverlordOf(call.Self<CountryScope>().Id) == other);
            });
            t.SetMethod("is_puppet_of", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id, other = CountryArg(ref call, 1).Id;
                call.Return(other != 0 && Hoi4Diplomacy.OverlordOf(id) == other && Hoi4Diplomacy.IsPuppet(id));
            });
            t.SetMethod("has_subject", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id;
                var arg = call[1];
                if (arg.IsNil || arg.Kind == ScriptValueKind.Boolean)
                    call.Return((Hoi4Diplomacy.SubjectsOf(id).Count > 0) == call.Bool(1));
                else
                {
                    ushort other = CountryArg(ref call, 1).Id;
                    call.Return(other != 0 && Hoi4Diplomacy.OverlordOf(other) == id);
                }
            });
            t.SetMethod("num_subjects", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, Hoi4Diplomacy.SubjectsOf(call.Self<CountryScope>().Id).Count)));
            t.SetMethod("has_autonomy_state", (ref ScriptCall call) =>
                call.Return(Hoi4Diplomacy.SubjectOf(call.Self<CountryScope>().Id)?.Autonomy == call.String(1)));
            t.SetMethod("overlord", (ref ScriptCall call) =>
                call.Return(CountryOrNone(Hoi4Diplomacy.OverlordOf(call.Self<CountryScope>().Id))));

            // ---- war goals and wars
            t.SetMethod("has_wargoal_against", (ref ScriptCall call) =>
            {
                ushort other = CountryArg(ref call, 1).Id;
                call.Return(other != 0 && Hoi4Diplomacy.HasWarGoal(call.Self<CountryScope>().Id, other));
            });
            t.SetMethod("is_justifying_wargoal_against", (ref ScriptCall call) =>
            {
                ushort other = CountryArg(ref call, 1).Id;
                call.Return(other != 0 && Hoi4Diplomacy.IsJustifying(call.Self<CountryScope>().Id, other));
            });
            t.SetMethod("has_defensive_war", (ref ScriptCall call) =>
                call.Return(Hoi4Diplomacy.HasDefensiveWar(call.Self<CountryScope>().Id) == call.Bool(1)));
            t.SetMethod("has_offensive_war", (ref ScriptCall call) =>
                call.Return(Hoi4Diplomacy.HasOffensiveWar(call.Self<CountryScope>().Id) == call.Bool(1)));
            t.SetMethod("has_defensive_war_with", (ref ScriptCall call) =>
            {
                ushort other = CountryArg(ref call, 1).Id;
                call.Return(other != 0 && Hoi4Diplomacy.HasDefensiveWar(call.Self<CountryScope>().Id, other));
            });
            t.SetMethod("has_offensive_war_with", (ref ScriptCall call) =>
            {
                ushort other = CountryArg(ref call, 1).Id;
                call.Return(other != 0 && Hoi4Diplomacy.HasOffensiveWar(call.Self<CountryScope>().Id, other));
            });
            t.SetMethod("has_capitulated", (ref ScriptCall call) =>
            {
                call.Return(Capitulated(call.Self<CountryScope>().Id) == call.Bool(1));
            });

            // ---- opinion
            t.SetMethod("has_opinion", (ref ScriptCall call) =>
            {
                // { target = X, value = { op, v } } (or value = v: equal)
                var b = call.Table(1);
                ushort other = TableCountry(b, "target").Id;
                var v = b["value"];
                if (v.Kind == ScriptValueKind.Table) call.Return(OpinionHolds(call.Self<CountryScope>().Id, other, v.Table[1].String, v.Table[2].Number()));
                else call.Return(OpinionHolds(call.Self<CountryScope>().Id, other, "=", v.Number()));
            });
            t.SetMethod("has_opinion_modifier", (ref ScriptCall call) =>
                call.Return(Hoi4Diplomacy.HasOpinionModifier(call.Self<CountryScope>().Id, 0, call.String(1))));

            // ---- effects: wars and war goals
            t.SetMethod("declare_war_on", (ref ScriptCall call) =>
            {
                var b = call.Table(1);
                ushort target = TableCountry(b, "target").Id;
                string type = b.String("type", "annex_everything");
                if (DescribedOnCountry(ref call, "declare_war_on", (int)target, type)) return;
                ushort id = call.Self<CountryScope>().Id;
                if (id == 0 || target == 0 || id == target || gameState.Diplomacy.IsAtWar(id, target)) return;
                Hoi4Diplomacy.DeclareWar(id, target, type, why: "script");
            });
            t.SetMethod("create_wargoal", (ref ScriptCall call) =>
            {
                var b = call.Table(1);
                ushort target = TableCountry(b, "target").Id;
                string type = b.String("type", "take_state");
                if (DescribedOnCountry(ref call, "create_wargoal", (int)target, type)) return;
                Hoi4Diplomacy.AddWarGoal(call.Self<CountryScope>().Id, target, type);
            });
            t.SetMethod("remove_wargoal", (ref ScriptCall call) =>
            {
                var b = call.Table(1);
                ushort target = TableCountry(b, "target").Id;
                string type = b.String("type", "all");
                if (DescribedOnCountry(ref call, "remove_wargoal", (int)target, type)) return;
                Hoi4Diplomacy.RemoveWarGoal(call.Self<CountryScope>().Id, target, type);
            });
            t.SetMethod("add_to_war", (ref ScriptCall call) =>
            {
                // { targeted_alliance = X, enemy = Y }: join X's war against Y on X's side
                var b = call.Table(1);
                ushort ally = TableCountry(b, "targeted_alliance").Id, enemy = TableCountry(b, "enemy").Id;
                if (DescribedOnCountry(ref call, "add_to_war", (int)ally, (int)enemy)) return;
                ushort id = call.Self<CountryScope>().Id;
                foreach (var w in Hoi4Diplomacy.Wars)
                {
                    var enemies = w.EnemiesOf(ally);
                    if (enemies == null || !enemies.Contains(enemy)) continue;
                    Hoi4Diplomacy.JoinWar(w, id, w.Attackers.Contains(ally), "script");
                    break;
                }
            });
            t.SetMethod("white_peace", (ref ScriptCall call) =>
            {
                // white_peace(X) or { tag = X }
                ushort other = call[1].Kind == ScriptValueKind.Table ? TableCountry(call.Table(1), "tag").Id : CountryArg(ref call, 1).Id;
                if (DescribedOnCountry(ref call, "white_peace", (int)other)) return;
                if (other != 0) Hoi4Diplomacy.WhitePeace(call.Self<CountryScope>().Id, other);
            });

            // ---- effects: factions
            t.SetMethod("create_faction", (ref ScriptCall call) =>
            {
                string name = Hoi4DiplomacyRules.FactionNameText(call.String(1));
                if (DescribedOnCountry(ref call, "create_faction", name)) return;
                Hoi4Diplomacy.CreateFaction(call.Self<CountryScope>().Id, name);
            });
            t.SetMethod("create_faction_from_template", (ref ScriptCall call) =>
            {
                // a block (template = ..., name = ...) or the template alone (Japan's New Order in East Asia: 87
                // calls; read as a block, it got a generic name, "The $LEADER_COUNTRY$ Congress")
                var b = call.Table(1);
                string template = b.IsValid ? b.String("template") : call.String(1);
                string name = b.IsValid && b.Has("name") ? Hoi4DiplomacyRules.FactionNameText(b.String("name")) : null;
                string shown = name ?? Hoi4DiplomacyRules.TemplateName(template);
                if (DescribedOnCountry(ref call, "create_faction", shown)) return;
                var f = Hoi4Diplomacy.CreateFaction(call.Self<CountryScope>().Id, shown, template);
                if (f != null && name != null) Hoi4Diplomacy.SetFactionName(f, name);
            });
            t.SetMethod("add_to_faction", (ref ScriptCall call) =>
            {
                ushort other = CountryArg(ref call, 1).Id;
                if (DescribedOnCountry(ref call, "add_to_faction", (int)other)) return;
                var f = Hoi4Diplomacy.FactionOf(call.Self<CountryScope>().Id);
                if (f != null && other != 0) Hoi4Diplomacy.AddToFaction(f, other);
            });
            t.SetMethod("remove_from_faction", (ref ScriptCall call) =>
            {
                ushort other = CountryArg(ref call, 1).Id;
                if (DescribedOnCountry(ref call, "remove_from_faction", (int)other)) return;
                if (other != 0 && Hoi4Diplomacy.SameFaction(call.Self<CountryScope>().Id, other)) Hoi4Diplomacy.RemoveFromFaction(other);
            });
            t.SetMethod("leave_faction", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id;
                if (DescribedOnCountry(ref call, "remove_from_faction", (int)id)) return;
                Hoi4Diplomacy.RemoveFromFaction(id);
            });
            t.SetMethod("dismantle_faction", (ref ScriptCall call) =>
            {
                var f = Hoi4Diplomacy.FactionOf(call.Self<CountryScope>().Id);
                if (DescribedOnCountry(ref call, "dismantle_faction", f?.Name ?? "")) return;
                Hoi4Diplomacy.DismantleFaction(f);
            });
            t.SetMethod("set_faction_name", (ref ScriptCall call) =>
            {
                var f = Hoi4Diplomacy.FactionOf(call.Self<CountryScope>().Id);
                string name = Hoi4DiplomacyRules.FactionNameText(call.String(1));
                if (DescribedOnCountry(ref call, "set_faction_name", f?.Name ?? "", name)) return;
                Hoi4Diplomacy.SetFactionName(f, name);
            });
            t.SetMethod("set_faction_leader", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id;
                var f = Hoi4Diplomacy.FactionOf(id);
                if (DescribedOnCountry(ref call, "set_faction_leader", f?.Name ?? "")) return;
                Hoi4Diplomacy.SetLeader(f, id);
            });

            // ---- effects: subjects
            t.SetMethod("puppet", (ref ScriptCall call) =>
            {
                // puppet(X) or { target = X, end_wars = ... }
                ushort other = call[1].Kind == ScriptValueKind.Table ? TableCountry(call.Table(1), "target").Id : CountryArg(ref call, 1).Id;
                if (DescribedOnCountry(ref call, "puppet", (int)other)) return;
                if (other != 0) Hoi4Diplomacy.MakeSubject(call.Self<CountryScope>().Id, other, null, FP.Zero);
            });
            t.SetMethod("set_autonomy", (ref ScriptCall call) =>
            {
                var b = call.Table(1);
                ushort other = TableCountry(b, "target").Id;
                string level = b.String("autonomy_state") ?? b.String("autonomous_state");
                if (DescribedOnCountry(ref call, "set_autonomy", (int)other, level)) return;
                if (other != 0) Hoi4Diplomacy.SetAutonomy(call.Self<CountryScope>().Id, other, level, FP.FromDouble(b.Number("freedom_level")));
            });
            t.SetMethod("end_puppet", (ref ScriptCall call) =>
            {
                ushort other = CountryArg(ref call, 1).Id;
                if (DescribedOnCountry(ref call, "end_puppet", (int)other)) return;
                if (other != 0 && Hoi4Diplomacy.OverlordOf(other) == call.Self<CountryScope>().Id) Hoi4Diplomacy.Release(other);
            });
            t.SetMethod("annex_country", (ref ScriptCall call) =>
            {
                ushort other = TableCountry(call.Table(1), "target").Id;
                if (DescribedOnCountry(ref call, "annex_country", (int)other)) return;
                if (other != 0) Hoi4Diplomacy.Annex(call.Self<CountryScope>().Id, other);
            });

            // ---- effects: guarantees, pacts, access
            t.SetMethod("give_guarantee", (ref ScriptCall call) =>
            {
                ushort other = CountryArg(ref call, 1).Id;
                if (DescribedOnCountry(ref call, "give_guarantee", (int)other)) return;
                Hoi4Diplomacy.Guarantee(call.Self<CountryScope>().Id, other);
            });
            t.SetMethod("give_military_access", (ref ScriptCall call) =>
            {
                ushort other = CountryArg(ref call, 1).Id;
                if (DescribedOnCountry(ref call, "give_military_access", (int)other)) return;
                Hoi4Diplomacy.GiveAccess(call.Self<CountryScope>().Id, other);
            });
            t.SetMethod("diplomatic_relation", (ref ScriptCall call) =>
            {
                // { country = X, relation = "non_aggression_pact" | "guarantee" | "military_access", active = true }
                if (Silent) return;
                var b = call.Table(1);
                ushort id = call.Self<CountryScope>().Id, other = TableCountry(b, "country").Id;
                bool active = !b.Has("active") || b.Bool("active", true);
                switch ((b.String("relation") ?? "").ToLowerInvariant())
                {
                    case "non_aggression_pact":
                        if (active) Hoi4Diplomacy.SignPact(id, other); else Hoi4Diplomacy.BreakPact(id, other);
                        break;
                    case "guarantee":
                        if (active) Hoi4Diplomacy.Guarantee(id, other); else Hoi4Diplomacy.RevokeGuarantee(id, other);
                        break;
                    case "military_access":
                        if (active) Hoi4Diplomacy.GiveAccess(id, other); else Hoi4Diplomacy.RevokeAccess(id, other);
                        break;
                }
            });
            t.SetMethod("set_rule", (ref ScriptCall call) =>
            {
                if (Silent) return;
                var b = call.Table(1);
                var names = new List<string>();
                b.FieldNames(names);
                ushort id = call.Self<CountryScope>().Id;
                foreach (string n in names) Hoi4Diplomacy.SetRule(id, n, b.Bool(n));
            });

            // ---- cosmetic tags (Hoi4Cosmetic): the name, flag and colour a country goes by
            t.SetMethod("has_cosmetic_tag", (ref ScriptCall call) =>
                call.Return(Hoi4.Modifiers.Hoi4Cosmetic.Has(call.Self<CountryScope>().Id, call.String(1))));
            t.SetMethod("set_cosmetic_tag", (ref ScriptCall call) =>
            {
                string cos = call.String(1);
                if (DescribedOnCountry(ref call, "set_cosmetic_tag", cos)) return;
                Hoi4.Modifiers.Hoi4Cosmetic.Set(call.Self<CountryScope>().Id, cos);
            });
            // ---- the capital (Hoi4Capitals): set_capital = { state = X remember_old_capital = ... }
            t.SetMethod("set_capital", (ref ScriptCall call) =>
            {
                var v = call[1];
                int s = v.Kind == ScriptValueKind.Table
                    ? call.Table(1)["state"].Object<StateScope>()?.Id ?? (int)call.Table(1).Number("state", -1)
                    : StateArg(ref call, 1);
                if (DescribedOnCountry(ref call, "set_capital", s)) return;
                if (s > 0) Hoi4.Map.Hoi4Capitals.SetState(gameState, call.Self<CountryScope>().Tag, s);
            });
            t.SetMethod("drop_cosmetic_tag", (ref ScriptCall call) =>
            {
                if (Silent) return;   // HOI4 lists nothing for it
                Hoi4.Modifiers.Hoi4Cosmetic.Drop(call.Self<CountryScope>().Id);
            });

            // ---- effects: opinion
            t.SetMethod("add_opinion_modifier", (ref ScriptCall call) =>
            {
                var b = call.Table(1);
                ushort other = TableCountry(b, "target").Id;
                if (DescribedOnCountry(ref call, "add_opinion_modifier", (int)other, b.String("modifier"))) return;
                Hoi4Diplomacy.AddOpinion(call.Self<CountryScope>().Id, other, b.String("modifier"));
            });
            t.SetMethod("reverse_add_opinion_modifier", (ref ScriptCall call) =>
            {
                var b = call.Table(1);
                ushort other = TableCountry(b, "target").Id;
                if (DescribedOnCountry(ref call, "reverse_add_opinion_modifier", (int)other, b.String("modifier"))) return;
                Hoi4Diplomacy.AddOpinion(other, call.Self<CountryScope>().Id, b.String("modifier"));
            });
            t.SetMethod("remove_opinion_modifier", (ref ScriptCall call) =>
            {
                var b = call.Table(1);
                ushort other = TableCountry(b, "target").Id;
                if (DescribedOnCountry(ref call, "remove_opinion_modifier", (int)other, b.String("modifier"))) return;
                Hoi4Diplomacy.RemoveOpinion(call.Self<CountryScope>().Id, other, b.String("modifier"));
            });
        }

        /// <summary>A country in a block (target = X): a country object or a tag; no country otherwise.</summary>
        static CountryScope TableCountry(ScriptTable b, string key)
        {
            if (!b.IsValid) return noCountry;
            var v = b[key];
            if (v.Kind == ScriptValueKind.Object) return v.Object<CountryScope>() ?? noCountry;
            return Country(v.String);
        }

        static CountryScope CountryOrNone(ushort id) => id != 0 ? Country(id) : noCountry;
    }
}
