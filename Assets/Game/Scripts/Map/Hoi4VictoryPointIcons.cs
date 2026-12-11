using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Core.Loaders;
using Core.Modding;
using Hoi4.Units;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace Hoi4.Map
{
    /// <summary>
    /// GAME (presentation): HOI4's victory point map icons (interface/mapicons.gui victory_point_mapicon and
    /// capital_mapicon): every province with victory points shows an icon on its spot and its name beside it, each
    /// up to a camera height of its own, so zooming in reveals ever smaller places. Measured on HOI4 1.19.5
    /// (Tools/prototypes/victory_points: vp_cutoffs.py read the cut-offs off hoi4-recorder's vp_probe.py,
    /// render_vps.py set the whole layer against HOI4 screenshots):
    ///  - the name shows below min(100 + 700 vp / 22, 1000), the icon below min(100 + 900 vp / 22, 1000) (NGraphics
    ///    VICTORY_POINT_MAP_ICON_TEXT_CUTOFF_MIN/MAX and DOT_CUTOFF_MIN/MAX over MAX_VICTORY_POINTS_FOR_PERCENT, the
    ///    share not clamped at 22 but the height at 1000); a capital's name below 1000 (CAPITAL_CUTOFF_MAX), its star
    ///    below 1100 (CAPITAL_ICON_CUTOFF). HOI4's heights count from 0 with the ground at 9.5; ours from the ground;
    ///    it is the camera's height, not its distance to the icon; they pop, no fade, and overlap freely.
    ///  - the icon (GFX_onmap_victorypoints_strip): a star for its holder's capital, else a circle from 20 victory
    ///    points, a pentagon from 9, a square below (VICTORY_POINT_MAP_ICON_AFTER); green the player's, red the
    ///    player's enemies' (at war), grey everyone else's. Blue and yellow are HOI4's too but weren't seen.
    ///  - the name in HOI4's bitmap font hoi_20bs (its glyphs carry their shadow), the holder's own when it has one
    ///    (GER_VICTORY_POINTS_692 München, not Munich); letters the font lacks lose their accent (Poznań reads
    ///    Poznan, as in HOI4).
    ///  - the container is drawn at HOI4's interface scale, 1.29 on a 1440 px high screen; its top left is 1 px left
    ///    of and 21 px above the spot, the icon at (-5, 0) in it, the name's pen at (26, 5).
    /// "Holder" is the controller, as for the map's colours. Southern ones draw over northern ones.
    ///
    /// Drawn like the port icons: one mesh of camera-facing quads (Hoi4/VictoryPoint shader), each carrying its own
    /// cut-off height, so the shader drops them as the camera rises and zooming rebuilds nothing. Rebuilt when
    /// control, the player's country, wars, capitals or victory points change. Data: map/hoi4_victory_points.json5,
    /// gfx/map/victory_points/strip.png and gfx/fonts/hoi_20bs.fnt/.png (hoi4_convert.py write_victory_points). Reads
    /// only.
    /// </summary>
    public sealed class Hoi4VictoryPointIcons : MonoBehaviour
    {
        [Tooltip("HOI4's interface scale on a 1440 px high screen (measured); scaled with the screen's height")]
        public float scaleAt1440 = 1.29f;

        // HOI4's NGraphics defines, as measured (see the summary); heights in HOI4's camera units (ground at 9.5)
        const float CutoffMin = 100f, NameCutoffMax = 800f, IconCutoffMax = 1000f, CutoffCap = 1000f;
        const float FullShareAt = 22f;     // MAX_VICTORY_POINTS_FOR_PERCENT
        const float CapitalName = 1000f, CapitalIcon = 1100f;
        const float Ground = 9.5f;         // HOI4's camera heights count from 0, ours from the ground
        const int Frames = 20;             // the strip: stars, circles, pentagons, squares; each red, blue, green, yellow, grey
        const int Red = 0, Green = 2, Grey = 4;
        // mapicons.gui's container, in interface px from the spot (y up): its top left, the icon, the name's pen
        const float ContainerX = -0.78f, ContainerTop = 16.3f, IconX = -5f, TextX = 26f, TextY = 5f;
        const int Pad = 2;

        static readonly int AtlasId = Shader.PropertyToID("_MainTex");
        static readonly int HeightmapId = Shader.PropertyToID("_HeightmapTexture");
        static readonly int HeightScaleId = Shader.PropertyToID("_HeightScale");
        static readonly int BoundsId = Shader.PropertyToID("_MapWorldBounds");
        static readonly int ParamsId = Shader.PropertyToID("_VpParams");

        struct Glyph { public int X, Y, W, H, XOffset, YOffset, Advance; }

        readonly Dictionary<ushort, Vector2> spots = new Dictionary<ushort, Vector2>();          // map px, y down
        readonly Dictionary<ushort, Dictionary<string, string>> names = new Dictionary<ushort, Dictionary<string, string>>();
        readonly Dictionary<int, Glyph> glyphs = new Dictionary<int, Glyph>();
        readonly Dictionary<(int, int), int> kerning = new Dictionary<(int, int), int>();
        readonly List<ushort> order = new List<ushort>(); // north first
        Material material;
        Mesh mesh;
        Texture2D atlas;
        int stripW, stripH, fontTop; // the strip at the atlas's bottom, the font page above it (atlas px, y up)
        int pageH;
        int mapWidth, mapHeight;
        Vector4 bounds;
        float worldPerMapPixel;
        int builtControl = -1, builtDiplomacy = -1, builtCapitals = -1, builtPoints = -1;
        ushort builtViewer = ushort.MaxValue;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4VictoryPointIcons");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4VictoryPointIcons>();
        }

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.TextureManager == null
                   || Hoi4UnitCounters.Instance == null || !Hoi4UnitCounters.Instance.IsReady
                   || Hoi4.War.Hoi4War.Instance == null || !DataFileResolver.IsInitialized)
                yield return null;
            var shader = Shader.Find("Hoi4/VictoryPoint");
            if (shader == null || !LoadData() || !BuildAtlas())
            {
                ArchonLogger.LogWarning("Hoi4VictoryPointIcons: shader or data missing (map/hoi4_victory_points.json5, gfx/map/victory_points, gfx/fonts/hoi_20bs: rerun Tools/hoi4_convert.py)", "map_initialization");
                enabled = false;
                yield break;
            }
            var engine = Engine.ArchonEngine.Instance;
            var counters = Hoi4UnitCounters.Instance;
            mapWidth = engine.TextureManager.MapWidth;
            mapHeight = engine.TextureManager.MapHeight;
            bounds = counters.MapWorldBounds;
            worldPerMapPixel = counters.WorldPerMapPixel;
            material = new Material(shader) { name = "Hoi4VictoryPointIcons" };
            material.renderQueue -= 2; // under the port icons and the division counters
            material.SetTexture(AtlasId, atlas);
            material.SetVector(BoundsId, bounds);
            if (counters.Heightmap != null) material.SetTexture(HeightmapId, counters.Heightmap);
            material.SetFloat(HeightScaleId, counters.HeightScale);
            mesh = new Mesh { name = "Hoi4VictoryPointIcons", indexFormat = IndexFormat.UInt32 };
        }

        void OnDestroy()
        {
            if (material != null) Destroy(material);
            if (mesh != null) Destroy(mesh);
            if (atlas != null) Destroy(atlas);
        }

        void LateUpdate()
        {
            if (material == null) return;
            var gs = Engine.ArchonEngine.Instance?.GameState;
            var war = Hoi4.War.Hoi4War.Instance;
            if (gs?.Provinces == null || war == null) return;
            var player = StarterKit.Initializer.Instance?.PlayerState;
            ushort viewer = player != null && player.HasPlayerCountry ? player.PlayerCountryId : (ushort)0;
            if (Core.Systems.SimulationThread.IsStateAvailable
                && (builtControl != gs.Provinces.ControlVersion || builtViewer != viewer || builtDiplomacy != Hoi4.Diplomacy.Hoi4Diplomacy.Version
                    || builtCapitals != Hoi4Capitals.Version || builtPoints != war.VictoryPointsVersion))
            {
                builtControl = gs.Provinces.ControlVersion;
                builtViewer = viewer;
                builtDiplomacy = Hoi4.Diplomacy.Hoi4Diplomacy.Version;
                builtCapitals = Hoi4Capitals.Version;
                builtPoints = war.VictoryPointsVersion;
                Rebuild(gs, war, viewer);
            }
            material.SetVector(ParamsId, new Vector4(scaleAt1440 * Screen.height / 1440f, worldPerMapPixel, 0f, 0f));
            if (mesh.vertexCount > 0) Graphics.DrawMesh(mesh, Matrix4x4.identity, material, 0);
        }

        /// <summary>The camera height (ours: map px above the look-at point) a name or icon shows below.</summary>
        static float NameCutoff(int vp, bool capital) =>
            (capital ? CapitalName : Mathf.Min(CutoffMin + (NameCutoffMax - CutoffMin) * vp / FullShareAt, CutoffCap)) - Ground;

        static float IconCutoff(int vp, bool capital) =>
            (capital ? CapitalIcon : Mathf.Min(CutoffMin + (IconCutoffMax - CutoffMin) * vp / FullShareAt, CutoffCap)) - Ground;

        void Rebuild(Core.GameState gs, Hoi4.War.Hoi4War war, ushort viewer)
        {
            var verts = new List<Vector3>();
            var uvs = new List<Vector2>();
            var offsets = new List<Vector2>();
            var cutoffs = new List<Vector2>();
            var tris = new List<int>();
            var countries = gs.Countries;
            var diplomacy = gs.Diplomacy;
            foreach (ushort p in order)
            {
                int vp = war.VictoryPoints(p);
                if (vp <= 0) continue;
                ushort holder = Hoi4Occupation.ControllerOf(gs, p);
                string tag = holder != 0 ? countries?.GetCountryTag(holder) : null;
                bool capital = tag != null && Hoi4Capitals.Of(tag) == p;
                int colour = viewer != 0 && holder == viewer ? Green
                    : viewer != 0 && holder != 0 && diplomacy != null && diplomacy.IsAtWar(viewer, holder) ? Red : Grey;
                int shape = capital ? 0 : vp >= 20 ? 1 : vp >= 9 ? 2 : 3;
                var spot = spots[p];
                var anchor = new Vector3(bounds.x + spot.x / mapWidth * bounds.z, 0f, bounds.y + (mapHeight - spot.y) / mapHeight * bounds.w);
                float cx = ContainerX, top = ContainerTop;

                // the icon: a frame of the strip, its top left at the container's (-5, 0)
                int frameW = stripW / Frames;
                float iconCut = IconCutoff(vp, capital);
                Quad(verts, uvs, offsets, cutoffs, tris, anchor, iconCut,
                     new Rect((shape * 5 + colour) * frameW, 0, frameW, stripH), cx + IconX, top - stripH);

                // the name: hoi_20bs glyphs from the pen at (26, 5)
                string name = NameOf(p, tag);
                if (string.IsNullOrEmpty(name)) continue;
                float nameCut = NameCutoff(vp, capital);
                float pen = cx + TextX, lineTop = top - TextY;
                int prev = -1;
                foreach (char raw in name)
                {
                    int ch = FontChar(raw);
                    if (ch < 0 || !glyphs.TryGetValue(ch, out var g)) continue;
                    if (prev >= 0 && kerning.TryGetValue((prev, ch), out int k)) pen += k;
                    if (g.W > 0 && g.H > 0)
                        Quad(verts, uvs, offsets, cutoffs, tris, anchor, nameCut,
                             new Rect(g.X, fontTop + pageH - g.Y - g.H, g.W, g.H), pen + g.XOffset, lineTop - g.YOffset - g.H);
                    pen += g.Advance;
                    prev = ch;
                }
            }
            mesh.Clear();
            mesh.SetVertices(verts);
            mesh.SetUVs(0, uvs);
            mesh.SetUVs(1, offsets);
            mesh.SetUVs(2, cutoffs);
            mesh.SetTriangles(tris, 0);
            mesh.bounds = new Bounds(Vector3.zero, Vector3.one * 1e6f); // the shader moves the quads in screen space: never cull
        }

        /// <summary>The name its holder gives it, else its own (VICTORY_POINTS_id); null for none.</summary>
        string NameOf(ushort p, string tag)
        {
            if (!names.TryGetValue(p, out var byTag)) return null;
            if (tag != null && byTag.TryGetValue(tag, out var own)) return own;
            return byTag.TryGetValue("", out var plain) ? plain : null;
        }

        /// <summary>A character the font has: itself, else the letter without its accent (ń n, Ł L), else -1.</summary>
        int FontChar(char c)
        {
            if (glyphs.ContainsKey(c)) return c;
            switch (c)
            {
                case 'Ł': return 'L';
                case 'ł': return 'l';
                case 'Đ': return 'D';
                case 'đ': return 'd';
                case 'ı': return 'i';
            }
            string d = c.ToString().Normalize(NormalizationForm.FormD);
            foreach (char b in d)
                if (CharUnicodeInfo.GetUnicodeCategory(b) != UnicodeCategory.NonSpacingMark)
                    return glyphs.ContainsKey(b) ? b : -1;
            return -1;
        }

        /// <summary>One sprite: four vertices at the spot, offsets in interface px (x right, y up) from it, the
        /// camera height it shows below.</summary>
        void Quad(List<Vector3> verts, List<Vector2> uvs, List<Vector2> offsets, List<Vector2> cutoffs, List<int> tris,
                  Vector3 anchor, float cutoff, Rect r, float x0, float y0)
        {
            int v = verts.Count;
            float u0 = r.x / atlas.width, u1 = (r.x + r.width) / atlas.width;
            float v0 = r.y / atlas.height, v1 = (r.y + r.height) / atlas.height;
            float x1 = x0 + r.width, y1 = y0 + r.height;
            var c = new Vector2(cutoff, 0f);
            for (int k = 0; k < 4; k++) { verts.Add(anchor); cutoffs.Add(c); }
            uvs.Add(new Vector2(u0, v0)); offsets.Add(new Vector2(x0, y0));
            uvs.Add(new Vector2(u0, v1)); offsets.Add(new Vector2(x0, y1));
            uvs.Add(new Vector2(u1, v1)); offsets.Add(new Vector2(x1, y1));
            uvs.Add(new Vector2(u1, v0)); offsets.Add(new Vector2(x1, y0));
            tris.Add(v); tris.Add(v + 1); tris.Add(v + 2);
            tris.Add(v); tris.Add(v + 2); tris.Add(v + 3);
        }

        // --- loading ------------------------------------------------------------------------------------

        bool LoadData()
        {
            string path = DataFileResolver.Resolve("map/hoi4_victory_points.json5");
            string fnt = DataFileResolver.Resolve("gfx/fonts/hoi_20bs.fnt");
            if (!File.Exists(path) || !File.Exists(fnt)) return false;
            JObject root = Json5Loader.LoadJson5File(path);
            if (root["spots"] is JObject s)
                foreach (var p in s.Properties())
                    if (p.Value is JArray v && v.Count >= 2)
                        spots[(ushort)int.Parse(p.Name)] = new Vector2((float)v[0], (float)v[1]);
            if (root["names"] is JObject n)
                foreach (var p in n.Properties())
                {
                    if (!(p.Value is JObject byTag)) continue;
                    var d = new Dictionary<string, string>();
                    foreach (var t in byTag.Properties()) d[t.Name] = (string)t.Value;
                    names[(ushort)int.Parse(p.Name)] = d;
                }
            order.AddRange(spots.Keys);
            order.Sort((a, b) => spots[a].y != spots[b].y ? spots[a].y.CompareTo(spots[b].y) : a.CompareTo(b));

            var field = new Regex(@"(\w+)=(-?\d+)");
            foreach (string line in File.ReadAllLines(fnt))
            {
                bool isChar = line.StartsWith("char "), isKern = line.StartsWith("kerning ");
                if (!isChar && !isKern && !line.StartsWith("common ")) continue;
                var kv = new Dictionary<string, int>();
                foreach (Match m in field.Matches(line)) kv[m.Groups[1].Value] = int.Parse(m.Groups[2].Value);
                if (line.StartsWith("common ")) { pageH = kv.TryGetValue("scaleH", out int h) ? h : 0; continue; }
                if (isKern) { kerning[(kv["first"], kv["second"])] = kv["amount"]; continue; }
                glyphs[kv["id"]] = new Glyph
                {
                    X = kv["x"], Y = kv["y"], W = kv["width"], H = kv["height"],
                    XOffset = kv["xoffset"], YOffset = kv["yoffset"], Advance = kv["xadvance"],
                };
            }
            return spots.Count > 0 && glyphs.Count > 0;
        }

        bool BuildAtlas()
        {
            var strip = Load("gfx/map/victory_points/strip.png");
            var page = Load("gfx/fonts/hoi_20bs.png");
            if (strip == null || page == null) return false;
            stripW = strip.width;
            stripH = strip.height;
            if (pageH == 0) pageH = page.height;
            fontTop = stripH + Pad;
            int w = Mathf.Max(strip.width, page.width), h = fontTop + page.height;
            atlas = new Texture2D(w, h, TextureFormat.RGBA32, false)
            {
                name = "Hoi4VictoryPointAtlas", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
            };
            atlas.SetPixels32(new Color32[w * h]);
            atlas.SetPixels32(0, 0, strip.width, strip.height, strip.GetPixels32());
            atlas.SetPixels32(0, fontTop, page.width, page.height, page.GetPixels32());
            atlas.Apply(false);
            Destroy(strip);
            Destroy(page);
            return true;
        }

        static Texture2D Load(string relative)
        {
            string path = DataFileResolver.Resolve(relative);
            if (!File.Exists(path)) return null;
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (tex.LoadImage(File.ReadAllBytes(path))) return tex;
            Destroy(tex);
            return null;
        }
    }
}
