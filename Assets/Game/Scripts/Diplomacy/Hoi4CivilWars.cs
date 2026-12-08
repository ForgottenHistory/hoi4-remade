using System.Collections.Generic;
using System.Linq;
using Core;
using Hoi4.Map;
using Hoi4.Modifiers;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Diplomacy
{
    /// <summary>
    /// GAME: HOI4's civil wars (start_civil_war). Part of the country rises against it as a new country: one of
    /// HOI4's dynamic tags (D01...) not used yet, named and flagged as the original under the revolt's ideology
    /// (Nationalist Spain), with the original as its original tag (is_original_tag, any_country_with_original_tag).
    /// As in HOI4:
    /// - both sides keep the research, focuses, doctrines, ideas (advisors stay), laws, templates, flags and
    ///   variables; political power, experience and command power stay with the original;
    /// - the land is the states the script names (and its states_filter), else a block of states sized by the
    ///   revolt (its ideology's popularity when no size is given), never the original's capital;
    /// - divisions (army_ratio, else size), the stockpile and the manpower are split by the revolt's size;
    /// - the revolt's party leader goes over and leads it; the original may change its ruling party (ruling_party);
    /// - the revolter declares war (tension TENSION_CIVIL_WAR_IMPACT of a war without a goal; no calls to arms,
    ///   subjects and guarantors stay out);
    /// - a side that capitulates is annexed by the other, with no peace conference (on_civil_war_end_before_annexation,
    ///   on_civil_war_end: ROOT the winner, FROM the loser).
    /// - the navy: whole task forces by the revolt's size, the largest first (Hoi4Navy.SplitCountry); the winner takes
    ///   the beaten side's ships, except when a revolter takes over its original (the original's ships are lost).
    /// Air forces aren't split (the game has none yet).
    /// </summary>
    public static class Hoi4CivilWars
    {
        public sealed class Request
        {
            public string Ideology;          // the revolt's (null: the most popular one that doesn't rule)
            public string RulingParty;       // the original's ruling party afterwards (null: unchanged)
            public FP Size = FP.FromInt(-1); // share of the country, 0..1 (below 0: the ideology's popularity)
            public FP ArmyRatio = FP.FromInt(-1); // share of the divisions (below 0: Size)
            public int Capital;              // the revolt's capital state (0: its state with the most victory points)
            public List<int> States;         // the states it takes (null: all, or by size when there's no filter)
            public bool AllStates;           // states = all
            public System.Func<int, bool> Filter; // states_filter
        }

        public sealed class CivilWar
        {
            public ushort Original, Revolter;
            public int WarId;
            public string Ideology;
        }

        static readonly Dictionary<ushort, ushort> originalOf = new Dictionary<ushort, ushort>(); // revolter -> original
        static readonly List<CivilWar> active = new List<CivilWar>();
        static readonly HashSet<ushort> used = new HashSet<ushort>();                         // dynamic tags given out
        const int MaxDynamicTags = 99;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() { originalOf.Clear(); active.Clear(); used.Clear(); }

        // ---- saves (Docs/save-load.md) --------------------------------------------------------------------------
        // The section "civil_wars": each dynamic country's original, the civil wars being fought (the war's id is
        // Hoi4Diplomacy's, saved there with its next id) and the dynamic tags given out. The country itself (tag,
        // colour) is the engine's; what the other systems copied to it is in their own sections.

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void RegisterSave()
        {
            if (!Hoi4.Hoi4Scenes.Active) return;
            Hoi4.SaveLoad.Hoi4Saves.Register("civil_wars", 1, Save, Load, missing: Reset);
        }

        static void Save(System.IO.BinaryWriter w)
        {
            Hoi4.SaveLoad.Hoi4SaveIO.WriteMap(w, originalOf, Hoi4.SaveLoad.Hoi4SaveIO.U16, Hoi4.SaveLoad.Hoi4SaveIO.U16);
            w.Write(active.Count);
            foreach (var cw in active)
            {
                w.Write(cw.Original);
                w.Write(cw.Revolter);
                w.Write(cw.WarId);
                Hoi4.SaveLoad.Hoi4SaveIO.WriteNullable(w, cw.Ideology);
            }
            Hoi4.SaveLoad.Hoi4SaveIO.WriteIds(w, used);
        }

        static void Load(System.IO.BinaryReader r, int version)
        {
            Reset();
            Hoi4.SaveLoad.Hoi4SaveIO.ReadMap(r, originalOf, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16, Hoi4.SaveLoad.Hoi4SaveIO.ReadU16);
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++)
                active.Add(new CivilWar
                {
                    Original = r.ReadUInt16(), Revolter = r.ReadUInt16(), WarId = r.ReadInt32(),
                    Ideology = Hoi4.SaveLoad.Hoi4SaveIO.ReadNullable(r),
                });
            Hoi4.SaveLoad.Hoi4SaveIO.ReadIds(r, used);
        }

        static GameState State => Engine.ArchonEngine.Instance != null ? Engine.ArchonEngine.Instance.GameState : null;

        // ---- queries ------------------------------------------------------------------------------------------

        /// <summary>The country it split from (its original tag's country): itself for any other.</summary>
        public static ushort OriginalOf(ushort country) => originalOf.TryGetValue(country, out ushort o) ? o : country;

        /// <summary>Whether the country is a civil war's new country (now or one that won).</summary>
        public static bool IsRevolter(ushort country) => originalOf.ContainsKey(country);

        public static IReadOnlyList<CivilWar> Active => active;

        /// <summary>Whether the country is fighting a civil war, on either side (has_civil_war).</summary>
        public static bool InCivilWar(ushort country)
        {
            foreach (var w in active) if (w.Original == country || w.Revolter == country) return true;
            return false;
        }

        /// <summary>Whether the two fight a civil war against each other (civilwar_target).</summary>
        public static bool Between(ushort a, ushort b)
        {
            foreach (var w in active)
                if ((w.Original == a && w.Revolter == b) || (w.Original == b && w.Revolter == a)) return true;
            return false;
        }

        /// <summary>The countries whose original tag is the country's: it, and the revolters split from it.</summary>
        public static IEnumerable<ushort> WithOriginal(ushort original)
        {
            if (original == 0) yield break;
            yield return original;
            foreach (var kv in originalOf.OrderBy(kv => kv.Key))
                if (kv.Value == original) yield return kv.Key;
        }

        // ---- starting -----------------------------------------------------------------------------------------

        /// <summary>start_civil_war: the new country, 0 when none could rise (no free tag, no land to take). Part
        /// of the simulation (an effect).</summary>
        public static ushort Start(ushort original, Request r)
        {
            var gs = State;
            if (gs == null || original == 0 || !Hoi4Diplomacy.Exists(original) || !Hoi4Politics.IsReady) return 0;
            string tag = gs.Countries.GetCountryTag(original);

            string ideology = r.Ideology;
            if (Hoi4Politics.Index(ideology) < 0) ideology = MostPopularOpposition(original);
            FP size = r.Size >= FP.Zero ? r.Size : Hoi4Politics.Popularity(original, ideology);
            size = FP.Clamp(size, FP.FromFraction(1, 20), FP.FromFraction(19, 20));
            FP armyRatio = r.ArmyRatio >= FP.Zero ? FP.Clamp(r.ArmyRatio, FP.Zero, FP.One) : size;

            ushort rebel = FreeTag(gs);
            if (rebel == 0)
            {
                Note("refused", original, 0, $"{tag}: no free dynamic tag for a civil war");
                return 0;
            }
            string rebelTag = gs.Countries.GetCountryTag(rebel);

            var states = PickStates(gs, original, r, size);
            if (states.Count == 0)
            {
                Note("refused", original, rebel, $"{tag}: no states for the {ideology} civil war");
                return 0;
            }
            // the country itself: what the original has, ruled by the revolt; its share of the stockpile and men
            Give(gs, original, original, rebel, ideology, size);
            if (Hoi4Politics.Index(r.RulingParty) >= 0 && Hoi4Politics.Ruling(original) != r.RulingParty)
                Hoi4Politics.SetRuling(original, r.RulingParty);
            Hoi4.Characters.Hoi4Characters.CivilWarLeader(original, rebel, ideology);
            Hoi4.Units.Hoi4Equipment.Instance?.SplitCountry(original, rebel, size);
            Hoi4.Units.Hoi4Manpower.Instance?.SplitCountry(original, rebel, size);
            Hoi4.Navy.Hoi4Navy.Instance?.SplitCountry(original, rebel, size);
            int capital = r.Capital != 0 && states.Contains(r.Capital) ? r.Capital : BestState(states);
            Hoi4Capitals.SetState(gs, rebelTag, capital);

            // the divisions first, those standing on its land before the others (so they aren't sent home), then the land
            int moved = SplitDivisions(gs, original, rebel, states, armyRatio);
            foreach (int s in states) Hoi4.War.Hoi4Territory.TransferState(gs, s, rebel, "civil war");

            var war = Hoi4Diplomacy.DeclareWar(rebel, original, null, why: $"{ideology} civil war", civil: true);
            active.Add(new CivilWar { Original = original, Revolter = rebel, WarId = war != null ? war.Id : -1, Ideology = ideology });
            Note("start", rebel, original,
                 $"{rebelTag} ({Hoi4Politics.CountryName(rebel) ?? rebelTag}, {ideology}) rises against {tag}: size {size.ToDouble():0.##}, " +
                 $"{states.Count} states (capital {capital}), {moved} divisions");
            return rebel;
        }

        /// <summary>A dynamic country takes its tag: ORIGINAL as its original tag, and what COPY has (research, focuses,
        /// doctrines, ideas but advisors, templates, flags, variables, stability, cores), ruled by IDEOLOGY.</summary>
        static void Give(GameState gs, ushort original, ushort copy, ushort to, string ideology, FP popularity)
        {
            used.Add(to);
            originalOf[to] = OriginalOf(original);
            string tag = gs.Countries.GetCountryTag(copy), toTag = gs.Countries.GetCountryTag(to);
            Hoi4Politics.CloneCountry(copy, to, ideology, popularity);
            Hoi4.Research.Hoi4Research.Instance?.CloneCountry(copy, to);
            Hoi4.Focus.Hoi4Focus.Instance?.CloneCountry(copy, to);
            Hoi4.Production.Hoi4Production.Instance?.CloneCountry(copy, to);
            Hoi4.Doctrines.Hoi4Doctrines.CloneCountry(copy, to);
            foreach (string idea in Hoi4Modifiers.Ideas(copy).ToList())
            {
                if (Hoi4.Characters.Hoi4Characters.ByToken(idea) != 0) continue; // advisors stay
                Hoi4Modifiers.AddIdea(to, idea);
                ulong expiry = Hoi4Modifiers.Expiry(copy, idea);
                if (expiry != 0) Hoi4Modifiers.SetExpiry(to, idea, expiry);
            }
            Hoi4Stability.AddStability(to, Hoi4Stability.StabilityParts(copy).Own - Hoi4Stability.StabilityParts(to).Own);
            Hoi4Stability.AddWarSupport(to, Hoi4Stability.WarSupportParts(copy).Own - Hoi4Stability.WarSupportParts(to).Own);
            Hoi4.Scripts.Hoi4Script.CloneCountry(copy, to);
            Hoi4.Units.Hoi4Divisions.Instance?.CloneTemplates(tag, toTag);
            Hoi4.Units.Hoi4Equipment.Instance?.SplitCountry(copy, to, FP.Zero);   // a stockpile of its own, empty
            Hoi4.Units.Hoi4Manpower.Instance?.SplitCountry(copy, to, FP.Zero);
            foreach (int s in Hoi4Regions.States)
                if (Hoi4.War.Hoi4Territory.IsCore(s, tag)) Hoi4.War.Hoi4Territory.AddCore(s, toTag);
            gs.Countries.SetCountryColor(to, Tint(gs.Countries.GetCountryColor(copy), ideology));
        }

        /// <summary>create_dynamic_country: a dynamic country with ORIGINAL as its original tag and what COPY has
        /// (the original when 0), no land, under COPY's government until its effects change it. 0 when no tag is
        /// free. It stays the scripts' (reserved) though it owns nothing. Part of the simulation (an effect).</summary>
        public static ushort CreateDynamic(ushort original, ushort copy = 0)
        {
            var gs = State;
            if (gs == null || original == 0 || !Hoi4Politics.IsReady) return 0;
            if (copy == 0) copy = original;
            ushort id = FreeTag(gs);
            if (id == 0)
            {
                Note("refused", original, 0, $"{Tag(gs, original)}: no free dynamic tag");
                return 0;
            }
            Give(gs, original, copy, id, Hoi4Politics.Ruling(copy), FP.Zero);
            Note("dynamic", id, original, $"{Tag(gs, id)} made with original tag {Tag(gs, original)}" +
                 (copy != original ? $", copied from {Tag(gs, copy)}" : ""));
            return id;
        }

        /// <summary>A country made by create_dynamic_country or a civil war (it may own nothing).</summary>
        public static bool IsDynamic(ushort country) => used.Contains(country);

        /// <summary>transfer_units_fraction: ARMY of the divisions (those standing in land the receiver controls first,
        /// then the newest), STOCKPILE of the equipment (each version in proportion) and ARMY of the manpower pool.
        /// Navies and air forces: none yet. Part of the simulation (an effect).</summary>
        public static int TransferUnits(ushort from, ushort to, FP army, FP stockpile)
        {
            var gs = State;
            var divisions = Hoi4.Units.Hoi4Divisions.Instance;
            if (gs == null || from == 0 || to == 0 || from == to || divisions == null) return 0;
            army = FP.Clamp(army, FP.Zero, FP.One);
            var units = gs.Units.GetCountryUnits(from);
            units.Sort();
            int want = (army * FP.FromInt(units.Count)).ToInt();
            var order = units.Where(u => gs.Provinces.GetProvinceController(gs.Units.GetUnit(u).provinceID) == to)
                             .Concat(units.Where(u => gs.Provinces.GetProvinceController(gs.Units.GetUnit(u).provinceID) != to).Reverse())
                             .Take(want).ToList();
            foreach (ushort u in order) divisions.Transfer(gs, u, to);
            Hoi4.Units.Hoi4Equipment.Instance?.SplitCountry(from, to, FP.Clamp(stockpile, FP.Zero, FP.One));
            Hoi4.Units.Hoi4Manpower.Instance?.SplitPool(from, to, army);
            Note("units", to, from, $"{order.Count} of {units.Count} divisions, {stockpile.ToDouble():0.##} of the stockpile from {Tag(gs, from)}");
            return order.Count;
        }

        static string MostPopularOpposition(ushort country)
        {
            string ruling = Hoi4Politics.Ruling(country), best = null;
            FP most = FP.FromInt(-1);
            foreach (string i in Hoi4Politics.Ideologies)
            {
                if (i == ruling) continue;
                FP p = Hoi4Politics.Popularity(country, i);
                if (p > most) { most = p; best = i; }
            }
            return best;
        }

        static ushort FreeTag(GameState gs)
        {
            for (int i = 1; i <= MaxDynamicTags; i++)
            {
                ushort id = gs.Countries.GetCountryIdFromTag($"D{i:00}");
                if (id == 0) break;  // the converter writes them in order
                if (!used.Contains(id) && !Hoi4Diplomacy.Exists(id)) return id;
            }
            return 0;
        }

        /// <summary>The states the revolt takes, in id order: the script's (filtered), else a block grown from the
        /// original's state farthest from its capital until it holds SIZE of its states. Never the capital, and
        /// always leaving the original a state.</summary>
        static List<int> PickStates(GameState gs, ushort original, Request r, FP size)
        {
            var owned = new List<int>();
            foreach (int s in Hoi4Regions.States)
                if (Hoi4.Scripts.Hoi4Script.StateOwner(s) == original) owned.Add(s);
            ushort capitalProvince = Hoi4Capitals.Of(gs.Countries.GetCountryTag(original));
            int capital = capitalProvince != 0 ? Hoi4Regions.State(capitalProvince) : 0;

            var picked = new List<int>();
            if (r.States != null || r.AllStates || r.Filter != null)
            {
                foreach (int s in r.States != null ? (IEnumerable<int>)r.States : owned)
                    if (s != capital && owned.Contains(s) && (r.Filter == null || r.Filter(s)) && !picked.Contains(s)) picked.Add(s);
            }
            else picked = Block(gs, owned, capital, size);
            if (picked.Count >= owned.Count) picked.RemoveAt(picked.Count - 1);
            picked.Sort();
            return picked;
        }

        static List<int> Block(GameState gs, List<int> owned, int capital, FP size)
        {
            var result = new List<int>();
            if (owned.Count < 2) return result;
            int want = Mathf.Clamp((size * FP.FromInt(owned.Count)).ToInt(), 1, owned.Count - 1);
            var neighbours = StateNeighbours(gs, owned);
            // the state farthest (in state steps) over land from the capital seeds it (not an island or a colony,
            // which would leave the block nowhere to grow)
            var dist = Distances(neighbours, capital != 0 && owned.Contains(capital) ? capital : owned[0]);
            var reachable = owned.Where(s => s != capital && dist.ContainsKey(s)).ToList();
            if (reachable.Count == 0) reachable = owned.Where(s => s != capital).ToList();
            int seed = reachable.OrderByDescending(s => dist.TryGetValue(s, out int d) ? d : 0).ThenBy(s => s).First();
            var frontier = new SortedSet<int> { seed };
            var seen = new HashSet<int> { seed, capital };
            while (result.Count < want && frontier.Count > 0)
            {
                // the frontier state farthest from the capital next, so the capital's side stays the original's
                int next = frontier.OrderByDescending(s => dist.TryGetValue(s, out int d) ? d : int.MaxValue).ThenBy(s => s).First();
                frontier.Remove(next);
                result.Add(next);
                foreach (int n in neighbours[next])
                    if (seen.Add(n)) frontier.Add(n);
            }
            return result;
        }

        static Dictionary<int, List<int>> StateNeighbours(GameState gs, List<int> states)
        {
            var set = new HashSet<int>(states);
            var map = new Dictionary<int, List<int>>();
            foreach (int s in states)
            {
                var near = new SortedSet<int>();
                foreach (ushort p in Hoi4Regions.ProvincesOf(s))
                {
                    if (Hoi4Regions.IsWater(p)) continue;
                    var n = gs.Adjacencies.GetNeighbors(p, Core.Systems.TempMemory.Allocator);
                    foreach (ushort q in n)
                    {
                        int t = Hoi4Regions.State(q);
                        if (t != s && set.Contains(t)) near.Add(t);
                    }
                    n.Dispose();
                }
                map[s] = near.ToList();
            }
            return map;
        }

        static Dictionary<int, int> Distances(Dictionary<int, List<int>> neighbours, int from)
        {
            var dist = new Dictionary<int, int> { [from] = 0 };
            var queue = new Queue<int>();
            queue.Enqueue(from);
            while (queue.Count > 0)
            {
                int s = queue.Dequeue();
                foreach (int n in neighbours[s])
                    if (!dist.ContainsKey(n)) { dist[n] = dist[s] + 1; queue.Enqueue(n); }
            }
            return dist;
        }

        static int BestState(List<int> states)
        {
            var war = Hoi4.War.Hoi4War.Instance;
            int best = states[0], most = -1;
            foreach (int s in states)
            {
                int vp = 0;
                if (war != null) foreach (ushort p in Hoi4Regions.ProvincesOf(s)) vp += war.VictoryPoints(p);
                if (vp > most) { most = vp; best = s; }
            }
            return best;
        }

        /// <summary>The original's colour moved a third of the way to the ideology's, so the two sides differ on the map.</summary>
        static Color32 Tint(Color32 c, string ideology)
        {
            int i = Hoi4Politics.Index(ideology);
            if (i < 0) return c;
            Color32 k = Hoi4Politics.IdeologyColor(i);
            return new Color32((byte)((c.r * 2 + k.r) / 3), (byte)((c.g * 2 + k.g) / 3), (byte)((c.b * 2 + k.b) / 3), 255);
        }

        static int SplitDivisions(GameState gs, ushort original, ushort rebel, List<int> states, FP ratio)
        {
            var divisions = Hoi4.Units.Hoi4Divisions.Instance;
            if (divisions == null) return 0;
            var units = gs.Units.GetCountryUnits(original);
            units.Sort();
            int want = (ratio * FP.FromInt(units.Count)).ToInt();
            var land = new HashSet<int>(states);
            // on its land first, then the rest from the highest id (the newest)
            var order = units.Where(u => land.Contains(Hoi4Regions.State(gs.Units.GetUnit(u).provinceID)))
                             .Concat(units.Where(u => !land.Contains(Hoi4Regions.State(gs.Units.GetUnit(u).provinceID))).Reverse())
                             .Take(want).ToList();
            foreach (ushort u in order) divisions.Transfer(gs, u, rebel);
            return order.Count;
        }

        // ---- ending -------------------------------------------------------------------------------------------

        /// <summary>From Hoi4War when a country capitulates: true when that ends a civil war (the other side annexes
        /// it; no peace conference). Part of the simulation.</summary>
        public static bool OnCapitulation(ushort loser)
        {
            var cw = active.Find(w => w.Original == loser || w.Revolter == loser);
            if (cw == null) return false;
            ushort winner = cw.Original == loser ? cw.Revolter : cw.Original;
            if (!Hoi4Diplomacy.Exists(winner)) return false;
            active.Remove(cw);
            var gs = State;
            Hoi4.Events.Hoi4OnActions.Fire("on_civil_war_end_before_annexation", winner, loser);
            // a revolter that beats the country it rose against becomes it: the original tag goes on, as the winner
            if (cw.Original == loser && IsRevolter(winner) && OriginalOf(winner) == loser)
            {
                TakeOver(gs, winner, loser);
                Hoi4.Events.Hoi4OnActions.Fire("on_civil_war_end", loser, winner);
                return true;
            }
            Hoi4.Units.Hoi4Equipment.Instance?.SplitCountry(loser, winner, FP.One);
            Hoi4.Units.Hoi4Manpower.Instance?.MergeCountry(loser, winner);
            Hoi4.Navy.Hoi4Navy.Instance?.SplitCountry(loser, winner, FP.One);
            Hoi4Diplomacy.Annex(winner, loser);
            if (IsRevolter(loser))   // a beaten revolter is gone for good: its cores go with it
            {
                string lost = Tag(gs, loser);
                foreach (int s in Hoi4Regions.States) Hoi4.War.Hoi4Territory.RemoveCore(s, lost);
            }
            Note("end", winner, loser, $"{Tag(gs, winner)} wins the civil war and annexes {Tag(gs, loser)}");
            Hoi4.Events.Hoi4OnActions.Fire("on_civil_war_end", winner, loser);
            return true;
        }

        /// <summary>The revolter WINNER beat ORIGINAL: the original's tag takes the winner's place. The original's
        /// divisions are gone; the winner's government, leader and people, ideas, focuses, research, doctrines, flags,
        /// variables, templates, divisions, stockpile and manpower become the original's, and the original takes all
        /// the land (the winner's capital its capital). The winner's dynamic tag is gone, its cores with it; a player
        /// who played it plays the original now.</summary>
        static void TakeOver(GameState gs, ushort winner, ushort original)
        {
            string winnerTag = Tag(gs, winner), tag = Tag(gs, original);
            int capital = Hoi4Regions.State(Hoi4Capitals.Of(winnerTag));
            var divisions = Hoi4.Units.Hoi4Divisions.Instance;

            // the beaten side's army is gone
            var lost = gs.Units.GetCountryUnits(original);
            lost.Sort();
            foreach (ushort u in lost)
            {
                divisions?.Remove(u);
                gs.Units.DisbandUnit(u, Core.Units.DestructionReason.Event);
            }
            Hoi4.Navy.Hoi4Navy.Instance?.RemoveCountry(original);

            // the country: the winner's
            Hoi4Politics.CloneCountry(winner, original, Hoi4Politics.Ruling(winner), FP.Zero);
            Hoi4.Characters.Hoi4Characters.TakeOver(winner, original);
            string cosmetic = Hoi4Cosmetic.Of(winner);
            if (cosmetic != null) Hoi4Cosmetic.Set(original, cosmetic); else Hoi4Cosmetic.Drop(original);
            Hoi4.Research.Hoi4Research.Instance?.TakeOver(winner, original);
            Hoi4.Focus.Hoi4Focus.Instance?.CloneCountry(winner, original);
            Hoi4.Production.Hoi4Production.Instance?.CloneCountry(winner, original);
            Hoi4.Doctrines.Hoi4Doctrines.CloneCountry(winner, original);
            foreach (string idea in Hoi4Modifiers.Ideas(original).ToList())
                if (Hoi4.Characters.Hoi4Characters.ByToken(idea) == 0 && !Hoi4Modifiers.HasIdea(winner, idea))
                    Hoi4Modifiers.RemoveIdea(original, idea);
            foreach (string idea in Hoi4Modifiers.Ideas(winner).ToList())
            {
                if (Hoi4.Characters.Hoi4Characters.ByToken(idea) != 0) continue;
                Hoi4Modifiers.AddIdea(original, idea);
                ulong expiry = Hoi4Modifiers.Expiry(winner, idea);
                if (expiry != 0) Hoi4Modifiers.SetExpiry(original, idea, expiry);
            }
            Hoi4Stability.AddStability(original, Hoi4Stability.StabilityParts(winner).Own - Hoi4Stability.StabilityParts(original).Own);
            Hoi4Stability.AddWarSupport(original, Hoi4Stability.WarSupportParts(winner).Own - Hoi4Stability.WarSupportParts(original).Own);
            Hoi4.Scripts.Hoi4Script.CloneCountry(winner, original);
            divisions?.CloneTemplates(winnerTag, tag);

            // its army, stockpile and men, then all the land
            var units = gs.Units.GetCountryUnits(winner);
            units.Sort();
            foreach (ushort u in units) divisions?.Transfer(gs, u, original);
            Hoi4.Units.Hoi4Equipment.Instance?.SplitCountry(winner, original, FP.One);
            Hoi4.Units.Hoi4Manpower.Instance?.MergeCountry(winner, original);
            Hoi4.Navy.Hoi4Navy.Instance?.SplitCountry(winner, original, FP.One);
            Hoi4Diplomacy.Annex(original, winner);
            foreach (int s in Hoi4Regions.States) Hoi4.War.Hoi4Territory.RemoveCore(s, winnerTag);
            if (capital != 0 && Hoi4.Scripts.Hoi4Script.StateOwner(capital) == original) Hoi4Capitals.SetState(gs, tag, capital);

            var player = StarterKit.Initializer.Instance?.PlayerState;
            if (player != null && player.HasPlayerCountry && player.PlayerCountryId == winner) player.SetPlayerCountry(original);
            Note("end", original, winner, $"{winnerTag} wins the civil war and becomes {tag} ({Hoi4Politics.Ruling(original)}): " +
                 $"{units.Count} divisions, {lost.Count} of the beaten side's disbanded");
        }

        /// <summary>add_civil_war_target: a war between the two counts as a civil war (its loser is annexed).</summary>
        public static void AddTarget(ushort country, ushort target)
        {
            if (country == 0 || target == 0 || Between(country, target)) return;
            active.Add(new CivilWar { Original = country, Revolter = target, WarId = -1 });
        }

        static string Tag(GameState gs, ushort c) => gs != null && c != 0 ? gs.Countries.GetCountryTag(c) : "";

        static void Note(string kind, ushort country, ushort target, string text) =>
            Core.Recording.SessionRecorder.Note("civil_war", kind, country, 0, 0, target, text);
    }
}
