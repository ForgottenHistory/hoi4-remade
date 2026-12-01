using System.Collections.Generic;
using Core.Characters;
using Hoi4.Characters;
using Hoi4.Modifiers;
using Hoi4.UI;
using Hoi4.Units;
using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: HOI4's character triggers and effects (Hoi4Characters on the engine's CharacterSystem): on a country
    /// (has_country_leader, retire_character, promote_character, create_country_leader, activate_advisor,
    /// add_country_leader_trait...) and on a character (character("GER_erwin_rommel"):is_country_leader(),
    /// add_trait, set_nationality, the character flags...). A character argument may be its key, its object or a
    /// table's `character` field. Effects describe themselves (Hoi4EffectText words them).
    /// </summary>
    public static partial class Hoi4Script
    {
        static void CharacterBindings(ScriptType country, ScriptType character)
        {
            // the country's characters: any_character, all_character, random_character (Germany's focuses pick the
            // leader with it to swap their traits), and the list every_character loops over
            Iterators(country, "character", id =>
            {
                var list = new List<CharacterScope>();
                var cs = Hoi4Characters.System;
                if (cs != null && id != 0)
                    foreach (int ch in cs.Of(id)) if (cs.Key(ch) is string key) list.Add(Character(key));
                return list;
            });

            // ---- country: triggers ----
            country.SetMethod("has_country_leader", (ref ScriptCall call) =>
            {
                ushort c = call.Self<CountryScope>().Id;
                var t = call.Table(1);
                if (!t.IsValid) { call.Return(false); return; }
                bool rulingOnly = t.Bool("ruling_only", true);
                int leader = Hoi4Characters.Leader(c);
                if (t.Has("character"))
                {
                    int id = CharacterArg(t["character"]);
                    call.Return(id != 0 && (rulingOnly ? id == leader
                        : Hoi4Characters.CountryOf(id) == c && Hoi4Characters.LeaderRoleOf(id) != null && Hoi4Characters.System.IsAlive(id)));
                }
                else if (t.Has("name")) call.Return(leader != 0 && Hoi4Characters.Name(leader) == Hoi4Text.Get(t.String("name")));
                else if (t.Has("id")) call.Return(leader != 0 && Hoi4Characters.HasLeaderId(leader, (int)t.Number("id")));
                else call.Return(false);
            });
            country.SetMethod("has_character", (ref ScriptCall call) =>
            {
                int id = CharacterArg(call[1]);
                call.Return(id != 0 && Hoi4Characters.CountryOf(id) == call.Self<CountryScope>().Id && Hoi4Characters.System.IsAlive(id));
            });
            country.SetMethod("has_country_leader_ideology", (ref ScriptCall call) =>
            {
                var role = Hoi4Characters.LeaderRoleOf(Hoi4Characters.Leader(call.Self<CountryScope>().Id));
                call.Return(role != null && role.Ideology == call.String(1));
            });
            country.SetMethod("has_country_leader_with_trait", (ref ScriptCall call) =>
                call.Return(Hoi4Characters.HasTrait(Hoi4Characters.Leader(call.Self<CountryScope>().Id), call.String(1))));
            country.SetMethod("can_be_country_leader", (ref ScriptCall call) =>
            {
                int id = CharacterArg(call[1]);
                call.Return(id != 0 && Hoi4Characters.LeaderRoleOf(id) != null && Hoi4Characters.System.IsAlive(id));
            });

            // ---- country: effects ----
            country.SetMethod("retire_character", (ref ScriptCall call) =>
            {
                int id = CharacterArg(call[1]);
                if (DescribedOnCountry(ref call, "retire_character", Hoi4Characters.Key(id) ?? ArgText(call[1]))) return;
                Hoi4Characters.Remove(id, CharacterStatus.Retired);
            });
            country.SetMethod("recruit_character", (ref ScriptCall call) =>
            {
                int id = CharacterArg(call[1]);
                if (DescribedOnCountry(ref call, "recruit_character", Hoi4Characters.Key(id) ?? ArgText(call[1]))) return;
                Hoi4Characters.Recruit(call.Self<CountryScope>().Id, id);
            });
            country.SetMethod("promote_character", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                int id = CharacterArg(t.IsValid ? t["character"] : call[1]);
                string ideology = t.IsValid ? t.String("ideology") : null;
                if (DescribedOnCountry(ref call, "promote_character", Hoi4Characters.Key(id) ?? ArgText(call[1]))) return;
                Hoi4Characters.Promote(call.Self<CountryScope>().Id, id, ideology);
            });
            country.SetMethod("kill_country_leader", (ref ScriptCall call) =>
            {
                ushort c = call.Self<CountryScope>().Id;
                int leader = Hoi4Characters.Leader(c);
                if (DescribedOnCountry(ref call, "kill_country_leader", Hoi4Characters.Key(leader) ?? "")) return;
                Hoi4Characters.Remove(leader, CharacterStatus.Dead);
            });
            country.SetMethod("retire_country_leader", (ref ScriptCall call) =>
            {
                ushort c = call.Self<CountryScope>().Id;
                int leader = Hoi4Characters.Leader(c);
                if (DescribedOnCountry(ref call, "retire_country_leader", Hoi4Characters.Key(leader) ?? "")) return;
                Hoi4Characters.Remove(leader, CharacterStatus.Retired);
            });
            country.SetMethod("create_country_leader", (ref ScriptCall call) =>
            {
                var t = call.Table(1);
                string name = Hoi4Text.Get(t.String("name") ?? "");
                string ideology = t.String("ideology");
                if (DescribedOnCountry(ref call, "create_country_leader", name, ideology ?? "")) return;
                Hoi4Characters.CreateLeader(call.Self<CountryScope>().Id, name, ideology, Strings(t["traits"]));
            });
            country.SetMethod("add_country_leader_trait", (ref ScriptCall call) =>
            {
                int leader = Hoi4Characters.Leader(call.Self<CountryScope>().Id);
                if (DescribedOnCountry(ref call, "add_country_leader_trait", Hoi4Characters.Key(leader) ?? "", call.String(1))) return;
                Hoi4Characters.AddTrait(leader, call.String(1), LeaderRole);
            });
            country.SetMethod("remove_country_leader_trait", (ref ScriptCall call) =>
            {
                int leader = Hoi4Characters.Leader(call.Self<CountryScope>().Id);
                if (DescribedOnCountry(ref call, "remove_country_leader_trait", Hoi4Characters.Key(leader) ?? "", call.String(1))) return;
                Hoi4Characters.RemoveTrait(leader, call.String(1), LeaderRole);
            });
            country.SetMethod("set_country_leader_ideology", (ref ScriptCall call) =>
            {
                if (Silent) return;
                ushort c = call.Self<CountryScope>().Id;
                int leader = Hoi4Characters.Leader(c);
                if (leader != 0) Hoi4Characters.Promote(c, leader, call.String(1));
            });
            country.SetMethod("activate_advisor", (ref ScriptCall call) =>
            {
                int id = CharacterArg(call[1]);
                if (DescribedOnCountry(ref call, "activate_advisor", Hoi4Characters.Key(id) ?? ArgText(call[1]))) return;
                Hoi4Characters.Hire(call.Self<CountryScope>().Id, id, null);
            });
            country.SetMethod("deactivate_advisor", (ref ScriptCall call) =>
            {
                int id = CharacterArg(call[1]);
                if (DescribedOnCountry(ref call, "deactivate_advisor", Hoi4Characters.Key(id) ?? ArgText(call[1]))) return;
                Hoi4Characters.Fire(id);
            });
            country.SetMethod("set_character_name", (ref ScriptCall call) =>
            {
                if (Silent) return;
                var t = call.Table(1);
                Hoi4Characters.Rename(CharacterArg(t["character"]), Hoi4Text.Get(t.String("name") ?? ""));
            });
            country.SetMethod("set_portraits", (ref ScriptCall call) => { });   // portraits are per ideology for now
            // the role effects take the character in the table on a country, or are called on the character
            country.SetMethod("add_country_leader_role", (ref ScriptCall call) =>
                AddLeaderRole(ref call, CharacterArg(call.Table(1)["character"]), call.Self<CountryScope>().Id));
            country.SetMethod("remove_country_leader_role", (ref ScriptCall call) =>
                RemoveLeaderRole(ref call, CharacterArg(call.Table(1)["character"])));
            country.SetMethod("add_advisor_role", (ref ScriptCall call) =>
                AddAdvisorRole(ref call, CharacterArg(call.Table(1)["character"]), call.Self<CountryScope>().Id));
            country.SetMethod("remove_advisor_role", (ref ScriptCall call) =>
                RemoveAdvisorRole(ref call, CharacterArg(call.Table(1)["character"])));
            country.SetMethod("add_trait", (ref ScriptCall call) => AddTrait(ref call, CharacterArg(call.Table(1)["character"]), true));
            country.SetMethod("remove_trait", (ref ScriptCall call) => AddTrait(ref call, CharacterArg(call.Table(1)["character"]), false));

            // ---- character: triggers ----
            character.SetMethod("is_country_leader", (ref ScriptCall call) => call.Return(Hoi4Characters.IsLeader(Self(ref call)) == call.Bool(1)));
            // is_air_chief / is_army_chief / is_navy_chief: hired in that advisor slot
            character.SetMethod("is_air_chief", (ref ScriptCall call) => call.Return(Hoi4Characters.IsHired(Self(ref call), "air_chief") == call.Bool(1)));
            character.SetMethod("is_army_chief", (ref ScriptCall call) => call.Return(Hoi4Characters.IsHired(Self(ref call), "army_chief") == call.Bool(1)));
            character.SetMethod("is_navy_chief", (ref ScriptCall call) => call.Return(Hoi4Characters.IsHired(Self(ref call), "navy_chief") == call.Bool(1)));
            character.SetMethod("is_hired_as_advisor", (ref ScriptCall call) => call.Return(Hoi4Characters.IsHired(Self(ref call)) == call.Bool(1)));
            character.SetMethod("has_advisor_role", (ref ScriptCall call) => call.Return(Hoi4Characters.Advisor(Self(ref call), call.String(1)) != null));
            character.SetMethod("is_character", (ref ScriptCall call) => call.Return(Self(ref call) != 0 && Self(ref call) == CharacterArg(call[1])));
            character.SetMethod("has_trait", (ref ScriptCall call) => call.Return(Hoi4Characters.HasTrait(Self(ref call), call.String(1))));
            character.SetMethod("has_id", (ref ScriptCall call) => call.Return(Hoi4Characters.HasLeaderId(Self(ref call), (int)call.Number(1, -2))));
            character.SetMethod("is_field_marshal", (ref ScriptCall call) => call.Return(IsFieldMarshal(Self(ref call)) == call.Bool(1)));
            // a general to field marshal: the commander picker's promotion (Hoi4Armies.Promote, Recently Promoted)
            character.SetMethod("promote_leader", (ref ScriptCall call) =>
            {
                int id = Self(ref call);
                if (DescribedOnCharacter(ref call, id, "promote_leader", Hoi4Characters.Key(id) ?? "")) return;
                ushort owner = Hoi4Characters.CountryOf(id);
                if (owner == 0 || IsFieldMarshal(id) || Hoi4Commanders.Get(owner, Hoi4Characters.Key(id)) == null) return;
                Hoi4Armies.Instance?.Promote(owner, Hoi4Characters.Key(id), gameState.Time.CurrentTick);
            });
            character.SetMethod("is_corps_commander", (ref ScriptCall call) => call.Return(Hoi4Characters.HasRole(Self(ref call), "corps_commander") == call.Bool(1)));
            character.SetMethod("has_character_flag", (ref ScriptCall call) =>
            {
                string flag = call.String(1) ?? call.Table(1).String("flag");
                var cs = Hoi4Characters.System;
                call.Return(cs != null && cs.HasFlag(Self(ref call), cs.NameId(flag)));
            });
            character.SetMethod("owner", (ref ScriptCall call) => call.Return(Country(Hoi4Characters.CountryOf(Self(ref call)))));

            // ---- character: effects ----
            character.SetMethod("set_character_flag", (ref ScriptCall call) =>
            {
                if (Silent) return;
                string flag = call.String(1) ?? call.Table(1).String("flag");
                Hoi4Characters.System?.SetFlag(Self(ref call), Hoi4Characters.System.Intern(flag), true);
            });
            character.SetMethod("clr_character_flag", (ref ScriptCall call) =>
            {
                if (Silent) return;
                string flag = call.String(1) ?? call.Table(1).String("flag");
                var cs = Hoi4Characters.System;
                cs?.SetFlag(Self(ref call), cs.NameId(flag), false);
            });
            character.SetMethod("promote_character", (ref ScriptCall call) =>
            {
                int id = Self(ref call);
                var t = call.Table(1);
                string ideology = t.IsValid ? t.String("ideology") : call.String(1);
                if (DescribedOnCharacter(ref call, id, "promote_character", Hoi4Characters.Key(id))) return;
                Hoi4Characters.Promote(Hoi4Characters.CountryOf(id), id, ideology);
            });
            character.SetMethod("retire_character", (ref ScriptCall call) =>
            {
                int id = Self(ref call);
                if (DescribedOnCharacter(ref call, id, "retire_character", Hoi4Characters.Key(id))) return;
                Hoi4Characters.Remove(id, CharacterStatus.Retired);
            });
            character.SetMethod("set_nationality", (ref ScriptCall call) =>
            {
                int id = Self(ref call);
                var t = call.Table(1);
                ushort to = (t.IsValid ? CountryValue(t["target_country"]) : CountryArg(ref call, 1)).Id;
                if (DescribedOnCharacter(ref call, id, "set_nationality", Hoi4Characters.Key(id), (int)to)) return;
                Hoi4Characters.Recruit(to, id);
            });
            character.SetMethod("add_country_leader_role", (ref ScriptCall call) => AddLeaderRole(ref call, Self(ref call), 0));
            character.SetMethod("remove_country_leader_role", (ref ScriptCall call) => RemoveLeaderRole(ref call, Self(ref call)));
            character.SetMethod("add_advisor_role", (ref ScriptCall call) => AddAdvisorRole(ref call, Self(ref call), 0));
            character.SetMethod("remove_advisor_role", (ref ScriptCall call) => RemoveAdvisorRole(ref call, Self(ref call)));
            character.SetMethod("add_trait", (ref ScriptCall call) => AddTrait(ref call, Self(ref call), true));
            character.SetMethod("remove_trait", (ref ScriptCall call) => AddTrait(ref call, Self(ref call), false));
            character.SetMethod("swap_country_leader_traits", (ref ScriptCall call) =>
            {
                int id = Self(ref call);
                var t = call.Table(1);
                string remove = t.String("remove"), add = t.String("add");
                if (DescribedOnCharacter(ref call, id, "swap_country_leader_traits", Hoi4Characters.Key(id), remove ?? "", add ?? "")) return;
                Hoi4Characters.RemoveTrait(id, remove, LeaderRole);
                Hoi4Characters.AddTrait(id, add, LeaderRole);
            });
            character.SetMethod("set_portraits", (ref ScriptCall call) => { });
        }

        const string LeaderRole = "country_leader";

        // ---- the role and trait effects, on a country (character in the table) or a character ----

        static void AddLeaderRole(ref ScriptCall call, int id, ushort country)
        {
            var t = call.Table(1);
            var role = t.Table("country_leader");
            string ideology = role.IsValid ? role.String("ideology") : null;
            bool promote = t.Bool("promote_leader") || t.Bool("promote_character");
            if (DescribedOnCharacter(ref call, id, "add_country_leader_role", Hoi4Characters.Key(id) ?? "", ideology ?? "", promote)) return;
            Hoi4Characters.AddLeaderRole(country, id, ideology, Strings(role["traits"]), promote);
        }

        static void RemoveLeaderRole(ref ScriptCall call, int id)
        {
            string ideology = call.Table(1).String("ideology");
            if (DescribedOnCharacter(ref call, id, "remove_country_leader_role", Hoi4Characters.Key(id) ?? "", ideology ?? "")) return;
            Hoi4Characters.RemoveLeaderRole(id, ideology);
        }

        static void AddAdvisorRole(ref ScriptCall call, int id, ushort country)
        {
            var t = call.Table(1);
            var a = t.Table("advisor");
            if (!a.IsValid) return;
            var role = new Hoi4Characters.AdvisorRole
            {
                Slot = a.String("slot"), Token = a.String("idea_token"), Ledger = a.String("ledger"),
                Cost = a.Number("cost", 150), CanFire = a.Bool("can_be_fired", true), Traits = Strings(a["traits"]),
            };
            bool activate = t.Bool("activate");
            if (DescribedOnCharacter(ref call, id, "add_advisor_role", Hoi4Characters.Key(id) ?? "", role.Slot ?? "", activate, role.Token ?? "", role.Traits)) return;
            Hoi4Characters.AddAdvisorRole(country, id, role, activate);
        }

        static void RemoveAdvisorRole(ref ScriptCall call, int id)
        {
            string slot = call.Table(1).String("slot");
            if (DescribedOnCharacter(ref call, id, "remove_advisor_role", Hoi4Characters.Key(id) ?? "", slot ?? "")) return;
            Hoi4Characters.RemoveAdvisorRole(id, slot);
        }

        // add_trait / remove_trait { trait, slot? }: the slot (an advisor slot, or country_leader) is the role
        static void AddTrait(ref ScriptCall call, int id, bool add)
        {
            var t = call.Table(1);
            string trait = t.IsValid ? t.String("trait") : call.String(1);
            string slot = t.IsValid ? t.String("slot") : null;
            // the role: the slot named (an advisor slot or the leader's); else, adding, the leader role when they have
            // one (HOI4's political traits), else their own; removing without a slot takes it from every role
            string role = slot == LeaderRole || Hoi4Characters.IsAdvisorSlot(slot) ? slot
                : add && Hoi4Characters.LeaderRoleOf(id) != null ? LeaderRole : null;
            if (DescribedOnCharacter(ref call, id, add ? "add_trait" : "remove_trait", Hoi4Characters.Key(id) ?? "", trait ?? "")) return;
            if (add) Hoi4Characters.AddTrait(id, trait, role);
            else Hoi4Characters.RemoveTrait(id, trait, role);
        }

        // ---- helpers ----

        /// <summary>The character a script value names: its object, its key, or 0.</summary>
        static int CharacterArg(ScriptValue v)
        {
            if (v.Kind == ScriptValueKind.Object && v.Object<CharacterScope>() is CharacterScope ch) return Hoi4Characters.Find(ch.Name);
            if (v.Kind == ScriptValueKind.Table) return CharacterArg(v.Table["character"]);
            return Hoi4Characters.Find(v.String);
        }

        // a field marshal from the start, or promoted since (Hoi4Armies)
        static bool IsFieldMarshal(int id)
        {
            ushort owner = Hoi4Characters.CountryOf(id);
            var c = owner == 0 ? null : Hoi4Commanders.Get(owner, Hoi4Characters.Key(id));
            if (c == null) return Hoi4Characters.HasRole(id, "field_marshal");
            return Hoi4Armies.Instance != null ? Hoi4Armies.Instance.IsFieldMarshal(owner, c) : c.FieldMarshal;
        }

        static int Self(ref ScriptCall call) => call.Self<CharacterScope>() is CharacterScope ch ? Hoi4Characters.Find(ch.Name) : 0;

        static CountryScope CountryValue(ScriptValue v) =>
            v.Kind == ScriptValueKind.Object ? v.Object<CountryScope>() ?? noCountry : Country(v.String);

        static string ArgText(ScriptValue v) =>
            v.Kind == ScriptValueKind.Object && v.Object<CharacterScope>() is CharacterScope ch ? ch.Name
            : v.Kind == ScriptValueKind.Table ? v.Table.String("character") : v.String;

        static string[] Strings(ScriptValue v)
        {
            if (v.Kind == ScriptValueKind.String) return new[] { v.String };
            var t = v.Table;
            if (!t.IsValid) return System.Array.Empty<string>();
            var list = new List<string>(t.Length);
            for (int i = 1; i <= t.Length; i++) if (t[i].String != null) list.Add(t[i].String);
            return list.ToArray();
        }

        /// <summary>In describe mode, record an effect on a character, under the character's country.</summary>
        static bool DescribedOnCharacter(ref ScriptCall call, int id, string effect, params object[] args)
        {
            if (describing == null) return false;
            ushort country = Hoi4Characters.CountryOf(id);
            if (country == 0) country = describing.Root;
            var kind = country == describing.Root ? EffectDescription.ScopeKind.Root : EffectDescription.ScopeKind.Country;
            describing.Entries.Add(new EffectDescription.Entry(kind, country, effect, args));
            return true;
        }
    }
}
