using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: lets several panels share the engine camera's ScrollCaptured flag. Each panel reports every
    /// frame whether the pointer is over it; the camera ignores the mouse wheel while any panel says yes.
    /// </summary>
    public static class Hoi4ScrollCapture
    {
        static readonly Dictionary<object, bool> over = new Dictionary<object, bool>();
        static readonly HashSet<object> fullScreen = new HashSet<object>();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset()
        {
            over.Clear();
            fullScreen.Clear();
            global::Map.CameraControllers.BaseCameraController.EdgeScrollCaptured = false;
        }

        /// <summary>Report whether the pointer is over a visible panel element (call once per frame).</summary>
        public static void Report(object owner, VisualElement panel)
        {
            bool hit = false;
            if (panel != null && panel.panel != null && panel.resolvedStyle.display != DisplayStyle.None)
            {
                Vector2 mp = Input.mousePosition;
                mp.y = Screen.height - mp.y;
                hit = panel.worldBound.Contains(RuntimePanelUtils.ScreenToPanel(panel.panel, mp));
            }
            over[owner] = hit;
            bool any = false;
            foreach (var v in over.Values) any |= v;
            global::Map.CameraControllers.BaseCameraController.ScrollCaptured = any;
        }

        /// <summary>A view that covers the screen: the wheel is its own wherever the pointer is, and the pointer at a
        /// screen edge does not move the map (call once per frame, with whether it is open).</summary>
        public static void ReportFullScreen(object owner, bool open)
        {
            over[owner] = open;
            if (open) fullScreen.Add(owner); else fullScreen.Remove(owner);
            bool any = false;
            foreach (var v in over.Values) any |= v;
            global::Map.CameraControllers.BaseCameraController.ScrollCaptured = any;
            global::Map.CameraControllers.BaseCameraController.EdgeScrollCaptured = fullScreen.Count > 0;
        }

        public static void Remove(object owner)
        {
            over.Remove(owner);
            if (fullScreen.Remove(owner)) global::Map.CameraControllers.BaseCameraController.EdgeScrollCaptured = fullScreen.Count > 0;
            bool any = false;
            foreach (var v in over.Values) any |= v;
            global::Map.CameraControllers.BaseCameraController.ScrollCaptured = any;
        }
    }
}
