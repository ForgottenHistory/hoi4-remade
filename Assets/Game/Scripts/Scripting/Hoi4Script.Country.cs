using System.Collections.Generic;
using Hoi4.Construction;
using Hoi4.Map;
using Hoi4.Modifiers;
using Hoi4.Research;
using Hoi4.Units;
using Scripting;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: what scripts can ask of and do to a country (the methods of `c`). See Hoi4Script for the conventions.
    /// Triggers:
    /// - Who: is_tag, is_original_tag (same as is_tag: no country changes tag yet), exists, has_government (the
    ///   ruling ideology, Hoi4Politics), party popularity as democratic / communism / fascism / neutrality
    ///   (op, share).
    /// - World tension (Hoi4WorldTension): threat (op, share), has_added_tension_amount (op, percent points).
    /// - What it has: has_idea, has_tech, has_flag, has_political_power, has_stability, has_war_support,
    ///   has_army_experience (and navy, air), num_of_factories (civilian
    ///   + military + dockyards) and each kind alone, num_of_controlled_states, amount_research_slots,
    ///   original_research_slots.
    /// - Diplomacy: has_war, has_war_with, has_war_together_with (a shared enemy), has_war_with_major,
    ///   is_ally_with (a faction member or subject), is_neighbor_of, has_non_aggression_pact_with, has_guaranteed,
    ///   is_guaranteed_by, gives_military_access_to, has_military_access_to; has_naval_control and
    ///   has_enemy_naval_control (a strategic region: Hoi4Navy.Dominance). Factions, subjects, war goals, the
    ///   kinds of war and opinion: Hoi4Script.Diplomacy.cs.
    /// - Standing: is_major (as the research AI counts majors), is_ai, surrender_progress, has_manpower.
    /// - Land: owns_state, controls_state (most of its provinces), has_full_control_of_state (every province),
    ///   controls_province; core states through any_/all_/random_core_state and core_states().
    /// - Its states and other countries, with a filter function: any_ / all_ owned_state, controlled_state,
    ///   neighbor_country, other_country, enemy_country, allied_country.
    /// Scopes and lists: capital() (a state), owned_states(), controlled_states(), neighbor_countries(),
    /// other_countries(), enemy_countries(), allied_countries(); random_owned_state, random_controlled_state,
    /// random_owned_controlled_state, random_neighbor_country, random_other_country (one passing the filter, or nil).
    /// Effects: add_popularity, set_politics (the ruling party), add_threat, add_named_threat, add_political_power, add_stability, add_war_support, add_army_experience (and navy, air: stored
    /// numbers nothing spends yet), add_tech_bonus (Hoi4Research's research bonuses), add_idea, remove_idea,
    /// swap_idea, add_research_slot, set_flag, clear_flag.
    /// Hoi4Focus adds has_completed_focus, focus_progress and complete_national_focus.
    /// Not here yet (reported as missing when a script calls them): doctrine cost reductions, rules, events, and the rest of HOI4's vocabulary.
    /// </summary>
    public static partial class Hoi4Script
    {
        static void CountryBindings(ScriptType t)
        {
            // ---- who
            // (the triggers C# also answers from a trigger's tree share their function: Hoi4Script.Trigger.cs)
            t.SetMethod("is_tag", (ref ScriptCall call) => call.Return(IsTag(call.Self<CountryScope>().Id, CountryArg(ref call, 1).Id)));
            // ---- territory: claims, cores, states changing hands (Hoi4Territory) ----
            t.SetMethod("add_state_claim", (ref ScriptCall call) =>
            {
                int s = StateArg(ref call, 1);
                if (DescribedOnCountry(ref call, "add_state_claim", s)) return;
                Hoi4.War.Hoi4Territory.AddClaim(s, call.Self<CountryScope>().Tag);
            });
            t.SetMethod("remove_state_claim", (ref ScriptCall call) =>
            {
                int s = StateArg(ref call, 1);
                if (DescribedOnCountry(ref call, "remove_state_claim", s)) return;
                Hoi4.War.Hoi4Territory.RemoveClaim(s, call.Self<CountryScope>().Tag);
            });
            t.SetMethod("add_state_core", (ref ScriptCall call) =>
            {
                int s = StateArg(ref call, 1);
                if (DescribedOnCountry(ref call, "add_state_core", s)) return;
                Hoi4.War.Hoi4Territory.AddCore(s, call.Self<CountryScope>().Tag);
            });
            t.SetMethod("remove_state_core", (ref ScriptCall call) =>
            {
                int s = StateArg(ref call, 1);
                if (DescribedOnCountry(ref call, "remove_state_core", s)) return;
                Hoi4.War.Hoi4Territory.RemoveCore(s, call.Self<CountryScope>().Tag);
            });
            t.SetMethod("transfer_state", (ref ScriptCall call) =>
            {
                int s = StateArg(ref call, 1);
                if (DescribedOnCountry(ref call, "transfer_state", s)) return;
                Hoi4.War.Hoi4Territory.TransferState(gameState, s, call.Self<CountryScope>().Id, "script");
            });
            // the AI's weights for other countries: quiet until the AI reads strategies (Docs/germany-playable.md)
            t.SetMethod("add_ai_strategy", (ref ScriptCall call) => { });
            // the men in the country's divisions (has_army_manpower = { size > 849999 })
            t.SetMethod("has_army_manpower", (ref ScriptCall call) =>
            {
                var size = call.Table(1).Table("size");
                double men = ArmyManpower(call.Self<CountryScope>().Id);
                call.Return(size.IsValid ? Compare(size[1].String ?? "=", men, size[2].Number())
                                         : Compare(">=", men, call.Table(1).Number("size")));
            });
            // countries whose original tag is the one given: that country and the civil wars' revolters split from
            // it (all_: true when none exists)
            t.SetMethod("any_country_with_original_tag", (ref ScriptCall call) =>
                call.Return(Any(ref call, WithOriginalTag(call.Table(2).String("original_tag_to_check")), call.Function(1))));
            t.SetMethod("all_country_with_original_tag", (ref ScriptCall call) =>
                call.Return(Any(ref call, WithOriginalTag(call.Table(2).String("original_tag_to_check")), call.Function(1), all: true)));
            t.SetMethod("exists", (ref ScriptCall call) => call.Return(ExistsNow(call.Self<CountryScope>().Id) == call.Bool(1)));
            // an ideology ("fascism"), or a country (ROOT, a tag): the same government as it, as HOI4 reads it
            t.SetMethod("has_government", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id;
                string arg = call[1].Kind == ScriptValueKind.Object ? null : call.String(1);
                if (arg != null && System.Array.IndexOf(Hoi4Politics.Ideologies, arg) >= 0) { call.Return(Hoi4Politics.Ruling(id) == arg); return; }
                call.Return(SameGovernment(id, CountryArg(ref call, 1).Id));
            });
            // party popularity: c:fascism(">", 0.5)
            foreach (string ideology in Hoi4Politics.Ideologies)
            {
                string name = ideology;
                t.SetMethod(name, (ref ScriptCall call) =>
                    call.Return(Compare(ref call, 1, Hoi4Politics.Popularity(call.Self<CountryScope>().Id, name).ToDouble())));
            }
            // world tension: the share 0..1, and what this country has caused in percent points
            t.SetMethod("threat", (ref ScriptCall call) => call.Return(Compare(ref call, 1, Hoi4.War.Hoi4WorldTension.Share.ToDouble())));
            t.SetMethod("has_added_tension_amount", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, Hoi4.War.Hoi4WorldTension.GeneratedBy(call.Self<CountryScope>().Id).ToDouble())));

            // ---- what it has
            t.SetMethod("has_idea", (ref ScriptCall call) => call.Return(Hoi4Modifiers.HasIdea(call.Self<CountryScope>().Id, call.String(1))));
            t.SetMethod("has_tech", (ref ScriptCall call) => call.Return(HasTech(call.Self<CountryScope>().Id, call.String(1))));
            t.SetMethod("has_flag", (ref ScriptCall call) =>
            {
                // has_country_flag = name, or { flag = name, value, days } (Hoi4Script.Flags.cs)
                flags.TryGetValue(call.Self<CountryScope>().Id, out var set);
                call.Return(HasFlag(set, ref call, 1));
            });
            t.SetMethod("has_political_power", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, Hoi4PoliticalPower.Of(call.Self<CountryScope>().Id).ToDouble())));
            t.SetMethod("has_stability", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, Hoi4Stability.Stability(call.Self<CountryScope>().Id).ToDouble())));
            t.SetMethod("has_war_support", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, Hoi4Stability.WarSupport(call.Self<CountryScope>().Id).ToDouble())));
            Experience(t, "army", Hoi4Experience.Kind.Army);
            Experience(t, "navy", Hoi4Experience.Kind.Navy);
            Experience(t, "air", Hoi4Experience.Kind.Air);
            t.SetMethod("num_of_factories", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id;
                call.Return(Compare(ref call, 1, Civilian(id) + Military(id) + Dockyards(id)));
            });
            t.SetMethod("num_of_civilian_factories", (ref ScriptCall call) => call.Return(Compare(ref call, 1, Civilian(call.Self<CountryScope>().Id))));
            t.SetMethod("num_of_military_factories", (ref ScriptCall call) => call.Return(Compare(ref call, 1, Military(call.Self<CountryScope>().Id))));
            t.SetMethod("num_of_naval_factories", (ref ScriptCall call) => call.Return(Compare(ref call, 1, Dockyards(call.Self<CountryScope>().Id))));
            t.SetMethod("num_of_controlled_states", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, ControlledStates(call.Self<CountryScope>().Id).Count)));
            t.SetMethod("amount_research_slots", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, Hoi4Research.Instance != null ? Hoi4Research.Instance.Slots(call.Self<CountryScope>().Id).Count : 0)));
            t.SetMethod("original_research_slots", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, Hoi4Research.Instance != null ? Hoi4Research.Instance.StartSlots(call.Self<CountryScope>().Id) : 0)));

            // ---- diplomacy
            t.SetMethod("has_war", (ref ScriptCall call) => call.Return(AtWar(call.Self<CountryScope>().Id) == call.Bool(1)));
            t.SetMethod("has_war_with", (ref ScriptCall call) => call.Return(AtWarWith(call.Self<CountryScope>().Id, CountryArg(ref call, 1).Id)));
            // naval dominance (Hoi4Navy.Dominance): has_naval_control = REGION, has_enemy_naval_control = REGION
            t.SetMethod("has_naval_control", (ref ScriptCall call) =>
            {
                var navy = Hoi4.Navy.Hoi4Navy.Instance;
                call.Return(navy != null && navy.HasNavalControl(call.Self<CountryScope>().Id, (int)call.Number(1)));
            });
            t.SetMethod("has_enemy_naval_control", (ref ScriptCall call) =>
            {
                var navy = Hoi4.Navy.Hoi4Navy.Instance;
                call.Return(navy != null && navy.EnemyControls(call.Self<CountryScope>().Id, (int)call.Number(1)));
            });
            t.SetMethod("is_ally_with", (ref ScriptCall call) =>
            {
                call.Return(Allied(call.Self<CountryScope>().Id, CountryArg(ref call, 1).Id));
            });
            t.SetMethod("is_neighbor_of", (ref ScriptCall call) =>
                call.Return(Neighbours(call.Self<CountryScope>().Id).Contains(CountryArg(ref call, 1))));
            t.SetMethod("has_non_aggression_pact_with", (ref ScriptCall call) => call.Return(NonAggressionPact(call.Self<CountryScope>().Id, CountryArg(ref call, 1).Id)));
            t.SetMethod("has_guaranteed", (ref ScriptCall call) => call.Return(Pact(ref call, (d, a, b) => d.IsGuaranteeing(a, b))));
            t.SetMethod("is_guaranteed_by", (ref ScriptCall call) => call.Return(Pact(ref call, (d, a, b) => d.IsGuaranteeing(b, a))));
            t.SetMethod("gives_military_access_to", (ref ScriptCall call) => call.Return(Pact(ref call, (d, a, b) => d.HasMilitaryAccess(a, b))));
            t.SetMethod("has_military_access_to", (ref ScriptCall call) => call.Return(Pact(ref call, (d, a, b) => d.HasMilitaryAccess(b, a))));
            t.SetMethod("has_war_together_with", (ref ScriptCall call) =>
            {
                // both at war with the same country
                ushort other = CountryArg(ref call, 1).Id;
                bool together = false;
                if (other != 0 && gameState.Diplomacy != null)
                    foreach (ushort enemy in gameState.Diplomacy.GetEnemies(call.Self<CountryScope>().Id))
                        if (gameState.Diplomacy.IsAtWar(other, enemy)) { together = true; break; }
                call.Return(together);
            });
            t.SetMethod("has_war_with_major", (ref ScriptCall call) =>
            {
                bool any = false;
                if (gameState.Diplomacy != null)
                    foreach (ushort enemy in gameState.Diplomacy.GetEnemies(call.Self<CountryScope>().Id))
                        if (Hoi4ResearchAI.IsMajor(enemy)) { any = true; break; }
                call.Return(any == call.Bool(1));
            });
            t.SetMethod("is_major", (ref ScriptCall call) => call.Return(Hoi4ResearchAI.IsMajor(call.Self<CountryScope>().Id) == call.Bool(1)));
            t.SetMethod("is_ai", (ref ScriptCall call) => call.Return(IsAI(call.Self<CountryScope>().Id) == call.Bool(1)));
            t.SetMethod("surrender_progress", (ref ScriptCall call) => call.Return(Compare(ref call, 1, Surrender(call.Self<CountryScope>().Id))));
            t.SetMethod("has_manpower", (ref ScriptCall call) =>
            {
                var pools = Hoi4Manpower.Instance;
                call.Return(Compare(ref call, 1, pools != null && pools.IsReady ? pools.Available(call.Self<CountryScope>().Id).ToDouble() : 0));
            });
            // the manpower pool per military factory: HOI4's AI weights for conscription and economy laws turn on it
            // (more conscription below ~800, war economy above 1000), so without it no AI ever changed those laws
            t.SetMethod("manpower_per_military_factory", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, ManpowerPerMilitaryFactory(call.Self<CountryScope>().Id))));

            // ---- land
            t.SetMethod("owns_state", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id;
                call.Return(id != 0 && StateOwner(StateArg(ref call, 1)) == id);
            });
            t.SetMethod("controls_state", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id;
                call.Return(id != 0 && StateController(StateArg(ref call, 1)) == id);
            });
            t.SetMethod("has_full_control_of_state", (ref ScriptCall call) =>
                call.Return(FullyControls(call.Self<CountryScope>().Id, StateArg(ref call, 1))));
            t.SetMethod("controls_province", (ref ScriptCall call) =>
            {
                ushort id = call.Self<CountryScope>().Id;
                int province = (int)call.Number(1, -1);
                Hoi4.Units.Hoi4Occupation.Snapshot(gameState, 0, out var ctrl, out _);
                call.Return(id != 0 && province > 0 && province < ctrl.Length && ctrl[province] == id);
            });
            Iterators(t, "core_state", Cores);

            // ---- its states and other countries
            t.SetMethod("capital", (ref ScriptCall call) =>
                call.Return(StateOrNone(Hoi4Regions.State(Hoi4.Map.Hoi4Capitals.Of(call.Self<CountryScope>().Tag)))));
            Iterators(t, "owned_state", id => OwnedStates(id));
            Iterators(t, "controlled_state", id => ControlledStates(id));
            Iterators(t, "owned_controlled_state", OwnedAndControlled);
            Iterators(t, "neighbor_country", id => Neighbours(id));
            Iterators(t, "other_country", Others);
            Iterators(t, "enemy_country", id => Related(id, enemies: true));
            Iterators(t, "allied_country", id => Related(id, enemies: false));
            Iterators(t, "subject_country", id =>
            {
                var list = new List<CountryScope>();
                foreach (ushort s in Hoi4.Diplomacy.Hoi4Diplomacy.SubjectsOf(id)) if (Exists(s)) list.Add(Country(s));
                return list;
            });

            // ---- effects
            // each starts with its describe-mode check (Hoi4Script.Describe.cs): in a description it only records itself
            t.SetMethod("add_political_power", (ref ScriptCall call) =>
            {
                if (DescribedOnCountry(ref call, "add_political_power", call.Number(1))) return;
                Hoi4PoliticalPower.Add(call.Self<CountryScope>().Id, FP.FromDouble(call.Number(1)));
            });
            // add_popularity(ideology, amount); the ideology may be a country (HOI4's ideology = ROOT: its ruling one)
            t.SetMethod("add_popularity", (ref ScriptCall call) =>
            {
                string ideology = call[1].Kind == ScriptValueKind.Object ? Hoi4Politics.Ruling(CountryArg(ref call, 1).Id) : call.String(1);
                if (DescribedOnCountry(ref call, "add_popularity", ideology, call.Number(2))) return;
                Hoi4Politics.AddPopularity(call.Self<CountryScope>().Id, ideology, FP.FromDouble(call.Number(2)));
            });
            t.SetMethod("set_politics", (ref ScriptCall call) =>
            {
                if (DescribedOnCountry(ref call, "set_politics", call.Table(1).String("ruling_party"))) return;
                Hoi4Politics.SetRuling(call.Self<CountryScope>().Id, call.Table(1).String("ruling_party"));
            });
            t.SetMethod("add_threat", (ref ScriptCall call) =>
            {
                if (DescribedOnCountry(ref call, "add_threat", call.Number(1))) return;
                Hoi4.War.Hoi4WorldTension.Add(call.Self<CountryScope>().Id, FP.FromDouble(call.Number(1)), "script");
            });
            t.SetMethod("add_named_threat", (ref ScriptCall call) =>
            {
                var b = call.Table(1);
                if (DescribedOnCountry(ref call, "add_threat", b.Number("threat"))) return;
                Hoi4.War.Hoi4WorldTension.Add(call.Self<CountryScope>().Id, FP.FromDouble(b.Number("threat")), b.String("name", "script"));
            });
            t.SetMethod("add_stability", (ref ScriptCall call) =>
            {
                if (DescribedOnCountry(ref call, "add_stability", call.Number(1))) return;
                Hoi4Stability.AddStability(call.Self<CountryScope>().Id, FP.FromDouble(call.Number(1)));
            });
            t.SetMethod("add_war_support", (ref ScriptCall call) =>
            {
                if (DescribedOnCountry(ref call, "add_war_support", call.Number(1))) return;
                Hoi4Stability.AddWarSupport(call.Self<CountryScope>().Id, FP.FromDouble(call.Number(1)));
            });
            t.SetMethod("add_tech_bonus", (ref ScriptCall call) =>
            {
                // { name, bonus, uses, ahead_reduction, categories = { ... }, technologies = { ... } }
                var b = call.Table(1);
                if (DescribedOnCountry(ref call, "add_tech_bonus", b.Number("bonus"), b.Number("ahead_reduction"), (int)b.Number("uses", 1),
                                       Strings(b.Table("categories")), Strings(b.Table("technologies")))) return;
                var research = Hoi4Research.Instance;
                if (!b.IsValid || research == null) return;
                research.AddBonus(call.Self<CountryScope>().Id, b.String("name"), FP.FromDouble(b.Number("bonus")),
                                  FP.FromDouble(b.Number("ahead_reduction")), (int)b.Number("uses", 1),
                                  Strings(b.Table("categories")), Strings(b.Table("technologies")));
            });
            t.SetMethod("add_idea", (ref ScriptCall call) =>
            {
                // add_timed_idea comes as add_idea(idea, { days = 60 }): described with its days
                double days = call[2].Kind == ScriptValueKind.Table ? NumberOf(call.Self<CountryScope>().Id, call.Table(2), "days") : 0;
                if (days > 0 ? DescribedOnCountry(ref call, "add_timed_idea", call.String(1), days)
                             : DescribedOnCountry(ref call, "add_idea", call.String(1))) return;
                GiveIdea(call.Self<CountryScope>().Id, call.String(1), days);   // a timed one runs out (SimulateIdeasDay)
            });
            t.SetMethod("remove_idea", (ref ScriptCall call) =>
            {
                if (DescribedOnCountry(ref call, "remove_idea", call.String(1))) return;
                TakeIdea(call.Self<CountryScope>().Id, call.String(1));
            });
            t.SetMethod("swap_idea", (ref ScriptCall call) =>
            {
                if (DescribedOnCountry(ref call, "swap_idea", call.String(1), call.String(2))) return;
                ushort id = call.Self<CountryScope>().Id;
                TakeIdea(id, call.String(1));
                GiveIdea(id, call.String(2), 0);
            });
            // tooltip only (HOI4 lists them, nothing happens): the decision or category a script unlocks by other means,
            // a mission it activates; the others are only shown in HOI4 and list nothing here yet
            t.SetMethod("unlock_decision_tooltip", (ref ScriptCall call) =>
            {
                string id = call[1].Kind == ScriptValueKind.Table ? call.Table(1).String("decision") : call.String(1);
                DescribedOnCountry(ref call, "unlock_decision", id);
                call.Return(true);
            });
            t.SetMethod("activate_mission_tooltip", (ref ScriptCall call) =>
            {
                DescribedOnCountry(ref call, "unlock_decision", call.String(1));
                call.Return(true);
            });
            t.SetMethod("unlock_decision_category_tooltip", (ref ScriptCall call) =>
            {
                DescribedOnCountry(ref call, "unlock_decision_category", call.String(1));
                call.Return(true);
            });
            t.SetMethod("show_unit_leaders_tooltip", (ref ScriptCall call) => call.Return(true));
            t.SetMethod("event_option_tooltip", (ref ScriptCall call) => call.Return(true));
            t.SetMethod("mark_focus_tree_layout_dirty", (ref ScriptCall call) => call.Return(true));
            // tooltip only: lists an idea in a description, does nothing
            t.SetMethod("show_ideas_tooltip", (ref ScriptCall call) => DescribedOnCountry(ref call, "show_idea", call.String(1)));
            t.SetMethod("add_research_slot", (ref ScriptCall call) =>
            {
                if (DescribedOnCountry(ref call, "add_research_slot", (int)call.Number(1))) return;
                Hoi4Research.Instance?.AddSlots(call.Self<CountryScope>().Id, (int)call.Number(1));
            });
            t.SetMethod("set_flag", (ref ScriptCall call) =>
            {
                if (Silent) return;
                ushort id = call.Self<CountryScope>().Id;
                if (id != 0) SetFlag(Flags(id), ref call, 1);
            });
            t.SetMethod("clear_flag", (ref ScriptCall call) =>
            {
                if (Silent) return;
                if (flags.TryGetValue(call.Self<CountryScope>().Id, out var set) && call.String(1) != null) set.Remove(call.String(1));
            });
        }

        /// <summary>add_X_experience(amount) and has_X_experience(op, value) for army, navy or air.</summary>
        static void Experience(ScriptType t, string name, Hoi4Experience.Kind kind)
        {
            t.SetMethod($"add_{name}_experience", (ref ScriptCall call) =>
                Hoi4Experience.Add(call.Self<CountryScope>().Id, kind, FP.FromDouble(call.Number(1))));
            t.SetMethod($"has_{name}_experience", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 1, Hoi4Experience.Of(call.Self<CountryScope>().Id, kind).ToDouble())));
        }

        /// <summary>The existing countries of an original tag: its country and the civil wars' revolters from it.</summary>
        static List<CountryScope> WithOriginalTag(string tag)
        {
            var list = new List<CountryScope>();
            foreach (ushort id in Hoi4.Diplomacy.Hoi4CivilWars.WithOriginal(Country(tag).Id))
                if (Exists(id)) list.Add(Country(id));
            return list;
        }

        /// <summary>A Lua list of strings.</summary>
        static List<string> Strings(ScriptTable list)
        {
            var items = new List<string>();
            for (int i = 1; i <= list.Length; i++) if (list[i].String != null) items.Add(list[i].String);
            return items;
        }

        /// <summary>The four forms of one HOI4 iterator over a country's states or countries: any_X(filter),
        /// all_X(filter), random_X(filter) and the list Xs() that every_X loops over.</summary>
        static void Iterators<T>(ScriptType t, string what, System.Func<ushort, List<T>> of) where T : ScriptObject
        {
            // the same items for trigger trees (Hoi4Trigger): countries and states (not characters)
            if (typeof(T) == typeof(CountryScope) || typeof(T) == typeof(StateScope)) countryIterators[what] = id => of(id);
            t.SetMethod("any_" + what, (ref ScriptCall call) =>
                call.Return(Any(ref call, of(call.Self<CountryScope>().Id), call.Function(1))));
            t.SetMethod("all_" + what, (ref ScriptCall call) =>
                call.Return(Any(ref call, of(call.Self<CountryScope>().Id), call.Function(1), all: true)));
            t.SetMethod("random_" + what, (ref ScriptCall call) =>
                call.Return(Pick(ref call, of(call.Self<CountryScope>().Id), call.Function(1))));
            string list = what.EndsWith("y") ? what.Substring(0, what.Length - 1) + "ies" : what + "s";
            t.SetMethod(list, (ref ScriptCall call) => call.ReturnList(of(call.Self<CountryScope>().Id)));
        }

        /// <summary>A two-country diplomacy question about this country (a) and the argument (b).</summary>
        static bool Allied(ushort id, ushort other) =>
            id != 0 && other != 0 && id != other && gameState.Diplomacy != null && gameState.Diplomacy.AreAllied(id, other);

        static bool NonAggressionPact(ushort id, ushort other) =>
            id != 0 && other != 0 && gameState.Diplomacy != null && gameState.Diplomacy.HasNonAggressionPact(id, other);

        /// <summary>The state's region (strategic region), from its first province.</summary>
        static bool InRegion(int state, int region)
        {
            foreach (ushort p in Hoi4Regions.ProvincesOf(state)) return Hoi4Regions.Region(p) == region;
            return false;
        }

        static double CommandPowerOf(ushort country) => Hoi4.Modifiers.Hoi4CommandPower.Of(country).ToDouble();

        static bool Pact(ref ScriptCall call, System.Func<Core.Diplomacy.DiplomacySystem, ushort, ushort, bool> ask)
        {
            ushort id = call.Self<CountryScope>().Id, other = CountryArg(ref call, 1).Id;
            return id != 0 && other != 0 && gameState.Diplomacy != null && ask(gameState.Diplomacy, id, other);
        }

        static double Surrender(ushort country)
        {
            var war = Hoi4.War.Hoi4War.Instance;
            return war != null && war.IsReady && country != 0 ? war.SurrenderProgress(country).ToDouble() : 0;
        }

        /// <summary>The states the country has a core on (at the start: cores don't change yet), by id.</summary>
        static List<StateScope> Cores(ushort country)
        {
            var list = new List<StateScope>();
            string tag = Country(country).Tag;
            if (string.IsNullOrEmpty(tag)) return list;
            foreach (var s in AllStates())
            {
                var info = Hoi4StateData.Get(s.Id);
                if (info != null && info.Cores.Contains(tag)) list.Add(s);
            }
            return list;
        }

        static double ArmyManpower(ushort country)
        {
            var divisions = Hoi4Divisions.Instance;
            if (divisions == null || country == 0) return 0;
            double men = 0;
            foreach (var p in divisions.All)
                if (gameState.Units.HasUnit(p.Key) && gameState.Units.GetUnit(p.Key).countryID == country) men += p.Value.Men.ToDouble();
            return men;
        }

        static int Civilian(ushort country) => Hoi4Construction.Instance != null ? Hoi4Construction.Instance.Civilian(country) : 0;

        static int Military(ushort country) => Hoi4Construction.Instance != null ? Hoi4Construction.Instance.Military(country) : 0;

        /// <summary>manpower_per_military_factory: the manpower pool over the military factories (at least one).</summary>
        static double ManpowerPerMilitaryFactory(ushort country)
        {
            var pools = Hoi4Manpower.Instance;
            double men = pools != null && pools.IsReady ? pools.Available(country).ToDouble() : 0;
            return men / System.Math.Max(1, Military(country));
        }

        static int Dockyards(ushort country)
        {
            int n = 0;
            if (country != 0 && Hoi4Buildings.Available)
                foreach (var kv in Hoi4Buildings.Users(gameState))
                    if (kv.Value == country) n += Hoi4Buildings.Level(kv.Key, "dockyard");
            return n;
        }

        static List<StateScope> OwnedAndControlled(ushort country)
        {
            var list = new List<StateScope>();
            foreach (var s in OwnedStates(country)) if (StateController(s.Id) == country) list.Add(s);
            return list;
        }

        static List<CountryScope> Others(ushort country)
        {
            var list = new List<CountryScope>();
            foreach (var c in Existing()) if (c.Id != country) list.Add(c);
            return list;
        }

        static List<CountryScope> Related(ushort country, bool enemies)
        {
            var list = new List<CountryScope>();
            var diplomacy = gameState.Diplomacy;
            if (diplomacy == null || country == 0) return list;
            var ids = new List<ushort>(enemies ? diplomacy.GetEnemies(country) : diplomacy.GetAllies(country));
            ids.Sort();     // the engine's order is not promised: scripts loop in id order
            foreach (ushort id in ids) if (countries.TryGetValue(id, out var scope)) list.Add(scope);
            return list;
        }
    }
}
