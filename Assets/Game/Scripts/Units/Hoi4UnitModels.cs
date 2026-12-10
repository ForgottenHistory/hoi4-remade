using System.Collections;
using System.Collections.Generic;
using Core.Loaders;
using Core.Modding;
using Map.Rendering.Models;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: HOI4's 3D unit figures, one per province with divisions, standing over the bottom counter of its pile
    /// (Hoi4UnitCounters.Piles), drawn by the engine's MapModelRenderer from the converter's models
    /// (gfx/models/entities.json5, Tools/hoi4_models.py).
    ///
    /// The model is HOI4's pick: the pile's main division type gives a sprite (common/units `sprite`), and the
    /// entity is <TAG>_<sprite>_entity, else <graphical culture>_<sprite>_entity, else <sprite>_entity. Its state
    /// follows the counter: idle, move (facing the province it heads for), attack (facing the battle), defend,
    /// training. Idle figures face the camera (south).
    /// </summary>
    public sealed class Hoi4UnitModels : MonoBehaviour
    {
        public static Hoi4UnitModels Instance { get; private set; }

        [Tooltip("Map px per model unit (HOI4's infantryman is about 6 units tall)")]
        [SerializeField] float modelScale = 2.2f;
        // zoom is linear in the camera's height (the visual style's camera section): 0.01..5 for 40.5..2990.5 map px
        [Tooltip("Camera zoom (BaseCameraController.currentZoom, small = close) below which the figures start to show")]
        [SerializeField] float showBelowZoom = 0.30f;   // ~210 map px above the ground
        [Tooltip("How much closer than showBelowZoom they are fully shown (dithered in between)")]
        [SerializeField] float fadeZoomBand = 0.08f;    // ~47 map px

        MapModelRenderer models;
        Hoi4UnitCounters counters;
        Core.GameState gameState;
        readonly Dictionary<string, string> spriteOf = new Dictionary<string, string>();
        readonly Dictionary<(ushort, string), string> entityOf = new Dictionary<(ushort, string), string>();
        readonly List<MapFigure> figures = new List<MapFigure>();
        Bounds mapBounds;
        int mapWidth, mapHeight;
        bool dirty;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            if (Instance != null) return;
            var go = new GameObject("Hoi4UnitModels");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4UnitModels>();
        }

        void Awake() => Instance = this;

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            if (counters != null) counters.PilesChanged -= OnPiles;
        }

        IEnumerator Start()
        {
            while (Hoi4UnitCounters.Instance == null || Engine.ArchonEngine.Instance == null
                   || Engine.ArchonEngine.Instance.TextureManager == null || Engine.ArchonEngine.Instance.MapMeshRenderer == null)
                yield return null;
            var engine = Engine.ArchonEngine.Instance;
            gameState = engine.GameState;
            counters = Hoi4UnitCounters.Instance;

            string file = DataFileResolver.Resolve("gfx/models/entities.json5");
            models = gameObject.AddComponent<MapModelRenderer>();
            if (!models.Initialize(engine.TextureManager, engine.MapMeshRenderer.transform, file))
            {
                ArchonLogger.LogWarning("Hoi4UnitModels: model renderer not set up", "game_units");
                yield break;
            }
            models.Fade = Vector2.zero; // shown by camera zoom (LateUpdate), not per figure
            if (System.IO.File.Exists(file) && Json5Loader.LoadJson5File(file)?["sprites"] is JObject sprites)
                foreach (var p in sprites.Properties()) spriteOf[p.Name] = (string)p.Value;

            mapBounds = engine.MapMeshRenderer.bounds;
            mapWidth = engine.TextureManager.MapWidth;
            mapHeight = engine.TextureManager.MapHeight;
            counters.PilesChanged += OnPiles;
            dirty = true;
        }

        void OnPiles() => dirty = true;

        void LateUpdate()
        {
            if (models == null || counters == null) return;
            models.Visible = !counters.Hidden;
            var cam = Engine.ArchonEngine.Instance != null ? Engine.ArchonEngine.Instance.CameraController : null;
            models.Opacity = cam == null ? 0f : Mathf.Clamp01((showBelowZoom - cam.currentZoom) / Mathf.Max(fadeZoomBand, 1e-4f));
            if (!dirty || !Core.Systems.SimulationThread.IsStateAvailable) return; // reads battles and countries
            dirty = false;
            Rebuild();
        }

        void Rebuild()
        {
            figures.Clear();
            float wppX = mapBounds.size.x / Mathf.Max(mapWidth, 1), wppZ = mapBounds.size.z / Mathf.Max(mapHeight, 1);
            foreach (var pile in counters.Piles)
            {
                string entity = EntityFor(pile.Country, pile.Tag, pile.Type);
                if (entity == null) continue;
                ushort toward = pile.Action == 1 ? pile.Toward : pile.Action == 3 ? BattleTarget(pile.Province) : (ushort)0;
                float yaw = 180f; // facing the camera
                if (toward != 0 && counters.TryGetProvinceCenter(toward, out var target))
                {
                    var d = target - pile.Anchor;
                    if (d.x * d.x + d.z * d.z > 1e-8f) yaw = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
                }
                figures.Add(new MapFigure
                {
                    Key = pile.Province,
                    Entity = entity,
                    Pixel = new Vector2((pile.Anchor.x - mapBounds.min.x) / wppX, mapHeight - (pile.Anchor.z - mapBounds.min.z) / wppZ),
                    Yaw = yaw,
                    Scale = modelScale * wppX,
                    State = pile.Action switch { 1 => "move", 2 => "defend", 3 => "attack", 4 => "training", _ => "idle" },
                });
            }
            models.SetFigures(figures);
        }

        static ushort BattleTarget(ushort province)
        {
            foreach (var b in Hoi4Combat.Battles)
                if (b.From == province) return b.To;
            return 0;
        }

        string EntityFor(ushort country, string tag, string type)
        {
            if (type == null) return null;
            if (entityOf.TryGetValue((country, type), out var e)) return e;
            var lib = models.Library;
            string sprite = spriteOf.TryGetValue(type, out var s) ? s : type;
            string culture = gameState?.Countries?.GetCountryColdData(country)?.graphicalCulture;
            e = null;
            if (tag != null && lib.Has($"{tag}_{sprite}_entity")) e = $"{tag}_{sprite}_entity";
            else if (!string.IsNullOrEmpty(culture) && lib.Has($"{culture}_{sprite}_entity")) e = $"{culture}_{sprite}_entity";
            else if (lib.Has($"{sprite}_entity")) e = $"{sprite}_entity";
            entityOf[(country, type)] = e;
            return e;
        }
    }
}
