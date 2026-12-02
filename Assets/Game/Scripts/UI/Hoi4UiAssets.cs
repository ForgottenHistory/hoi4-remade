using System;
using System.Collections.Generic;
using System.IO;
using Core;
using Core.Loaders;
using Core.Modding;
using UnityEngine;
using UnityEngine.TextCore.LowLevel;
using TextFontAsset = UnityEngine.TextCore.Text.FontAsset;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: shared loader for the converted HOI4 interface sprites (PNG files in the data
    /// directory, made by Tools/hoi4_convert.py) and the UI font. Textures are cached for the session.
    /// </summary>
    public static class Hoi4UiAssets
    {
        const string FontFile = "gfx/fonts/Oswald.ttf";

        static readonly Dictionary<string, Texture2D> textures = new Dictionary<string, Texture2D>();
        static TextFontAsset font;
        static bool fontTried;
        static readonly Dictionary<string, Texture2D> greys = new Dictionary<string, Texture2D>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            textures.Clear();
            greys.Clear();
            font = null;
            fontTried = false;
        }

        /// <summary>A PNG under the data directory (e.g. "gfx/interface/unitpanel/header.png"), or null when missing.
        /// optional: a file that may well not exist (a country's own tech picture), so no warning when it doesn't.</summary>
        public static Texture2D Texture(string relativePath, bool optional = false)
        {
            if (textures.TryGetValue(relativePath, out var t) && t != null) return t;
            t = null;
            string path = DataFileResolver.Resolve(relativePath);
            if (File.Exists(path))
            {
                t = new Texture2D(2, 2, TextureFormat.RGBA32, false)
                {
                    name = "Hoi4Ui_" + relativePath, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
                };
                if (!t.LoadImage(File.ReadAllBytes(path))) { UnityEngine.Object.Destroy(t); t = null; }
            }
            else if (!optional) ArchonLogger.LogWarning($"Hoi4UiAssets: missing {path} (run Tools/hoi4_convert.py)", "game_ui");
            textures[relativePath] = t;
            return t;
        }

        /// <summary>A greyscale copy of a picture (HOI4 greys out what can't be picked: portraits, icons), or null.</summary>
        public static Texture2D Grey(string relativePath)
        {
            if (greys.TryGetValue(relativePath, out var g) && g != null) return g;
            var src = Texture(relativePath, optional: true);
            if (src == null) return null;
            var px = src.GetPixels32();
            for (int i = 0; i < px.Length; i++)
            {
                byte l = (byte)Mathf.Clamp(px[i].r * 0.30f + px[i].g * 0.59f + px[i].b * 0.11f, 0f, 255f);
                px[i] = new Color32(l, l, l, px[i].a);
            }
            g = new Texture2D(src.width, src.height, TextureFormat.RGBA32, false)
            {
                name = "Hoi4UiGrey_" + relativePath, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
            };
            g.SetPixels32(px);
            g.Apply(false, true);
            greys[relativePath] = g;
            return g;
        }

        /// <summary>The UI font (Oswald, like the map labels) as an SDF font asset, or null to use the default font.</summary>
        public static TextFontAsset Font
        {
            get
            {
                if (font != null || fontTried) return font;
                fontTried = true;
                string path = Path.GetFullPath(DataFileResolver.Resolve(FontFile));
                if (!File.Exists(path)) return null;
                // Built from a Font made from the file, not from the path: since Unity 6.6 a font asset
                // made from a path fails to load its face and, having no source font file, is
                // "invalid" and draws no text at all.
                try
                {
                    var source = new Font(path) { name = Path.GetFileNameWithoutExtension(path) };
                    font = TextFontAsset.CreateFontAsset(source, 64, 6, GlyphRenderMode.SDFAA, 1024, 1024,
                        UnityEngine.TextCore.Text.AtlasPopulationMode.Dynamic, true);
                }
                catch (Exception ex) { ArchonLogger.LogWarning($"Hoi4UiAssets: could not load {path} ({ex.Message})", "game_ui"); }
                if (font == null || font.sourceFontFile == null)
                {
                    ArchonLogger.LogWarning($"Hoi4UiAssets: could not make a font asset from {path}, using the default font", "game_ui");
                    font = null;
                }
                return font;
            }
        }
    }
}
