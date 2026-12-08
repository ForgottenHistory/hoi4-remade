using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Core;
using Core.Recording;
using Hoi4.Map;
using UnityEngine;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME (debug): records play sessions with the engine's SessionRecorder so the game can be read
    /// afterwards (Tools/recorder, report.py first). Policy only: when to record (in the editor, once the
    /// player has a country), where (Recordings/ at the project root, gitignored), and the HOI4 tables.
    /// The engine adds meta.json, countries, commands, log and notes (SessionRecorder.Note, called by the
    /// AI, plans and combat); ProvinceControlSource adds control.tsv. The HOI4 tables:
    ///   divisions.tsv    a row whenever a division's province, destination, plan, slot, army or state changes;
    ///                    a full snapshot ("snap") at the start and every snapshotDays; "gone" when it dies
    ///   plans.tsv        a row whenever a plan's figures change: divisions, slotted, holding, marching, away
    ///                    (idle but not on its slot: should not last), unslotted; "removed" at the end
    ///   plan_fronts.tsv  the provinces of each front of a plan, in line order, whenever they change
    ///   battles.tsv      every battle every hour: who fights, who is within the width, the bar, organisation
    ///   hubs.tsv         supply hubs (Hoi4Railways): every hub at the start, then a row whenever one's controller,
    ///                    connection, rail level, distance (rail links from the capital) or capacity changes; ready_day = the day its own province's rail is converted (0: is)
    ///   world.tsv        every country daily: factories, dockyards, manpower, divisions, controlled states, ideology,
    ///                    faction, enemies; states.tsv every state's owner and controller, changes only (WorldSource)
    ///   navy.tsv         task forces (Hoi4Navy): a row whenever one's country, province, destination, mission or number of ships changes
    ///                    ("change"), a full snapshot ("snap") at the start and every snapshotDays, "gone" when it goes
    /// Records after everything else in the hour (Hoi4Simulation) and only reads.
    /// </summary>
    public sealed class Hoi4Recorder : MonoBehaviour
    {
        [Tooltip("Record play sessions in the editor (Recordings/ at the project root)")] public bool record = true;
        [Tooltip("Recordings to keep; older ones are deleted when a new one starts")] public int keep = 12;
        [Tooltip("Full division snapshot every this many game days")] public int snapshotDays = 7;

        public static Hoi4Recorder Instance { get; private set; }

#if UNITY_EDITOR
        // On/off switch remembered per machine (EditorPrefs): menu HOI4 > Record Sessions. Recording costs
        // simulation time (about 15 ms per game day in a large war), so turn it off for clean profiles.
        const string EnabledPref = "Hoi4.Recorder.Enabled";
        const string MenuPath = "HOI4/Record Sessions";

        static bool Enabled
        {
            get => UnityEditor.EditorPrefs.GetBool(EnabledPref, true);
            set => UnityEditor.EditorPrefs.SetBool(EnabledPref, value);
        }

        [UnityEditor.MenuItem(MenuPath)]
        static void ToggleEnabled()
        {
            Enabled = !Enabled;
            // Off during play: stop now (the recording so far stays). On during play: takes effect next Play.
            if (!Enabled && Instance != null && Instance.session != null)
            {
                Instance.session.Stop();
                Instance.session = null;
            }
            ArchonLogger.Log($"Hoi4Recorder: session recording {(Enabled ? "on (from the next Play)" : "off")}", "game_units");
        }

        [UnityEditor.MenuItem(MenuPath, true)]
        static bool ToggleEnabledValidate()
        {
            UnityEditor.Menu.SetChecked(MenuPath, Enabled);
            return true;
        }
#else
        static bool Enabled => false;
#endif

        SessionRecorder session;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            if (!Application.isEditor) return;
            if (!Enabled) return; // switched off: HOI4 > Record Sessions
            var go = new GameObject("Hoi4Recorder");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Recorder>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            session?.Stop();
            session = null;
            if (Instance == this) Instance = null;
        }

        void OnApplicationQuit() => session?.Stop();

        static ushort Player
        {
            get
            {
                var p = StarterKit.Initializer.Instance?.PlayerState;
                return p != null && p.HasPlayerCountry ? p.PlayerCountryId : (ushort)0;
            }
        }

        IEnumerator Start()
        {
            if (!record) yield break;
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || Engine.ArchonEngine.Instance.GameState.Time == null
                   || StarterKit.Initializer.Instance == null || !StarterKit.Initializer.Instance.IsInitialized)
                yield return null;
            var gameState = Engine.ArchonEngine.Instance.GameState;
            // Once the player has a country (or time runs without one: an observer game)
            while (Player == 0 && gameState.Time.CurrentTick == 0) yield return null;

            string tag = Player != 0 ? gameState.Countries.GetCountryTag(Player) : "OBS";
            var options = new RecordingOptions
            {
                Root = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Recordings"),
                Name = $"{DateTime.Now:yyyyMMdd_HHmmss}_{tag}",
                Keep = keep,
            };
            options.Meta["player"] = Player != 0 ? tag : "";
            options.Meta["player_id"] = Player.ToString();
            gameState.Time?.JoinNow(); // the sources' first snapshot reads the game state: wait for hours that are out
            session = SessionRecorder.Start(gameState, options);
            if (session == null) yield break;
            // what the game was set to before recording began (chosen at the start, paused): game rules, AI values
            Hoi4.Rules.Hoi4GameRules.NoteInForce("in force");
            Hoi4.AI.Hoi4AISettings.NoteInForce("in force");
            session.Add(new BattlesSource());
            session.Add(new DivisionsSource(snapshotDays));
            session.Add(new PlansSource());
            session.Add(new HubsSource());
            session.Add(new SupplySource());
            session.Add(new WeatherSource());
            session.Add(new NavySource(snapshotDays));
            session.Add(new NavalBattlesSource());
            session.Add(new ConvoysSource(snapshotDays));
            session.Add(new DominanceSource(snapshotDays));
            session.Add(new ProvinceControlSource(p => !Hoi4Regions.IsWater(p)));
            session.Add(new WorldSource());
            session.Flush();
        }

        /// <summary>From Hoi4Simulation at the end of every game hour.</summary>
        public void AfterHour() => session?.Record();

        // --- HOI4 tables ------------------------------------------------------------------------------

        sealed class BattlesSource : IRecordingSource
        {
            RecordingTable table;

            public void Begin(SessionRecorder r) =>
                table = r.Table("battles", "to\tfrom\tpercent\tattackers\tdefenders\tattacker_front\tdefender_front\tattacker_org\tdefender_org" +
                                           "\tterrain\twidth\tdirections\triver\tdefender_entrenchment");

            public void Record(SessionRecorder r)
            {
                var gs = Engine.ArchonEngine.Instance?.GameState;
                foreach (var b in Hoi4Combat.Battles)
                {
                    if (b.Attackers == null) continue;
                    table.Row($"{b.To}\t{b.From}\t{b.AttackerPercent}\t{SessionRecorder.Join(b.Attackers)}\t{SessionRecorder.Join(b.Defenders)}" +
                              $"\t{SessionRecorder.Join(b.AttackerFront)}\t{SessionRecorder.Join(b.DefenderFront)}\t{OrgSum(b.Attackers)}\t{OrgSum(b.Defenders)}" +
                              $"\t{Hoi4.Map.Hoi4CombatTerrain.TerrainKey(gs, b.To)}\t{b.Width}\t{b.Directions}\t{(b.River == 2 ? "large" : b.River == 1 ? "small" : "")}" +
                              $"\t{MeanEntrenchment(b.DefenderFront)}");
                }
            }

            static string MeanEntrenchment(List<ushort> ids)
            {
                float sum = 0; int n = 0;
                foreach (ushort id in ids)
                {
                    var d = Hoi4Divisions.Instance?.Get(id);
                    if (d == null) continue;
                    sum += d.Entrenchment.ToFloat(); n++;
                }
                return n > 0 ? $"{sum / n:0.#}" : "";
            }

            static string OrgSum(List<ushort> ids)
            {
                float org = 0, max = 0;
                foreach (ushort id in ids)
                {
                    var d = Hoi4Divisions.Instance?.Get(id);
                    if (d == null) continue;
                    org += d.Organisation.ToFloat();
                    max += d.MaxOrganisation.ToFloat();
                }
                return $"{org:0}/{max:0}";
            }
        }

        sealed class DivisionsSource : IRecordingSource
        {
            readonly int snapshotDays;
            readonly Dictionary<ushort, string> last = new Dictionary<ushort, string>();
            readonly Dictionary<ushort, (ushort, ushort, ushort, int, ushort, int, string)> lastValues =
                new Dictionary<ushort, (ushort, ushort, ushort, int, ushort, int, string)>(); // compared hourly, no text
            RecordingTable table;
            ulong nextSnapshot;
            readonly HashSet<ushort> attacking = new HashSet<ushort>(), defending = new HashSet<ushort>(), alive = new HashSet<ushort>();
            readonly List<ushort> gone = new List<ushort>();
            // An hour's divisions to look at, between the weekly snapshots: those Hoi4UnitChanges marked (moved, ordered,
            // halted, created, gone, handed over, reassigned to a plan, slot or army) and those whose state can change
            // without a mark, this hour's and last hour's (in battle, retreating, borrowed for an attack, under a
            // manual order, on a train). Comparing all of them every hour cost 19 ms a game day in 1944.
            readonly List<ushort> look = new List<ushort>();
            readonly HashSet<ushort> lookSet = new HashSet<ushort>();
            HashSet<ushort> active = new HashSet<ushort>(), wasActive = new HashSet<ushort>();

            public DivisionsSource(int snapshotDays) => this.snapshotDays = Math.Max(1, snapshotDays);

            public void Begin(SessionRecorder r)
            {
                table = r.Table("divisions", "why\tid\ttag\tprovince\tdest\tplan\tslot\tarmy\tstate\torg\tstr");
                nextSnapshot = r.Tick;
                Hoi4UnitChanges.Attach(r.GameState.Units);
                Record(r); // the starting state
            }

            static ushort Destination(GameState gs, ushort id) => gs.Units.MovementQueue.GetFinalDestination(id);

            public void Record(SessionRecorder r)
            {
                var gs = r.GameState;
                var units = gs.Units;
                var divisions = Hoi4Divisions.Instance;
                var plans = Hoi4BattlePlans.Instance;
                var armies = Hoi4Armies.Instance;
                bool snapshot = r.Tick >= nextSnapshot;
                if (snapshot) nextSnapshot = r.Tick + (ulong)(snapshotDays * 24);

                attacking.Clear(); defending.Clear(); alive.Clear(); gone.Clear();
                foreach (var b in Hoi4Combat.Battles)
                {
                    if (b.Attackers != null) attacking.UnionWith(b.Attackers);
                    if (b.Defenders != null) defending.UnionWith(b.Defenders);
                }

                (active, wasActive) = (wasActive, active);
                active.Clear();
                active.UnionWith(attacking);
                active.UnionWith(defending);
                active.UnionWith(Hoi4Combat.Retreating);
                active.UnionWith(Hoi4Redeployment.Redeploying);
                if (plans != null) { active.UnionWith(plans.Borrowed); active.UnionWith(plans.ManualOrdered); }
                look.Clear();
                bool all = Hoi4UnitChanges.Take(look) | snapshot;
                List<ushort> ids;
                if (all) ids = units.GetAllUnits();
                else
                {
                    look.AddRange(active);
                    look.AddRange(wasActive);
                    lookSet.Clear();
                    ids = new List<ushort>(look.Count);
                    foreach (ushort id in look) if (lookSet.Add(id)) ids.Add(id);
                }
                ids.Sort();
                foreach (ushort id in ids)
                {
                    if (!units.HasUnit(id))
                    {
                        if (!all && last.ContainsKey(id)) gone.Add(id); // gone since it was last seen
                        continue;
                    }
                    alive.Add(id);
                    var u = units.GetUnit(id);
                    ushort dest = Destination(gs, id);
                    var plan = plans?.PlanOf(id);
                    ushort slot = plan != null && plan.Slot.TryGetValue(id, out ushort s) ? s : (ushort)0;
                    int army = armies?.ArmyOf(id)?.Id ?? 0;
                    string state =
                        Hoi4Combat.IsRetreating(id) ? "retreat" :
                        attacking.Contains(id) ? "attack" :
                        defending.Contains(id) ? "defend" :
                        plans != null && plans.IsBorrowed(id) ? "ai_attack" :
                        plans != null && plans.HasManualOrder(id) ? (dest != 0 ? "manual_march" : "manual") :
                        dest != 0 && Hoi4Redeployment.IsRedeploying(id) ? "rail" :
                        dest != 0 ? "march" : "idle";
                    var values = (u.countryID, u.provinceID, dest, plan?.Id ?? 0, slot, army, state);
                    bool changed = !lastValues.TryGetValue(id, out var before) || !before.Equals(values);
                    if (!changed && !snapshot) continue;
                    lastValues[id] = values;
                    string key = $"{r.Tag(u.countryID)}\t{u.provinceID}\t{dest}\t{plan?.Id ?? 0}\t{slot}\t{army}\t{state}";
                    last[id] = key;
                    var d = divisions?.Get(id);
                    string org = d != null && d.MaxOrganisation.ToFloat() > 0 ? ((int)(100 * d.Organisation.ToFloat() / d.MaxOrganisation.ToFloat())).ToString() : "";
                    string str = d != null && d.MaxStrength.ToFloat() > 0 ? ((int)(100 * d.Strength.ToFloat() / d.MaxStrength.ToFloat())).ToString() : "";
                    table.Row($"{(snapshot ? "snap" : "change")}\t{id}\t{key}\t{org}\t{str}");
                }
                if (all) foreach (ushort id in last.Keys) if (!alive.Contains(id)) gone.Add(id);
                gone.Sort();
                foreach (ushort id in gone)
                {
                    table.Row($"gone\t{id}\t{last[id]}\t\t");
                    last.Remove(id);
                    lastValues.Remove(id);
                }
            }
        }

        sealed class HubsSource : IRecordingSource
        {
            RecordingTable table;
            readonly Dictionary<ushort, string> last = new Dictionary<ushort, string>();
            int version = -1;

            public void Begin(SessionRecorder r)
            {
                table = r.Table("hubs", "hub	state	tag	capital	connected	level	distance	capacity	ready_day");
                Record(r);
            }

            public void Record(SessionRecorder r)
            {
                if (!Hoi4.Supply.Hoi4Railways.Available || Hoi4.Supply.Hoi4Railways.Version == version) return;
                version = Hoi4.Supply.Hoi4Railways.Version;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                foreach (ushort p in Hoi4.Supply.Hoi4Railways.HubProvinces)
                {
                    string key;
                    if (Hoi4.Supply.Hoi4Railways.TryGetHub(p, out var h))
                        key = $"{r.Tag(h.Country)}	{(h.IsCapital ? 1 : 0)}	{(h.Connected ? 1 : 0)}	{h.Level}	{h.Distance}	{h.Capacity.ToDouble().ToString("0.0", inv)}	{Hoi4.Supply.Hoi4Railways.ReadyDay(r.GameState, p)}";
                    else if (last.ContainsKey(p)) key = "	0	0	0	0	0	0"; // a capital-only hub no longer a capital
                    else continue;
                    if (last.TryGetValue(p, out string before) && before == key) continue;
                    last[p] = key;
                    table.Row($"{p}	{Hoi4Regions.State(p)}	{key}");
                }
            }
        }

        /// <summary>supply.tsv: each country's divisions against their supply, weekly. division_supply.tsv: a division's
        /// supply ratio and target whenever the ratio moves into another 10% band.</summary>
        sealed class SupplySource : IRecordingSource
        {
            RecordingTable countries, divisions;
            readonly Dictionary<ushort, int> band = new Dictionary<ushort, int>();
            readonly List<ushort> ids = new List<ushort>();
            long lastWeek = -1, lastDay = -1;

            public void Begin(SessionRecorder r)
            {
                countries = r.Table("supply", "tag	divisions	need	from_state	from_hubs	full	under_half	mean_ratio");
                divisions = r.Table("division_supply", "unit	tag	province	ratio	target	lack	hub_supply	state_supply");
            }

            public void Record(SessionRecorder r)
            {
                if (Hoi4Divisions.Instance == null || r.GameState == null) return;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                long week = (long)(r.GameState.Time.CurrentTick / (24 * 7));
                if (week != lastWeek)
                {
                    lastWeek = week;
                    var tags = new List<ushort>();
                    foreach (var kv in Hoi4.Supply.Hoi4Supply.Countries) tags.Add(kv.Key);
                    tags.Sort();
                    foreach (ushort c in tags)
                    {
                        Hoi4.Supply.Hoi4Supply.TryGetCountry(c, out var s);
                        if (s.Divisions == 0) continue;
                        countries.Row($"{r.Tag(c)}	{s.Divisions}	{s.Need.ToDouble().ToString("0.00", inv)}	{s.FromState.ToDouble().ToString("0.00", inv)}	"
                                      + $"{s.FromHubs.ToDouble().ToString("0.00", inv)}	{s.Full}	{s.UnderHalf}	{(s.RatioSum.ToDouble() / s.Divisions).ToString("0.00", inv)}");
                    }
                }
                long day = (long)(r.GameState.Time.CurrentTick / 24);
                if (day == lastDay) return; // ratios change only in the daily supply step
                lastDay = day;
                ids.Clear();
                ids.AddRange(Hoi4Divisions.Instance.All.Keys);
                ids.Sort();
                foreach (ushort id in ids)
                {
                    if (!r.GameState.Units.HasUnit(id)) continue;
                    double ratio = Hoi4.Supply.Hoi4Supply.Ratio(id).ToDouble();
                    int b = (int)System.Math.Floor(ratio * 10 + 1e-9);
                    if (band.TryGetValue(id, out int before) ? before == b : b >= 10) { band[id] = b; continue; } // full from the start: no row
                    band[id] = b;
                    var u = r.GameState.Units.GetUnit(id);
                    ushort p = u.provinceID;
                    divisions.Row($"{id}	{r.Tag(u.countryID)}	{p}	{ratio.ToString("0.00", inv)}	{Hoi4.Supply.Hoi4Supply.TargetRatio(id).ToDouble().ToString("0.00", inv)}	{Hoi4.Supply.Hoi4Supply.Lack(id).ToDouble().ToString("0.00", inv)}	"
                                  + $"{Hoi4.Supply.Hoi4Supply.HubSupply(p).ToDouble().ToString("0.00", inv)}	{Hoi4.Supply.Hoi4Supply.StateSupply(r.GameState, p).ToDouble().ToString("0.0", inv)}");
                }
            }
        }

        /// <summary>navy.tsv: task forces (see the class summary).</summary>
        /// <summary>naval_battles.tsv: every naval battle every hour, a row a side.</summary>
        sealed class NavalBattlesSource : IRecordingSource
        {
            RecordingTable table;

            public void Begin(SessionRecorder r) =>
                table = r.Table("naval_battles", "battle\tprovince\thour\tside\ttag\ttask_forces\tships\tescaping\thp\tmax_hp\torg\tmax_org\tsunk\tescaped\thp_lost");

            public void Record(SessionRecorder r)
            {
                var navy = Hoi4.Navy.Hoi4Navy.Instance;
                if (navy == null || !navy.IsLoaded || r.GameState == null) return;
                foreach (var b in navy.Battles)
                    for (int side = 0; side < 2; side++)
                    {
                        int ships = 0, escaping = 0;
                        FP hp = FP.Zero, maxHp = FP.Zero, org = FP.Zero, maxOrg = FP.Zero;
                        foreach (ushort u in b.Sides[side])
                        {
                            var tf = navy.TaskForce(u);
                            if (tf == null) continue;
                            foreach (var s in tf.Ships)
                            {
                                ships++;
                                if (navy.IsEscaping(s.Id)) escaping++;
                                hp += s.Strength; maxHp += s.MaxStrength; org += s.Organisation; maxOrg += s.MaxOrganisation;
                            }
                        }
                        table.Row($"{b.Id}\t{b.Province}\t{b.Hours}\t{side}\t{r.GameState.Countries.GetCountryTag(b.Country[side])}\t{b.Sides[side].Count}\t{ships}\t{escaping}" +
                                  $"\t{hp.ToFloat():0}\t{maxHp.ToFloat():0}\t{org.ToFloat():0}\t{maxOrg.ToFloat():0}\t{b.Sunk[side]}\t{b.Escaped[side]}\t{b.HpLost[side].ToFloat():0}");
                    }
            }
        }

        /// <summary>convoys.tsv: each country's convoys once a day when they changed, all of them every snapshot.</summary>
        sealed class ConvoysSource : IRecordingSource
        {
            readonly int snapshotDays;
            readonly Dictionary<ushort, string> last = new Dictionary<ushort, string>();
            RecordingTable table;
            long lastDay = -1, lastSnap = -1;

            public ConvoysSource(int snapshotDays) => this.snapshotDays = System.Math.Max(1, snapshotDays);

            public void Begin(SessionRecorder r) =>
                table = r.Table("convoys", "why\ttag\tconvoys\tat_sea\troutes\tneed\tassigned\tefficiency\tlost");

            public void Record(SessionRecorder r)
            {
                var navy = Hoi4.Navy.Hoi4Navy.Instance;
                if (navy == null || !navy.IsLoaded || r.GameState == null) return;
                long day = (long)(r.GameState.Time.CurrentTick / 24);
                if (day == lastDay) return;
                lastDay = day;
                bool snap = lastSnap < 0 || day - lastSnap >= snapshotDays;
                if (snap) lastSnap = day;
                foreach (ushort c in navy.ConvoyCountries())
                {
                    int routes = 0, need = 0, assigned = 0;
                    foreach (var rt in navy.RoutesOf(c)) { routes++; need += rt.Need; assigned += rt.Assigned; }
                    string row = $"{navy.Convoys(c)}\t{navy.TransferConvoys(c)}\t{routes}\t{need}\t{assigned}" +
                                 $"\t{navy.ConvoyEfficiency(c).ToFloat():0.00}\t{navy.ConvoysLost(c)}";
                    bool changed = !last.TryGetValue(c, out string was) || was != row;
                    last[c] = row;
                    if (snap || changed) table.Row($"{(snap ? "snap" : "change")}\t{r.GameState.Countries.GetCountryTag(c)}\t{row}");
                }
            }
        }

        /// <summary>dominance.tsv: naval dominance (Hoi4Navy.Dominance), every country in every region, weekly
        /// (control changes are naval/control notes). control: 1 the country's side controls, -1 its enemies, 0 neither.</summary>
        sealed class DominanceSource : IRecordingSource
        {
            readonly int snapshotDays;
            RecordingTable table;
            long lastSnap = -1;

            public DominanceSource(int snapshotDays) => this.snapshotDays = System.Math.Max(1, snapshotDays);

            public void Begin(SessionRecorder r) =>
                table = r.Table("dominance", "region\ttag\tdominance\ttarget\tcontrol");

            public void Record(SessionRecorder r)
            {
                var navy = Hoi4.Navy.Hoi4Navy.Instance;
                if (navy == null || !navy.IsLoaded || r.GameState == null) return;
                long day = (long)(r.GameState.Time.CurrentTick / 24);
                if (lastSnap >= 0 && day - lastSnap < snapshotDays) return;
                lastSnap = day;
                foreach (int region in navy.DominanceRegions())
                    foreach (var (c, v) in navy.DominanceOf(region))
                    {
                        int control = navy.HasNavalControl(c, region) ? 1 : navy.EnemyControls(c, region) ? -1 : 0;
                        table.Row($"{region}\t{r.GameState.Countries.GetCountryTag(c)}\t{v.ToInt()}\t{navy.DominanceTarget(region, c).ToInt()}\t{control}");
                    }
            }
        }

        sealed class NavySource : IRecordingSource
        {
            readonly int snapshotDays;
            readonly Dictionary<ushort, (ushort country, ushort province, string mission, int ships, ushort dest)> last = new Dictionary<ushort, (ushort, ushort, string, int, ushort)>();
            readonly List<ushort> gone = new List<ushort>();
            RecordingTable table;
            long lastSnap = -1;

            public NavySource(int snapshotDays) => this.snapshotDays = System.Math.Max(1, snapshotDays);

            public void Begin(SessionRecorder r) =>
                table = r.Table("navy", "why\tunit\ttag\tfleet\tname\tprovince\tdest\tmission\tships\ttypes\thp\tmax_hp\torg\tmax_org");

            public void Record(SessionRecorder r)
            {
                var navy = Hoi4.Navy.Hoi4Navy.Instance;
                if (navy == null || !navy.IsLoaded || r.GameState == null) return;
                long day = (long)(r.GameState.Time.CurrentTick / 24);
                bool snap = lastSnap < 0 || day - lastSnap >= snapshotDays;
                if (snap) lastSnap = day;
                var queue = navy.Units.MovementQueue;
                var seen = new HashSet<ushort>();
                foreach (var f in navy.Fleets)
                    foreach (ushort u in f.TaskForces)
                    {
                        var tf = navy.TaskForce(u);
                        if (tf == null) continue;
                        seen.Add(u);
                        ushort province = navy.Units.GetUnit(u).provinceID;
                        ushort dest = queue.IsUnitMoving(u) ? queue.GetFinalDestination(u) : (ushort)0;
                        var now = (f.Country, province, tf.Mission, tf.Ships.Count, dest);
                        bool changed = !last.TryGetValue(u, out var was) || was != now;
                        last[u] = now;
                        if (!snap && !changed) continue;
                        var kinds = new SortedDictionary<string, int>();
                        FP hp = FP.Zero, maxHp = FP.Zero, org = FP.Zero, maxOrg = FP.Zero;
                        foreach (var s in tf.Ships)
                        {
                            kinds[s.Type ?? "?"] = kinds.TryGetValue(s.Type ?? "?", out int n) ? n + 1 : 1;
                            hp += s.Strength; maxHp += s.MaxStrength; org += s.Organisation; maxOrg += s.MaxOrganisation;
                        }
                        string types = string.Join(",", System.Linq.Enumerable.Select(kinds, k => $"{k.Key}:{k.Value}"));
                        table.Row($"{(snap ? "snap" : "change")}\t{u}\t{r.GameState.Countries.GetCountryTag(f.Country)}\t{f.Id}\t{tf.Name}\t{province}"
                                  + $"\t{(dest != 0 ? dest.ToString() : "")}\t{tf.Mission}\t{tf.Ships.Count}\t{types}\t{hp.ToFloat():0}\t{maxHp.ToFloat():0}\t{org.ToFloat():0}\t{maxOrg.ToFloat():0}");
                    }
                gone.Clear();
                foreach (ushort u in last.Keys) if (!seen.Contains(u)) gone.Add(u);
                foreach (ushort u in gone)
                {
                    last.Remove(u);
                    table.Row($"gone\t{u}\t\t\t\t\t\t\t0\t\t\t\t\t");
                }
            }
        }

        /// <summary>weather.tsv, weekly per strategic region: its weather event, mean temperature, and the share of
        /// its land provinces under ground snow, deep snow and (unfrozen) mud.</summary>
        sealed class WeatherSource : IRecordingSource
        {
            RecordingTable table;
            long lastWeek = -1;

            public void Begin(SessionRecorder r) =>
                table = r.Table("weather", "region\tweather\ttemp\tsnow\tdeep_snow\tmud\tprovinces");

            public void Record(SessionRecorder r)
            {
                if (r.GameState == null || !Hoi4.Weather.Hoi4Weather.Available) return;
                long week = (long)(r.GameState.Time.CurrentTick / (24 * 7));
                if (week == lastWeek) return;
                lastWeek = week;
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var byRegion = new SortedDictionary<int, (double temp, int snow, int deep, int mud, int n, Hoi4.Weather.Hoi4Weather.Kind kind)>();
                foreach (int state in Hoi4.Map.Hoi4Regions.States)
                    foreach (ushort p in Hoi4.Map.Hoi4Regions.ProvincesOf(state))
                    {
                        int region = Hoi4.Map.Hoi4Regions.Region(p);
                        if (region < 0 || Hoi4.Map.Hoi4Regions.IsWater(p)) continue;
                        byRegion.TryGetValue(region, out var a);
                        int g = Hoi4.Weather.Hoi4Weather.GroundSnow(p);
                        byRegion[region] = (a.temp + Hoi4.Weather.Hoi4Weather.Temperature(p).ToDouble(), a.snow + (g == 1 ? 1 : 0),
                                            a.deep + (g == 2 ? 1 : 0), a.mud + (Hoi4.Weather.Hoi4Weather.IsMud(p) ? 1 : 0), a.n + 1,
                                            Hoi4.Weather.Hoi4Weather.KindAt(p));
                    }
                foreach (var kv in byRegion)
                {
                    var a = kv.Value;
                    if (a.n == 0) continue;
                    table.Row($"{kv.Key}\t{a.kind}\t{(a.temp / a.n).ToString("0.0", inv)}\t{(a.snow / (double)a.n).ToString("0.00", inv)}\t"
                              + $"{(a.deep / (double)a.n).ToString("0.00", inv)}\t{(a.mud / (double)a.n).ToString("0.00", inv)}\t{a.n}");
                }
            }
        }

        sealed class PlansSource : IRecordingSource
        {
            readonly Dictionary<int, (ushort, bool, ushort, int, int, int, int, int, int, int, object)> last =
                new Dictionary<int, (ushort, bool, ushort, int, int, int, int, int, int, int, object)>(); // compared hourly, no text
            readonly HashSet<int> alive = new HashSet<int>();
            readonly List<int> removed = new List<int>();
            readonly Dictionary<int, object> lastFronts = new Dictionary<int, object>(); // the fronts list: replaced when the line moves
            RecordingTable plansTable, frontsTable;

            public void Begin(SessionRecorder r)
            {
                plansTable = r.Table("plans", "plan\towner\tai\tcountry\tarmy\tdivisions\tslotted\tholding\tmarching\taway\tunslotted\tfronts");
                frontsTable = r.Table("plan_fronts", "plan\tfront\tcount\tprovinces");
                Record(r);
            }

            public void Record(SessionRecorder r)
            {
                var plans = Hoi4BattlePlans.Instance;
                if (plans == null) return;
                var units = r.GameState.Units;
                var queue = units.MovementQueue;
                alive.Clear(); removed.Clear();
                foreach (var plan in plans.Plans)
                {
                    alive.Add(plan.Id);
                    int slotted = 0, holding = 0, marching = 0, away = 0, unslotted = 0;
                    foreach (ushort u in plan.Units)
                    {
                        if (!units.HasUnit(u)) continue;
                        if (!plan.Slot.TryGetValue(u, out ushort slot)) { unslotted++; continue; }
                        slotted++;
                        if (units.GetUnit(u).provinceID == slot) holding++;
                        else if (queue.IsUnitMoving(u)) marching++;
                        else away++;
                    }
                    // the fronts list is replaced when the line moves, so its reference tells a change
                    var values = (plan.Owner, plan.IsAI, plan.Country, plan.ArmyId, plan.Units.Count, slotted, holding, marching, away, unslotted, (object)plan.Fronts);
                    if (!last.TryGetValue(plan.Id, out var before) || !before.Equals(values))
                    {
                        last[plan.Id] = values;
                        string fronts = "none";
                        if (plan.Fronts != null && plan.Fronts.Count > 0)
                        {
                            var parts = new List<string>();
                            foreach (var f in plan.Fronts) parts.Add(f.Count.ToString());
                            fronts = string.Join("+", parts);
                        }
                        plansTable.Row($"{plan.Id}\t{r.Tag(plan.Owner)}\t{(plan.IsAI ? 1 : 0)}\t{r.Tag(plan.Country)}\t{plan.ArmyId}\t{plan.Units.Count}\t{slotted}\t{holding}\t{marching}\t{away}\t{unslotted}\t{fronts}");
                    }

                    if (plan.Fronts == null) continue;
                    if (lastFronts.TryGetValue(plan.Id, out object beforeF) && ReferenceEquals(beforeF, plan.Fronts)) continue;
                    lastFronts[plan.Id] = plan.Fronts;
                    for (int i = 0; i < plan.Fronts.Count; i++)
                        frontsTable.Row($"{plan.Id}\t{i}\t{plan.Fronts[i].Count}\t{string.Join(",", plan.Fronts[i])}");
                }
                foreach (int id in last.Keys) if (!alive.Contains(id)) removed.Add(id);
                removed.Sort();
                foreach (int id in removed)
                {
                    plansTable.Row($"{id}\tremoved\t\t\t\t\t\t\t\t\t\t");
                    last.Remove(id);
                    lastFronts.Remove(id);
                }
            }
        }

        /// <summary>world.tsv: every existing country (one that owns a state) once a game day: factories, dockyards,
        /// manpower pool, divisions, controlled states, ruling ideology, faction and the countries it is at war with.
        /// states.tsv: every state's owner and controller on the first day, then a row where one changed. Both match
        /// the HOI4 recorder's tables of the same names (hoi4-recorder countryrec), so a run of ours can be set
        /// against a real HOI4 game of the same years (Tools/benchmark).</summary>
        sealed class WorldSource : IRecordingSource
        {
            RecordingTable world, statesTable;
            readonly Dictionary<int, (ushort owner, ushort ctrl)> lastState = new Dictionary<int, (ushort, ushort)>();
            readonly SortedDictionary<ushort, int> controlled = new SortedDictionary<ushort, int>();
            readonly Dictionary<ushort, int> divisions = new Dictionary<ushort, int>(), dockyards = new Dictionary<ushort, int>();
            readonly Dictionary<ushort, SortedSet<string>> enemies = new Dictionary<ushort, SortedSet<string>>();
            long lastDay = -1;

            public void Begin(SessionRecorder r)
            {
                world = r.Table("world", "tag\tnum_of_civilian_factories\tnum_of_military_factories\tnum_of_naval_factories\tmanpower\tnum_divisions\tnum_of_controlled_states\tideology\tfaction\tenemies");
                statesTable = r.Table("states", "state\towner\tcontroller");
            }

            public void Record(SessionRecorder r)
            {
                var gs = r.GameState;
                if (gs == null || !Hoi4Regions.Available) return;
                long day = (long)(gs.Time.CurrentTick / 24);
                if (day == lastDay) return;
                lastDay = day;

                var existing = new SortedSet<ushort>();
                controlled.Clear();
                foreach (int s in Hoi4Regions.States)
                {
                    ushort o = Hoi4.Scripts.Hoi4Script.StateOwner(s), c = Hoi4.Scripts.Hoi4Script.StateController(s);
                    if (o != 0) existing.Add(o);
                    if (c != 0) controlled[c] = controlled.TryGetValue(c, out int n) ? n + 1 : 1;
                    if (lastState.TryGetValue(s, out var before) && before == (o, c)) continue;
                    lastState[s] = (o, c);
                    statesTable.Row($"{s}\t{r.Tag(o)}\t{r.Tag(c)}");
                }

                divisions.Clear();
                if (Hoi4Divisions.Instance != null)
                    foreach (ushort id in Hoi4Divisions.Instance.All.Keys)
                        if (gs.Units.HasUnit(id))
                        {
                            ushort c = gs.Units.GetUnit(id).countryID;
                            divisions[c] = divisions.TryGetValue(c, out int n) ? n + 1 : 1;
                        }
                dockyards.Clear();
                if (Hoi4.Construction.Hoi4Buildings.Available)
                    foreach (var kv in Hoi4.Construction.Hoi4Buildings.Users(gs))
                        dockyards[kv.Value] = (dockyards.TryGetValue(kv.Value, out int n) ? n : 0) + Hoi4.Construction.Hoi4Buildings.Level(kv.Key, "dockyard");
                enemies.Clear();
                foreach (var w in Hoi4.Diplomacy.Hoi4Diplomacy.Wars)
                    foreach (ushort a in w.Attackers)
                        foreach (ushort d in w.Defenders)
                        {
                            Enemies(a).Add(r.Tag(d));
                            Enemies(d).Add(r.Tag(a));
                        }

                var construction = Hoi4.Construction.Hoi4Construction.Instance;
                var manpower = Hoi4Manpower.Instance;
                foreach (ushort c in existing)
                {
                    long men = manpower != null ? (long)manpower.Available(c).ToDouble() : 0;
                    string faction = Hoi4.Diplomacy.Hoi4Diplomacy.FactionName(c) ?? "";
                    string at = enemies.TryGetValue(c, out var e) ? string.Join(" ", e) : "";
                    world.Row($"{r.Tag(c)}\t{(construction != null ? construction.Civilian(c) : 0)}\t{(construction != null ? construction.Military(c) : 0)}\t"
                              + $"{(dockyards.TryGetValue(c, out int dy) ? dy : 0)}\t{men}\t{(divisions.TryGetValue(c, out int dv) ? dv : 0)}\t"
                              + $"{(controlled.TryGetValue(c, out int cs) ? cs : 0)}\t{Hoi4.Modifiers.Hoi4Politics.Ruling(c)}\t{faction}\t{at}");
                }
            }

            SortedSet<string> Enemies(ushort c)
            {
                if (!enemies.TryGetValue(c, out var set)) enemies[c] = set = new SortedSet<string>();
                return set;
            }
        }
    }
}
