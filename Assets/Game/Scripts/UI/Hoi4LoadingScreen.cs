using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Core;
using Core.Common;
using Core.Loaders;
using Core.Modding;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's loading screen (interface/load_screen.gui), over everything from the first frame until the game has
    /// loaded: a random picture of gfx/loadingscreens (cut to another every few seconds, no fade), the phase and the
    /// progress bar at the top, a random LOADING_TIP quote at the bottom. No Paradox or Clausewitz logos.
    ///
    /// The game is "loaded" when every phase in <see cref="Phases"/> is done: the engine and the map, the databases,
    /// the focuses, events and decisions (the Lua files), and the simulation's load-time preparation. While it is up,
    /// the loaders' frame budget (<see cref="FrameBudget"/>) is large: frames of 50 ms behind a picture are fine and
    /// loading finishes sooner. Afterwards the budget is back to the playable default and nothing is left to load, so
    /// the country selection and the game run without loading hitches.
    ///
    /// Structure is Resources/Hoi4UI/LoadingScreen.uxml, look LoadingScreenStyle.uss; the textures, pictures and tips
    /// are in gfx/interface/loading/ (Tools/hoi4_convert.py convert_loading_gfx). Prototype:
    /// Tools/prototypes/loading/render_loading.py.
    /// </summary>
    public sealed class Hoi4LoadingScreen : MonoBehaviour
    {
        const string Dir = "gfx/interface/loading/";
        const double LoadingBudgetMs = 50;
        const float PictureSeconds = 5f;          // a picture shows this long before the next fades in
        const float StuckSeconds = 60f;           // no phase moved for this long: give up waiting, say which

        /// <summary>The loading screen is up (the game is still loading).</summary>
        public static bool IsUp { get; private set; }

        /// <summary>A loading phase: its status text, its share of the bar and how far along it is (0 to 1).</summary>
        readonly struct Phase
        {
            public readonly string Text;
            public readonly float Weight;
            public readonly Func<float> Progress;
            public Phase(string text, float weight, Func<float> progress) { Text = text; Weight = weight; Progress = progress; }
        }

        static float Done(bool ready) => ready ? 1f : 0f;

        /// <summary>The phases, in the order they finish (roughly); the weights are their rough share of the time.</summary>
        static readonly Phase[] Phases =
        {
            new Phase("Loading map", 3f, () =>
            {
                var e = Engine.ArchonEngine.Instance;
                return e == null ? 0f : e.IsInitialized ? 1f : e.InitializationProgress / 100f;
            }),
            new Phase("Setting up the map", 1f, () => Done(StarterKit.Initializer.Instance != null && StarterKit.Initializer.Instance.IsInitialized)),
            new Phase("Loading databases", 1f, () =>
                (Done(Research.Hoi4Research.Instance != null && Research.Hoi4Research.Instance.IsReady)
                 + Done(Construction.Hoi4Construction.Instance != null && Construction.Hoi4Construction.Instance.IsReady)
                 + Done(Units.Hoi4Divisions.Instance != null && Units.Hoi4Divisions.Instance.IsLoaded)
                 + Done(Production.Hoi4Production.Instance != null && Production.Hoi4Production.Instance.IsReady)) / 4f),
            new Phase("Loading national focuses", 2f, () => Focus.Hoi4Focus.Instance == null ? 0f
                : Focus.Hoi4Focus.Instance.IsReady ? 1f : Focus.Hoi4Focus.Instance.LoadProgress),
            new Phase("Loading events", 1f, () => Events.Hoi4Events.Instance == null ? 0f
                : Events.Hoi4Events.Instance.IsReady ? 1f : Events.Hoi4Events.Instance.LoadProgress),
            new Phase("Loading decisions", 1.5f, () =>
            {
                var d = Decisions.Hoi4Decisions.Instance;
                return d == null ? 0f : d.IsLoaded ? 1f : 0.75f * d.LoadProgress + 0.25f * d.CountryProgress;
            }),
            new Phase("Preparing the world", 1f, () => Done(Units.Hoi4Simulation.Prepared)),
        };

        VisualElement root, barFill;
        VisualElement[] pictureLayers;
        Label status;
        readonly List<Texture2D> owned = new List<Texture2D>();
        readonly List<string> pictureFiles = new List<string>();
        int pictureIndex, shownLayer;
        float nextPicture, hideUnder, shownProgress, lastMoved;
        float lastTotal = -1f;
        bool closing;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void Reset() => IsUp = false;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            IsUp = true;
            FrameBudget.Milliseconds = LoadingBudgetMs;
            var go = new GameObject("Hoi4LoadingScreen");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4LoadingScreen>();
        }

        IEnumerator Start()
        {
            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/LoadingScreen");
            var style = Resources.Load<StyleSheet>("Hoi4UI/LoadingScreenStyle");
            if (tree == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4LoadingScreen: Resources/Hoi4UI/LoadingScreen.uxml / LoadingScreenStyle.uss missing, no loading screen", "game_ui");
                Finish();
                yield break;
            }
            PanelSettings settings = null;
            while (settings == null)
            {
                foreach (var doc in FindObjectsByType<UIDocument>(FindObjectsSortMode.None))
                    if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
                if (settings == null) yield return null;
            }
            var document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 1000; // over every screen, the country selection included
            yield return null;            // let the document create its root

            var docRoot = document.rootVisualElement;
            docRoot.pickingMode = PickingMode.Ignore;
            docRoot.styleSheets.Add(style);
            root = tree.Instantiate().Q("loading-screen");
            docRoot.Add(root);           // the root takes the clicks: nothing under it can be clicked while loading
            pictureLayers = new[] { root.Q("ls-picture-a"), root.Q("ls-picture-b") };
            status = root.Q<Label>("ls-status-text");
            barFill = root.Q("ls-bar-fill");
            lastMoved = Time.unscaledTime;

            // black until the data directory is known (the engine reads its settings first), then the pictures
            while (!DataFileResolver.IsInitialized) yield return null;
            Hoi4Sprites.ApplyFont(docRoot);
            SetBackground(root.Q("ls-status"), Hoi4UiAssets.Texture(Dir + "status_bg.png"));
            SetBackground(root.Q("ls-bar"), Hoi4UiAssets.Texture(Dir + "bar_empty.png"));
            SetBackground(root.Q("ls-bar-fill-image"), Hoi4UiAssets.Texture(Dir + "bar_fill.png"));
            SetBackground(root.Q("ls-tip"), Hoi4UiAssets.Texture(Dir + "tip_bg.png"));
            var tip = root.Q<Label>("ls-tip-text");
            tip.text = RandomTip();
            FitTip(tip);

            string pictures = DataFileResolver.Resolve(Dir + "pictures");
            if (Directory.Exists(pictures)) pictureFiles.AddRange(Directory.GetFiles(pictures, "*.jpg"));
            Shuffle(pictureFiles);
            ShowNextPicture();
        }

        void Update()
        {
            if (root == null || closing) return;
            float total = 0f, sum = 0f;
            string text = null;
            foreach (var p in Phases)
            {
                float f = Mathf.Clamp01(p.Progress());
                total += p.Weight;
                sum += p.Weight * f;
                if (text == null && f < 1f) text = p.Text;
            }
            float target = sum / total;
            if (target > lastTotal) { lastTotal = target; lastMoved = Time.unscaledTime; }
            // the bar eases toward the target and never goes back
            shownProgress = Mathf.Max(shownProgress, Mathf.MoveTowards(shownProgress, target, Time.unscaledDeltaTime * 1.5f));
            barFill.style.width = Length.Percent(shownProgress * 100f);
            if (text != null) status.text = text.ToUpperInvariant();

            if (pictureFiles.Count > 0 && Time.unscaledTime >= nextPicture) ShowNextPicture();
            if (Time.unscaledTime >= hideUnder && hideUnder > 0)
            {
                // the new picture has faded in over the old: the old layer goes, unseen under it
                pictureLayers[1 - shownLayer].RemoveFromClassList("ls-shown");
                hideUnder = 0;
            }

            if (text == null && shownProgress >= 0.999f) StartCoroutine(Close());
            else if (Time.unscaledTime - lastMoved > StuckSeconds)
            {
                ArchonLogger.LogWarning($"Hoi4LoadingScreen: \"{text}\" has not moved for {StuckSeconds:0} s; showing the game anyway", "game_ui");
                StartCoroutine(Close());
            }
        }

        IEnumerator Close()
        {
            closing = true;
            Finish();
            root.AddToClassList("ls-hidden");
            yield return new WaitForSecondsRealtime(0.45f);
            Destroy(gameObject);
        }

        /// <summary>Loading is over: back to the playable budget.</summary>
        void Finish()
        {
            IsUp = false;
            FrameBudget.Milliseconds = FrameBudget.DefaultMilliseconds;
        }

        void OnDestroy()
        {
            Finish();
            foreach (var t in owned) if (t != null) Destroy(t);
            owned.Clear();
        }

        /// <summary>The next picture shows on the other layer, on top of the shown one, which is hidden on the next
        /// update: a cut, never a frame of black. The layer's last picture, long hidden, is freed.</summary>
        void ShowNextPicture()
        {
            nextPicture = Time.unscaledTime + PictureSeconds;
            if (pictureFiles.Count == 0) return;                  // no pictures converted (or mid-conversion): black
            if (pictureFiles.Count == 1 && pictureIndex > 0) return;
            var tex = LoadPicture(pictureFiles[pictureIndex++ % pictureFiles.Count]);
            if (tex == null) return;
            int next = 1 - shownLayer;
            var layer = pictureLayers[next];
            var old = layer.style.backgroundImage.value.texture;
            SetBackground(layer, tex);
            layer.PlaceInFront(pictureLayers[shownLayer]);   // still behind the status box and the tip
            layer.AddToClassList("ls-shown");
            shownLayer = next;
            hideUnder = pictureIndex > 1 ? Time.unscaledTime : 0;   // a cut, no fade (as in HOI4): the old layer goes now
            if (old != null) { owned.Remove(old); Destroy(old); }
        }

        Texture2D LoadPicture(string path)
        {
            var t = new Texture2D(2, 2, TextureFormat.RGB24, false)
            {
                name = "Hoi4Loading_" + Path.GetFileName(path), filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
            };
            if (!t.LoadImage(File.ReadAllBytes(path), true)) { Destroy(t); return null; }
            owned.Add(t);
            return t;
        }

        /// <summary>A long quote wraps to more lines than the tip box holds (90 px): its font shrinks a pixel at a time,
        /// after each layout, until the wrapped text fits (not below 12 px). Hidden until then, so the steps don't show.</summary>
        static void FitTip(Label tip)
        {
            const float BoxHeight = 90f, MinSize = 12f;
            tip.style.visibility = Visibility.Hidden;
            tip.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                float size = tip.resolvedStyle.fontSize;
                if (tip.layout.height > BoxHeight && size > MinSize) tip.style.fontSize = size - 1f;
                else tip.style.visibility = Visibility.Visible;
            });
        }

        static void SetBackground(VisualElement e, Texture2D t)
        {
            if (e != null && t != null) e.style.backgroundImage = new StyleBackground(t);
        }

        static string RandomTip()
        {
            try
            {
                string path = DataFileResolver.Resolve(Dir + "tips.json5");
                if (File.Exists(path) && Json5Loader.LoadJson5File(path)["tips"] is JArray tips && tips.Count > 0)
                    return (string)tips[UnityEngine.Random.Range(0, tips.Count)];
            }
            catch (Exception e)
            {
                ArchonLogger.LogWarning($"Hoi4LoadingScreen: tips unreadable ({e.Message})", "game_ui");
            }
            return "";
        }

        static void Shuffle(List<string> list)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = UnityEngine.Random.Range(0, i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
        }
    }
}
