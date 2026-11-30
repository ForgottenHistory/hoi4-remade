using System.Collections;
using UnityEngine;
using UnityEngine.UIElements;
using Utils;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: sets up the engine's tooltips (Utils.Tooltips, Utils.TooltipLayer) for every HOI4 screen: one layer
    /// over all of them, the shared look (Resources/Hoi4UI/TooltipStyle.uss, the HOI4 font), HOI4's colour markup
    /// (§R...§!) turned into rich text, and the supply map mode's province tooltip over the map.
    ///
    /// Screens give an element a tooltip with a plain <c>tooltip</c> string (UXML or code), or with
    /// <c>Tooltips.Set(element, () => text)</c> for text worked out on hover (<c>live: true</c> for figures that change
    /// while it is up).
    /// </summary>
    public sealed class Hoi4Tooltips : MonoBehaviour
    {
        const int Sorting = 500;   // over every screen and dialog, under the loading screen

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
            Tooltips.Format = s => s.IndexOf('§') >= 0 ? Hoi4Text.Rich(s) : s;
            Tooltips.WorldText = MapText;

            PanelSettings settings = null;
            while (settings == null)
            {
                foreach (var doc in FindObjectsByType<UIDocument>(FindObjectsSortMode.None))
                    if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
                if (settings == null) yield return null;
            }
            var style = Resources.Load<StyleSheet>("Hoi4UI/TooltipStyle");
            if (style == null) ArchonLogger.LogWarning("Hoi4Tooltips: TooltipStyle.uss is missing, plain tooltips", "game_ui");
            var layer = TooltipLayer.Create(settings, Sorting, style, "hoi4-tooltip");
            Hoi4Sprites.ApplyFont(layer.Root);
        }

        /// <summary>Over the map: the supply map mode's province tooltip (supply, hubs, weather), as HOI4 shows it.
        /// The other map modes have none yet.</summary>
        static string MapText(Vector2 screen)
        {
            var engine = Engine.ArchonEngine.Instance;
            var modes = engine != null ? engine.MapModeManager : null;
            var selector = engine != null ? engine.ProvinceSelector : null;
            if (modes == null || !modes.IsInitialized || selector == null) return null;
            if (!(modes.GetHandler(modes.CurrentMode) is Hoi4.Supply.Hoi4SupplyMapMode)) return null;
            var cam = engine.MapCamera != null ? engine.MapCamera : Camera.main;
            if (cam == null) return null;
            ushort province = selector.GetProvinceAtScreenPosition(screen, cam);
            return province != 0 ? modes.GetProvinceTooltip(province) : null;
        }
    }
}
