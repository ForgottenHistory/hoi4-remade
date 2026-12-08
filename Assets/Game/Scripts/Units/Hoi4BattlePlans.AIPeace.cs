using System;
using System.Collections.Generic;
using Hoi4.Map;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: the AI's divisions in peacetime, a basic stand-in for HOI4's (whose AI watches the borders of countries
    /// it expects to fight and garrisons its capital, victory points and ports). Per AI country at peace, at its hour:
    /// - Weekly plan, per landmass (Landmasses), over its divisions there that are free (not fighting, retreating,
    ///   at sea or being shipped):
    ///   - Threats: each neighbour (controls passable land next to ours) by how likely a war with it is: a war goal
    ///     or a justification either way 3; a war strategy on either side (Hoi4DiplomacyAI.WarIntents: conquer,
    ///     antagonize, declare_war above 0) 2; a neighbour at war with someone else 1 (a war next door).
    ///   - Borders: a share of the divisions by the worst threat on the landmass (3: 75%, 2: 60%, 1: 35%) goes to
    ///     our side's provinces next to threats (AISide: our land and allied land near it), spread by the province's threat (D'Hondt), at most BorderMax a province
    ///     and what its hub supply feeds (at least one).
    ///   - Garrisons: the rest over the capital (CapitalWeight + its victory points), the other victory points and
    ///     the ports (PortWeight), the same way.
    ///   - Who goes where: a division standing on (or marching to) a place keeps it; the rest take the nearest free
    ///     places, nearest pair first. Divisions left over (every place full) stay where they are.
    /// - Daily orders: divisions not yet at their place march there, at most max(4, a tenth of the army) a day.
    /// When a war starts the war layer takes over (RunCountry); the divisions it finds already stand on the
    /// borders of the countries it was likely to fight. Noted: "ai_peace" (plan, move).
    /// Not modelled: HOI4's exercises, front lines and armies at peace, coastal defence against invasions.
    /// </summary>
    public sealed partial class Hoi4BattlePlans
    {
        sealed class PeaceState
        {
            public int LastPlan = int.MinValue;
            public readonly SortedDictionary<ushort, ushort> Target = new SortedDictionary<ushort, ushort>(); // division -> province
        }

        readonly Dictionary<ushort, PeaceState> peaceStates = new Dictionary<ushort, PeaceState>();

        static int BorderMax => Hoi4.AI.Hoi4AIDefines.Acting.Peace.BorderMax;          // divisions per border province at most
        static int CapitalWeight => Hoi4.AI.Hoi4AIDefines.Acting.Peace.CapitalWeight;     // the capital's garrison weight, on top of its victory points
        static int PortWeight => Hoi4.AI.Hoi4AIDefines.Acting.Peace.PortWeight;         // a port's

        void RunPeace(ushort country)
        {
            if (landProvinces == null || Hoi4Divisions.Instance == null) return;
            if (!peaceStates.TryGetValue(country, out var ps)) peaceStates[country] = ps = new PeaceState();
            if (ps.LastPlan == int.MinValue || Today - ps.LastPlan >= PlanDays)
            {
                long t = CostStart();
                PlanPeace(country, ps);
                ps.LastPlan = Today;
                Spent("ai_peace_plan", t);
            }
            IssuePeaceOrders(country, ps);
        }

        /// <summary>How likely a war with each neighbour is, asked once a neighbour (peace garrisons, war reserves'
        /// border posts): a war goal, a justification or a running focus that leads to war with it (Prepares) either
        /// way 3, also between the two blocs (each country with its
        /// faction, overlord and subjects: they join the war it starts or is attacked in; the warlords stood idle while
        /// Japan justified against China, their faction's leader, and Manchukuo while Japan justified); a war strategy
        /// on either side (Hoi4DiplomacyAI.WarIntents: conquer, antagonize, declare_war above 0) 2; a neighbour at war
        /// with someone else 1; else 0.</summary>
        sealed class NeighbourThreats
        {
            readonly Hoi4BattlePlans plans;
            readonly ushort country;
            readonly Dictionary<ushort, double> intents;
            public readonly Dictionary<ushort, int> Weight = new Dictionary<ushort, int>();
            public readonly Dictionary<ushort, string> Why = new Dictionary<ushort, string>();

            public NeighbourThreats(Hoi4BattlePlans plans, ushort country)
            {
                this.plans = plans;
                this.country = country;
                intents = Hoi4.Diplomacy.Hoi4DiplomacyAI.WarIntents(country);
            }

            public int Of(ushort t)
            {
                if (Weight.TryGetValue(t, out int w)) return w;
                string r = null;
                if (Prepares(country, t)) { w = 3; r = "our war goal"; }
                else if (Prepares(t, country)) { w = 3; r = "their war goal"; }
                else if (BlocGoal(Bloc(country), Bloc(t), out string between)) { w = 3; r = between; }
                else if (intents.TryGetValue(t, out double v) && v > 0) { w = 2; r = "our strategy"; }
                else if (Hoi4.Diplomacy.Hoi4DiplomacyAI.WarIntents(t).TryGetValue(country, out double o) && o > 0) { w = 2; r = "their strategy"; }
                else if (plans.gameState.Diplomacy.IsAtWar(t)) { w = 1; r = "at war"; }
                Weight[t] = w;
                Why[t] = r ?? "neighbour";
                return w;
            }
            List<ushort> ours;
            List<ushort> Bloc(ushort c)
            {
                if (c == country && ours != null) return ours;
                var set = new SortedSet<ushort> { c };
                ushort top = Hoi4.Diplomacy.Hoi4Diplomacy.OverlordOf(c);
                if (top != 0) set.Add(top);
                foreach (ushort x in new List<ushort>(set))
                {
                    var f = Hoi4.Diplomacy.Hoi4Diplomacy.FactionOf(x);
                    if (f != null) foreach (ushort m in f.Members) set.Add(m);
                }
                foreach (ushort x in new List<ushort>(set))
                    foreach (ushort s in Hoi4.Diplomacy.Hoi4Diplomacy.SubjectsOf(x)) set.Add(s);
                var list = new List<ushort>(set);
                if (c == country) ours = list;
                return list;
            }

            /// <summary>A is getting ready for war on B: a war goal, a justification, or a running focus that leads to war
            /// with it (will_lead_to_war_with; HOI4 warns B as for a justification).</summary>
            static bool Prepares(ushort a, ushort b) =>
                Hoi4.Diplomacy.Hoi4Diplomacy.HasWarGoal(a, b) || Hoi4.Diplomacy.Hoi4Diplomacy.IsJustifying(a, b)
                || (Hoi4.Focus.Hoi4Focus.Instance?.LeadsToWar(a, b) ?? false);

            /// <summary>A war goal or justification between the blocs (WHY: whose, for the notes).</summary>
            static bool BlocGoal(List<ushort> us, List<ushort> them, out string why)
            {
                why = null;
                foreach (ushort a in us)
                    foreach (ushort b in them)
                    {
                        if (a == b) continue;
                        if (Prepares(a, b)) { why = "our bloc's war goal"; return true; }
                        if (Prepares(b, a)) { why = "their bloc's war goal"; return true; }
                    }
                return false;
            }
        }

        static int ThreatShare(int worst) => worst >= 3 ? 75 : worst == 2 ? 60 : worst == 1 ? 35 : 0;

        bool PeaceFree(ushort u)
        {
            var units = gameState.Units;
            return units.HasUnit(u) && !Hoi4Combat.IsFighting(u) && !Hoi4Combat.IsRetreating(u) && !borrowed.Contains(u)
                   && !shipping.Contains(u) && !Hoi4Regions.IsWater(units.GetUnit(u).provinceID) && !Hoi4.Navy.Hoi4Navy.InInvasion(u);
        }

        void PlanPeace(ushort country, PeaceState ps)
        {
            SnapshotHour();
            var units = gameState.Units;
            var queue = units.MovementQueue;
            var divs = Hoi4Divisions.Instance;
            int[] lab = Landmasses(country);
            int Label(ushort p) => p < lab.Length ? lab[p] : -1;

            // how likely a war with each neighbour is
            var neighbours = new NeighbourThreats(this, country);
            var weight = neighbours.Weight;
            var why = neighbours.Why;
            int Threat(ushort t) => neighbours.Of(t);

            // border provinces: their worst threat
            var border = new Dictionary<int, SortedDictionary<ushort, int>>(); // landmass -> province -> threat
            var threatsOn = new Dictionary<int, SortedDictionary<ushort, int>>(); // landmass -> threat country -> provinces
            var places = new Dictionary<int, SortedDictionary<ushort, int>>(); // landmass -> province -> garrison weight
            var war = Hoi4.War.Hoi4War.Instance;
            ushort capital = Hoi4.Map.Hoi4Capitals.Of(Tag(country));
            var ports = new HashSet<ushort>();
            if (Hoi4.Supply.Hoi4Ports.Available) foreach (ushort p in Hoi4.Supply.Hoi4Ports.Ports) ports.Add(p);
            // our side (AISide): our land and allied land near it, so the border posts stand on an ally's border too
            // (Germany lined up against Poland only on its own border, not in Slovakia or Bohemia); garrisons only
            // on our own land
            var side = AISide(country);
            foreach (ushort p in landProvinces)
            {
                if (!side[p] || Hoi4Regions.IsImpassable(p)) continue;
                int l = Label(p);
                if (l < 0) continue;
                int worst = 0;
                ushort by = 0;
                foreach (ushort n in Neighbours(p))
                {
                    ushort c = hourCtrl[n];
                    if (c == 0 || c == country || side[n] || Hoi4Regions.IsImpassable(n) || Hoi4Regions.IsWater(n)) continue;
                    int w = Threat(c);
                    if (w > worst || (w == worst && w > 0 && c < by)) { worst = w; by = c; }
                }
                if (worst > 0)
                {
                    if (!border.TryGetValue(l, out var b)) border[l] = b = new SortedDictionary<ushort, int>();
                    b[p] = worst;
                    if (!threatsOn.TryGetValue(l, out var tl)) threatsOn[l] = tl = new SortedDictionary<ushort, int>();
                    tl[by] = (tl.TryGetValue(by, out int k) ? k : 0) + 1;
                }
                if (hourCtrl[p] != country) continue;
                int g = (war != null ? war.VictoryPoints(p) : 0) + (p == capital ? CapitalWeight : 0) + (ports.Contains(p) ? PortWeight : 0);
                if (g > 0)
                {
                    if (!places.TryGetValue(l, out var pl)) places[l] = pl = new SortedDictionary<ushort, int>();
                    pl[p] = g;
                }
            }

            // free divisions per landmass, where they stand (or march to)
            var own = units.GetCountryUnits(country);
            own.Sort();
            var pool = new SortedDictionary<int, List<ushort>>();
            var at = new Dictionary<ushort, ushort>();
            FP use = FP.Zero;
            int counted = 0;
            foreach (ushort u in own)
            {
                if (!PeaceFree(u)) continue;
                ushort p = queue.IsUnitMoving(u) ? HeadingTo(u) : units.GetUnit(u).provinceID;
                int l = Label(p);
                if (l < 0) continue;
                at[u] = p;
                if (!pool.TryGetValue(l, out var list)) pool[l] = list = new List<ushort>();
                list.Add(u);
                var dv = divs.Get(u);
                if (dv != null) { use += dv.SupplyUse; counted++; }
            }
            FP avgUse = counted > 0 ? use / counted : FP.One;
            int Feeds(ushort p) =>
                avgUse > FP.Zero ? Math.Max(1, (Hoi4.Supply.Hoi4Supply.HubSupply(p) / avgUse).ToInt()) : BorderMax;

            ShipPeace(country, pool, border, Label, Feeds);

            ps.Target.Clear();
            var summary = new List<string>();
            foreach (var kv in pool)
            {
                int l = kv.Key;
                var list = kv.Value;
                var slots = new SortedDictionary<ushort, int>();
                int worst = 0;
                if (border.TryGetValue(l, out var b)) foreach (int w in b.Values) worst = Math.Max(worst, w);
                int toBorder = b != null ? (list.Count * ThreatShare(worst) + 50) / 100 : 0;
                int onBorder = b != null ? Spread(b, toBorder, slots, p => Math.Min(BorderMax, Feeds(p))) : 0;
                int garrisons = places.TryGetValue(l, out var pl) ? Spread(pl, list.Count - onBorder, slots, p => Feeds(p)) : 0;
                Assign(list, slots, at, ps.Target);
                var threats = new List<string>();
                if (threatsOn.TryGetValue(l, out var tl))
                    foreach (var t in tl) threats.Add($"{Tag(t.Key)} {weight[t.Key]} ({why[t.Key]}, {t.Value} provinces)");
                summary.Add($"{list.Count} divisions: {onBorder} on borders [{string.Join(", ", threats)}], {garrisons} garrisons");
            }
            if (summary.Count > 0)
                Core.Recording.SessionRecorder.Note("ai_peace", "plan", country, 0, 0, 0, string.Join(" | ", summary));
        }

        /// <summary>
        /// Landmasses short of border posts get divisions by sea (the peacetime ShipReserves): the country's border
        /// share (ThreatShare of its worst threat anywhere) is spread over every border province like Spread, each
        /// landmass's part is its target, and a landmass with fewer divisions than that gets the difference from
        /// landmasses with more than their own target, the ones nearest its port first, through the port nearest its
        /// border's middle. At most max(2, a twentieth of the free divisions) a week. Shipped divisions leave the
        /// pools (they take their place at the next plan, once landed). East Prussia faced Poland's northern border
        /// with the 4 divisions it started with.
        /// </summary>
        void ShipPeace(ushort country, SortedDictionary<int, List<ushort>> pool, Dictionary<int, SortedDictionary<ushort, int>> border,
                       Func<ushort, int> label, Func<ushort, int> feeds)
        {
            var units = gameState.Units;
            shipping.RemoveWhere(u => !units.HasUnit(u) || !units.MovementQueue.IsUnitMoving(u)); // landed, stopped or gone
            if (!Hoi4.Supply.Hoi4Ports.Available || border.Count == 0) return;
            var all = new SortedDictionary<ushort, int>();
            int worst = 0, total = 0;
            foreach (var kv in border) foreach (var x in kv.Value) { all[x.Key] = x.Value; worst = Math.Max(worst, x.Value); }
            foreach (var kv in pool) total += kv.Value.Count;
            var want = new SortedDictionary<ushort, int>();
            Spread(all, (total * ThreatShare(worst) + 50) / 100, want, p => Math.Min(BorderMax, feeds(p)));
            var target = new SortedDictionary<int, int>();
            var middle = new Dictionary<int, ushort>();
            foreach (var kv in border)
            {
                int t = 0;
                var ps = new List<ushort>(kv.Value.Keys);
                foreach (ushort p in ps) t += want.TryGetValue(p, out int w) ? w : 0;
                target[kv.Key] = t;
                middle[kv.Key] = ps[ps.Count / 2];
            }
            int Have(int l) => pool.TryGetValue(l, out var list) ? list.Count : 0;
            int Target(int l) => target.TryGetValue(l, out int t) ? t : 0;
            var shortBy = new List<(int gap, int l)>();
            foreach (var kv in target) if (kv.Value > Have(kv.Key)) shortBy.Add((kv.Value - Have(kv.Key), kv.Key));
            if (shortBy.Count == 0) return;
            shortBy.Sort((a, b) => a.gap != b.gap ? b.gap.CompareTo(a.gap) : a.l.CompareTo(b.l));
            movementRules ??= new Hoi4MovementRules(gameState);
            int left = Math.Max(2, total / 20);
            foreach (var (gapStart, l) in shortBy)
            {
                if (left <= 0) break;
                ushort toward = middle[l], port = 0;
                long bestKm = long.MaxValue;
                foreach (ushort p in Hoi4.Supply.Hoi4Ports.Ports) // sorted
                {
                    if (label(p) != l || !movementRules.CanUsePort(country, p)) continue;
                    long km = Hoi4Movement.TryDistanceKm(p, toward, out FP d) ? d.RawValue : long.MaxValue - 1;
                    if (km < bestKm) { bestKm = km; port = p; }
                }
                if (port == 0) continue; // no port of ours there: nothing can land
                var donors = new List<(long km, ushort u, int from)>();
                foreach (var kv in pool)
                {
                    if (kv.Key == l || Have(kv.Key) <= Target(kv.Key)) continue;
                    foreach (ushort u in kv.Value)
                        if (!units.MovementQueue.IsUnitMoving(u))
                            donors.Add((Hoi4Movement.TryDistanceKm(units.GetUnit(u).provinceID, port, out FP d) ? d.RawValue : long.MaxValue, u, kv.Key));
                }
                donors.Sort((a, b) => a.km != b.km ? a.km.CompareTo(b.km) : a.u.CompareTo(b.u));
                var shipped = new List<ushort>();
                int gap = gapStart, failed = 0;
                foreach (var (_, u, from) in donors)
                {
                    if (gap <= 0 || left <= 0 || failed >= ShipTries) break;
                    if (Have(from) <= Target(from)) continue; // its landmass has no more to spare
                    if (!OrderMove(u, units.GetUnit(u), port, log: false)) { failed++; continue; }
                    pool[from].Remove(u);
                    shipping.Add(u);
                    shipped.Add(u);
                    gap--;
                    left--;
                }
                if (shipped.Count > 0)
                    Core.Recording.SessionRecorder.Note("ai_peace", "ship", country, 0, port, toward,
                        $"{shipped.Count} divisions by sea to the port in {port} (its border wants {Target(l)}, has {Have(l)}): {string.Join(" ", shipped)}");
            }
        }

        /// <summary>Hand out COUNT places over the provinces by weight (D'Hondt: the next goes to the highest weight /
        /// (places it has + 1), ties to the lower id), each at most cap(p) places; adds to SLOTS, returns how many.</summary>
        static int Spread(SortedDictionary<ushort, int> weights, int count, SortedDictionary<ushort, int> slots, Func<ushort, int> cap)
        {
            if (count <= 0 || weights.Count == 0) return 0;
            var have = new Dictionary<ushort, int>();
            var caps = new Dictionary<ushort, int>();
            foreach (ushort p in weights.Keys) caps[p] = cap(p) - (slots.TryGetValue(p, out int s) ? s : 0);
            int given = 0;
            while (given < count)
            {
                ushort best = 0;
                long bestNum = -1, bestDen = 1;
                foreach (var kv in weights)
                {
                    int h = have.TryGetValue(kv.Key, out int x) ? x : 0;
                    if (h >= caps[kv.Key]) continue;
                    long num = kv.Value, den = h + 1;
                    if (bestNum < 0 || num * bestDen > bestNum * den) { best = kv.Key; bestNum = num; bestDen = den; }
                }
                if (bestNum < 0) break; // every province full
                have[best] = (have.TryGetValue(best, out int y) ? y : 0) + 1;
                slots[best] = (slots.TryGetValue(best, out int z) ? z : 0) + 1;
                given++;
            }
            return given;
        }

        /// <summary>Divisions to places: those standing on (or marching to) a place keep it, then the nearest
        /// division-place pairs (straight-line km, ties by ids).</summary>
        static void Assign(List<ushort> divisions, SortedDictionary<ushort, int> slots, Dictionary<ushort, ushort> at, SortedDictionary<ushort, ushort> target)
        {
            var left = new SortedDictionary<ushort, int>(slots);
            var free = new List<ushort>();
            foreach (ushort u in divisions)
            {
                ushort p = at[u];
                if (left.TryGetValue(p, out int n) && n > 0) { left[p] = n - 1; target[u] = p; }
                else free.Add(u);
            }
            var pairs = new List<(long km, ushort u, ushort p)>();
            foreach (ushort u in free)
                foreach (var kv in left)
                    if (kv.Value > 0)
                        pairs.Add((Hoi4Movement.TryDistanceKm(at[u], kv.Key, out FP d) ? d.RawValue : long.MaxValue, u, kv.Key));
            pairs.Sort((a, b) => a.km != b.km ? a.km.CompareTo(b.km) : a.u != b.u ? a.u.CompareTo(b.u) : a.p.CompareTo(b.p));
            var placed = new HashSet<ushort>();
            foreach (var (_, u, p) in pairs)
            {
                if (placed.Contains(u) || left[p] <= 0) continue;
                left[p]--;
                target[u] = p;
                placed.Add(u);
            }
        }

        void IssuePeaceOrders(ushort country, PeaceState ps)
        {
            if (ps.Target.Count == 0) return;
            var units = gameState.Units;
            var queue = units.MovementQueue;
            int cap = Math.Max(4, units.GetCountryUnits(country).Count / 10);
            var moved = new List<string>();
            var gone = new List<ushort>();
            foreach (var kv in ps.Target)
            {
                if (moved.Count >= cap) break;
                ushort u = kv.Key, p = kv.Value;
                if (!units.HasUnit(u) || units.GetUnit(u).countryID != country) { gone.Add(u); continue; }
                var unit = units.GetUnit(u);
                if (unit.provinceID == p) continue;
                if (queue.IsUnitMoving(u)) continue; // on its way (or busy with another order)
                if (!PeaceFree(u)) continue;
                if (!OrderMove(u, unit, p, log: false)) { gone.Add(u); continue; }
                moved.Add($"{u} {unit.provinceID}->{p}");
            }
            foreach (ushort u in gone) ps.Target.Remove(u);
            if (moved.Count > 0)
                Core.Recording.SessionRecorder.Note("ai_peace", "move", country, 0, 0, 0, $"{moved.Count} divisions to their places: {string.Join(", ", moved)}");
        }
    }
}
