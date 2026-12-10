using System.Collections;
using System.Collections.Generic;
using System.IO;
using Core.Loaders;
using Core.Modding;
using Map.Rendering.Models;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace Hoi4.Map
{
    /// <summary>
    /// GAME (presentation): HOI4's map frame, the riveted metal strips past the map's north and south edges and the
    /// logo on the top one. HOI4 draws them as meshes placed by map/ambient_object.txt; the converter writes them
    /// to gfx/models/frame/ (Tools/hoi4_models.py write_frame: a static .glb per mesh and frame.json5 with each
    /// piece's place in HOI4 world units). Drawn with Hoi4/MapFrame (HOI4's PdxMeshBorder: alpha tested, normal and
    /// specular maps, a fixed sun of its own), after the clouds (the atmosphere cuts them at the map's edge) and
    /// before the labels. A piece spans the map's width, so on the wrapping map the wrap views' copies meet it.
    ///
    /// HOI4 world units to ours: x and z are map px from the map's south-west corner; y is HOI4's height, where the
    /// heightmap's 255 is 25.5, put on our terrain's scale (the map's (h - 0.5) * _HeightScale), so the strips stand
    /// as high above the sea as in HOI4 (followed live: the visual style can change _HeightScale).
    /// Prototype: Tools/prototypes/frame/render_frame.py
    /// </summary>
    public sealed class Hoi4MapFrame : MonoBehaviour
    {
        const int RenderQueue = 2947;          // after the clouds (2945), before the labels (2950)
        const float Hoi4HeightRange = 25.5f;   // HOI4's world height of the heightmap's 255

        static readonly int HeightScaleId = Shader.PropertyToID("_HeightScale");

        struct Piece
        {
            public Mesh Mesh;
            public Material Material;
            public Matrix4x4 Local;   // in HOI4 world units
        }

        readonly List<Piece> pieces = new List<Piece>();
        readonly List<Object> owned = new List<Object>();
        MeshRenderer map;
        int mapWidth, mapHeight;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4MapFrame");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4MapFrame>();
        }

        IEnumerator Start()
        {
            while (Engine.ArchonEngine.Instance == null || Engine.ArchonEngine.Instance.TextureManager == null
                   || Engine.ArchonEngine.Instance.TextureManager.MapWidth <= 0 || Engine.ArchonEngine.Instance.MapMeshRenderer == null)
                yield return null;
            var engine = Engine.ArchonEngine.Instance;
            map = engine.MapMeshRenderer;
            mapWidth = engine.TextureManager.MapWidth;
            mapHeight = engine.TextureManager.MapHeight;
            Load(DataFileResolver.Resolve("gfx/models/frame/frame.json5"));
        }

        void Load(string file)
        {
            if (file == null || !File.Exists(file)) return; // an older Hoi4Data: no frame
            var shader = Shader.Find("Hoi4/MapFrame");
            if (shader == null)
            {
                ArchonLogger.LogWarning("Hoi4MapFrame: shader Hoi4/MapFrame not found", "map_rendering");
                return;
            }
            string folder = Path.GetDirectoryName(file);
            var models = new Dictionary<string, (Mesh mesh, Material material)>();
            if (!(Json5Loader.LoadJson5File(file)?["pieces"] is JArray list)) return;
            foreach (JObject p in list)
            {
                string model = (string)p["model"];
                if (model == null) continue;
                if (!models.TryGetValue(model, out var m))
                {
                    try { m = LoadModel(Path.Combine(folder, model), shader); }
                    catch (System.Exception ex)
                    {
                        ArchonLogger.LogWarning($"Hoi4MapFrame: {model} not loaded: {ex.Message}", "map_rendering");
                        m = (null, null);
                    }
                    models[model] = m;
                }
                if (m.mesh == null) continue;
                var pos = p["position"] as JArray;
                var at = pos != null && pos.Count == 3 ? new Vector3((float)pos[0], (float)pos[1], (float)pos[2]) : Vector3.zero;
                float scale = (float?)p["scale"] ?? 1f;
                pieces.Add(new Piece { Mesh = m.mesh, Material = m.material, Local = Matrix4x4.TRS(at, Quaternion.identity, Vector3.one * scale) });
            }
            ArchonLogger.Log($"Hoi4MapFrame: {pieces.Count} pieces, {models.Count} models", "map_rendering");
        }

        /// <summary>A static .glb from the converter back in HOI4's own axes (left-handed, y up, z north, as Unity's):
        /// the converter mirrored z for glTF, so z is mirrored back (and the winding with it); v runs down from the
        /// image's top in glTF, up in Unity.</summary>
        (Mesh, Material) LoadModel(string path, Shader shader)
        {
            var glb = GlbReader.Read(path);
            var json = glb.Json;
            var positions = new List<Vector3>();
            var normals = new List<Vector3>();
            var uvs = new List<Vector2>();
            var tris = new List<int>();
            int materialIndex = -1;
            foreach (JObject mesh in (JArray)json["meshes"])
            foreach (JObject prim in (JArray)mesh["primitives"])
            {
                var attrs = (JObject)prim["attributes"];
                if (attrs["POSITION"] == null || attrs["NORMAL"] == null || attrs["TEXCOORD_0"] == null) continue;
                int baseVertex = positions.Count;
                float[] pp = glb.Floats((int)attrs["POSITION"]);
                float[] nn = glb.Floats((int)attrs["NORMAL"]);
                float[] uv = glb.Floats((int)attrs["TEXCOORD_0"]);
                int count = pp.Length / 3;
                for (int v = 0; v < count; v++)
                {
                    positions.Add(new Vector3(pp[v * 3], pp[v * 3 + 1], -pp[v * 3 + 2]));
                    normals.Add(new Vector3(nn[v * 3], nn[v * 3 + 1], -nn[v * 3 + 2]).normalized);
                    uvs.Add(new Vector2(uv[v * 2], 1f - uv[v * 2 + 1]));
                }
                int[] idx = glb.Ints((int)prim["indices"]);
                for (int t = 0; t + 2 < idx.Length; t += 3)
                {
                    tris.Add(baseVertex + idx[t]);
                    tris.Add(baseVertex + idx[t + 2]);
                    tris.Add(baseVertex + idx[t + 1]);
                }
                if (materialIndex < 0 && prim["material"] != null) materialIndex = (int)prim["material"];
            }
            var m = new Mesh { name = Path.GetFileNameWithoutExtension(path) };
            if (positions.Count > 65535) m.indexFormat = IndexFormat.UInt32;
            m.SetVertices(positions);
            m.SetNormals(normals);
            m.SetUVs(0, uvs);
            m.SetTriangles(tris, 0);
            m.RecalculateTangents();
            m.RecalculateBounds();
            m.UploadMeshData(true);
            owned.Add(m);

            var mat = new Material(shader) { name = m.name, renderQueue = RenderQueue };
            owned.Add(mat);
            string folder = Path.GetDirectoryName(path);
            var gm = materialIndex >= 0 ? (JObject)json["materials"][materialIndex] : null;
            mat.SetTexture("_MainTex", Texture(folder, json, gm?["pbrMetallicRoughness"]?["baseColorTexture"]?["index"], true));
            mat.SetTexture("_NormalTex", Texture(folder, json, gm?["normalTexture"]?["index"], true));
            string spec = (string)gm?["extras"]?["specular"];
            mat.SetTexture("_SpecTex", spec != null ? LoadPng(Path.Combine(folder, spec), true) : null);
            return (m, mat);
        }

        Texture2D Texture(string folder, JObject json, JToken index, bool linear)
        {
            if (index == null) return null;
            var tex = (JObject)json["textures"][(int)index];
            string uri = (string)json["images"][(int)tex["source"]]["uri"];
            return uri != null ? LoadPng(Path.Combine(folder, uri), linear) : null;
        }

        /// <summary>Every map read raw (linear: no sRGB decode): HOI4 lights the colour's raw values in gamma space
        /// (Hoi4/MapFrame does too, and converts the result for our linear rendering).</summary>
        Texture2D LoadPng(string path, bool linear)
        {
            if (!File.Exists(path)) return null;
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear)
            {
                name = Path.GetFileNameWithoutExtension(path),
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
                anisoLevel = 8,
            };
            if (!tex.LoadImage(File.ReadAllBytes(path), true))
            {
                Destroy(tex);
                return null;
            }
            owned.Add(tex);
            return tex;
        }

        void LateUpdate()
        {
            if (pieces.Count == 0 || map == null) return;
            var b = map.bounds;
            var mat = map.sharedMaterial;
            float heightScale = mat != null && mat.HasProperty(HeightScaleId) ? mat.GetFloat(HeightScaleId) : 0f;
            // HOI4 world units to ours: map px across, HOI4 height on the terrain's scale (y = (h - 0.5) * _HeightScale)
            var toWorld = Matrix4x4.Translate(new Vector3(b.min.x, map.transform.position.y - 0.5f * heightScale, b.min.z))
                        * Matrix4x4.Scale(new Vector3(b.size.x / mapWidth, heightScale / Hoi4HeightRange, b.size.z / mapHeight));
            foreach (var p in pieces)
                Graphics.DrawMesh(p.Mesh, toWorld * p.Local, p.Material, 0, null, 0, null, ShadowCastingMode.Off, false);
        }

        void OnDestroy()
        {
            foreach (var o in owned) if (o != null) Destroy(o);
            owned.Clear();
            pieces.Clear();
        }
    }
}
