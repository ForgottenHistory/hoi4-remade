using System.Collections.Generic;
using Hoi4.Construction;
using Hoi4.Map;
using Scripting;

namespace Hoi4.Scripts
{
    /// <summary>
    /// GAME: what scripts can ask of and do to a state (the methods of `s`). See Hoi4Script for the conventions.
    /// Triggers: is_state (its id), is_coastal, is_impassable, is_owned_by, is_controlled_by, is_fully_controlled_by
    /// and is_owned_and_controlled_by (owner and controller), is_capital (of its owner), is_in_home_area (joined to
    /// its owner's capital by land the owner owns), has_state_category, is_core_of (a core at the start);
    /// is_demilitarized_zone (the start's zones, changed by set_demilitarized_zone; the map outlines them: Hoi4DemilitarizedZones),
    /// is_claimed_by says no (the game has no claims), building_level(building, op, value),
    /// free_building_slots(building, op, value, include_locked): the levels of the building the state can still
    /// take, counting what is built and queued (include_locked is not told apart: slots are not locked behind
    /// technologies here), has_flag.
    /// Scopes: owner(), controller() (the "no country" object when none).
    /// Effects: add_building(building, levels) builds at once, up to what the state can hold (a province building,
    /// which needs a province, is left out); add_building_slots(n) adds shared slots; set_flag, clear_flag.
    /// </summary>
    public static partial class Hoi4Script
    {
        static readonly System.Collections.Generic.Dictionary<int, FlagSet> stateFlags =
            new System.Collections.Generic.Dictionary<int, FlagSet>();

        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStateFlags() => stateFlags.Clear();

        static bool OnContinent(int state, string continent)
        {
            var info = Hoi4StateData.Get(state);
            return info != null && info.Continent == continent;
        }

        /// <summary>A state trigger's country argument: OWNER is the state's owner (HOI4's is_controlled_by = OWNER),
        /// CONTROLLER its controller (is_fully_controlled_by = controller), else a country as CountryArg reads it.
        /// Both were read as no country, so those triggers never held (the trigger trees had them right).</summary>
        static ushort StateCountryArg(ref ScriptCall call, int index)
        {
            var value = call[index];
            if (value.Kind == ScriptValueKind.String && string.Equals(value.String, "OWNER", System.StringComparison.OrdinalIgnoreCase))
                return StateOwner(call.Self<StateScope>().Id);
            if (value.Kind == ScriptValueKind.String && string.Equals(value.String, "CONTROLLER", System.StringComparison.OrdinalIgnoreCase))
                return StateController(call.Self<StateScope>().Id);
            return CountryArg(ref call, index).Id;
        }

        // demilitarized zones: the start's (Hoi4StateData), then as set_demilitarized_zone changes them
        static readonly HashSet<int> demilitarized = new HashSet<int>();
        static bool demilitarizedLoaded;

        /// <summary>Goes up whenever the demilitarized zones may have changed (set_demilitarized_zone, a load, a new
        /// session): the map's outline (Hoi4DemilitarizedZones) redraws on it.</summary>
        public static int DemilitarizedVersion { get; private set; }

        /// <summary>The demilitarized states now, into list (cleared first). Reads game state: on the main thread
        /// only while SimulationThread.IsStateAvailable.</summary>
        public static void DemilitarizedStates(List<int> list)
        {
            list.Clear();
            Demilitarized(0);   // the start's zones first
            list.AddRange(demilitarized);
        }

        static bool Demilitarized(int state)
        {
            if (!demilitarizedLoaded)
            {
                demilitarizedLoaded = true;
                foreach (int id in Hoi4Regions.States)
                    if (Hoi4StateData.Get(id)?.Demilitarized == true) demilitarized.Add(id);
            }
            return demilitarized.Contains(state);
        }

        static void StateBindings(ScriptType t)
        {
            t.SetMethod("is_state", (ref ScriptCall call) => call.Return(call.Self<StateScope>().Id == (int)call.Number(1, -1)));
            t.SetMethod("is_coastal", (ref ScriptCall call) =>
            {
                call.Return(IsCoastal(call.Self<StateScope>().Id) == call.Bool(1));
            });
            t.SetMethod("is_impassable", (ref ScriptCall call) =>
                call.Return(Hoi4Regions.IsImpassableState(call.Self<StateScope>().Id) == call.Bool(1)));
            t.SetMethod("is_owned_by", (ref ScriptCall call) =>
            {
                ushort who = StateCountryArg(ref call, 1);
                call.Return(who != 0 && StateOwner(call.Self<StateScope>().Id) == who);
            });
            t.SetMethod("is_controlled_by", (ref ScriptCall call) =>
            {
                ushort who = StateCountryArg(ref call, 1);
                call.Return(who != 0 && StateController(call.Self<StateScope>().Id) == who);
            });
            t.SetMethod("is_fully_controlled_by", (ref ScriptCall call) =>
            {
                // every province controlled by it, whoever owns the state (it was owned and controlled: occupied land
                // never counted, and Italy's call to Aussa, BBA_italo_ethiopian_war_events.400, never came)
                call.Return(FullyControls(StateCountryArg(ref call, 1), call.Self<StateScope>().Id));
            });
            t.SetMethod("is_core_of", (ref ScriptCall call) =>
            {
                call.Return(IsCoreOf(call.Self<StateScope>().Id, CountryArg(ref call, 1).Id));
            });
            t.SetMethod("building_level", (ref ScriptCall call) =>
                call.Return(Compare(ref call, 2, Hoi4Buildings.Level(call.Self<StateScope>().Id, call.String(1)))));
            t.SetMethod("free_building_slots", (ref ScriptCall call) =>
            {
                var construction = Hoi4Construction.Instance;
                int free = construction != null ? construction.Room(call.Self<StateScope>().Id, call.String(1)) : 0;
                call.Return(Compare(ref call, 2, free));
            });
            t.SetMethod("has_flag", (ref ScriptCall call) =>
            {
                stateFlags.TryGetValue(call.Self<StateScope>().Id, out var set);
                call.Return(HasFlag(set, ref call, 1));
            });

            t.SetMethod("is_owned_and_controlled_by", (ref ScriptCall call) =>
            {
                ushort who = CountryArg(ref call, 1).Id;
                int id = call.Self<StateScope>().Id;
                call.Return(who != 0 && StateOwner(id) == who && StateController(id) == who);
            });
            t.SetMethod("is_capital", (ref ScriptCall call) =>
            {
                call.Return(IsCapitalState(call.Self<StateScope>().Id) == call.Bool(1));   // the capital of the country that owns it
            });
            t.SetMethod("is_in_home_area", (ref ScriptCall call) =>
            {
                int id = call.Self<StateScope>().Id;
                call.Return(InHomeArea(StateOwner(id), id) == call.Bool(1));
            });
            t.SetMethod("has_state_category", (ref ScriptCall call) =>
            {
                var info = Hoi4StateData.Get(call.Self<StateScope>().Id);
                call.Return(info != null && info.Category == call.String(1));
            });
            t.SetMethod("is_demilitarized_zone", (ref ScriptCall call) =>
                call.Return(Demilitarized(call.Self<StateScope>().Id) == call.Bool(1, true)));
            t.SetMethod("set_demilitarized_zone", (ref ScriptCall call) =>
            {
                if (Silent) return;
                int id = call.Self<StateScope>().Id;
                Demilitarized(id);   // the start's zones first, so a later first read doesn't add one back
                if (call.Bool(1, true) ? demilitarized.Add(id) : demilitarized.Remove(id)) DemilitarizedVersion++;
            });
            t.SetMethod("is_claimed_by", (ref ScriptCall call) =>
                call.Return(Hoi4.War.Hoi4Territory.IsClaimedBy(call.Self<StateScope>().Id, CountryArg(ref call, 1).Tag)));
            t.SetMethod("is_on_continent", (ref ScriptCall call) =>
                call.Return(OnContinent(call.Self<StateScope>().Id, call.String(1))));
            t.SetMethod("add_claim_by", (ref ScriptCall call) =>
            {
                var who = CountryArg(ref call, 1);
                if (DescribedOnState(ref call, "add_claim_by", (int)who.Id)) return;
                Hoi4.War.Hoi4Territory.AddClaim(call.Self<StateScope>().Id, who.Tag);
            });
            t.SetMethod("remove_claim_by", (ref ScriptCall call) =>
            {
                var who = CountryArg(ref call, 1);
                if (DescribedOnState(ref call, "remove_claim_by", (int)who.Id)) return;
                Hoi4.War.Hoi4Territory.RemoveClaim(call.Self<StateScope>().Id, who.Tag);
            });
            t.SetMethod("add_core_of", (ref ScriptCall call) =>
            {
                var who = CountryArg(ref call, 1);
                if (DescribedOnState(ref call, "add_core_of", (int)who.Id)) return;
                Hoi4.War.Hoi4Territory.AddCore(call.Self<StateScope>().Id, who.Tag);
            });
            t.SetMethod("remove_core_of", (ref ScriptCall call) =>
            {
                var who = CountryArg(ref call, 1);
                if (DescribedOnState(ref call, "remove_core_of", (int)who.Id)) return;
                Hoi4.War.Hoi4Territory.RemoveCore(call.Self<StateScope>().Id, who.Tag);
            });
            t.SetMethod("transfer_state_to", (ref ScriptCall call) =>
            {
                var who = CountryArg(ref call, 1);
                if (DescribedOnState(ref call, "transfer_state_to", (int)who.Id)) return;
                Hoi4.War.Hoi4Territory.TransferState(gameState, call.Self<StateScope>().Id, who.Id, "script");
            });

            t.SetMethod("owner", (ref ScriptCall call) => call.Return(Country(StateOwner(call.Self<StateScope>().Id))));
            t.SetMethod("controller", (ref ScriptCall call) => call.Return(Country(StateController(call.Self<StateScope>().Id))));

            t.SetMethod("add_building", (ref ScriptCall call) =>
            {
                if (DescribedOnState(ref call, "add_building", call.String(1), (int)call.Number(2, 1))) return;
                int state = call.Self<StateScope>().Id;
                string building = call.String(1);
                var construction = Hoi4Construction.Instance;
                var def = Hoi4StateData.Def(building);
                if (construction == null || def == null || Hoi4Construction.IsProvinceBuilding(building) || def.StateMax <= 0) return;
                int room = construction.MaxLevel(state, building) - Hoi4Buildings.Level(state, building);
                int levels = System.Math.Min((int)call.Number(2, 1), room);
                if (levels <= 0) return;
                Hoi4Buildings.Add(state, building, levels);
                Core.Recording.SessionRecorder.Note("script", "building", StateOwner(state), 0, 0, 0,
                    $"{levels} {building} in state {state} (now {Hoi4Buildings.Level(state, building)})");
            });
            t.SetMethod("add_building_slots", (ref ScriptCall call) =>
            {
                if (DescribedOnState(ref call, "add_building_slots", (int)call.Number(1))) return;
                Hoi4Buildings.AddSlots(call.Self<StateScope>().Id, (int)call.Number(1));
            });
            t.SetMethod("set_flag", (ref ScriptCall call) =>
            {
                if (Silent) return;
                int id = call.Self<StateScope>().Id;
                if (!stateFlags.TryGetValue(id, out var set)) stateFlags[id] = set = new FlagSet();
                SetFlag(set, ref call, 1);
            });
            t.SetMethod("clear_flag", (ref ScriptCall call) =>
            {
                if (Silent) return;
                if (stateFlags.TryGetValue(call.Self<StateScope>().Id, out var set) && call.String(1) != null) set.Remove(call.String(1));
            });
        }
    }
}
