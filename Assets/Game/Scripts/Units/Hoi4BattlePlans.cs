using System;
using System.Collections;
using System.Collections.Generic;
using Core;
using Core.Systems;

using Hoi4.Map;
using Map.Rendering.Border;
using UnityEngine;
using UnityEngine.Rendering;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.Units
{
    /// <summary>One battle plan: a front line along the border of its owner against a country, held by an
    /// army's divisions. The player's are drawn with the tool; an AI country's (IsAI) are made by its war AI
    /// (Hoi4BattlePlans.AICountry), one per army and enemy its section faces, and drawn only with ShowAIPlans.</summary>
    public sealed class Hoi4BattlePlan
    {
        public int Id;
        public ushort Owner;                        // the country whose divisions hold the line
        public bool IsAI;                           // made by the war AI: drawn only with ShowAIPlans, not the player's tools'
        public int ArmyId;                          // the army holding it
        public ushort Country;                      // the country the line is drawn against (0: a fallback line)
        // A fallback line (Hoi4BattlePlans.Fallback): the provinces it was drawn through, in drag order. It holds
        // those (its one front: the ones no enemy has taken) and follows no border. Null: a front line.
        public List<ushort> Line;
        public bool IsFallback => Line != null;
        // An area defence order (Hoi4BattlePlans.Area): the states the army guards and what in them. Its fronts
        // are the guarded provinces, most important first. Null: a line.
        public Hoi4AreaDefense Area;
        public bool IsArea => Area != null;
        /// <summary>A front line along a border (offensives start from these; they give the army its play buttons).</summary>
        public bool IsFront => Line == null && Area == null;
        // Presentation only (the player's plans): the traced border the line is drawn along
        public List<BorderArc> Arcs;                // the border arcs the line follows
        public List<List<Vector3>> Chains;          // the arcs joined into continuous polylines, enemy side on the left of travel
        public List<List<Vector3>> Drawn;           // Chains moved aside where other lines run along the same border (StackLines); null: as Chains
        public bool LabelsStacked;                  // the labels were placed on Drawn
        public List<List<Vector3>> Shown => Drawn ?? Chains;
        public bool TraceDirty;                     // the simulation moved the line: traced again at the next (throttled) redraw
        public readonly HashSet<ushort> Units = new HashSet<ushort>();
        public List<ushort> FrontProvinces;         // own provinces along the line, in line order (all fronts)
        public List<List<ushort>> Fronts;           // the same per separate stretch of the line (a pocket is its own front); simulation, from adjacency
        // The stretch of the border this line holds (its own front provinces): player lines cover only the stretch
        // they were drawn on, like HOI4, so a border split by a third country (Luxembourg between Belgium and
        // Alsace) is two lines. Follows the border as it moves. Null: the whole border (AI plans).
        public HashSet<ushort> Section;
        // A line dragged over part of a stretch (right-drag): the stretch's other front provinces, which it keeps out
        // as the border moves (new front provinces next to it join, these never do). Null: it holds whole stretches.
        public HashSet<ushort> Outside;
        // An AI defence line's divisions per province (Hoi4BattlePlans.AIDefence): spread by these instead of evenly.
        // Null: evenly.
        public Dictionary<ushort, int> Want;
        public readonly UnitMap<ushort> Slot = new UnitMap<ushort>(); // unit -> the front province it holds (marks changes: Hoi4UnitChanges)
        public readonly Dictionary<(ushort, int), bool> Reach = new Dictionary<(ushort, int), bool>(); // (province, front) reachable by land; cleared with the fronts
        public readonly Dictionary<ushort, int> FrontIndex = new Dictionary<ushort, int>(); // front province -> its front
        // Presentation: one label per front (a pocket gets its own), on that front's longest drawn stretch,
        // and the front each drawn stretch (Chains[i]) belongs to
        public readonly List<FrontLabel> Labels = new List<FrontLabel>();
        public readonly List<int> ChainFront = new List<int>();

        /// <summary>Divisions slotted on each front (an attack from the line still counts for its front).</summary>
        public int[] DivisionsPerFront()
        {
            var counts = new int[Fronts?.Count ?? 0];
            foreach (var kv in Slot)
                if (FrontIndex.TryGetValue(kv.Value, out int f) && f < counts.Length) counts[f]++;
            return counts;
        }
    }

    /// <summary>Text anchor on a front's line and a point a little further along it (the text's direction).</summary>
    public struct FrontLabel
    {
        public int Front;
        public Vector3 World, Ahead;
        public List<Vector3> Path;  // the line around the label (world, on the terrain): the text bends along it
        public int Anchor;          // index in Path of the label's centre
    }

    /// <summary>
    /// GAME: battle plans, HOI4's way of ordering a front: front lines here, offensives in
    /// Hoi4BattlePlans.Offensives.cs, fallback lines in Hoi4BattlePlans.Fallback.cs, area defence in
    /// Hoi4BattlePlans.Area.cs. The front line tool (button in
    /// Hoi4BattlePlanPanel) follows the cursor: hovering a country shows its border with the player as a green
    /// dashed line and stripes the player's provinces along it; a left click places the line in the colour
    /// of the army of the selected divisions, which get assigned to it unless they already follow another
    /// plan. The assigned divisions spread evenly over the own provinces along the line and hold them
    /// (Distribute); a manual move or halt takes a division off its plan. Every other division of an army
    /// with a plan joins one of the army's plans by itself (AutoAssign), and leaves it if it leaves the army. When provinces change hands the
    /// lines are traced again along the new border (RefreshPlans), so they follow the front as it moves;
    /// a plan whose country no longer borders its owner is removed.
    /// AI countries get the same front lines from their war AI (AICountry: theatres, armies and sections,
    /// Docs/war-ai.md), not drawn unless ShowAIPlans. Hoi4EnemyAI decides their attacks from the line; an
    /// attacking division keeps its slot (Borrow) and the line leaves it alone until the attack is over.
    /// Simulation and presentation are separate: which provinces form a front and in what order comes from
    /// the province adjacency graph with integer maths only (FrontsAgainst), so it is the same on every
    /// client and doesn't depend on the renderer. The drawn line is presentation: ribbons built from the
    /// engine's traced border arcs (IBorderArcSource), drawn by Hoi4/PlanLine, for the player's plans only.
    /// The province stripes come from a province-indexed texture (_Hoi4PlanTex) read in Hoi4MapModes.hlsl.
    /// Offensive plans (arrows to a target province) are in Hoi4BattlePlans.Offensives.cs.
    /// </summary>
    public sealed partial class Hoi4BattlePlans : MonoBehaviour
    {
        public static Hoi4BattlePlans Instance { get; private set; }

        const int TexWidth = 256;
        static readonly int PlanTexId = Shader.PropertyToID("_Hoi4PlanTex");
        static readonly int PlanActiveId = Shader.PropertyToID("_Hoi4PlanActive");
        static readonly int HeightmapId = Shader.PropertyToID("_HeightmapTexture");
        static readonly int HeightScaleId = Shader.PropertyToID("_HeightScale");
        static readonly int BoundsId = Shader.PropertyToID("_MapWorldBounds");

        [Tooltip("Placed front line width in map pixels (HOI4: about 1/6 of a European province)")] public float lineWidthPx = 1.7f;
        [Tooltip("Width of the unconfirmed (dashed) line relative to the placed one")] public float previewWidthScale = 0.75f;
        public Color previewColor = new Color(0.36f, 0.92f, 0.32f, 1f);
        [Tooltip("A plan under the cursor: its front line, or an offensive's arrow and objective line, turn this colour (HOI4)")]
        public Color hoverColor = new Color(0.36f, 0.92f, 0.32f, 1f);
        [Tooltip("The line or offensive under the cursor with the delete tool on")]
        public Color deleteHoverColor = new Color(0.95f, 0.22f, 0.18f, 1f);
        Color HotColor => DeleteActive ? deleteHoverColor : hoverColor;
        [Tooltip("Hovering: lines thinner than this on screen are still picked within it (screen px)")]
        public float hoverMinPx = 5f;

        GameState gameState;
        Material material;
        Mesh mesh;
        Texture2D planTex;
        Color32[] planPixels;
        bool dirtyMesh, dirtyTex;
        bool ready;

        List<BorderArc> allArcs;
        float mapHeightPx;
        Vector4 bounds;
        float worldPerPxX, worldPerPxZ;

        readonly List<Hoi4BattlePlan> plans = new List<Hoi4BattlePlan>();
        readonly UnitMap<Hoi4BattlePlan> planOf = new UnitMap<Hoi4BattlePlan>(); // marks changes (Hoi4UnitChanges)
        int nextId = 1;
        // On a manual order: unit -> the plan it left (0: none). Off its plan until the order is done (it stops),
        // then back to that plan, like HOI4
        readonly Dictionary<ushort, int> manualOrders = new Dictionary<ushort, int>();
        IDisposable[] subscriptions;
        bool borderDirty;
        readonly HashSet<ushort> dirtyCountries = new HashSet<ushort>();   // controllers that gained or lost land since the last refresh
        readonly HashSet<ushort> borrowed = new HashSet<ushort>();         // AI divisions off their line while they attack
        /// <summary>Divisions borrowed for an AI attack, and those under a manual order (read only: Hoi4Recorder).</summary>
        public IReadOnlyCollection<ushort> Borrowed => borrowed;
        public IReadOnlyCollection<ushort> ManualOrdered => manualOrders.Keys;
        readonly HashSet<Hoi4BattlePlan> dirtyPlans = new HashSet<Hoi4BattlePlan>(); // lost a division: spread again this hour
        // Orders the player just gave: the divisions have their places (the line shows its count at once), but
        // the marches there, a path search each, are ordered on the next game hour, not in the frame of the click
        readonly HashSet<Hoi4BattlePlan> pendingMarch = new HashSet<Hoi4BattlePlan>();
        /// <summary>Set by the commands that give an order while they run: Distribute slots without marching.</summary>
        public bool DeferMarch;
        bool simReady;                                                     // adjacency loaded: plans work even when drawing them fails
        ushort[] landProvinces;                                            // sorted
        ushort[][] landNeighbours;                                         // per province id: land neighbours, sorted
        ushort[] ctrl;                                                     // controller per province id, snapshot during a refresh
        readonly Dictionary<ushort, HashSet<ushort>> enemyLand = new Dictionary<ushort, HashSet<ushort>>(); // per country, this hour
        readonly Dictionary<ushort, List<ushort>> landByController = new Dictionary<ushort, List<ushort>>(); // this hour
        bool landByControllerBuilt;                                            // ... (its lists are kept, emptied, between hours)
        readonly Stack<HashSet<ushort>> spareSets = new Stack<HashSet<ushort>>(); // enemy-land sets of earlier hours, emptied
        readonly Dictionary<ushort, int[]> walkLabelBuffers = new Dictionary<ushort, int[]>(); // per country, reused every hour
        bool[] walkScratch;
        readonly List<ushort> walkQueue = new List<ushort>();
        readonly Dictionary<ushort, int[]> landmasses = new Dictionary<ushort, int[]>();       // Landmasses per country, this hour
        readonly Dictionary<ushort, int[]> landmassBuffers = new Dictionary<ushort, int[]>();  // ... reused every hour
        // Owner and controller of every land province, read once per hour (on first use) and shared by every
        // country's EnemyLand and WalkLabels: each used to read the whole map itself (two hash lookups per
        // province per country per hour)
        ushort[] hourOwner, hourCtrl;
        bool[] impassable; // static map data, by province id

        void SnapshotHour()
        {
            if (hourOwner != null) return;
            Hoi4Occupation.Snapshot(gameState, landNeighbours.Length, out hourCtrl, out hourOwner); // shared: read only
        }
        readonly Dictionary<ushort, int[]> walkLabels = new Dictionary<ushort, int[]>();                // per country, this hour
        readonly Dictionary<ushort, bool[]> aiSides = new Dictionary<ushort, bool[]>();                 // per AI country, this hour (AISide)

        /// <summary>
        /// An AI country's side of the front, this hour: the land it controls, and the land of allies it may stand in
        /// (Hoi4MovementRules.HasAccess) on its own landmasses (Landmasses: walkable from its own land). Its fronts
        /// run over both, so it stacks on an ally's border too (Germany left Slovakia's and Bohemia's borders with
        /// Poland to them); an ally's land its divisions can't walk to (Libya, Japan's China) stays the ally's. A hop
        /// limit (4) left eastern Slovakia out. The player's lines are drawn by the player: Ctrl(p) == owner for them.
        /// </summary>
        bool[] AISide(ushort country)
        {
            if (aiSides.TryGetValue(country, out var side)) return side;
            SnapshotHour();
            movementRules ??= new Hoi4MovementRules(gameState);
            side = new bool[landNeighbours.Length];
            var diplomacy = gameState.Diplomacy;
            int[] lab = Landmasses(country);
            var allied = new Dictionary<ushort, bool>();
            foreach (ushort p in landProvinces)
            {
                if (Hoi4Regions.IsImpassable(p)) continue;
                ushort c = hourCtrl[p];
                if (c == country) { side[p] = true; continue; }
                if (c == 0 || p >= lab.Length || lab[p] < 0) continue;
                if (!allied.TryGetValue(c, out bool ok))
                    allied[c] = ok = diplomacy.AreAllied(country, c) && !diplomacy.IsAtWar(country, c) && movementRules.HasAccess(country, c);
                side[p] = ok;
            }
            aiSides[country] = side;
            return side;
        }

        /// <summary>Whether the province is on the AI country's side of the front (AISide).</summary>
        public bool OnAISide(ushort country, ushort province) =>
            simReady && province < landNeighbours.Length && AISide(country)[province];
        // Path search results between two walkable pieces (or a lone province, -1 - id), per country, this hour:
        // the same for every province in them, so a failing search (the costliest kind) runs once, not per plan,
        // division and front every time a line moves
        readonly Dictionary<(ushort country, int from, int to), bool> pieceReach = new Dictionary<(ushort, int, int), bool>();
        int distributeSearches;
        Hoi4MovementRules movementRules;
        int[] hopDist, hopStamp;
        int hopRun;
        double distributeMs;

        // Hover preview
        ushort hoverProvince, hoverCountry;
        // Right-drag along a border (front line tool): the line from where the press was to the cursor
        bool lineDrag;
        ushort lineDragStart, lineDragCountry;
        Vector3 lineDragStartWorld;
        Vector2 lineDragPress;               // screen: a release without moving is a plain right click (cancel)
        List<BorderArc> previewArcs;
        List<List<Vector3>> previewChains;
        readonly HashSet<ushort> previewProvinces = new HashSet<ushort>();

        readonly List<Vector3> verts = new List<Vector3>();
        readonly List<Color> colors = new List<Color>();
        readonly List<Vector2> uvs = new List<Vector2>();
        readonly List<Vector2> styles = new List<Vector2>();
        readonly List<Vector2> centers = new List<Vector2>();
        readonly List<int> tris = new List<int>();

        /// <summary>True while the draw tool is on.</summary>
        public bool Active { get; private set; }
        public IReadOnlyList<Hoi4BattlePlan> Plans => plans;
        public event Action Changed;

        public Hoi4BattlePlan PlanOf(ushort unitId) => planOf.TryGetValue(unitId, out var p) ? p : null;
        public bool IsBorrowed(ushort unitId) => borrowed.Contains(unitId);         // an AI division off its line, attacking

        /// <summary>Debug: draw the AI's front lines and offensives too (menu HOI4 > Show AI Plans).</summary>
        public static bool ShowAIPlans { get; private set; }

        /// <summary>A plan is drawn: the player's always, the AI's only with ShowAIPlans.</summary>
        static bool IsDrawn(Hoi4BattlePlan plan) => !plan.IsAI || ShowAIPlans;

        /// <summary>Turn the AI plans' drawing on or off (they are traced when turned on).</summary>
        public static void SetShowAIPlans(bool on)
        {
            if (ShowAIPlans == on) return;
            ShowAIPlans = on;
            var me = Instance;
            if (me == null || !me.ready) return;
            if (on) foreach (var plan in me.plans) if (plan.IsAI) me.TraceLine(plan);
            me.dirtyMesh = true;
            Hoi4UnitCounters.Instance?.MarkDirty();
        }
        public bool HasManualOrder(ushort unitId) => manualOrders.ContainsKey(unitId); // a player division following a manual order

        public Hoi4BattlePlan GetPlan(int planId)
        {
            foreach (var p in plans) if (p.Id == planId) return p;
            return null;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            if (Instance != null) return;
            var go = new GameObject("Hoi4BattlePlans");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4BattlePlans>();
        }

        void Awake()
        {
            Instance = this;
            ShowAIPlans = ShowAIPreference; // menu HOI4 > Show AI Plans (editor)
            Changed += () => Hoi4UnitCounters.Instance?.MarkDirty(); // the no-orders mark follows plan and army membership
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            Hoi4.SaveLoad.Hoi4Saves.Loaded -= AfterLoad;
            Shader.SetGlobalFloat(PlanActiveId, 0f);
            if (subscriptions != null)
                foreach (var s in subscriptions) s?.Dispose();
            if (material != null) Destroy(material);
            if (mesh != null) Destroy(mesh);
            if (planTex != null) Destroy(planTex);
            DestroyOffensiveDrawing();
        }

        IEnumerator Start()
        {
            // Simulation: needs only the game state and the province graph
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.GameState == null
                   || Engine.ArchonEngine.Instance.GameState.Adjacencies == null
                   || Engine.ArchonEngine.Instance.GameState.Pathfinding == null
                   || !Engine.ArchonEngine.Instance.GameState.Pathfinding.IsInitialized)
                yield return null;
            var engine = Engine.ArchonEngine.Instance;
            gameState = engine.GameState;
            BuildLandGraph();
            // synchronous: in order with the hour (the queued events come after however many hours a frame ran, so
            // which hour refreshed the plans depended on the frames)
            var provinces = gameState.Provinces;
            System.Action<ushort, ushort, ushort> changed = (p, a, b) => MarkBorder(a, b);
            provinces.ControllerChanged += changed;
            provinces.OwnerChanged += changed;
            subscriptions = new IDisposable[]
            {
                new Hoi4Unhook(() => { provinces.ControllerChanged -= changed; provinces.OwnerChanged -= changed; }),
            };
            ClearRefreshCaches(); // a new game state: its versions start over
            borderDirty = true; // first hour: the AI draws its lines for the wars already going
            simReady = true;
            RegisterSave(); // Hoi4BattlePlans.Save.cs

            // Presentation: the tool and the drawn lines
            while (Hoi4UnitSelection.Instance == null || Hoi4UnitCounters.Instance == null || !Hoi4UnitCounters.Instance.IsReady)
                yield return null;

            var shader = Shader.Find("Hoi4/PlanLine");
            if (shader == null)
            {
                ArchonLogger.LogWarning("Hoi4BattlePlans: Hoi4/PlanLine shader missing, battle plans disabled", "game_units");
                yield break;
            }
            var counters = Hoi4UnitCounters.Instance;
            bounds = counters.MapWorldBounds;
            mapHeightPx = engine.TextureManager.MapHeight;
            worldPerPxX = counters.WorldPerMapPixel;
            worldPerPxZ = bounds.w / Mathf.Max(mapHeightPx, 1f);

            material = new Material(shader) { name = "Hoi4PlanLine" };
            var mask = LoadTexture("gfx/maparrows/front_mask.png");
            var pattern = LoadTexture("gfx/maparrows/front_pattern.png");
            if (mask == null || pattern == null)
            {
                ArchonLogger.LogWarning("Hoi4BattlePlans: gfx/maparrows/front_mask.png missing (rerun Tools/hoi4_convert.py), battle plans disabled", "game_units");
                yield break;
            }
            var pmask = LoadTexture("gfx/maparrows/preview_mask.png");
            var ppattern = LoadTexture("gfx/maparrows/preview_pattern.png");
            if (pmask != null && ppattern != null)
            {
                material.SetTexture("_PreviewMaskTex", pmask);
                material.SetTexture("_PreviewPatternTex", ppattern);
            }
            material.SetTexture("_MaskTex", mask);
            material.SetTexture("_PatternTex", pattern);
            var umask = LoadTexture("gfx/maparrows/front_unassigned_mask.png");
            material.SetTexture("_UnassignedMaskTex", umask != null ? umask : mask); // older data: drawn like a held front
            var fmask = LoadTexture("gfx/maparrows/fallback_mask.png");
            var fpattern = LoadTexture("gfx/maparrows/fallback_pattern.png");
            var fumask = LoadTexture("gfx/maparrows/fallback_unassigned_mask.png");
            if (fmask != null && fpattern != null)
            {
                material.SetTexture("_FallbackMaskTex", fmask);
                material.SetTexture("_FallbackPatternTex", fpattern);
                material.SetTexture("_FallbackUnassignedMaskTex", fumask != null ? fumask : fmask);
            }
            else ArchonLogger.LogWarning("Hoi4BattlePlans: gfx/maparrows/fallback_mask.png missing (rerun Tools/hoi4_convert.py), fallback lines drawn plain", "game_units");
            material.SetVector(BoundsId, bounds);
            if (counters.Heightmap != null) material.SetTexture(HeightmapId, counters.Heightmap);
            material.SetFloat(HeightScaleId, counters.HeightScale);
            mesh = new Mesh { name = "Hoi4BattlePlans", indexFormat = IndexFormat.UInt32 };

            planTex = new Texture2D(TexWidth, TexWidth, TextureFormat.RGBA32, false, linear: true)
            {
                filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, name = "Hoi4PlanTex"
            };
            planPixels = new Color32[TexWidth * TexWidth];
            planTex.SetPixelData(planPixels, 0);
            planTex.Apply(false);
            Shader.SetGlobalTexture(PlanTexId, planTex);
            Shader.SetGlobalFloat(PlanActiveId, 0f);
            SetUpOffensiveDrawing(counters);
            ready = true;
            foreach (var plan in plans) if (IsDrawn(plan)) TraceLine(plan); // placed before drawing was ready
            dirtyMesh = true;
        }

        /// <summary>Land provinces and their land neighbours, sorted (the engine's adjacency map has no fixed order).</summary>
        void BuildLandGraph()
        {
            var ids = gameState.Provinces.GetAllProvinceIds(Core.Systems.TempMemory.Allocator);
            var land = new List<ushort>(ids.Length);
            int max = 0;
            foreach (ushort id in ids)
            {
                max = Mathf.Max(max, id);
                if (id != 0 && !Hoi4Regions.IsWater(id)) land.Add(id);
            }
            ids.Dispose();
            land.Sort();
            landProvinces = land.ToArray();
            landNeighbours = new ushort[max + 1][];
            var buffer = new List<ushort>();
            foreach (ushort p in landProvinces)
            {
                buffer.Clear();
                var n = gameState.Adjacencies.GetNeighbors(p, Core.Systems.TempMemory.Allocator);
                foreach (ushort q in n) if (q != 0 && q <= max && !Hoi4Regions.IsWater(q)) buffer.Add(q);
                n.Dispose();
                buffer.Sort();
                landNeighbours[p] = buffer.ToArray();
            }
        }

        ushort Ctrl(ushort province) => ctrl != null ? ctrl[province] : Hoi4Occupation.ControllerOf(gameState, province);

        // Shared by every plan and the war AI while control stays the same (EnsureRefreshCaches: rebuilt when
        // ProvinceSystem's ownership or control version moves; null before the first build), from the controller snapshot:
        // the border provinces of each (owner, enemy) pair, and the connected pieces of same-controller land,
        // with (pieceAll) and without (pieceWalk, impassable = -1) impassable provinces. Each plan used to scan the
        // whole map and flood both countries' land itself: hundreds of ms an hour in a world at war.
        Dictionary<(ushort, ushort), List<ushort>> borderOf;
        int[] pieceAll, pieceWalk;
        List<int> pieceAllSize;
        // their memory, kept between refreshes (a war refreshes almost every hour: two province-sized label arrays
        // and a list per border pair were most of the refresh's 3 MB of garbage a game day)
        readonly Dictionary<(ushort, ushort), List<ushort>> borderStore = new Dictionary<(ushort, ushort), List<ushort>>();
        int[] labelAllBuffer, labelWalkBuffer;
        readonly List<int> labelAllSizes = new List<int>(), labelWalkSizes = new List<int>();
        readonly List<ushort> labelQueue = new List<ushort>();

        int cacheOwnership = -1, cacheControl = -1;

        /// <summary>
        /// The shared border and piece caches for the current controllers, built when ownership or control changed
        /// since the last build. They lived only during the line refresh, so the war AI's army lines (FrontsAgainst
        /// for every army and enemy) and the offensives traced borders by scanning the map and flooding both
        /// countries' land through dictionaries: the war AI's army lines were its costliest step (79 ms a game week).
        /// </summary>
        void EnsureRefreshCaches()
        {
            var provinces = gameState.Provinces;
            if (borderOf != null && cacheOwnership == provinces.OwnershipVersion && cacheControl == provinces.ControlVersion) return;
            var saved = ctrl;
            Hoi4Occupation.Snapshot(gameState, landNeighbours.Length, out ctrl, out _); // read only
            using (RefreshCachesMarker.Auto()) BuildRefreshCaches();
            ctrl = saved;
            cacheOwnership = provinces.OwnershipVersion;
            cacheControl = provinces.ControlVersion;
        }

        void BuildRefreshCaches()
        {
            foreach (var l in borderStore.Values) l.Clear(); // an empty list reads the same as none (TraceFronts)
            borderOf = borderStore;
            var seen = new List<ushort>(8);
            foreach (ushort p in landProvinces)          // sorted: each list comes out sorted
            {
                if (Hoi4Regions.IsImpassable(p)) continue;
                ushort a = ctrl[p];
                if (a == 0) continue;
                seen.Clear();
                foreach (ushort q in Neighbours(p))
                {
                    ushort b = ctrl[q];
                    if (b == 0 || b == a || seen.Contains(b)) continue;
                    seen.Add(b);
                    if (!borderOf.TryGetValue((a, b), out var list)) borderOf[(a, b)] = list = new List<ushort>();
                    list.Add(p);
                }
            }
            pieceAll = Label(walkOnly: false, ref labelAllBuffer, labelAllSizes);
            pieceAllSize = labelAllSizes;
            pieceWalk = Label(walkOnly: true, ref labelWalkBuffer, labelWalkSizes);
        }

        /// <summary>Connected same-controller land, one label per piece (flood in province order).</summary>
        int[] Label(bool walkOnly, ref int[] buffer, List<int> sizes)
        {
            if (buffer == null || buffer.Length != landNeighbours.Length) buffer = new int[landNeighbours.Length];
            var label = buffer;
            for (int i = 0; i < label.Length; i++) label[i] = -1;
            sizes.Clear();
            var queue = labelQueue;
            foreach (ushort s in landProvinces)
            {
                if (label[s] >= 0 || (walkOnly && Hoi4Regions.IsImpassable(s))) continue;
                ushort c = ctrl[s];
                int id = sizes.Count;
                queue.Clear();
                queue.Add(s);
                label[s] = id;
                for (int k = 0; k < queue.Count; k++)
                    foreach (ushort r in Neighbours(queue[k]))
                        if (label[r] < 0 && ctrl[r] == c && !(walkOnly && Hoi4Regions.IsImpassable(r))) { label[r] = id; queue.Add(r); }
                sizes.Add(queue.Count);
            }
            return label;
        }

        void ClearRefreshCaches()
        {
            cacheOwnership = cacheControl = -1;
            borderOf = null;
            pieceAll = pieceWalk = null;
            pieceAllSize = null;
        }

        ushort[] Neighbours(ushort province) =>
            province < landNeighbours.Length && landNeighbours[province] != null ? landNeighbours[province] : Array.Empty<ushort>();

        void MarkBorder(ushort a, ushort b)
        {
            borderDirty = true;
            if (a != 0) dirtyCountries.Add(a);
            if (b != 0) dirtyCountries.Add(b);
        }

        static Texture2D LoadTexture(string relative)
        {
            string path = Core.Modding.DataFileResolver.Resolve(relative);
            if (!System.IO.File.Exists(path)) return null;
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear, name = System.IO.Path.GetFileNameWithoutExtension(path) };
            if (tex.LoadImage(System.IO.File.ReadAllBytes(path), true)) return tex;
            Destroy(tex);
            return null;
        }

        static ushort Player
        {
            get
            {
                var p = StarterKit.Initializer.Instance?.PlayerState;
                return p != null && p.HasPlayerCountry ? p.PlayerCountryId : (ushort)0;
            }
        }

        // --- Tool --------------------------------------------------------------------------------

        /// <summary>The own divisions that are selected and belong to an army: the ones a plan is made for.</summary>
        public bool HasArmySelection => ArmySelection(out _) != null;

        List<ushort> ArmySelection(out Hoi4Army army)
        {
            army = null;
            var armies = Hoi4Armies.Instance;
            var units = gameState?.Units;
            ushort player = Player;
            if (armies == null || units == null || player == 0) return null;
            List<ushort> result = null;
            foreach (ushort id in Hoi4UnitSelection.Instance.Selected)
            {
                if (!units.HasUnit(id) || units.GetUnit(id).countryID != player) continue;
                var a = armies.ArmyOf(id);
                if (a == null || (army != null && a != army)) continue;
                army = a;
                (result ??= new List<ushort>()).Add(id);
            }
            return result;
        }

        // --- Delete tool (HOI4): click a front line or offensive to remove it; counters hidden meanwhile ---------

        public bool DeleteActive { get; private set; }
        int toolEscapeFrame = -1;

        /// <summary>Escape with a plan tool on, like HOI4: the tool goes off and the army is deselected, in one press.</summary>
        void EscapeTool()
        {
            toolEscapeFrame = Time.frameCount;
            Hoi4.UI.Hoi4Escape.Handled();
            if (Active) Cancel();
            if (OffensiveActive) CancelOffensive();
            CancelFallback();
            CancelArea();
            CancelDelete();
            CancelAssign();
            Hoi4UnitSelection.Instance?.Clear();
        }

        /// <summary>A plan tool is on, or one was closed with Escape this frame (that press is handled here: EscapeTool).</summary>
        public bool ToolOn => Active || OffensiveActive || FallbackActive || AreaActive || DeleteActive || AssignActive || toolEscapeFrame == Time.frameCount;

        public void BeginDelete()
        {
            if (!ready) return;
            if (Active) Cancel();
            if (OffensiveActive) CancelOffensive();
            CancelFallback();
            CancelArea();
            CancelAssign();
            DeleteActive = true;
            if (Hoi4UnitCounters.Instance != null) Hoi4UnitCounters.Instance.Hidden = true;
            dirtyMesh = true;
            Changed?.Invoke();
        }

        public void CancelDelete()
        {
            if (!DeleteActive) return;
            DeleteActive = false;
            if (Hoi4UnitCounters.Instance != null) Hoi4UnitCounters.Instance.Hidden = false;
            dirtyMesh = true;
            Changed?.Invoke();
        }

        /// <summary>The delete tool's click: removes the offensive or the front line under the cursor (the player's own).</summary>
        bool OnDeleteClick(int button)
        {
            if (button == 1) { CancelDelete(); return true; }
            if (button != 0) return true;
            if (hoverOffensive != null && hoverOffensive.Owner == Player)
                gameState.TryExecuteCommand(new DeleteOffensiveCommand { CountryId = Player, OffensiveId = hoverOffensive.Id }, out _);
            else if (hoverPlan != null && !hoverPlan.IsAI && hoverPlan.Owner == Player)
                gameState.TryExecuteCommand(new DeleteBattlePlanCommand { CountryId = Player, PlanId = hoverPlan.Id }, out _);
            hoverPlan = null; hoverOffensive = null; hoverFront = -1;
            dirtyMesh = true;
            return true;
        }

        public void BeginDrawing()
        {
            if (!ready || !HasArmySelection) return;
            CancelDelete();
            CancelAssign();
            CancelFallback();
            CancelArea();
            if (OffensiveActive) CancelOffensive();
            Active = true;
            WarnIfAreaDefended();
            lineDrag = false;
            hoverProvince = 0;
            SetPreview(0);
            Changed?.Invoke();
        }

        public void Cancel()
        {
            if (!Active) return;
            Active = false;
            lineDrag = false;
            SetPreview(0);
            Changed?.Invoke();
        }

        /// <summary>Shift + right click on the bin (HOI4): remove every order of the selected divisions' armies, all
        /// their offensives and front lines.</summary>
        public void DeleteSelectedPlans()
        {
            var armyIds = new SortedSet<int>();
            foreach (ushort id in Hoi4UnitSelection.Instance.Selected)
            {
                var army = Hoi4Armies.Instance?.ArmyOf(id);
                if (army != null) armyIds.Add(army.Id);
            }
            if (armyIds.Count == 0) return;
            var offensiveIds = new SortedSet<int>();
            foreach (var o in offensives)
                if (o.Owner == Player && armyIds.Contains(o.ArmyId)) offensiveIds.Add(o.Id);
            foreach (int oid in offensiveIds)
                gameState.TryExecuteCommand(new DeleteOffensiveCommand { CountryId = Player, OffensiveId = oid }, out _);
            var planIds = new SortedSet<int>();
            foreach (var plan in plans)
                if (!plan.IsAI && plan.Owner == Player && armyIds.Contains(plan.ArmyId)) planIds.Add(plan.Id);
            foreach (int planId in planIds)
                gameState.TryExecuteCommand(new DeleteBattlePlanCommand { CountryId = Player, PlanId = planId }, out _);
        }

        /// <summary>DeleteBattlePlanCommand.</summary>
        public void DeletePlan(int planId)
        {
            var plan = GetPlan(planId);
            if (plan == null) return;
            RemovePlan(plan);
            if (!plan.IsAI) RemoveOrphanedOffensives(plan.ArmyId);
            dirtyMesh = true;
            Changed?.Invoke();
        }

        int armiesVersion = -1;

        /// <summary>An army that is gone (disbanded, or emptied and pruned) takes its front lines, areas, fallback
        /// lines and offensives with it. Hourly, only when the armies changed.</summary>
        internal void PruneArmyless()
        {
            if (!simReady) return;
            var armies = Hoi4Armies.Instance;
            if (armies == null || armies.Version == armiesVersion) return;
            armiesVersion = armies.Version;
            bool any = false;
            foreach (var plan in new List<Hoi4BattlePlan>(plans))
                if (armies.Get(plan.ArmyId) == null) { RemovePlan(plan); any |= IsDrawn(plan); }
            foreach (var o in new List<Hoi4Offensive>(offensives))
                if (armies.Get(o.ArmyId) == null) { RemoveOffensive(o, "army gone"); any = true; }
            executing.RemoveWhere(id => armies.Get(id) == null);
            // divisions that changed army leave the old army's lines and join the new one's, now (paused too):
            // armies merged by the player follow the plans of the army they joined at once, like HOI4
            // (the player's plans: the AI's armies change in loops and are settled at the hour, as before)
            var touched = new HashSet<Hoi4BattlePlan>();
            ushort player = Player;
            DropLeavers(touched, player);
            AutoAssign(touched, player);
            foreach (var plan in plans)
                if (touched.Contains(plan)) { Distribute(plan); any |= IsDrawn(plan); }
            if (touched.Count > 0) AssignOffensives();
            if (any) { dirtyMesh = true; Changed?.Invoke(); }
        }

        /// <summary>Divisions gone, or no longer in the plan's army, leave it (owner != 0: only that owner's plans).</summary>
        void DropLeavers(HashSet<Hoi4BattlePlan> touched, ushort owner = 0)
        {
            var units = gameState.Units;
            var armies = Hoi4Armies.Instance;
            foreach (var plan in plans)
            {
                if (owner != 0 && plan.Owner != owner) continue;
                int removed = plan.Units.RemoveWhere(u =>
                {
                    bool keep = units.HasUnit(u) && armies != null && armies.ArmyOf(u)?.Id == plan.ArmyId; // dead, or left the army
                    if (keep) return false;
                    planOf.Remove(u);
                    plan.Slot.Remove(u);
                    return true;
                });
                if (removed > 0) touched.Add(plan);
            }
        }

        void RemovePlan(Hoi4BattlePlan plan)
        {
            Core.Recording.SessionRecorder.Note("plans", "removed", plan.Owner, 0, 0, plan.Country, $"plan {plan.Id}, {plan.Units.Count} divisions released");
            plans.Remove(plan);
            dirtyPlans.Remove(plan);
            pendingMarch.Remove(plan);
            foreach (ushort u in plan.Units) planOf.Remove(u);
            plan.Units.Clear();
            plan.Slot.Clear();
        }

        /// <summary>Selection click interceptor while the tool is on. Always consumes the click.</summary>
        public bool OnClick(int button, Vector2 screen)
        {
            if (ToolOn && Hoi4.UI.Hoi4ConfirmDialog.IsOpen) return true; // a warning is up: it takes the click
            if (OffensiveActive) return OnOffensiveClick(button);
            if (FallbackActive) return OnFallbackClick(button);
            if (AreaActive) return OnAreaClick(button);
            if (DeleteActive) return OnDeleteClick(button);
            if (AssignActive) return OnAssignClick(button);
            if (!Active) return false;
            if (button == 0 && previewArcs != null && previewArcs.Count > 0) Place();
            else if (button == 1 && previewArcs != null && previewArcs.Count > 0 && !lineDrag)
            {
                // Right press on a border: drag the line along it (placed on release)
                lineDrag = true;
                lineDragCountry = hoverCountry;
                lineDragStart = hoverProvince;
                lineDragPress = Input.mousePosition;
                var cam = Camera.main;
                lineDragStartWorld = cam != null && TryCursorWorld(cam, out var w) ? w : Vector3.zero;
                SetPreview(hoverProvince);
            }
            else if (button == 1 && !lineDrag) Cancel();
            return true;
        }

        void Place()
        {
            ushort end = lineDrag ? (hoverProvince != 0 ? hoverProvince : lineDragStart) : (ushort)0;
            ushort start = lineDrag ? lineDragStart : hoverProvince;
            lineDrag = false;
            var selected = ArmySelection(out var army);
            if (selected == null) { Cancel(); return; }
            selected.Sort();
            ushort target = hoverCountry;
            Active = false;
            SetPreview(0);
            // Province picks the stretch of the border; with End (dragged) the line covers only start to end
            gameState.TryExecuteCommand(new PlaceBattlePlanCommand { CountryId = Player, TargetCountry = target, Province = start, End = end, ArmyId = army.Id, UnitIds = selected }, out _);
            dirtyMesh = true;
            Changed?.Invoke();
        }

        /// <summary>True when the owner controls land next to land the country controls.</summary>
        public bool HasBorder(ushort owner, ushort country) => simReady && country != 0 && country != owner && FrontsAgainst(owner, country).Count > 0;

        /// <summary>PlaceBattlePlanCommand: the owner's front line against the country, traced from the
        /// current border, held by these divisions (those already on another plan stay there).</summary>
        public Hoi4BattlePlan CreatePlan(ushort owner, int armyId, ushort country, List<ushort> unitIds, ushort province = 0, ushort end = 0)
        {
            if (!simReady) return null;
            var plan = new Hoi4BattlePlan { Id = nextId++, Owner = owner, ArmyId = armyId, Country = country };
            var all = FrontsAgainst(owner, country);
            plan.Section = end != 0 ? SectionBetween(all, province, end, out plan.Outside) : StretchAt(all, province);
            var fronts = FrontsOf(plan, all);
            if (fronts.Count == 0) return null;
            ReplaceAreaDefence(armyId); // a line replaces the army's area defence order
            SetFronts(plan, fronts);
            foreach (ushort u in unitIds)
            {
                manualOrders.Remove(u);
                unassigned.Remove(u); // selected for a new line: on lines again
                pinnedOffensive.Remove(u);
                if (!planOf.ContainsKey(u)) { plan.Units.Add(u); planOf[u] = plan; }
            }
            TraceLine(plan);
            plans.Add(plan);
            Core.Recording.SessionRecorder.Note("plans", "created", owner, 0, 0, country, $"plan {plan.Id} army {armyId}: {plan.Units.Count} of {unitIds.Count} selected divisions, fronts {FrontSizes(plan)}");
            Distribute(plan);
            dirtyMesh = true;
            Changed?.Invoke();
            return plan;
        }

        // --- Hover -------------------------------------------------------------------------------

        void Update()
        {
            if (!ready) return;
            if (!Core.Systems.SimulationThread.IsStateAvailable) return; // the hours are still running: this frame reads no game state
            UpdateHover();
            UpdateShownArea();
            if (dirtyMesh) { dirtyMesh = false; Rebuild(); }
            if (OffensiveActive) { UpdateOffensiveTool(); return; }
            if (FallbackActive) { UpdateFallbackTool(); return; }
            if (AreaActive) { UpdateAreaTool(); return; }
            if (DeleteActive || AssignActive)
            {
                if (global::Utils.KeyboardFocus.KeyDown(KeyCode.Escape)) EscapeTool();
                else if (AssignActive && !HasOwnSelection) CancelAssign();
                return;
            }
            if (!Active) return;
            if (Hoi4.UI.Hoi4ConfirmDialog.IsOpen) return; // the area defence warning is up: its Escape isn't the tool's
            if (global::Utils.KeyboardFocus.KeyDown(KeyCode.Escape)) { EscapeTool(); return; }
            if (!HasArmySelection) { Cancel(); return; }

            ushort province = 0;
            var cam = Camera.main;
            var selector = Engine.ArchonEngine.Instance.ProvinceSelector;
            if (cam != null && selector != null && !global::Map.CameraControllers.BaseCameraController.ScrollCaptured)
                province = selector.GetProvinceAtScreenPosition(Input.mousePosition, cam);
            if (province != hoverProvince)
            {
                hoverProvince = province;
                SetPreview(province);
            }
            if (lineDrag)
            {
                if (!Input.GetMouseButton(1))
                {
                    if (((Vector2)Input.mousePosition - lineDragPress).sqrMagnitude < 36f) Cancel();
                    else if (previewArcs != null && previewArcs.Count > 0) Place();
                    else { lineDrag = false; SetPreview(hoverProvince); }
                    return;
                }
                dirtyMesh = true; // the end ring follows the cursor
            }
        }

        /// <summary>
        /// Game time, not frames, drives the plans so they behave the same at any speed: every hour the lines
        /// follow border changes from that hour (several provinces often flip at once), divisions that died
        /// or left the army drop off, new army divisions join, and idle divisions return to their spots.
        /// </summary>
        /// <summary>The hour's caches start over (their memory is kept: a province-sized label array per country, an
        /// enemy-land set per country and the land lists were allocated anew every hour, most of the plans' 16 MB of
        /// garbage a game day in a world war).</summary>
        void ClearHourCaches()
        {
            foreach (var set in enemyLand.Values) { set.Clear(); spareSets.Push(set); }
            enemyLand.Clear();
            foreach (var list in landByController.Values) list.Clear();
            landByControllerBuilt = false;
            walkLabels.Clear();
            aiSides.Clear();
            landmasses.Clear();
            pieceReach.Clear();
            hourOwner = hourCtrl = null;
            arcPairs = null;
        }

        /// <summary>The hour is over (Hoi4Simulation, after every hourly system): its caches go. Battles run before
        /// the plans' own hour and may move a front, so without this they read the last hour's caches, while a game
        /// loaded between the hours starts with none: the two placed divisions differently. Saves fall between
        /// hours, so a running game now holds what a loaded one does.</summary>
        public void EndHour() => ClearHourCaches();

        public void SimulateHour()
        {
            if (!simReady) return;
            PruneArmyless();
            ClearHourCaches(); // already empty after EndHour, unless something ran before the first hour
            ReportCost();
            bool refreshed = borderDirty;
            long mem = System.GC.GetTotalMemory(false);
            if (borderDirty)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                RefreshPlans();
                refreshMs += sw.Elapsed.TotalMilliseconds; // timing only (perf.tsv)
            }
            mem = Allocated(0, mem);
            long t = CostStart();
            using (HourPruneMarker.Auto())
            {
                PruneOffensives(refreshed);
                PruneExecuting();
            }
            Spent("prune", t);
            mem = Allocated(1, mem);
            // The war AI's country and strategic layers, per country at its hour: armies, sections, lines (new
            // and moved lines are spread below, this hour). Before the no-plans return: a war starts with none
            var aiWatch = System.Diagnostics.Stopwatch.StartNew();
            using (HourAIMarker.Auto()) UpdateAI((int)(gameState.Time.CurrentTick % 24));
            aiMs += aiWatch.Elapsed.TotalMilliseconds; // timing only (perf.tsv)
            mem = Allocated(2, mem);
            if (plans.Count == 0) return;
            var units = gameState.Units;
            var queue = units.MovementQueue;
            var armies = Hoi4Armies.Instance;
            var touched = new HashSet<Hoi4BattlePlan>(dirtyPlans);
            dirtyPlans.Clear();
            ReturnFromManualOrders(touched);
            // An AI attack is over once the division stops (won, broke off, or retreated): back to the line
            borrowed.RemoveWhere(u => !units.HasUnit(u) || !queue.IsUnitMoving(u));
            DropLeavers(touched);
            t = CostStart();
            using (HourAssignMarker.Auto()) AutoAssign(touched);
            Spent("assign", t);
            mem = Allocated(3, mem);
            bool playerTouched = false;
            t = CostStart();
            using (HourHoldMarker.Auto())
                foreach (var plan in plans)
                {
                    bool march = pendingMarch.Remove(plan);
                    if (touched.Contains(plan)) { Distribute(plan); playerTouched |= !plan.IsAI; }
                    else Hold(plan, force: march); // a new order: everyone to their place, as Distribute would have
                }
            Spent("hold", t);
            mem = Allocated(4, mem);
            using (HourOffensivesMarker.Auto())
            {
                t = CostStart();
                AssignOffensives();
                Spent("offensives_assign", t);
                t = CostStart();
                Advance();
                Spent("offensives_advance", t);
            }
            Allocated(5, mem);
            if (playerTouched) Changed?.Invoke();
        }

        // Cost (timing only, not simulation): Stopwatch ticks this week per part of the hourly step, written once a
        // game week as a plans / cost note ("55.0 ms this week: ai_plan 20.1 refresh_caches 9.3 ..."), most first
        readonly Dictionary<string, long> cost = new Dictionary<string, long>();
        long costWeek = -1;

        static long CostStart() => System.Diagnostics.Stopwatch.GetTimestamp();

        /// <summary>A profiler marker that also counts into the cost note (a part of a part: it is counted inside
        /// the part around it too, e.g. ai_membership inside ai_follow).</summary>
        CostScope Cost(Unity.Profiling.ProfilerMarker marker, string part) => new CostScope(this, marker, part);

        readonly struct CostScope : System.IDisposable
        {
            readonly Hoi4BattlePlans owner;
            readonly Unity.Profiling.ProfilerMarker.AutoScope scope;
            readonly string part;
            readonly long start;
            public CostScope(Hoi4BattlePlans owner, Unity.Profiling.ProfilerMarker marker, string part)
            {
                this.owner = owner; this.part = part; scope = marker.Auto(); start = CostStart();
            }
            public void Dispose() { owner.Spent(part, start); scope.Dispose(); }
        }

        void Spent(string part, long since)
        {
            long t = System.Diagnostics.Stopwatch.GetTimestamp() - since;
            cost[part] = cost.TryGetValue(part, out long c) ? c + t : t;
        }

        void AddMs(string part, double ms)
        {
            long t = (long)(ms * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            cost[part] = cost.TryGetValue(part, out long c) ? c + t : t;
        }

        void ReportCost()
        {
            long week = (long)(gameState.Time.CurrentTick / (24 * 7));
            if (week == costWeek) return;
            bool first = costWeek < 0;
            costWeek = week;
            if (first || cost.Count == 0 || !Core.Recording.SessionRecorder.IsRecording) { cost.Clear(); return; }
            var list = new List<KeyValuePair<string, long>>(cost);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency, total = 0;
            foreach (var kv in list) total += kv.Value * f;
            var sb = new System.Text.StringBuilder($"{total:0.0} ms this week:");
            foreach (var kv in list) sb.Append($" {kv.Key} {kv.Value * f:0.0}");
            cost.Clear();
            Core.Recording.SessionRecorder.Note("plans", "cost", 0, 0, 0, 0, sb.ToString());
            Core.Recording.SessionRecorder.Note("plans", "paths", 0, 0, 0, 0,
                $"{pathSearches} path searches this week, {pathExplored} provinces explored ({(pathSearches > 0 ? pathExplored / pathSearches : 0)} each), {pathFailed} found none");
            pathSearches = pathExplored = pathFailed = 0;
        }

        /// <summary>The hourly step's parts, for alloc.tsv: what each allocated (heap growth; a collection inside
        /// a part makes it count as nothing).</summary>
        public static readonly string[] AllocParts = { "plans_refresh", "plans_prune", "plans_ai", "plans_assign", "plans_hold", "plans_offensives" };
        readonly long[] partAlloc = new long[6];

        long Allocated(int part, long before)
        {
            long now = System.GC.GetTotalMemory(false);
            if (now > before) partAlloc[part] += now - before;
            return now;
        }

        /// <summary>Bytes each part allocated since the last call (Hoi4Simulation's alloc.tsv), then zero.</summary>
        public long[] TakePartAlloc()
        {
            var v = (long[])partAlloc.Clone();
            System.Array.Clear(partAlloc, 0, partAlloc.Length);
            return v;
        }

        double refreshMs, aiMs;
        bool simMeshDirty;    // the simulation changed what the lines look like (redrawn throttled, LateUpdate)
        float nextSimRedraw;  // real time (presentation throttle)
        const float MeshRedrawSeconds = 0.25f;
        Dictionary<(ushort, ushort), List<int>> arcPairs; // controller pair (lower first) -> arc indices, this hour (BorderWith)
        ushort HourController(ushort p) => p < hourCtrl.Length ? hourCtrl[p] : (ushort)0;
        static readonly Unity.Profiling.ProfilerMarker HourPruneMarker = new Unity.Profiling.ProfilerMarker("Hoi4.plans.prune");
        static readonly Unity.Profiling.ProfilerMarker HourAIMarker = new Unity.Profiling.ProfilerMarker("Hoi4.plans.ai_country");
        static readonly Unity.Profiling.ProfilerMarker HourAssignMarker = new Unity.Profiling.ProfilerMarker("Hoi4.plans.auto_assign");
        static readonly Unity.Profiling.ProfilerMarker HourHoldMarker = new Unity.Profiling.ProfilerMarker("Hoi4.plans.distribute_hold");
        static readonly Unity.Profiling.ProfilerMarker HourOffensivesMarker = new Unity.Profiling.ProfilerMarker("Hoi4.plans.offensives");

        /// <summary>Milliseconds spent in the war AI's country layer since the last call (perf.tsv).</summary>
        public double TakeAIMs() { double v = aiMs; aiMs = 0; return v; }
        /// <summary>Milliseconds spent refreshing the lines since the last call (Hoi4Simulation's perf.tsv).</summary>
        public double TakeRefreshMs() { double v = refreshMs; refreshMs = 0; return v; }

        /// <summary>Milliseconds spent spreading divisions over lines since the last call (perf.tsv).</summary>
        public double TakeDistributeMs() { double v = distributeMs; distributeMs = 0; return v; }

        /// <summary>
        /// The land a country's divisions may walk on without attacking, in connected pieces: passable land it
        /// has access to (Hoi4MovementRules) that no enemy holds. Once per country per hour. Two provinces with
        /// the same label are connected by such a walk; -1 = not walkable. Plans use it to see which fronts a
        /// division can reach without a path search per division and front.
        /// </summary>
        int[] WalkLabels(ushort country)
        {
            if (walkLabels.TryGetValue(country, out var label)) return label;
            movementRules ??= new Hoi4MovementRules(gameState);
            var enemy = EnemyLand(country);
            SnapshotHour();
            if (impassable == null)
            {
                impassable = new bool[landNeighbours.Length];
                foreach (ushort p in landProvinces) impassable[p] = Hoi4Regions.IsImpassable(p);
            }
            // the country's array from the hour before (callers use the labels within the hour) and one scratch array
            if (!walkLabelBuffers.TryGetValue(country, out label) || label.Length != landNeighbours.Length)
                walkLabelBuffers[country] = label = new int[landNeighbours.Length];
            if (walkScratch == null || walkScratch.Length != landNeighbours.Length) walkScratch = new bool[landNeighbours.Length];
            else Array.Clear(walkScratch, 0, walkScratch.Length);
            var walk = walkScratch;
            var access = new Dictionary<ushort, bool>(); // by owner: access depends on the owner, not the province
            foreach (ushort p in landProvinces)
            {
                label[p] = -1;
                if (impassable[p] || enemy.Contains(p)) continue;
                ushort owner = hourOwner[p];
                if (!access.TryGetValue(owner, out bool ok)) access[owner] = ok = movementRules.HasAccess(country, owner);
                walk[p] = ok;
            }
            int next = 0;
            var queue = walkQueue;
            foreach (ushort s in landProvinces)
            {
                if (!walk[s] || label[s] >= 0) continue;
                int id = next++;
                queue.Clear();
                queue.Add(s);
                label[s] = id;
                for (int k = 0; k < queue.Count; k++)
                    foreach (ushort r in Neighbours(queue[k]))
                        if (walk[r] && label[r] < 0) { label[r] = id; queue.Add(r); }
            }
            walkLabels[country] = label;
            return label;
        }

        /// <summary>Daily, from Hoi4Simulation: wars declared or ended change the borders the lines face, so all
        /// lines are checked on the next hour.</summary>
        public void SimulateDay()
        {
            if (!simReady) return;
            borderDirty = true;
            UpdatePlanning();
        }

        /// <summary>Hoi4EnemyAI sends a division of a line to attack. It stays on its line with its slot kept (the
        /// line doesn't order it about while it attacks, and nobody is moved up to fill the gap), so it comes back
        /// to the same place: closing the gap re-slotted the line and sent the attacker, once back, to whatever
        /// slot was free, often thousands of km away.</summary>
        public void Borrow(ushort unitId) => borrowed.Add(unitId);

        /// <summary>
        /// A manual order lasts until the division stops: arrived, halted, or its attack over (a retreat still
        /// counts as marching). Then it goes back to the plan it left, if that plan is still its army's;
        /// otherwise AutoAssign gives it its army's least loaded plan, or it stays put when the army has none.
        /// </summary>
        void ReturnFromManualOrders(HashSet<Hoi4BattlePlan> touched)
        {
            if (manualOrders.Count == 0) return;
            var units = gameState.Units;
            var queue = units.MovementQueue;
            var armies = Hoi4Armies.Instance;
            var done = new List<ushort>();
            foreach (var kv in manualOrders)
            {
                ushort u = kv.Key;
                if (!units.HasUnit(u) || armies == null || armies.ArmyOf(u) == null) { done.Add(u); continue; } // gone, or left the army
                if (queue.IsUnitMoving(u) || Hoi4Combat.IsRetreating(u)) continue;                          // still on its order
                done.Add(u);
            }
            done.Sort();
            foreach (ushort u in done)
            {
                int planId = manualOrders[u];
                manualOrders.Remove(u);
                if (!units.HasUnit(u)) continue;
                if (planOf.TryGetValue(u, out var still)) // still its plan's (a manual order keeps it): a slot again
                {
                    touched.Add(still);
                    Core.Recording.SessionRecorder.Note("plans", "rejoined", still.Owner, u, units.GetUnit(u).provinceID, 0, $"plan {still.Id}: manual order done");
                    continue;
                }
                var plan = planId != 0 ? GetPlan(planId) : null;
                var army = armies?.ArmyOf(u);
                if (plan == null || plan.IsAI || army == null || plan.ArmyId != army.Id) continue; // AutoAssign decides
                plan.Units.Add(u);
                planOf[u] = plan;
                touched.Add(plan);
                Core.Recording.SessionRecorder.Note("plans", "rejoined", plan.Owner, u, units.GetUnit(u).provinceID, 0, $"plan {plan.Id}: manual order done");
            }
        }

        /// <summary>Divisions of an army with a plan that follow no plan (new to the army, or never selected
        /// when the line was drawn) join the army's plan with the fewest divisions per front province.</summary>
        bool AutoAssign(HashSet<Hoi4BattlePlan> touched, ushort owner = 0)
        {
            var armies = Hoi4Armies.Instance;
            if (armies == null || plans.Count == 0) return false;
            bool any = false;
            foreach (var army in armies.All)
            {
                if (owner != 0 && army.Owner != owner) continue;
                foreach (ushort u in army.Units)
                {
                    if (planOf.ContainsKey(u) || manualOrders.ContainsKey(u) || unassigned.Contains(u)) continue;
                    // A front line before a fallback line: that one only when the army has no front line
                    Hoi4BattlePlan best = null;
                    foreach (var plan in plans)
                        if (plan.ArmyId == army.Id
                            && (best == null || (best.IsFallback && !plan.IsFallback) || (best.IsFallback == plan.IsFallback && LessLoaded(plan, best)))) best = plan;
                    if (best == null) break; // this army has no plan
                    best.Units.Add(u);
                    planOf[u] = best;
                    touched.Add(best);
                    any = true;
                }
            }
            return any;
        }

        /// <summary>Fewer divisions per front province than b (integer cross-multiplication; ties keep b, the earlier plan).</summary>
        static bool LessLoaded(Hoi4BattlePlan a, Hoi4BattlePlan b)
        {
            long pa = Math.Max(a.FrontProvinces?.Count ?? 1, 1), pb = Math.Max(b.FrontProvinces?.Count ?? 1, 1);
            return a.Units.Count * pb < b.Units.Count * pa;
        }

        bool EnsureArcs()
        {
            if (allArcs != null) return true;
            var renderer = Engine.ArchonEngine.Instance.BorderDispatcher?.GetActiveBorderRenderer() as IBorderArcSource;
            var arcs = renderer?.Arcs;
            if (arcs == null || arcs.Count == 0) return false;
            allArcs = new List<BorderArc>(arcs);
            return true;
        }

        System.Action refreshPreview;

        void SetPreview(ushort province)
        {
            previewProvinces.Clear();
            previewArcs = null;
            previewChains = null;
            hoverCountry = 0;
            if (province != 0 && EnsureArcs()) FindBorder(province);
            dirtyTex = dirtyMesh = true;
            RebuildTexture();
        }

        /// <summary>The country to draw against: the hovered province's controller, or for an own province the
        /// foreign country holding most of its neighbouring arcs.</summary>
        void FindBorder(ushort province)
        {
            ushort player = Player;
            if (lineDrag)
            {
                if (!simReady) return;
                var all = FrontsAgainst(player, lineDragCountry);
                ushort end = province != 0 && !Hoi4Regions.IsWater(province) ? province : lineDragStart;
                var between = SectionBetween(all, lineDragStart, end, out _);
                if (between == null) return;
                var dragArcs = BorderWith(player, lineDragCountry, previewProvinces, between);
                if (dragArcs.Count == 0) { previewProvinces.Clear(); return; }
                hoverCountry = lineDragCountry;
                previewArcs = dragArcs;
                previewChains = BuildChains(dragArcs, lineDragCountry);
                return;
            }
            if (player == 0 || Hoi4Regions.IsWater(province)) return;
            ushort country = Hoi4Occupation.ControllerOf(gameState, province);
            if (country == player)
            {
                var votes = new Dictionary<ushort, int>();
                int best = 0;
                foreach (var arc in allArcs)
                {
                    ushort other = arc.ProvinceA == province ? arc.ProvinceB : arc.ProvinceB == province ? arc.ProvinceA : (ushort)0;
                    if (other == 0 || Hoi4Regions.IsWater(other)) continue;
                    ushort c = Hoi4Occupation.ControllerOf(gameState, other);
                    if (c == 0 || c == player) continue;
                    votes.TryGetValue(c, out int n);
                    votes[c] = ++n;
                    if (n > best) { best = n; country = c; }
                }
                if (best == 0) return;
            }
            if (country == 0) return;

            // Only the stretch of the border nearest the cursor (what Place will create)
            var section = simReady ? StretchAt(FrontsAgainst(player, country), province) : null;
            var arcs = BorderWith(player, country, previewProvinces, section);
            if (arcs.Count == 0) { previewProvinces.Clear(); return; }
            hoverCountry = country;
            previewArcs = arcs;
            previewChains = BuildChains(arcs, country);
        }

        /// <summary>Presentation: the traced arcs between provinces the owner controls and provinces the country
        /// controls (the drawn line); the owner's provinces along them go into ownSide (the preview stripes).</summary>
        List<BorderArc> BorderWith(ushort owner, ushort country, HashSet<ushort> ownSide, HashSet<ushort> section = null)
        {
            var arcs = new List<BorderArc>();
            if (owner == 0 || !EnsureArcs()) return arcs;
            if (!simReady) // no hourly snapshot yet: the live controllers, every arc
            {
                foreach (var arc in allArcs)
                {
                    ushort a = Hoi4Occupation.ControllerOf(gameState, arc.ProvinceA), b = Hoi4Occupation.ControllerOf(gameState, arc.ProvinceB);
                    ushort own = a == owner && b == country ? arc.ProvinceA : b == owner && a == country ? arc.ProvinceB : (ushort)0;
                    if (own == 0 || !InSection(section, own)) continue;
                    ownSide.Add(own);
                    arcs.Add(arc);
                }
                return arcs;
            }
            // The arcs between each pair of controllers, indexed once per hour (the hour's controller snapshot):
            // every drawn line scanned all ~43,000 arcs with two controller lookups each, ~90% of a line refresh
            if (arcPairs == null)
            {
                SnapshotHour();
                arcPairs = new Dictionary<(ushort, ushort), List<int>>();
                for (int i = 0; i < allArcs.Count; i++)
                {
                    ushort a = HourController(allArcs[i].ProvinceA), b = HourController(allArcs[i].ProvinceB);
                    if (a == b || a == 0 || b == 0) continue;
                    var key = (Math.Min(a, b), Math.Max(a, b));
                    if (!arcPairs.TryGetValue(key, out var l)) arcPairs[key] = l = new List<int>();
                    l.Add(i);
                }
            }
            if (country == 0 || !arcPairs.TryGetValue((Math.Min(owner, country), Math.Max(owner, country)), out var list)) return arcs;
            foreach (int i in list)
            {
                var arc = allArcs[i];
                ushort own = HourController(arc.ProvinceA) == owner ? arc.ProvinceA : arc.ProvinceB;
                if (!InSection(section, own)) continue; // another stretch of the border
                ownSide.Add(own);
                arcs.Add(arc);
            }
            return arcs;
        }

        /// <summary>
        /// Simulation: the owner's provinces facing the country, as separate fronts each in order along the
        /// line. A front province is owner land (not impassable) next to land the country controls. Two of
        /// them belong to the same front when they are neighbours or face the same enemy province (that
        /// bridges a gap such as a lake on our side, but only within one connected piece of our land), and
        /// face the same connected piece of the enemy's land; so an own pocket and an enemy pocket are each a
        /// front of their own. The order
        /// along a front runs from one end (the farthest province from the lowest id) by hop distance.
        /// Integer graph maths only, in id order, so every client gets the same fronts.
        /// </summary>
        // Within one refresh or one AI run (null otherwise): fronts per (owner, country) and stretches per fronts
        // list (by reference). Every army's line against an enemy asked for the same border: five armies on one
        // front traced and split it five times per refresh. Callers don't modify the lists they get.
        Dictionary<(ushort, ushort), List<List<ushort>>> frontsMemo;
        Dictionary<List<List<ushort>>, List<List<int>>> stretchesMemo;

        void BeginFrontsMemo()
        {
            frontsMemo = new Dictionary<(ushort, ushort), List<List<ushort>>>();
            stretchesMemo = new Dictionary<List<List<ushort>>, List<List<int>>>();
        }

        void EndFrontsMemo() { frontsMemo = null; stretchesMemo = null; }

        List<List<ushort>> FrontsAgainst(ushort owner, ushort country)
        {
            if (frontsMemo == null) return TraceFronts(owner, country);
            if (!frontsMemo.TryGetValue((owner, country), out var f)) frontsMemo[(owner, country)] = f = TraceFronts(owner, country);
            return f;
        }

        List<List<ushort>> TraceFronts(ushort owner, ushort country)
        {
            var result = new List<List<ushort>>();
            if (owner == 0 || country == 0 || owner == country) return result;
            EnsureRefreshCaches();
            List<ushort> front;
            bool[] side = owner != Player ? AISide(owner) : null; // an AI's fronts run over allied land too
            bool Side(ushort p) => side != null ? side[p] : Ctrl(p) == owner;
            if (side != null)
            {
                front = new List<ushort>();
                foreach (ushort p in landProvinces)
                {
                    if (!side[p] || Hoi4Regions.IsImpassable(p)) continue;
                    foreach (ushort q in Neighbours(p))
                        if (Ctrl(q) == country) { front.Add(p); break; }
                }
            }
            else if (borderOf != null)
                front = borderOf.TryGetValue((owner, country), out var cached) ? new List<ushort>(cached) : new List<ushort>();
            else
            {
                front = new List<ushort>();
                foreach (ushort p in landProvinces)
                {
                    if (Ctrl(p) != owner || Hoi4Regions.IsImpassable(p)) continue;
                    foreach (ushort q in Neighbours(p))
                        if (Ctrl(q) == country) { front.Add(p); break; }
                }
            }
            if (front.Count == 0) return result;

            // The enemy's land in connected pieces: a pocket of it inside our land is a front of its own, like
            // HOI4, even where the ring around it touches the main line. Each front province faces the smallest
            // piece it borders (ties: the lower piece id), so the pocket gets the corner provinces.
            var pieceSize = new List<int>();
            var piece = EnemyPieces(front, country, pieceSize);
            var faces = new int[front.Count];
            for (int i = 0; i < front.Count; i++) faces[i] = PieceFaced(front[i], piece, pieceSize);

            // Our own land in connected pieces (walkable: not impassable). Facing the same enemy province only
            // bridges a gap within one piece (a lake on our side); an encircled pocket of ours is its own front.
            var own = new Dictionary<ushort, int>();
            int ownPieces = 0;
            if (pieceWalk != null)
                foreach (ushort p in front) own[p] = pieceWalk[p]; // only compared for equality between front provinces
            foreach (ushort p in front)
            {
                if (own.ContainsKey(p)) continue;
                int id = ownPieces++;
                var queue = new List<ushort> { p };
                own[p] = id;
                for (int k = 0; k < queue.Count; k++)
                    foreach (ushort r in Neighbours(queue[k]))
                        if (!own.ContainsKey(r) && Side(r) && !Hoi4Regions.IsImpassable(r)) { own[r] = id; queue.Add(r); }
            }

            // Links (within one enemy piece): own neighbours, and own provinces facing the same enemy province
            var index = new Dictionary<ushort, int>(front.Count);
            for (int i = 0; i < front.Count; i++) index[front[i]] = i;
            var links = new List<int>[front.Count];
            for (int i = 0; i < front.Count; i++) links[i] = new List<int>();
            var facing = new SortedDictionary<ushort, List<int>>();
            for (int i = 0; i < front.Count; i++)
                foreach (ushort q in Neighbours(front[i]))
                {
                    if (index.TryGetValue(q, out int j)) { if (j > i && faces[i] == faces[j]) { links[i].Add(j); links[j].Add(i); } }
                    else if (Ctrl(q) == country)
                    {
                        if (!facing.TryGetValue(q, out var list)) facing[q] = list = new List<int>();
                        list.Add(i);
                    }
                }
            foreach (var list in facing.Values)
                for (int a = 0; a < list.Count; a++)
                    for (int b = a + 1; b < list.Count; b++)
                        if (faces[list[a]] == faces[list[b]] && own[front[list[a]]] == own[front[list[b]]]
                            && !links[list[a]].Contains(list[b])) { links[list[a]].Add(list[b]); links[list[b]].Add(list[a]); }
            foreach (var l in links) l.Sort();

            // Components in order of their lowest province id (front is sorted, so the first unvisited)
            var dist = new int[front.Count];
            var seen = new bool[front.Count];
            for (int s = 0; s < front.Count; s++)
            {
                if (seen[s]) continue;
                var members = Bfs(s, links, dist);
                foreach (int m in members) seen[m] = true;
                int end = Farthest(members, dist);            // one end of the front
                Bfs(end, links, dist);
                members.Sort((x, y) => dist[x] != dist[y] ? dist[x].CompareTo(dist[y]) : x.CompareTo(y));
                var ordered = new List<ushort>(members.Count);
                foreach (int m in members) ordered.Add(front[m]);
                result.Add(ordered);
            }
            return result;
        }

        /// <summary>The fronts grouped into stretches of border: fronts whose provinces touch (a pocket at the main
        /// line) are one stretch; a third country in between (Luxembourg) splits them. Front indices, in order of the
        /// lowest front index.</summary>
        List<List<int>> Stretches(List<List<ushort>> fronts)
        {
            if (stretchesMemo == null) return GroupStretches(fronts);
            if (!stretchesMemo.TryGetValue(fronts, out var s)) stretchesMemo[fronts] = s = GroupStretches(fronts);
            return s;
        }

        List<List<int>> GroupStretches(List<List<ushort>> fronts)
        {
            var frontOf = new Dictionary<ushort, int>();
            for (int f = 0; f < fronts.Count; f++) foreach (ushort p in fronts[f]) frontOf[p] = f;
            var root = new int[fronts.Count];
            for (int f = 0; f < root.Length; f++) root[f] = f;
            int Find(int x) { while (root[x] != x) x = root[x] = root[root[x]]; return x; }
            for (int f = 0; f < fronts.Count; f++)
                foreach (ushort p in fronts[f])
                    foreach (ushort n in Neighbours(p))
                        if (frontOf.TryGetValue(n, out int g))
                        {
                            int a = Find(f), b = Find(g);
                            if (a != b) root[Math.Max(a, b)] = Math.Min(a, b);
                        }
            var groups = new SortedDictionary<int, List<int>>();
            for (int f = 0; f < fronts.Count; f++)
            {
                int r = Find(f);
                if (!groups.TryGetValue(r, out var list)) groups[r] = list = new List<int>();
                list.Add(f);
            }
            return new List<List<int>>(groups.Values);
        }

        /// <summary>The stretch nearest the province (hops over land, ties: the lower province id), as its front
        /// provinces; null (the whole border) when no province is given or none is reachable.</summary>
        HashSet<ushort> StretchAt(List<List<ushort>> fronts, ushort province)
        {
            if (province == 0 || fronts.Count == 0) return null;
            var stretches = Stretches(fronts);
            var stretchOf = new Dictionary<ushort, int>();
            for (int s = 0; s < stretches.Count; s++)
                foreach (int f in stretches[s]) foreach (ushort p in fronts[f]) stretchOf[p] = s;
            ushort best = Nearest(province, stretchOf.ContainsKey);
            if (best == 0) return null;
            var set = new HashSet<ushort>();
            foreach (int f in stretches[stretchOf[best]]) set.UnionWith(fronts[f]);
            return set;
        }

        /// <summary>The province matching the test nearest the start (hops over land, ties: the lower id), 0 none.</summary>
        ushort Nearest(ushort start, Func<ushort, bool> match)
        {
            if (start == 0) return 0;
            var seen = new HashSet<ushort> { start };
            var level = new List<ushort> { start };
            while (level.Count > 0)
            {
                ushort best = 0;
                foreach (ushort p in level) if (match(p) && (best == 0 || p < best)) best = p;
                if (best != 0) return best;
                var next = new List<ushort>();
                foreach (ushort p in level)
                    foreach (ushort n in Neighbours(p))
                        if (seen.Add(n)) next.Add(n);
                level = next;
            }
            return 0;
        }

        /// <summary>
        /// A dragged line: the front provinces between the one nearest the start and the one nearest the end, on the
        /// stretch the start is on (an end beyond the stretch stops at its nearest province). Between = on a shortest
        /// walk along the front provinces (neighbours in the stretch), so a bulge the walk passes is kept. Where the
        /// walk is broken (a lake on our side) the whole stretch. Outside gets the stretch's other front provinces.
        /// </summary>
        HashSet<ushort> SectionBetween(List<List<ushort>> fronts, ushort start, ushort end, out HashSet<ushort> outside)
        {
            outside = null;
            var stretch = StretchAt(fronts, start);
            if (stretch == null) return null;
            ushort a = Nearest(start, stretch.Contains), b = Nearest(end, stretch.Contains);
            var da = WalkDistances(a, stretch);
            var db = WalkDistances(b, stretch);
            var section = new HashSet<ushort>();
            if (da.TryGetValue(b, out int length))
                foreach (var kv in da)
                    if (db.TryGetValue(kv.Key, out int d) && kv.Value + d <= length) section.Add(kv.Key);
            if (section.Count == 0) return stretch;
            outside = new HashSet<ushort>(stretch);
            outside.ExceptWith(section);
            return section;
        }

        /// <summary>Hops from the start to every province of the set reachable through neighbours within it.</summary>
        Dictionary<ushort, int> WalkDistances(ushort start, HashSet<ushort> within)
        {
            var dist = new Dictionary<ushort, int> { [start] = 0 };
            var queue = new Queue<ushort>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                ushort p = queue.Dequeue();
                foreach (ushort n in Neighbours(p))
                    if (within.Contains(n) && !dist.ContainsKey(n)) { dist[n] = dist[p] + 1; queue.Enqueue(n); }
            }
            return dist;
        }

        /// <summary>The fronts a plan holds: all of them for a whole-border plan, else the stretches that keep or
        /// touch its last provinces (the border moved by a province or two; two stretches that join become one).
        /// Updates the plan's section to them.</summary>
        List<List<ushort>> FrontsOf(Hoi4BattlePlan plan, List<List<ushort>> fronts)
        {
            if (plan.Section == null) return fronts;
            if (plan.Outside != null) return PartialFrontsOf(plan, fronts);
            var kept = new List<List<ushort>>();
            foreach (var stretch in Stretches(fronts))
            {
                bool touches = false;
                foreach (int f in stretch)
                {
                    foreach (ushort p in fronts[f])
                    {
                        if (plan.Section.Contains(p)) { touches = true; break; }
                        foreach (ushort n in Neighbours(p)) if (plan.Section.Contains(n)) { touches = true; break; }
                        if (touches) break;
                    }
                    if (touches) break;
                }
                if (touches) foreach (int f in stretch) kept.Add(fronts[f]);
            }
            if (kept.Count > 0)
            {
                plan.Section = new HashSet<ushort>();
                foreach (var f in kept) plan.Section.UnionWith(f);
            }
            return kept;
        }

        /// <summary>A dragged line follows the border without creeping along it: it keeps its front provinces that are
        /// still front provinces, and takes new ones next to them (land won ahead, or the line behind land lost)
        /// unless they were outside it before. Each front keeps its order, filtered.</summary>
        List<List<ushort>> PartialFrontsOf(Hoi4BattlePlan plan, List<List<ushort>> fronts)
        {
            var kept = new List<List<ushort>>();
            var section = new HashSet<ushort>();
            var outside = new HashSet<ushort>();
            foreach (var stretch in Stretches(fronts))
            {
                var mine = new List<List<ushort>>();
                foreach (int f in stretch)
                {
                    var list = new List<ushort>();
                    foreach (ushort p in fronts[f])
                    {
                        bool take = plan.Section.Contains(p);
                        if (!take && !plan.Outside.Contains(p))
                            foreach (ushort n in Neighbours(p)) if (plan.Section.Contains(n)) { take = true; break; }
                        if (take) list.Add(p);
                    }
                    if (list.Count > 0) mine.Add(list);
                }
                if (mine.Count == 0) continue;
                kept.AddRange(mine);
                foreach (var l in mine) section.UnionWith(l);
                foreach (int f in stretch) foreach (ushort p in fronts[f]) outside.Add(p);
            }
            if (kept.Count > 0)
            {
                outside.ExceptWith(section);
                plan.Section = section;
                plan.Outside = outside;
            }
            return kept;
        }

        /// <summary>An own province's arcs belong to the stretch when it is a front province of it, or an impassable
        /// province next to one (impassable land is never a front province but its border is still drawn).</summary>
        bool InSection(HashSet<ushort> section, ushort own)
        {
            if (section == null || section.Contains(own)) return true;
            if (!Hoi4Regions.IsImpassable(own)) return false;
            foreach (ushort n in Neighbours(own)) if (section.Contains(n)) return true;
            return false;
        }

        /// <summary>The country's land next to the given provinces, split into connected pieces (id per province,
        /// in the order the provinces list them; sizes filled per id).</summary>
        /// <summary>The country's land next to `along`, by connected piece (ids in order found, sizes in `sizes`).
        /// `also`: one more province of its land to place in its piece, wherever it is (an offensive's target deep
        /// inside: left out when its piece borders nothing along the line).</summary>
        Dictionary<ushort, int> EnemyPieces(IEnumerable<ushort> along, ushort country, List<int> sizes, ushort also = 0)
        {
            var piece = new Dictionary<ushort, int>();
            EnsureRefreshCaches();
            if (pieceAll != null)
            {
                // From the shared labels: the same ids (order found along `along`) and sizes as the flood below;
                // only the enemy provinces next to `along` are filled, the only ones the callers look up
                var local = new Dictionary<int, int>();
                foreach (ushort p in along)
                    foreach (ushort q in Neighbours(p))
                    {
                        if (Ctrl(q) != country || piece.ContainsKey(q)) continue;
                        int label = pieceAll[q];
                        if (!local.TryGetValue(label, out int id))
                        {
                            local[label] = id = sizes.Count;
                            sizes.Add(pieceAllSize[label]);
                        }
                        piece[q] = id;
                    }
                // a province further in (a fast-path regression once left every deep offensive target out, and
                // with it every offensive the player drew)
                if (also != 0 && !piece.ContainsKey(also) && also < pieceAll.Length && Ctrl(also) == country
                    && local.TryGetValue(pieceAll[also], out int alsoId))
                    piece[also] = alsoId;
                return piece;
            }
            foreach (ushort p in along)
                foreach (ushort q in Neighbours(p))
                {
                    if (Ctrl(q) != country || piece.ContainsKey(q)) continue;
                    int id = sizes.Count;
                    var queue = new List<ushort> { q };
                    piece[q] = id;
                    for (int k = 0; k < queue.Count; k++)
                        foreach (ushort r in Neighbours(queue[k]))
                            if (Ctrl(r) == country && !piece.ContainsKey(r)) { piece[r] = id; queue.Add(r); }
                    sizes.Add(queue.Count);
                }
            return piece;
        }

        /// <summary>The enemy piece a front province belongs with: the smallest it borders (ties: lower id), -1 none.</summary>
        int PieceFaced(ushort province, Dictionary<ushort, int> piece, List<int> sizes)
        {
            int best = -1;
            foreach (ushort q in Neighbours(province))
            {
                if (!piece.TryGetValue(q, out int id)) continue;
                if (best < 0 || sizes[id] < sizes[best] || (sizes[id] == sizes[best] && id < best)) best = id;
            }
            return best;
        }

        /// <summary>Breadth-first from start over the links: fills dist (hops) and returns the members reached.</summary>
        static List<int> Bfs(int start, List<int>[] links, int[] dist)
        {
            var members = new List<int> { start };
            var queue = new Queue<int>();
            var visited = new HashSet<int> { start };
            dist[start] = 0;
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                int c = queue.Dequeue();
                foreach (int n in links[c])
                    if (visited.Add(n))
                    {
                        dist[n] = dist[c] + 1;
                        members.Add(n);
                        queue.Enqueue(n);
                    }
            }
            return members;
        }

        static int Farthest(List<int> members, int[] dist)
        {
            int best = members[0];
            foreach (int m in members)
                if (dist[m] > dist[best] || (dist[m] == dist[best] && m < best)) best = m;
            return best;
        }

        static bool SameFronts(List<List<ushort>> a, List<List<ushort>> b)
        {
            if (b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].Count != b[i].Count) return false;
                for (int k = 0; k < a[i].Count; k++) if (a[i][k] != b[i][k]) return false;
            }
            return true;
        }

        static string FrontSizes(Hoi4BattlePlan plan)
        {
            if (plan.Fronts == null || plan.Fronts.Count == 0) return "none";
            var parts = new List<string>(plan.Fronts.Count);
            foreach (var f in plan.Fronts) parts.Add(f.Count.ToString());
            return string.Join("+", parts);
        }

        void SetFronts(Hoi4BattlePlan plan, List<List<ushort>> fronts)
        {
            plan.Fronts = fronts;
            plan.FrontProvinces = new List<ushort>();
            plan.FrontIndex.Clear();
            for (int f = 0; f < fronts.Count; f++)
            {
                plan.FrontProvinces.AddRange(fronts[f]);
                foreach (ushort p in fronts[f]) plan.FrontIndex[p] = f;
            }
            plan.Reach.Clear();
        }

        /// <summary>Presentation: the drawn line and its label from the traced border (player plans only).
        /// Empty when the border renderer exposes no arcs; the plan works the same without it.</summary>
        // Drawing a plan (its line, its labels, the plan texture) is presentation: it reads the heightmap and the
        // map's transforms, so it runs on the main thread. Called there (the player's tools, LateUpdate) it runs at
        // once; called from the simulation's hour it is posted, and the line follows when the hours are done.
        void TraceLine(Hoi4BattlePlan plan) => Core.Systems.SimulationThread.PostToMain(() => TraceLineNow(plan));

        void TraceLineNow(Hoi4BattlePlan plan)
        {
            if (!ready) { plan.Arcs = new List<BorderArc>(); plan.Chains = new List<List<Vector3>>(); return; }
            if (plan.IsFallback) { TraceFallback(plan); return; }
            if (plan.IsArea) { TraceArea(plan); return; }
            plan.Arcs = BorderWith(plan.Owner, plan.Country, new HashSet<ushort>(), plan.Section);
            plan.Chains = new List<List<Vector3>>();
            plan.ChainFront.Clear();
            // Each front is drawn from its own arcs (the own-side province decides), so a pocket that touches the
            // main line at a corner stays a line of its own, with its own label and look, like HOI4
            // A corner province belongs to one front (the pocket's) but its arc towards the other enemy piece is
            // drawn with the front that faces that piece
            var sizes = new List<int>();
            var piece = EnemyPieces(plan.FrontProvinces ?? new List<ushort>(), plan.Country, sizes);
            var frontPiece = new int[plan.Fronts?.Count ?? 0];
            for (int f = 0; f < frontPiece.Length; f++)
                frontPiece[f] = plan.Fronts[f].Count > 0 ? PieceFaced(plan.Fronts[f][0], piece, sizes) : -1;
            var byFront = new SortedDictionary<int, List<BorderArc>>();
            foreach (var arc in plan.Arcs)
            {
                // the arcs' own controllers (BorderWith's hourly snapshot once the simulation runs)
                bool aOwn = (simReady && hourCtrl != null ? HourController(arc.ProvinceA) : Hoi4Occupation.ControllerOf(gameState, arc.ProvinceA)) == plan.Owner;
                ushort own = aOwn ? arc.ProvinceA : arc.ProvinceB, enemy = aOwn ? arc.ProvinceB : arc.ProvinceA;
                int f = plan.FrontIndex.TryGetValue(own, out int fi) ? fi : -1; // -1: impassable, not part of a front
                if (f >= 0 && piece.TryGetValue(enemy, out int ep) && frontPiece[f] != ep)
                {
                    // the front facing that piece next to this enemy province (lowest province id first)
                    int g = -1;
                    foreach (ushort n in Neighbours(enemy))
                        if (plan.FrontIndex.TryGetValue(n, out int fn) && frontPiece[fn] == ep) { g = fn; break; }
                    if (g >= 0) f = g;
                }
                if (!byFront.TryGetValue(f, out var list)) byFront[f] = list = new List<BorderArc>();
                list.Add(arc);
            }
            foreach (var kv in byFront)
                foreach (var chain in BuildChains(kv.Value, plan.Country))
                {
                    plan.Chains.Add(chain);
                    plan.ChainFront.Add(kv.Key);
                }
            ComputeLabelAnchor(plan);
        }

        /// <summary>Provinces changed hands: every line follows the new border with its country and its
        /// divisions spread over the new front (those still on a front province stay put).</summary>
        static readonly Unity.Profiling.ProfilerMarker RefreshCachesMarker = new Unity.Profiling.ProfilerMarker("Hoi4.plans.refresh_caches");
        static readonly Unity.Profiling.ProfilerMarker RefreshFrontsMarker = new Unity.Profiling.ProfilerMarker("Hoi4.plans.refresh_fronts");
        static readonly Unity.Profiling.ProfilerMarker RefreshDistributeMarker = new Unity.Profiling.ProfilerMarker("Hoi4.plans.refresh_distribute");
        static readonly Unity.Profiling.ProfilerMarker RefreshAIPlansMarker = new Unity.Profiling.ProfilerMarker("Hoi4.plans.refresh_ai_plans");

        void RefreshPlans()
        {
            // Timing only (slow_refresh note, profiler markers): not part of the simulation
            var total = System.Diagnostics.Stopwatch.StartNew();
            var part = new System.Diagnostics.Stopwatch();
            double cachesMs, frontsMs = 0, distMs = 0, aiPlansMs;
            int looked = 0, moved = 0, searches = distributeSearches;

            borderDirty = false;
            BeginFrontsMemo();
            // One snapshot of every land province's controller, shared by all plans this hour
            Hoi4Occupation.Snapshot(gameState, landNeighbours.Length, out ctrl, out _); // shared: read only
            part.Restart();
            EnsureRefreshCaches();
            cachesMs = part.Elapsed.TotalMilliseconds;

            var changedCountries = new HashSet<ushort>(dirtyCountries);
            dirtyCountries.Clear();
            bool any = false;
            foreach (var plan in new List<Hoi4BattlePlan>(plans))
            {
                if (plan.IsArea)
                {
                    // The guarded provinces follow what is held and what borders whom
                    var guarded = AreaFronts(plan);
                    if (SameFronts(guarded, plan.Fronts)) continue;
                    string had = FrontSizes(plan);
                    SetFronts(plan, guarded);
                    Core.Recording.SessionRecorder.Note("plans", "line_moved", plan.Owner, 0, 0, 0, $"plan {plan.Id} (area defence): provinces guarded {had} -> {FrontSizes(plan)}");
                    moved++;
                    areaStamp++;
                    Distribute(plan);
                    continue;
                }
                if (plan.IsFallback)
                {
                    // It stays where it was drawn; only the provinces an enemy took (or lost again) change
                    var held = FallbackFronts(plan);
                    if (held.Count == 0) { RemovePlan(plan); any = true; continue; }
                    if (SameFronts(held, plan.Fronts)) continue;
                    string was = FrontSizes(plan);
                    SetFronts(plan, held);
                    Core.Recording.SessionRecorder.Note("plans", "line_moved", plan.Owner, 0, 0, 0, $"plan {plan.Id} (fallback): provinces held {was} -> {FrontSizes(plan)} of {plan.Line.Count}");
                    moved++;
                    Distribute(plan);
                    continue;
                }
                // Only a country that gained or lost land can move this line (all of them on the daily pass)
                if (changedCountries.Count > 0 && !changedCountries.Contains(plan.Owner) && !changedCountries.Contains(plan.Country)) continue;
                looked++;
                part.Restart();
                List<List<ushort>> fronts;
                using (RefreshFrontsMarker.Auto()) fronts = FrontsOf(plan, FrontsAgainst(plan.Owner, plan.Country));
                frontsMs += part.Elapsed.TotalMilliseconds;
                if (fronts.Count == 0) { RemovePlan(plan); any |= IsDrawn(plan); continue; } // nothing left to hold against
                if (SameFronts(fronts, plan.Fronts)) continue;                        // a change somewhere else on the map
                string before = FrontSizes(plan);
                SetFronts(plan, fronts);
                Core.Recording.SessionRecorder.Note("plans", "line_moved", plan.Owner, 0, 0, plan.Country, $"plan {plan.Id}: fronts {before} -> {FrontSizes(plan)}");
                if (IsDrawn(plan)) { plan.TraceDirty = true; any = true; }
                moved++;
                part.Restart();
                using (RefreshDistributeMarker.Auto()) Distribute(plan);
                distMs += part.Elapsed.TotalMilliseconds;
            }
            aiPlansMs = 0;
            double refreshAll = total.Elapsed.TotalMilliseconds;
            AddMs("refresh_caches", cachesMs);
            AddMs("refresh_fronts", frontsMs);
            AddMs("refresh_distribute", distMs);
            AddMs("refresh_other", refreshAll - cachesMs - frontsMs - distMs);
            double totalMs = total.Elapsed.TotalMilliseconds;
            if (totalMs > 50) // where a slow refresh went, for the recording
                Core.Recording.SessionRecorder.Note("perf", "slow_refresh", 0, 0, 0, 0,
                    $"{totalMs:0} ms: caches {cachesMs:0}, fronts {frontsMs:0} ({looked} plans looked at), " +
                    $"distribute {distMs:0} ({moved} lines moved, {distributeSearches - searches} path searches), " +
                    $"AI plans {aiPlansMs:0}; {plans.Count} plans, {changedCountries.Count} countries changed land");
            ctrl = null; // outside a refresh, read live controllers (the caches stay: EnsureRefreshCaches)
            EndFrontsMemo();
            if (Active) Core.Systems.SimulationThread.PostToMain(refreshPreview ??= () => { if (Active) SetPreview(hoverProvince); }); // the tool's preview: presentation
            if (any)
            {
                simMeshDirty = true;
                Changed?.Invoke();
            }
        }

        System.Action rebuildTextureNow;
        void RebuildTexture() => Core.Systems.SimulationThread.PostToMain(rebuildTextureNow ??= RebuildTextureNow);

        void RebuildTextureNow()
        {
            if (!dirtyTex) return;
            dirtyTex = false;
            Array.Clear(planPixels, 0, planPixels.Length);
            bool show = Active && previewArcs != null;
            if (OffensiveActive || FallbackActive)
            {
                PaintOffensiveTargets();
                show = offensiveTargets.Count > 0;
            }
            else if (AreaActive)
            {
                PaintAreaTool();
                show = true;
            }
            else if (!show && shownArea != null && !ToolOn)
            {
                PaintShownArea();
                show = true;
            }
            else if (show)
            {
                var green = (Color32)previewColor;
                foreach (ushort p in previewProvinces)
                    planPixels[p] = new Color32(green.r, green.g, green.b, 128);
                if (hoverProvince != 0 && hoverProvince < planPixels.Length)
                    planPixels[hoverProvince] = new Color32(green.r, green.g, green.b, 255);
            }
            planTex.SetPixelData(planPixels, 0);
            planTex.Apply(false);
            Shader.SetGlobalFloat(PlanActiveId, show && !hidden ? 1f : 0f);
        }

        // --- Mesh --------------------------------------------------------------------------------

        /// <summary>Nothing drawn (lines, arrows, the tools' province stripes), e.g. during the peace conference.</summary>
        public bool Hidden
        {
            get => hidden;
            set { if (hidden == value) return; hidden = value; dirtyTex = true; if (ready) RebuildTexture(); }
        }
        bool hidden;

        void LateUpdate()
        {
            if (!ready || hidden) return;
            // The player's edits redraw at once; the simulation's (lines moving, divisions slotting, AI armies) at
            // most MeshRedrawSeconds apart in real time: at several game hours a frame the mesh of every drawn line
            // was rebuilt every frame (10 ms a frame with the AI lines shown)
            if (Core.Systems.SimulationThread.IsStateAvailable && (dirtyMesh || (simMeshDirty && Time.unscaledTime >= nextSimRedraw)))
            {
                dirtyMesh = simMeshDirty = false;
                nextSimRedraw = Time.unscaledTime + MeshRedrawSeconds;
                // lines the simulation moved are traced here, once per redraw, not in the simulation step for
                // every change (with the AI lines shown, tracing was most of the AI's line updates)
                foreach (var plan in plans)
                    if (plan.TraceDirty) { plan.TraceDirty = false; if (IsDrawn(plan)) TraceLine(plan); }
                Rebuild();
            }
            if (mesh.vertexCount > 0)
                Graphics.DrawMesh(mesh, Matrix4x4.identity, material, 0);
            DrawOffensiveArrows();
        }

        Vector3 PixelToWorld(Vector2 px) =>
            new Vector3(bounds.x + px.x * worldPerPxX, 0f, bounds.y + (mapHeightPx - px.y) * worldPerPxZ);

        // --- Hover (presentation): the plan under the cursor is drawn green ----------------------------

        Hoi4BattlePlan hoverPlan;
        int hoverFront = -1;
        Hoi4Offensive hoverOffensive;

        /// <summary>
        /// The plan part under the cursor, like HOI4: an offensive (its arrow or its objective line; both light up)
        /// before a front line (the stretch under the cursor). Picked within the drawn width, at least hoverMinPx
        /// on screen. Not while a tool is on or the cursor is over a panel.
        /// </summary>
        void UpdateHover()
        {
            Hoi4BattlePlan plan = null;
            int front = -1;
            Hoi4Offensive offensive = null;
            var cam = Camera.main;
            var selector = Engine.ArchonEngine.Instance.ProvinceSelector;
            if (!Active && !OffensiveActive && !FallbackActive && !AreaActive && cam != null && selector != null
                && !global::Map.CameraControllers.BaseCameraController.ScrollCaptured
                && selector.TryGetMapPointAtScreenPosition(Input.mousePosition, cam, out var world, out _))
            {
                var q = new Vector2(world.x, world.z);
                float perScreenPx = 2f * Vector3.Distance(cam.transform.position, world) * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Max(Screen.height, 1);
                float minR = hoverMinPx * perScreenPx;
                float best = float.MaxValue;
                foreach (var o in offensives)
                {
                    float r = Mathf.Max(offensiveRibbonPx * worldPerPxX * 0.5f, minR);
                    float d = Mathf.Min(PolylineDistance(o.HitLine, q), PolylineDistance(o.Objective, q));
                    float ro = Mathf.Max(objectiveWidthPx * worldPerPxX * 0.75f, minR);
                    if ((d <= r || PolylineDistance(o.Objective, q) <= ro) && d < best) { best = d; offensive = o; }
                }
                if (offensive == null)
                {
                    foreach (var p in plans)
                    {
                        if (p.IsAI || p.Chains == null) continue;
                        float r = Mathf.Max((p.IsFallback ? fallbackWidthPx * 0.5f : lineWidthPx * 0.75f) * worldPerPxX, minR);
                        for (int c = 0; c < p.Shown.Count; c++)
                        {
                            float d = PolylineDistance(p.Shown[c], q);
                            if (d <= r && d < best) { best = d; plan = p; front = c < p.ChainFront.Count ? p.ChainFront[c] : -1; }
                        }
                    }
                }
            }
            if (plan == hoverPlan && front == hoverFront && offensive == hoverOffensive) return;
            hoverPlan = plan; hoverFront = front; hoverOffensive = offensive;
            dirtyMesh = true;
        }

        /// <summary>Distance in the map plane (world xz) from a point to a polyline; MaxValue when there is none.</summary>
        static float PolylineDistance(List<Vector3> pts, Vector2 q)
        {
            if (pts == null || pts.Count == 0) return float.MaxValue;
            float best = float.MaxValue;
            var a = new Vector2(pts[0].x, pts[0].z);
            if (pts.Count == 1) return Vector2.Distance(a, q);
            for (int i = 1; i < pts.Count; i++)
            {
                var b = new Vector2(pts[i].x, pts[i].z);
                var ab = b - a;
                float t = ab.sqrMagnitude > 1e-12f ? Mathf.Clamp01(Vector2.Dot(q - a, ab) / ab.sqrMagnitude) : 0f;
                float d = (a + ab * t - q).sqrMagnitude;
                if (d < best) best = d;
                a = b;
            }
            return Mathf.Sqrt(best);
        }

        void Rebuild()
        {
            verts.Clear(); colors.Clear(); uvs.Clear(); styles.Clear(); centers.Clear(); tris.Clear();
            if (Active && previewChains != null)
            {
                if (lineDrag) AddLineDragPreview();
                else
                    foreach (var chain in previewChains)
                        AddRibbon(chain, previewColor, 0f);
            }
            StackLines(); // lines along the same border side by side
            foreach (var plan in plans)
            {
                if (!IsDrawn(plan)) continue; // AI lines: only with ShowAIPlans
                var color = Hoi4Armies.ColorOf(plan.ArmyId, 0.95f);
                // A front nobody is slotted on: HOI4's unassigned line (separate teeth)
                var counts = plan.DivisionsPerFront();
                for (int c = 0; c < plan.Chains.Count; c++)
                {
                    int f = c < plan.ChainFront.Count ? plan.ChainFront[c] : -1;
                    bool held = f < 0 || f >= counts.Length || counts[f] > 0;
                    bool hot = plan == hoverPlan && f == hoverFront;
                    if (plan.IsFallback) AddFallbackRibbon(plan.Chains[c], hot ? HotColor : color, held);
                    else AddRibbon(plan.Shown[c], hot ? HotColor : color, held ? 1f : 5f);
                }
            }
            RebuildOffensives();
            AddFallbackDragPreview();

            mesh.Clear();
            if (verts.Count == 0) return;
            mesh.SetVertices(verts);
            mesh.SetColors(colors);
            mesh.SetUVs(0, uvs);
            mesh.SetUVs(1, styles);
            mesh.SetUVs(2, centers);
            mesh.SetTriangles(tris, 0);
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 1e6f); // heights come from the shader
        }

        // --- Holding the line ----------------------------------------------------------------------

        /// <summary>A manual order overrides the plan, like HOI4: the division stays assigned to its plan and keeps
        /// its place on the line (the front's count still has it), but the plan doesn't march it (Hold) or attack
        /// with it while it follows the order. When the order is done the plan takes it back to its place
        /// (ReturnFromManualOrders).</summary>
        public void Unassign(ushort unitId)
        {
            if (planOf.TryGetValue(unitId, out var plan) && plan.IsAI) return; // the player's orders, the player's plans
            if (!manualOrders.ContainsKey(unitId)) manualOrders[unitId] = plan?.Id ?? 0;
            if (plan != null) Changed?.Invoke();
        }

        /// <summary>
        /// Spread the plan's divisions evenly over its front provinces, like HOI4: with fewer divisions than
        /// provinces they take evenly spaced provinces along the line, with more every province gets its
        /// share and the rest are spaced out the same way. A division keeps its slot while that province is still
        /// on its front and the front has room; the other slots go to the nearest free division (greedy on
        /// distance), and divisions not already there march.
        /// </summary>
        void Distribute(Hoi4BattlePlan plan)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int searches = distributeSearches;
            lastHoldMs = 0; lastHoldPaths = 0;
            try { DistributeInner(plan); }
            finally
            {
                double ms = sw.Elapsed.TotalMilliseconds;
                distributeMs += ms; // timing only (perf.tsv)
                if (ms > 50) // which plan is slow, for the recording (timing: not part of the simulation)
                    Core.Recording.SessionRecorder.Note("perf", "slow_distribute", plan.Owner, 0, 0, plan.Country,
                        $"plan {plan.Id}: {ms:0} ms, {plan.Units.Count} divisions, {plan.Fronts?.Count ?? 0} fronts, " +
                        $"{plan.FrontProvinces?.Count ?? 0} front provinces, {distributeSearches - searches} path searches; " +
                        $"march orders {lastHoldMs:0} ms, {lastHoldPaths} path searches");
            }
        }

        void DistributeInner(Hoi4BattlePlan plan)
        {
            if (IsDrawn(plan)) simMeshDirty = true; // a front may have gained or lost all its divisions (unassigned look)
            var previous = new Dictionary<ushort, ushort>(plan.Slot); // kept where still on the line (below)
            plan.Slot.Clear();
            // a division on a manual order keeps its place while that is still on the line (it isn't spread below)
            foreach (var kv in previous)
                if (manualOrders.ContainsKey(kv.Key) && plan.Units.Contains(kv.Key) && plan.FrontIndex.ContainsKey(kv.Value))
                    plan.Slot[kv.Key] = kv.Value;
            var fronts = plan.Fronts;
            if (fronts == null || fronts.Count == 0 || plan.Units.Count == 0) return;
            var units = gameState.Units;
            var ids = new List<ushort>();
            foreach (ushort u in plan.Units) if (units.HasUnit(u) && !manualOrders.ContainsKey(u)) ids.Add(u); // on a manual order: no slot meanwhile
            ids.Sort(); // deterministic order
            if (ids.Count == 0) return;
            if (plan.IsArea)
            {
                // Guarding provinces isn't holding a line: its own slotting (one division per province first)
                SlotArea(plan, previous, ids);
                if (DeferMarch) pendingMarch.Add(plan);
                else Hold(plan, force: true);
                return;
            }

            // Which fronts each division can reach by land (a colonial front across the sea can't be walked to)
            var reachCache = plan.Reach;
            bool Reaches(ushort u, int f)
            {
                var unit = units.GetUnit(u);
                var key = (unit.provinceID, f);
                if (reachCache.TryGetValue(key, out bool ok)) return ok;
                ok = fronts[f].Contains(unit.provinceID);
                if (!ok)
                {
                    // Same walkable piece as the front: reachable. Otherwise a path search decides, once per pair of
                    // pieces: two pieces may be joined by sea (a naval transfer between friendly ports, as a manual
                    // order sails: East Prussia from the rest of Germany), and an end outside every piece (a division
                    // on enemy land, a front province it may not walk on) needs the search anyway.
                    var walk = WalkLabels(unit.countryID);
                    ushort to = fronts[f][0];
                    int a = unit.provinceID < walk.Length ? walk[unit.provinceID] : -1;
                    int b = to < walk.Length ? walk[to] : -1;
                    ok = a >= 0 && a == b;
                    var pathfinding = gameState.Pathfinding;
                    if (!ok && pathfinding != null && pathfinding.IsInitialized)
                    {
                        var pieceKey = (unit.countryID, a >= 0 ? a : -1 - unit.provinceID, b >= 0 ? b : -1 - to);
                        if (!pieceReach.TryGetValue(pieceKey, out ok))
                        {
                            distributeSearches++;
                            long searchStart = CostStart();
                            var path = FriendlyPath(unit.provinceID, to, unit.countryID).Path;
                            Spent("path_reach", searchStart);
                            ok = path != null && path.Count >= 2;
                            pieceReach[pieceKey] = ok;
                        }
                    }
                }
                reachCache[key] = ok;
                return ok;
            }
            // Divisions assigned to an offensive stay on its front (if they can reach it); the rest are spread
            var pinned = new Dictionary<ushort, int>();
            foreach (ushort u in ids)
            {
                int pf = PinnedFront(plan, u);
                if (pf >= 0 && Reaches(u, pf)) pinned[u] = pf;
            }
            int PinnedOn(int f) { int n = 0; foreach (var kv in pinned) if (kv.Value == f) n++; return n; }
            var reachers = new int[fronts.Count];
            foreach (ushort u in ids)
            {
                if (pinned.ContainsKey(u)) continue;
                for (int f = 0; f < fronts.Count; f++)
                    if (Reaches(u, f)) reachers[f]++;
            }

            // Divisions per front: every reachable front (an encircled pocket too) gets one while there are
            // enough, the rest go by front length (D'Hondt: the next one to the front with the most provinces
            // per division). A front never gets more divisions than can reach it.
            var alloc = new int[fronts.Count];
            foreach (var kv in pinned) alloc[kv.Value]++;
            var order = new List<int>();
            for (int i = 0; i < fronts.Count; i++) if (reachers[i] > 0) order.Add(i);
            order.Sort((x, y) => fronts[y].Count != fronts[x].Count ? fronts[y].Count.CompareTo(fronts[x].Count) : x.CompareTo(y));
            int left = ids.Count - pinned.Count;
            foreach (int i in order) { if (left == 0) break; if (alloc[i] > 0) continue; alloc[i] = 1; left--; }
            while (left > 0)
            {
                int best = -1;
                foreach (int i in order)
                {
                    if (alloc[i] >= reachers[i] + PinnedOn(i)) continue;
                    // Most provinces per division after one more: count_i/(alloc_i+1) > count_best/(alloc_best+1)
                    if (best < 0 || (long)fronts[i].Count * (alloc[best] + 1) > (long)fronts[best].Count * (alloc[i] + 1)) best = i;
                }
                if (best < 0) break;
                alloc[best]++;
                left--;
            }

            // Where each division stands (or, marching, the slot it was given): a front keeps the divisions standing
            // on it, taking them from a front given more than stand there (never below half its share, at least
            // one). By length alone a lake splitting a front into 1 and 2 provinces split 12 divisions 4 and 8 and
            // sent the 5th of the player's five west of the lake around it; he could not keep it there.
            var provFront = new Dictionary<ushort, int>();
            for (int f = 0; f < fronts.Count; f++) foreach (ushort q in fronts[f]) provFront[q] = f;
            var standOn = new Dictionary<ushort, int>();
            var standFront = new int[fronts.Count];
            foreach (ushort u in ids)
            {
                if (pinned.ContainsKey(u) || borrowed.Contains(u)) continue;
                ushort at = units.MovementQueue.IsUnitMoving(u) ? (previous.TryGetValue(u, out ushort was) ? was : (ushort)0) : units.GetUnit(u).provinceID;
                if (at == 0 || !provFront.TryGetValue(at, out int sf) || !Reaches(u, sf)) continue;
                standOn.TryGetValue(at, out int n);
                standOn[at] = n + 1;
                standFront[sf]++;
            }
            var share0 = (int[])alloc.Clone();
            while (true)
            {
                int want = -1, donor = -1;
                foreach (int f in order)
                    if (alloc[f] < standFront[f] && (want < 0 || standFront[f] - alloc[f] > standFront[want] - alloc[want])) want = f;
                if (want < 0) break;
                foreach (int f in order)
                    if (f != want && alloc[f] > standFront[f] && alloc[f] > Math.Max(1, (share0[f] + 1) / 2)
                        && (donor < 0 || alloc[f] - standFront[f] > alloc[donor] - standFront[donor])) donor = f;
                if (donor < 0) break;
                alloc[donor]--;
                alloc[want]++;
            }

            // Within a front: evenly spaced provinces along it, every province its share when there are more
            var planned = new List<(int index, int front)>(ids.Count);
            for (int f = 0; f < fronts.Count; f++)
            {
                var front = fronts[f];
                int m = alloc[f], p = front.Count;
                if (m == 0 || p == 0) continue;
                if (plan.Want != null)
                {
                    // An AI defence line: each province its share of the front's divisions by its Want (largest
                    // remainder, ties the earlier along the line)
                    long sum = 0;
                    foreach (ushort q in front) sum += plan.Want.TryGetValue(q, out int w) ? Math.Max(1, w) : 1;
                    var share = new int[p];
                    var rem = new List<(long r, int i)>(p);
                    int handed = 0;
                    for (int i = 0; i < p; i++)
                    {
                        long w = plan.Want.TryGetValue(front[i], out int wi) ? Math.Max(1, wi) : 1;
                        share[i] = (int)(w * m / sum);
                        handed += share[i];
                        rem.Add((w * m % sum, i));
                    }
                    rem.Sort((x, y) => x.r != y.r ? y.r.CompareTo(x.r) : x.i.CompareTo(y.i));
                    for (int k = 0; k < m - handed && k < rem.Count; k++) share[rem[k].i]++;
                    for (int i = 0; i < p; i++)
                    {
                        for (int k = 0; k < share[i]; k++) planned.Add((i, f));
                    }
                    continue;
                }
                int each = m / p, extra = m % p;
                for (int i = 0; i < p; i++)
                    for (int k = 0; k < each; k++) planned.Add((i, f));
                if (extra == 0) continue;
                // The divisions beyond an even share go where one already stands beyond it (so it stays), then to
                // evenly spaced provinces ((k + 0.5) * p / extra), then along the front. Fixed spacing alone moved
                // the extras whenever the front changed length, and divisions standing where they were needed
                // walked off while others came from provinces away: gaps.
                var spaced = new HashSet<int>();
                for (int k = 0; k < extra; k++) spaced.Add(Math.Min((2 * k + 1) * p / (2 * extra), p - 1));
                var byPref = new List<int>(p);
                for (int i = 0; i < p; i++) byPref.Add(i);
                int Pref(int i) => (standOn.TryGetValue(front[i], out int st) && st > each ? 0 : 2) + (spaced.Contains(i) ? 0 : 1);
                byPref.Sort((x, y) => Pref(x) != Pref(y) ? Pref(x).CompareTo(Pref(y)) : x.CompareTo(y));
                for (int k = 0; k < extra; k++) planned.Add((byPref[k], f));
            }

            // Stable lines: a division keeps its slot while that province is still on the same front and the plan
            // still has a slot free on that very province; it takes that slot. Only the rest is handed out again,
            // so a province won or lost moves a division or two, not the whole line (re-spacing every slot each
            // time a front changed kept most divisions marching between slots they never reached). Keeping up to
            // the fullest province's count and taking any slot of the front instead let stacks stay where they
            // stood: 10 divisions on 4 provinces kept 3-3-3 and left 1 for the fourth instead of 2-3-2-3.
            var frontIndex = new Dictionary<ushort, (int front, int index)>();
            for (int f = 0; f < fronts.Count; f++)
                for (int i = 0; i < fronts[f].Count; i++) frontIndex[fronts[f][i]] = (f, i);
            var kept = new int[fronts.Count];
            var onProvince = new Dictionary<ushort, int>();
            var plannedLeft = new bool[planned.Count];
            for (int s = 0; s < planned.Count; s++) plannedLeft[s] = true;
            foreach (ushort u in ids)
            {
                // A division standing on a front province of this line keeps that one (it took it, or the line
                // moved onto it): going back to its old slot behind sent attackers back and forth, take, back, take
                ushort here = units.GetUnit(u).provinceID;
                ushort had;
                if (frontIndex.ContainsKey(here) && !borrowed.Contains(u) && !units.MovementQueue.IsUnitMoving(u)) had = here;
                else if (!previous.TryGetValue(u, out had)) continue;
                if (!frontIndex.TryGetValue(had, out var at)) continue;
                int f = at.front;
                if (kept[f] >= alloc[f] || !Reaches(u, f)) continue;
                if (pinned.TryGetValue(u, out int pinFront) && pinFront != f) continue;
                onProvince.TryGetValue(had, out int there);
                int best = -1;
                for (int s = 0; s < planned.Count && best < 0; s++)
                    if (plannedLeft[s] && planned[s].front == f && planned[s].index == at.index) best = s;
                if (best < 0) continue; // its province is full: it goes where the plan is short
                plannedLeft[best] = false;
                kept[f]++;
                onProvince[had] = there + 1;
                plan.Slot[u] = had;
            }
            var slots = new List<(ushort province, int front)>(planned.Count);
            for (int s = 0; s < planned.Count; s++)
                if (plannedLeft[s]) slots.Add((fronts[planned[s].front][planned[s].index], planned[s].front));

            // Each slot to the nearest free division that can reach it (greedy on land hops). A division only
            // weighs its NearestSlots nearest slot provinces (the hop search stops there): scoring every division
            // against every slot was ids x slots pairs, sorted, each time a line moved (22,500 for a big front).
            const int NearestSlots = 8;
            FP MaxReslotKm = FP.FromInt(500);
            var slotsAt = new Dictionary<ushort, List<int>>();
            for (int s = 0; s < slots.Count; s++)
            {
                if (!slotsAt.TryGetValue(slots[s].province, out var at)) slotsAt[slots[s].province] = at = new List<int>(2);
                at.Add(s);
            }
            var startOf = new Dictionary<ushort, ushort>();
            var locations = new SortedSet<ushort>();
            foreach (ushort u in ids)
            {
                // A division already marching counts from where it is going, so a redistribution keeps it on course
                ushort heading = HeadingTo(u);
                ushort at = heading != 0 ? heading : units.GetUnit(u).provinceID;
                startOf[u] = at;
                if (!plan.Slot.ContainsKey(u)) locations.Add(at); // kept its slot: no search needed
            }
            // Hops between every division location and every slot province (within MaxHops), nearest first.
            // Searched from whichever side has fewer provinces: 138 divisions on a 9-province front used to mean
            // 138 searches across a whole country; now it is 9.
            var near = HopsBetween(locations, new SortedSet<ushort>(slotsAt.Keys));
            // A division that already held a slot on this line takes a new one only within MaxReslotKm (about a
            // week's march): re-slotting across a long line sent divisions thousands of km whenever its fronts
            // changed length. New to the line (a new war, a new division): anywhere.
            bool InRange(ushort u, ushort province) =>
                !previous.ContainsKey(u) || !Hoi4Movement.TryDistanceKm(startOf[u], province, out var km) || km <= MaxReslotKm;
            var pairs = new List<(bool pinned, int d, ushort unit, int slot)>(ids.Count * NearestSlots);
            foreach (ushort u in ids)
            {
                if (plan.Slot.ContainsKey(u)) continue; // kept its slot
                bool isPinned = pinned.TryGetValue(u, out int pinFront);
                var list = near[startOf[u]];
                for (int i = 0; i < list.Count && i < NearestSlots; i++)
                    foreach (int s in slotsAt[list[i].province])
                    {
                        if (!Reaches(u, slots[s].front) || (isPinned && slots[s].front != pinFront)) continue;
                        if (!InRange(u, slots[s].province)) continue;
                        pairs.Add((isPinned, list[i].hops, u, s));
                    }
            }
            // Pinned divisions take their front's slots first, so a spread division can't leave them without one
            pairs.Sort((x, y) =>
            {
                if (x.pinned != y.pinned) return x.pinned ? -1 : 1;
                return x.d != y.d ? x.d.CompareTo(y.d) : x.unit != y.unit ? x.unit.CompareTo(y.unit) : x.slot.CompareTo(y.slot);
            });
            var taken = new bool[slots.Count];
            foreach (var (_, d, u, s) in pairs)
            {
                if (taken[s] || plan.Slot.ContainsKey(u)) continue;
                taken[s] = true;
                plan.Slot[u] = slots[s].province;
            }
            // Still free: the nearest free slot it can reach, searching farther (its near slots were taken)
            foreach (ushort u in ids)
            {
                if (plan.Slot.ContainsKey(u)) continue;
                bool isPinned = pinned.TryGetValue(u, out int pinFront);
                if (!near.ContainsKey(startOf[u])) continue;
                foreach (var (_, sp) in near[startOf[u]]) // nearest first, already searched
                {
                    if (!InRange(u, sp)) continue;
                    foreach (int s in slotsAt[sp])
                        if (!taken[s] && Reaches(u, slots[s].front) && (!isPinned || slots[s].front == pinFront))
                        {
                            taken[s] = true;
                            plan.Slot[u] = slots[s].province;
                            break;
                        }
                    if (plan.Slot.ContainsKey(u)) break;
                }
            }
            // Left over (the fronts they can reach are full): double up on the nearest slot they can reach in range;
            // a division with none in range stays on its old slot if that is still on the line, else takes the
            // nearest front province in range (a reserve there), and only then anything (no slot at all)
            foreach (var (_, d, u, s) in pairs)
                if (!plan.Slot.ContainsKey(u)) plan.Slot[u] = slots[s].province;
            foreach (ushort u in ids)
            {
                if (plan.Slot.ContainsKey(u)) continue;
                if (previous.TryGetValue(u, out ushort had) && frontIndex.TryGetValue(had, out var hadAt) && Reaches(u, hadAt.front))
                {
                    plan.Slot[u] = had;
                    continue;
                }
                ushort nearest = 0;
                FP bestKm = FP.MaxValue;
                foreach (var kv2 in frontIndex)
                {
                    if (!Reaches(u, kv2.Value.front) || !Hoi4Movement.TryDistanceKm(startOf[u], kv2.Key, out var km)) continue;
                    if (km < bestKm || (km == bestKm && kv2.Key < nearest)) { bestKm = km; nearest = kv2.Key; }
                }
                if (nearest != 0 && bestKm <= MaxReslotKm) plan.Slot[u] = nearest;
            }
            foreach (ushort u in ids) // nothing in range at all: the nearest slot it can reach, wherever
            {
                if (plan.Slot.ContainsKey(u) || !near.ContainsKey(startOf[u])) continue;
                foreach (var (_, sp) in near[startOf[u]])
                {
                    foreach (int s in slotsAt[sp])
                        if (Reaches(u, slots[s].front)) { plan.Slot[u] = slots[s].province; break; }
                    if (plan.Slot.ContainsKey(u)) break;
                }
            }
            if (Core.Recording.SessionRecorder.IsRecording)
            {
                var parts = new List<string>(fronts.Count);
                for (int f = 0; f < fronts.Count; f++) parts.Add($"{fronts[f].Count}p:{alloc[f]}/{reachers[f]}");
                Core.Recording.SessionRecorder.Note("plans", "distribute", plan.Owner, 0, 0, plan.Country,
                    $"plan {plan.Id}: {ids.Count} divisions, {plan.Slot.Count} slotted; per front provinces:allotted/can_reach {string.Join(" ", parts)}");
            }
            foreach (ushort u in ids)
                if (!plan.IsAI && !plan.Slot.ContainsKey(u))
                {
                    var unit = units.GetUnit(u);
                    if (fronts.Count > 0 && fronts[0].Count > 0) OrderMove(u, unit, fronts[0][0], dryRun: true); // logs why there is no path
                    // Once per division and province: plans spread their divisions again every time the line moves
                    if (!noPathWarned.Add(((uint)u << 16 | unit.provinceID, 0))) continue;
                    ArchonLogger.LogWarning($"Hoi4BattlePlans: plan {plan.Id}: unit {u} in province {unit.provinceID} can reach none of the {fronts.Count} fronts", "game_units");
                    Core.Recording.SessionRecorder.Note("plans", "unreachable", plan.Owner, u, unit.provinceID, 0, $"plan {plan.Id}: can reach none of the {fronts.Count} fronts");
                }
            var holdSw = System.Diagnostics.Stopwatch.StartNew(); // timing only (slow_distribute note)
            if (DeferMarch) pendingMarch.Add(plan);
            else Hold(plan, force: true);
            lastHoldMs = holdSw.Elapsed.TotalMilliseconds;
        }

        double lastHoldMs; int lastHoldPaths; // the last spread's march orders: time and path searches (diagnostics)

        /// <summary>
        /// Land hops between every province of `from` and every province of `to` (within Hops' MaxHops): for each
        /// `from` province the `to` provinces it reaches, nearest first (ties: lower id). Searches from the smaller
        /// set (hops are symmetric: land adjacency goes both ways), one breadth-first search per source.
        /// </summary>
        Dictionary<ushort, List<(int hops, ushort province)>> HopsBetween(SortedSet<ushort> from, SortedSet<ushort> to)
        {
            var result = new Dictionary<ushort, List<(int, ushort)>>();
            foreach (ushort a in from) result[a] = new List<(int, ushort)>();
            bool forward = from.Count <= to.Count;
            var sources = forward ? from : to;
            var targets = new HashSet<ushort>(forward ? (IEnumerable<ushort>)to : from);
            foreach (ushort s in sources)
                foreach (var kv in Hops(s, targets))
                {
                    if (forward) result[s].Add((kv.Value, kv.Key));
                    else result[kv.Key].Add((kv.Value, s));
                }
            foreach (var list in result.Values)
                list.Sort((x, y) => x.Item1 != y.Item1 ? x.Item1.CompareTo(y.Item1) : x.Item2.CompareTo(y.Item2));
            return result;
        }

        /// <summary>Land hops from a province to each of the targets (breadth-first, stops when all are found
        /// or after MaxHops). Missing = farther than that.</summary>
        Dictionary<ushort, int> Hops(ushort from, HashSet<ushort> targets, int limit = int.MaxValue)
        {
            const int MaxHops = 64;
            var found = new Dictionary<ushort, int>();
            // Distances in arrays reused across calls (a stamp per run marks what this run has visited)
            if (hopDist == null || hopDist.Length < landNeighbours.Length)
            {
                hopDist = new int[Math.Max(landNeighbours.Length, from + 1)];
                hopStamp = new int[hopDist.Length];
            }
            if (from >= hopDist.Length) return found;
            int run = ++hopRun;
            var queue = new Queue<ushort>();
            queue.Enqueue(from);
            hopStamp[from] = run;
            hopDist[from] = 0;
            if (targets.Contains(from)) found[from] = 0;
            int want = Math.Min(targets.Count, limit);
            while (queue.Count > 0 && found.Count < want)
            {
                ushort c = queue.Dequeue();
                int d = hopDist[c];
                if (d >= MaxHops) break;
                foreach (ushort n in Neighbours(c))
                {
                    if (hopStamp[n] == run) continue;
                    hopStamp[n] = run;
                    hopDist[n] = d + 1;
                    if (targets.Contains(n)) found[n] = d + 1;
                    queue.Enqueue(n);
                }
            }
            return found;
        }

        /// <summary>Send every division of the plan that is idle and away from its province back to it.</summary>
        void Hold(Hoi4BattlePlan plan, bool force = false)
        {
            var units = gameState.Units;
            var queue = units.MovementQueue;
            int ordered = 0, holding = 0, marching = 0, noPath = 0;
            lastHoldPaths = 0;
            foreach (var kv in plan.Slot)
            {
                if (!units.HasUnit(kv.Key)) continue;
                if (manualOrders.ContainsKey(kv.Key)) { marching++; continue; } // following the player's order: back once it's done
                var unit = units.GetUnit(kv.Key);
                if (IsPlanAttack(kv.Key, unit) || borrowed.Contains(kv.Key)) { marching++; continue; } // attacking from the line: leave it be
                bool moving = queue.IsUnitMoving(kv.Key);
                if (moving && Hoi4Combat.IsRetreating(kv.Key)) { marching++; continue; } // falling back: back to the line once it stops
                if (unit.provinceID == kv.Value)
                {
                    if (force && moving) queue.CancelMovement(kv.Key);
                    holding++;
                    continue;
                }
                // Re-ordering restarts the current hop, so leave a march to the right place alone
                if (moving && (!force || HeadingTo(kv.Key) == kv.Value)) { marching++; continue; }
                lastHoldPaths++;
                long orderStart = CostStart();
                if (OrderMove(kv.Key, unit, kv.Value, log: !plan.IsAI)) ordered++;
                else noPath++;
                Spent("path_orders", orderStart);
            }
            if (ordered > 0) Hoi4UnitCounters.Instance?.MarkDirty();
            if (!plan.IsAI && (force || ordered > 0) && (GameSettings.Instance?.ShouldLog(LogLevel.Debug) ?? false))
                ArchonLogger.Log($"Hoi4BattlePlans: plan {plan.Id} ({plan.Units.Count} divisions, {plan.FrontProvinces?.Count ?? 0} front provinces in {plan.Fronts?.Count ?? 0} fronts): " +
                                 $"{holding} holding, {marching} marching, {ordered} ordered, {noPath} without a path", "game_units");
        }

        /// <summary>Final province of the division's current march, 0 when it isn't moving.</summary>
        ushort HeadingTo(ushort unitId) => gameState.Units.MovementQueue.GetFinalDestination(unitId);

        readonly HashSet<(uint, ushort)> noPathWarned = new HashSet<(uint, ushort)>();

        bool OrderMove(ushort unitId, Core.Units.UnitState unit, ushort target, bool dryRun = false, bool log = true)
        {
            var pathfinding = gameState.Pathfinding;
            if (pathfinding == null || !pathfinding.IsInitialized) return false;
            // Strategic redeployment: a division flagged for rail (the player's B), or a march of AutoMinPath provinces
            // or more (FRONT_MIN_PATH_TO_REDEPLOY; all of it through friendly land), goes by rail
            bool rail = Hoi4Redeployment.IsFlagged(unitId);
            var result = FriendlyPath(unit.provinceID, target, unit.countryID, rail, avoidBattles: !dryRun);
            var path = result.Path;
            if (!rail && !dryRun && path != null && path.Count - 1 >= Hoi4Redeployment.AutoMinPath && !Hoi4Redeployment.CrossesSea(path))
            {
                var byRail = FriendlyPath(unit.provinceID, target, unit.countryID, true, avoidBattles: true);
                if (byRail.Path != null && byRail.Path.Count >= 2)
                {
                    result = byRail;
                    path = byRail.Path;
                    Hoi4Redeployment.Flag(unitId);
                }
            }
            if (path == null || path.Count < 2)
            {
                if (!dryRun) Core.Recording.SessionRecorder.Note("plans", "no_path", unit.countryID, unitId, unit.provinceID, target, $"{result.Status}, {result.NodesExplored} explored");
                // Diagnostics: why a front division can't march (owner of both ends, search status). Once per
                // division, start and target: a front out of reach (across the sea) would otherwise warn every hour.
                if (!log || !noPathWarned.Add(((uint)unitId << 16 | unit.provinceID, target))) return false;
                var provinces = gameState.Provinces;
                ArchonLogger.LogWarning($"Hoi4BattlePlans: no path for unit {unitId} (type {unit.unitTypeID}, country {unit.countryID}) " +
                    $"from {unit.provinceID} (owner {provinces.GetProvinceOwner(unit.provinceID)}, water {Hoi4Regions.IsWater(unit.provinceID)}) " +
                    $"to {target} (owner {provinces.GetProvinceOwner(target)}, controller {Hoi4Occupation.ControllerOf(gameState, target)}): " +
                    $"{result.Status}, {result.NodesExplored} explored", "game_units");
                return false;
            }
            if (dryRun) return true;
            // A division defending in a battle stays in it: HOI4 doesn't move troops on its own while they are
            // attacked (the plan's next order waits for the battle's end). Plans re-slotting defenders sent
            // full-organisation divisions off in grey withdrawals the player couldn't stop.
            if (Hoi4Combat.Instance != null && Hoi4Combat.Instance.IsHoldingInBattle(unitId)) return false;
            // Not a command: holding the line is simulation that every client runs the same way (lockstep).
            // Only decisions (placing a plan, a manual order, an AI attack) are commands; sending these
            // moves as commands too would apply them twice on the other clients and in a replay.
            var type = StarterKit.Initializer.Instance?.UnitSystem?.GetUnitType(unit.unitTypeID);
            var queue = gameState.Units.MovementQueue;
            if (!gameState.Units.HasUnit(unitId)) return false; // destroyed this hour, before the plans pruned it
            if (queue.IsUnitMoving(unitId)) queue.CancelMovement(unitId); // a new march replaces the old one
            queue.StartMovement(unitId, path[1], type?.Speed ?? 3, new List<ushort>(path));
            return true;
        }

        /// <summary>
        /// A path that never enters land held by a country at war with this one, nor a province an enemy division
        /// stands in (still ours, but marching in is an attack there). Holding the line is not attacking: a march
        /// through an enemy province is an attack there (Hoi4Combat), so a plan that routed a division to its spot
        /// that way had it attack every hour, at any organisation (a broken division drops the order, the plan gave
        /// it again the next hour). The division's own start and target stay open: the pathfinder never checks the
        /// start (a unit may always leave where it stands) and lets the goal in (GoalAlwaysAllowed). AVOIDBATTLES (a
        /// march being ordered, not a reach check): not through a province under attack either (HOI4: troops don't
        /// march through a battle), though it may end in one (reinforcing it). Enemy land and the battles go to the
        /// pathfinder as two sets, neither copied.
        /// </summary>
        Core.Systems.PathResult FriendlyPath(ushort from, ushort to, ushort country, bool rail = false, bool avoidBattles = false)
        {
            var options = Hoi4Redeployment.Options(country, rail);
            // enemy land as it is, the battles' provinces beside it, the target always open (the start is never
            // checked): copying the enemy's land for every march in a world war was most of the plans' path cost
            options.ForbiddenProvinces = EnemyLand(country);
            battleProvinces.Clear();
            if (avoidBattles) foreach (var b in Hoi4Combat.Battles) battleProvinces.Add(b.To);
            options.MoreForbiddenProvinces = battleProvinces;
            options.GoalAlwaysAllowed = true;
            var result = gameState.Pathfinding.FindPathWithOptions(from, to, options);
            pathSearches++;
            pathExplored += result.NodesExplored;
            if (result.Path == null || result.Path.Count < 2) pathFailed++;
            return result;
        }

        // FriendlyPath this week, for the plans / paths note (diagnostics only)
        long pathSearches, pathExplored, pathFailed;
        readonly HashSet<ushort> battleProvinces = new HashSet<ushort>(); // FriendlyPath's, refilled each search

        /// <summary>Land provinces grouped by controller, this hour (one pass over the map for every EnemyLand).</summary>
        Dictionary<ushort, List<ushort>> LandByController()
        {
            if (landByControllerBuilt) return landByController;
            landByControllerBuilt = true;
            SnapshotHour();
            foreach (ushort p in landProvinces)
            {
                ushort c = hourCtrl[p];
                if (!landByController.TryGetValue(c, out var list)) landByController[c] = list = new List<ushort>();
                list.Add(p);
            }
            return landByController;
        }

        /// <summary>Land controlled by countries at war with this one, and provinces where their divisions stand,
        /// once per hour per country.</summary>
        HashSet<ushort> EnemyLand(ushort country)
        {
            if (enemyLand.TryGetValue(country, out var set)) return set;
            set = spareSets.Count > 0 ? spareSets.Pop() : new HashSet<ushort>();
            var diplomacy = gameState.Diplomacy;
            if (diplomacy != null)
            {
                foreach (var kv in LandByController())
                    if (kv.Key != 0 && kv.Key != country && diplomacy.IsAtWar(country, kv.Key))
                        set.UnionWith(kv.Value);
                var divisions = Hoi4Divisions.Instance;
                if (divisions != null && diplomacy.IsAtWar(country))
                    foreach (ushort id in divisions.All.Keys)
                    {
                        if (!gameState.Units.HasUnit(id)) continue;
                        var u = gameState.Units.GetUnit(id);
                        if (u.countryID != country && diplomacy.IsAtWar(country, u.countryID)) set.Add(u.provinceID);
                    }
            }
            enemyLand[country] = set;
            return set;
        }

        // --- Line geometry (prototype: Tools/prototypes/battleplan/battleplan_line.py) ---------------
        // Map pixel space (x right, y down) until the final conversion to world.

        static Vector2Int EndKey(Vector2 p) => new Vector2Int(Mathf.RoundToInt(p.x * 2f), Mathf.RoundToInt(p.y * 2f));

        /// <summary>The border between the player and the country as smooth polylines in world space, each
        /// running with the enemy on its left: arcs chained by shared endpoints regardless of direction,
        /// oriented by sampling the province ids on both sides, then resampled and relaxed.</summary>
        List<List<Vector3>> BuildChains(List<BorderArc> arcs, ushort country)
        {
            var byEnd = new Dictionary<Vector2Int, List<int>>();
            void AddEnd(Vector2Int k, int i)
            {
                if (!byEnd.TryGetValue(k, out var l)) byEnd[k] = l = new List<int>(2);
                l.Add(i);
            }
            for (int i = 0; i < arcs.Count; i++)
            {
                if (arcs[i].Points.Length < 2) continue;
                AddEnd(EndKey(arcs[i].Points[0]), i);
                AddEnd(EndKey(arcs[i].Points[arcs[i].Points.Length - 1]), i);
            }
            bool IsEnd(Vector2Int k) => byEnd.TryGetValue(k, out var l) && l.Count == 1;

            var used = new bool[arcs.Count];
            var result = new List<List<Vector3>>();
            // Open chains first (from an end used by one arc), then whatever is left (loops)
            for (int pass = 0; pass < 2; pass++)
                for (int s = 0; s < arcs.Count; s++)
                {
                    var sp = arcs[s].Points;
                    if (used[s] || sp.Length < 2) continue;
                    bool startsAtEnd = IsEnd(EndKey(sp[0])), endsAtEnd = IsEnd(EndKey(sp[sp.Length - 1]));
                    if (pass == 0 && !startsAtEnd && !endsAtEnd) continue;
                    used[s] = true;
                    var pts = new List<Vector2>(sp);
                    if (!startsAtEnd && endsAtEnd) pts.Reverse();
                    var enemy = new HashSet<ushort>();
                    var own = new HashSet<ushort>();
                    void Sides(BorderArc arc)
                    {
                        bool aEnemy = Hoi4Occupation.ControllerOf(gameState, arc.ProvinceA) == country;
                        enemy.Add(aEnemy ? arc.ProvinceA : arc.ProvinceB);
                        own.Add(aEnemy ? arc.ProvinceB : arc.ProvinceA);
                    }
                    Sides(arcs[s]);
                    for (int dir = 0; dir < 2; dir++) // grow from the end, then from the start
                    {
                        while (true)
                        {
                            var end = EndKey(pts[pts.Count - 1]);
                            int next = -1;
                            if (byEnd.TryGetValue(end, out var cands))
                                foreach (int c in cands) if (!used[c]) { next = c; break; }
                            if (next < 0) break;
                            used[next] = true;
                            Sides(arcs[next]);
                            var np = arcs[next].Points;
                            if (EndKey(np[0]) == end) for (int k = 1; k < np.Length; k++) pts.Add(np[k]);
                            else for (int k = np.Length - 2; k >= 0; k--) pts.Add(np[k]);
                        }
                        pts.Reverse();
                    }
                    if (!EnemyOnLeft(pts, enemy, own)) pts.Reverse();
                    var smooth = Relax(pts, 0.25f, 14);
                    var world = new List<Vector3>(smooth.Count);
                    foreach (var p in smooth) world.Add(PixelToWorld(p));
                    result.Add(world);
                }
            return result;
        }

        /// <summary>Every segment samples the province ids a little to each side; the enemy on the left
        /// (map space, y down: (t.y, -t.x)) votes yes.</summary>
        bool EnemyOnLeft(List<Vector2> pts, HashSet<ushort> enemy, HashSet<ushort> own)
        {
            var tm = Engine.ArchonEngine.Instance.TextureManager;
            int h = tm.MapHeight;
            int votes = 0;
            for (int m = 0; m < pts.Count - 1; m++)
            {
                var t = pts[m + 1] - pts[m];
                float len = t.magnitude;
                if (len < 1e-6f) continue;
                var n = new Vector2(t.y, -t.x) / len;
                var mid = (pts[m] + pts[m + 1]) * 0.5f;
                for (int di = 0; di < 3; di++)
                {
                    float d = di == 0 ? 0.7f : di == 1 ? 1.5f : 2.5f;
                    for (int sgn = 1; sgn >= -1; sgn -= 2)
                    {
                        var q = mid + n * (d * sgn);
                        // The lookup takes y from the bottom of the map
                        ushort id = tm.GetProvinceID(Mathf.FloorToInt(q.x), h - 1 - Mathf.FloorToInt(q.y));
                        if (enemy.Contains(id)) votes += sgn;
                        else if (own.Contains(id)) votes -= sgn;
                    }
                }
            }
            return votes >= 0;
        }

        /// <summary>Resample evenly, then relax (endpoints fixed): the border corners become gentle bends.</summary>
        static List<Vector2> Relax(List<Vector2> pts, float spacing, int passes)
        {
            float total = 0f;
            for (int i = 1; i < pts.Count; i++) total += Vector2.Distance(pts[i - 1], pts[i]);
            int n = Mathf.Max(Mathf.RoundToInt(total / spacing), 1);
            var res = new List<Vector2>(n + 1);
            float step = total / n;
            int seg = 0;
            float segStart = 0f;
            for (int k = 0; k <= n; k++)
            {
                float at = Mathf.Min(k * step, total);
                while (seg < pts.Count - 2 && segStart + Vector2.Distance(pts[seg], pts[seg + 1]) < at)
                {
                    segStart += Vector2.Distance(pts[seg], pts[seg + 1]);
                    seg++;
                }
                float sl = Vector2.Distance(pts[seg], pts[seg + 1]);
                res.Add(Vector2.Lerp(pts[seg], pts[seg + 1], sl > 1e-6f ? Mathf.Clamp01((at - segStart) / sl) : 0f));
            }
            if (res.Count < 3) return res;
            var tmp = new Vector2[res.Count];
            for (int p = 0; p < passes; p++)
            {
                tmp[0] = res[0];
                tmp[res.Count - 1] = res[res.Count - 1];
                for (int i = 1; i < res.Count - 1; i++) tmp[i] = (res[i - 1] + res[i] * 2f + res[i + 1]) * 0.25f;
                for (int i = 0; i < res.Count; i++) res[i] = tmp[i];
            }
            return res;
        }

        /// <summary>Ribbon along a chain: uv.x = distance in ribbon widths, uv.y = 0 own side .. 1 enemy side (left of travel).
        /// widthPx > 0 overrides the style's width. tile > 0 (world units): uv.x counts tiles of that length instead.</summary>
        void AddRibbon(List<Vector3> pts, Color color, float style, float widthPx = -1f, float tile = -1f)
        {
            if (pts.Count < 2) return;
            float width = widthPx > 0f ? widthPx * worldPerPxX
                : style > 1.5f ? objectiveWidthPx * worldPerPxX
                : lineWidthPx * worldPerPxX * (style < 0.5f ? previewWidthScale : 1f);
            float half = width * 0.5f;
            float dist = 0f;
            int first = verts.Count;
            for (int i = 0; i < pts.Count; i++)
            {
                var t = pts[Mathf.Min(i + 1, pts.Count - 1)] - pts[Mathf.Max(i - 1, 0)];
                t.y = 0f;
                t = t.sqrMagnitude > 1e-14f ? t.normalized : Vector3.right;
                // World z points north (map y flipped), so the map-space left (t.y, -t.x) is (-t.z, t.x) in world xz
                var left = new Vector3(-t.z, 0f, t.x);
                if (i > 0) dist += Vector3.Distance(pts[i - 1], pts[i]);
                var p = pts[i];
                var center = new Vector2(p.x, p.z);
                for (int side = 0; side < 2; side++)
                {
                    verts.Add(p + left * (side == 0 ? -half : half));
                    colors.Add(color);
                    uvs.Add(new Vector2(dist / (tile > 0f ? tile : width), side));
                    styles.Add(new Vector2(style, 0f));
                    centers.Add(center);
                }
            }
            for (int i = 0; i < pts.Count - 1; i++)
            {
                int a = first + i * 2;
                tris.Add(a); tris.Add(a + 1); tris.Add(a + 2);
                tris.Add(a + 1); tris.Add(a + 3); tris.Add(a + 2);
            }
        }

        /// <summary>Anchor and direction for the plan's text: the middle of its longest arc.</summary>
        [Tooltip("Text along a line: how much of the line around the label is kept to bend the text along (map px each way)")]
        public float labelPathPx = 40f;

        /// <summary>The part of a line within labelPathPx (along it) of the point at distance 'at', with that point
        /// inserted (anchor) and every point lifted onto the terrain. Presentation.</summary>
        internal List<Vector3> LabelPath(List<Vector3> pts, float at, out int anchor)
        {
            var counters = Hoi4UnitCounters.Instance;
            float window = labelPathPx * worldPerPxX;
            var path = new List<Vector3>();
            anchor = 0;
            float run = 0f;
            bool placed = false;
            for (int i = 0; i < pts.Count; i++)
            {
                if (i > 0)
                {
                    float seg = Vector3.Distance(pts[i - 1], pts[i]);
                    if (!placed && run + seg >= at)
                    {
                        float f = seg > 1e-6f ? (at - run) / seg : 0f;
                        anchor = path.Count;
                        path.Add(Vector3.Lerp(pts[i - 1], pts[i], f));
                        placed = true;
                    }
                    run += seg;
                }
                if (Mathf.Abs(run - at) <= window) path.Add(pts[i]);
            }
            if (!placed) { anchor = path.Count; path.Add(pts[pts.Count - 1]); }
            if (counters != null)
                for (int i = 0; i < path.Count; i++)
                {
                    var p = path[i];
                    p.y = counters.TerrainHeight(p);
                    path[i] = p;
                }
            return path;
        }

        /// <summary>
        /// One label per front, like HOI4 (an encircled pocket is its own front with its own count): each drawn
        /// stretch belongs to the front it was traced for (ChainFront, TraceLine), and a front's label sits
        /// halfway along its longest stretch.
        /// </summary>
        void ComputeLabelAnchor(Hoi4BattlePlan plan) => Core.Systems.SimulationThread.PostToMain(() => ComputeLabelAnchorNow(plan));

        void ComputeLabelAnchorNow(Hoi4BattlePlan plan)
        {
            plan.Labels.Clear();
            var counters = Hoi4UnitCounters.Instance;
            if (counters == null || plan.Chains == null) return;
            var longest = new SortedDictionary<int, (List<Vector3> pts, float len)>();
            var shown = plan.Shown;
            for (int c = 0; c < shown.Count && c < plan.ChainFront.Count; c++)
            {
                var pts = shown[c];
                int front = plan.ChainFront[c];
                if (front < 0 || pts.Count < 2) continue;
                float len = 0f;
                for (int i = 1; i < pts.Count; i++) len += Vector3.Distance(pts[i - 1], pts[i]);
                if (!longest.TryGetValue(front, out var was) || len > was.len) longest[front] = (pts, len);
            }

            foreach (var kv in longest)
            {
                var pts = kv.Value.pts;
                float half = kv.Value.len * 0.5f, run = 0f;
                var label = new FrontLabel { Front = kv.Key, World = pts[0], Ahead = pts[1] };
                for (int i = 1; i < pts.Count; i++)
                {
                    float seg = Vector3.Distance(pts[i - 1], pts[i]);
                    if (run + seg >= half)
                    {
                        float f = seg > 1e-6f ? (half - run) / seg : 0f;
                        label.World = Vector3.Lerp(pts[i - 1], pts[i], f);
                        label.Ahead = pts[i];
                        if ((label.Ahead - label.World).sqrMagnitude < 1e-8f) label.Ahead = pts[Mathf.Min(i + 1, pts.Count - 1)];
                        break;
                    }
                    run += seg;
                }
                label.World.y = counters.TerrainHeight(label.World);
                label.Ahead.y = counters.TerrainHeight(label.Ahead);
                label.Path = LabelPath(pts, half, out label.Anchor);
                plan.Labels.Add(label);
            }
        }
    }
}
