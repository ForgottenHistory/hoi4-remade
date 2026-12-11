using System.Collections;
using UnityEngine;
using UnityEngine.UIElements;
using Utils;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: sets up the engine's tooltips (Utils.Tooltips, Utils.TooltipLayer) for every HOI4 screen: one layer
    /// over all of them, HOI4's look (Resources/Hoi4UI/TooltipStyle.uss in the UI font, Oswald; HOI4's box,
    /// tiles_dialog, 9-sliced), HOI4's markup (§R...§!
    /// colours in HOI4's own codes, £icon£ text icons from gfx/texticons: Hoi4Text.TooltipRich), and the supply map
    /// mode's province tooltip over the map, the province tooltip in the others (Hoi4ProvinceTooltip). As HOI4's
    /// (NGraphics TOOLTIP_SHOW_DELAY, TOOLTIP_DELAYED_DELAY): the map's shows at once and follows the pointer, and a
    /// tooltip's part after the dashed line written with <c>Tooltips.MoreMark</c> waits a second of hovering.
    /// Prototype: Tools/prototypes/politics/render_law_tooltip.py
    ///
    /// Screens give an element a tooltip with a plain <c>tooltip</c> string (UXML or code), or with
    /// <c>Tooltips.Set(element, () => text)</c> for text worked out on hover (<c>live: true</c> for figures that change
    /// while it is up).
    /// </summary>
    public sealed class Hoi4Tooltips : MonoBehaviour
    {
        const int Sorting = 500;   // over every screen and dialog, under the loading screen
        const string BoxFile = "gfx/interface/tooltip/box.png";
        const int BoxSlice = 8;    // tiles_dialog: a 4 px shadow and the rim
        const float WorldDelay = 0.05f;   // NGraphics TOOLTIP_SHOW_DELAY
        const float MoreDelay = 1f;       // NGraphics TOOLTIP_DELAYED_DELAY
        static readonly Vector2 TextFlag = new Vector2(15f, 10f);   // a text flag (@TAG), HOI4's small flag scaled up

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4Tooltips");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4Tooltips>();
        }

        IEnumerator Start()
        {
            // text already made rich (no § or £ left) is shown as is
            Tooltips.Format = s => s.IndexOf('§') >= 0 || s.IndexOf('£') >= 0 ? Hoi4Text.TooltipRich(s) : s;
            // £name£ text icons; @TAG the country's small flag (Hoi4Text turns HOI4's text flags into these)
            Tooltips.Icon = name => name.StartsWith("@")
                ? Hoi4UiAssets.Texture(Hoi4Flags.Path("gfx/counters/flags/", name.Substring(1)), optional: true)
                : Hoi4UiAssets.Texture($"gfx/texticons/{name}.png", optional: true);
            Tooltips.IconSize = (name, tex) => name.StartsWith("@") ? TextFlag : Vector2.zero;
            Tooltips.WorldText = MapText;

            PanelSettings settings = null;
            while (settings == null)
            {
                foreach (var doc in FindObjectsByType<UIDocument>())
                    if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
                if (settings == null) yield return null;
            }
            var style = Resources.Load<StyleSheet>("Hoi4UI/TooltipStyle");
            if (style == null) ArchonLogger.LogWarning("Hoi4Tooltips: TooltipStyle.uss is missing, plain tooltips", "game_ui");
            var layer = TooltipLayer.Create(settings, Sorting, style, "hoi4-tooltip");
            layer.WorldDelay = WorldDelay;
            layer.MoreDelay = MoreDelay;
            Hoi4Sprites.ApplyFont(layer.Root);
            var box = Hoi4UiAssets.Texture(BoxFile, optional: true);
            if (box != null)
            {
                layer.Box.style.backgroundImage = new StyleBackground(box);
                layer.Box.style.unitySliceLeft = layer.Box.style.unitySliceRight = BoxSlice;
                layer.Box.style.unitySliceTop = layer.Box.style.unitySliceBottom = BoxSlice;
                layer.Box.style.backgroundColor = Color.clear;
            }
        }

        /// <summary>Over the map: the supply map mode's province tooltip (supply, hubs, weather), as HOI4 shows it;
        /// in the other map modes the province tooltip (Hoi4ProvinceTooltip).</summary>
        static string MapText(Vector2 screen)
        {
            var engine = Engine.ArchonEngine.Instance;
            var modes = engine != null ? engine.MapModeManager : null;
            var selector = engine != null ? engine.ProvinceSelector : null;
            if (modes == null || !modes.IsInitialized || selector == null) return null;
            var cam = engine.MapCamera != null ? engine.MapCamera : Camera.main;
            if (cam == null) return null;
            ushort province = selector.GetProvinceAtScreenPosition(screen, cam);
            if (province == 0) return null;
            if (modes.GetHandler(modes.CurrentMode) is Hoi4.Supply.Hoi4SupplyMapMode) return modes.GetProvinceTooltip(province);
            return Hoi4ProvinceTooltip.Text(engine.GameState, province);
        }
    }
}
