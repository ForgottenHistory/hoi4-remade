using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using Hoi4.Navy;
using Newtonsoft.Json.Linq;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Production
{
    /// <summary>One naval production line: ships of one design (or convoys), built by dockyards.</summary>
    public sealed class NavalLine
    {
        public int Id;               // unique within the country
        public string Design;        // Hoi4ShipDesigns id ("GER:Type II"), or "convoy"
        public int Requested;        // dockyards the line asks for
        public int Active;           // dockyards it got today
        public FP Progress;          // IC toward the next ship
        public int Amount = -1;      // ships still to build (-1: until removed)
        public string NextName;      // the next ship's name (a history or script line's), null: from its name group
        public FP OutputToday;
        public bool WaitingForMen;   // a ship is done but the manpower pool can't crew it
    }

    /// <summary>
    /// GAME: naval production (Docs/navy.md, phase 8; NDefines.NProduction, checked on a real game's daily country
    /// blocks in Tools/prototypes/navy/naval_production.py):
    /// - Dockyards: a state's dockyard buildings count for the country that uses the state's buildings, like military
    ///   factories.
    /// - Lines, in priority order, take dockyards top-down, each up to what it asks for and at most
    ///   DEFAULT_MAX_NAV_FACTORIES_PER_LINE 10 (convoys CONVOY_MAX 15, battleships, battlecruisers and carriers
    ///   CAPITAL_SHIP_MAX 5: our reading of which ships are capital).
    /// - A dockyard gives POWERED_FACTORY_SPEED_NAV 2.5 IC a day x (1 + industrial_capacity_dockyard). There is no
    ///   production efficiency: the real game's naval lines show 100% in every slot from the first day.
    /// - A ship is done when the line's progress reaches the design's build_cost_ic (the rest carries over); it takes
    ///   the design's manpower from the pool, and waits, its line full, while the pool can't give it. It comes into
    ///   service at the deployment base (Hoi4Navy.Commission); a line of a set amount ends after its last.
    /// - 1936: each naval OOB's ships under construction (common/hoi4_navy.json5 "lines"), their first ship that far
    ///   along. Scripts add lines the same way (add_equipment_production).
    /// - A line builds a design of its country's, or the 1936 or script line's own (another country's history
    ///   design); a player's or AI's new line needs the design's hull and modules researched.
    /// Not yet: the industrial organisations' (MIO) bonuses (Germany's real dockyards give 2.935 IC a day on day one,
    /// ours 2.875), resources, refits, the line's deployment choice, saving (production isn't saved yet).
    /// </summary>
    public sealed partial class Hoi4Production
    {
        const string NavyFile = "common/hoi4_navy.json5";
        public static readonly FP DockyardSpeed = FP.FromFraction(5, 2);   // POWERED_FACTORY_SPEED_NAV
        public const int NavalLineCap = 10, ConvoyLineCap = 15, CapitalLineCap = 5, MaxNavalLines = 64;
        static readonly HashSet<string> CapitalTypes = new HashSet<string> { "battleship", "battle_cruiser", "carrier" };

        readonly SortedDictionary<ushort, List<NavalLine>> naval = new SortedDictionary<ushort, List<NavalLine>>();
        readonly Dictionary<ushort, int> dockyardCount = new Dictionary<ushort, int>();
        readonly Dictionary<ushort, int> nextNavalId = new Dictionary<ushort, int>();
        int dockCountedUsers = int.MinValue, dockCountedBuildings = -1;
        ushort dockOutputId;

        /// <summary>Dockyards the country has (the states whose buildings it uses).</summary>
        public int Dockyards(ushort country)
        {
            CountDockyards();
            return dockyardCount.TryGetValue(country, out int n) ? n : 0;
        }

        /// <summary>The country's naval lines in priority order (empty when none). Read only.</summary>
        public IReadOnlyList<NavalLine> NavalLines(ushort country) =>
            naval.TryGetValue(country, out var l) ? l : (IReadOnlyList<NavalLine>)System.Array.Empty<NavalLine>();

        public NavalLine NavalLineOf(ushort country, int id)
        {
            if (naval.TryGetValue(country, out var l)) foreach (var x in l) if (x.Id == id) return x;
            return null;
        }

        /// <summary>Dockyards the country's naval lines ask for (each up to its cap).</summary>
        public int DockyardsRequested(ushort country)
        {
            int n = 0;
            foreach (var l in NavalLines(country)) n += System.Math.Min(l.Requested, LineCap(l.Design));
            return n;
        }

        /// <summary>The most dockyards a line of the design can use.</summary>
        public static int LineCap(string design)
        {
            if (design == Hoi4Navy.ConvoyDesign) return ConvoyLineCap;
            var d = Hoi4ShipDesigns.Get(design);
            return d != null && CapitalTypes.Contains(d.ShipType) ? CapitalLineCap : NavalLineCap;
        }

        /// <summary>IC a dockyard of the country gives a day.</summary>
        public FP DockyardRate(ushort country) =>
            DockyardSpeed * FP.Max(FP.Zero, FP.One + Hoi4.Modifiers.Hoi4Modifiers.Sum(country, dockOutputId));

        /// <summary>The IC one ship of the design costs (the convoy's from its design too).</summary>
        public static FP ShipCost(string design)
        {
            var d = Hoi4ShipDesigns.Get(design);
            return d != null ? d.Cost : FP.Zero;
        }

        void CountDockyards()
        {
            if (!Construction.Hoi4Buildings.Available || gameState == null) return;
            int users = Construction.Hoi4Buildings.UsersVersion(gameState);
            if (dockCountedUsers == users && dockCountedBuildings == Construction.Hoi4Buildings.Version) return;
            dockCountedUsers = users;
            dockCountedBuildings = Construction.Hoi4Buildings.Version;
            dockyardCount.Clear();
            foreach (var kv in Construction.Hoi4Buildings.Users(gameState))
            {
                int n = Construction.Hoi4Buildings.Level(kv.Key, "dockyard");
                if (n <= 0) continue;
                dockyardCount.TryGetValue(kv.Value, out int have);
                dockyardCount[kv.Value] = have + n;
            }
        }

        /// <summary>The 1936 naval lines (from Start, once the land lines are in).</summary>
        void LoadNavalLines()
        {
            dockOutputId = Hoi4.Modifiers.Hoi4Modifiers.Id("industrial_capacity_dockyard");
            Hoi4ShipDesigns.EnsureLoaded();
            string path = DataFileResolver.Resolve(NavyFile);
            if (!File.Exists(path)) return;
            JObject root;
            try { root = Json5Loader.LoadJson5File(path); }
            catch (System.Exception e)
            {
                ArchonLogger.LogError($"Hoi4Production: failed to read {path}: {e.Message}", "game_production");
                return;
            }
            int n = 0;
            foreach (var c in root.Properties())
            {
                ushort country = gameState.Countries.GetCountryIdFromTag(c.Name);
                if (country == 0 || !(c.Value["lines"] is JArray lines)) continue;
                foreach (JObject l in lines)
                {
                    string design = (string)l["design"];
                    if (Hoi4ShipDesigns.Get(design) == null) continue;
                    var line = AddNavalLine(country, design, (int?)l["requested"] ?? 1, (int?)l["amount"] ?? 1, null);
                    if (line != null)
                    {
                        line.Progress = ShipCost(design) * FP.FromDouble((double?)l["progress"] ?? 0);
                        n++;
                    }
                }
            }
            CountDockyards();
            int docks = 0;
            foreach (int d in dockyardCount.Values) docks += d;
            ArchonLogger.Log($"Hoi4Production: {n} naval lines, {docks} dockyards", "game_production");
        }

        // ---- changes (from the commands and scripts) ----------------------------------------------------

        /// <summary>Why the country can't start a line of the design (null: it can). A design of its own whose
        /// hull and modules it has researched, or convoys.</summary>
        public string CheckNavalLine(ushort country, string design)
        {
            if (country == 0 || !IsReady) return "no production";
            if (NavalLines(country).Count >= MaxNavalLines) return "too many lines";
            if (design == Hoi4Navy.ConvoyDesign) return null;
            var d = Hoi4ShipDesigns.Get(design);
            if (d == null) return "no such design";
            if (d.Tag != gameState.Countries.GetCountryTag(country)) return "not this country's design";
            return Hoi4ShipDesigns.CheckDesign(country, d);
        }

        /// <summary>A naval line at the bottom (amount -1: until removed). No checks (CheckNavalLine).</summary>
        public NavalLine AddNavalLine(ushort country, string design, int requested, int amount, string name)
        {
            if (!naval.TryGetValue(country, out var lines)) naval[country] = lines = new List<NavalLine>();
            if (lines.Count >= MaxNavalLines) return null;
            nextNavalId.TryGetValue(country, out int id);
            nextNavalId[country] = ++id;
            var l = new NavalLine
            {
                Id = id, Design = design, Requested = System.Math.Clamp(requested, 0, LineCap(design)),
                Amount = amount == 0 ? -1 : amount, NextName = string.IsNullOrEmpty(name) ? null : name,
            };
            lines.Add(l);
            LinesChanged?.Invoke(country);
            return l;
        }

        public bool SetNavalLine(ushort country, int id, int requested)
        {
            var l = NavalLineOf(country, id);
            if (l == null) return false;
            l.Requested = System.Math.Clamp(requested, 0, LineCap(l.Design));
            LinesChanged?.Invoke(country);
            return true;
        }

        public bool RemoveNavalLine(ushort country, int id)
        {
            var l = NavalLineOf(country, id);
            if (l == null) return false;
            naval[country].Remove(l);
            LinesChanged?.Invoke(country);
            return true;
        }

        /// <summary>A line switched to another design of the same hull's archetype keeps its progress (a refit-free
        /// change in the yard); to another archetype, none. The AI uses it when a role's design changes.</summary>
        public bool SwitchNavalLine(ushort country, int id, string design)
        {
            var l = NavalLineOf(country, id);
            if (l == null || l.Design == design) return false;
            var from = Hoi4ShipDesigns.Get(l.Design);
            var to = Hoi4ShipDesigns.Get(design);
            if (from == null || to == null || from.Archetype != to.Archetype) l.Progress = FP.Zero;
            l.Design = design;
            l.Requested = System.Math.Min(l.Requested, LineCap(design));
            l.NextName = null;
            LinesChanged?.Invoke(country);
            return true;
        }

        // ---- daily --------------------------------------------------------------------------------------

        /// <summary>Daily, from SimulateDay: dockyards to lines top-down, output, ships into service.</summary>
        void SimulateNavalDay()
        {
            CountDockyards();
            var navy = Hoi4Navy.Instance;
            var manpower = Hoi4.Units.Hoi4Manpower.Instance;
            foreach (var kv in naval)
            {
                ushort country = kv.Key;
                dockyardCount.TryGetValue(country, out int left);
                FP rate = DockyardRate(country);
                var lines = kv.Value;
                for (int i = 0; i < lines.Count; i++)
                {
                    var l = lines[i];
                    l.Active = System.Math.Min(System.Math.Min(l.Requested, LineCap(l.Design)), left);
                    left -= l.Active;
                    l.OutputToday = rate * l.Active;
                    FP cost = ShipCost(l.Design);
                    if (cost <= FP.Zero) continue;
                    l.Progress = FP.Min(l.Progress + l.OutputToday, cost * 2); // a waiting ship holds the line's work
                    while (l.Progress >= cost && l.Amount != 0)
                    {
                        FP men = Hoi4ShipDesigns.Get(l.Design)?.Stat("manpower") ?? FP.Zero;
                        if (men > FP.Zero && manpower != null && manpower.IsReady)
                        {
                            if (manpower.Available(country) < men)
                            {
                                if (!l.WaitingForMen)
                                    Core.Recording.SessionRecorder.Note("production", "ship_waits", country, 0, 0, 0,
                                        $"{l.Design}: no {men.ToFloat():0} men to crew it");
                                l.WaitingForMen = true;
                                break;
                            }
                            gameState.Resources.RemoveResource(country, Hoi4.Units.Hoi4Manpower.ResourceId, men);
                        }
                        l.WaitingForMen = false;
                        l.Progress -= cost;
                        if (l.Amount > 0) l.Amount--;
                        navy?.Commission(country, l.Design, l.NextName, "built");
                        l.NextName = null;
                    }
                    if (l.Amount == 0) { lines.RemoveAt(i--); LinesChanged?.Invoke(country); }
                }
            }
        }

        /// <summary>The weekly report's naval part: " | dockyards 10 | GER:Type II 1/1 2.9ic 75%".</summary>
        string NavalReport(ushort country)
        {
            if (Dockyards(country) == 0 && NavalLines(country).Count == 0) return "";
            var sb = new System.Text.StringBuilder($" || dockyards {Dockyards(country)}");
            foreach (var l in NavalLines(country))
            {
                FP cost = ShipCost(l.Design);
                int pct = cost > FP.Zero ? FP.Round(l.Progress * 100 / cost).ToInt() : 0;
                sb.Append($" | {l.Design} {l.Active}/{l.Requested} {l.OutputToday.ToFloat():0.0}ic {pct}%");
                if (l.Amount > 0) sb.Append($" x{l.Amount}");
            }
            return sb.ToString();
        }
    }
}
