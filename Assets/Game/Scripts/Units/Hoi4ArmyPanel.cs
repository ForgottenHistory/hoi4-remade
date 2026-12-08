using System.Collections;
using System.Collections.Generic;
using Hoi4.UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.Units
{
    /// <summary>
    /// GAME: the army cards at the bottom of the screen (HOI4's leader group row). One card per army of the
    /// player's: left-click selects its divisions, right-click adds the selected divisions to it, the small cross
    /// disbands it; two bars in the army's colour at its sides (Hoi4Armies.ColorOf). The plus card after them makes a
    /// new army from the selected divisions, and is grey while none of the player's are selected.
    /// Army groups: the plus card with the field marshal at the left makes an army group of the armies wholly
    /// selected, led by a free field marshal (Hoi4Commanders); its card (laurel frame, the marshal's portrait,
    /// armies, or armies/5 with a field marshal) comes before its armies: the boxes above their cards are tinted
    /// in the group's colour and join into one block (HOI4 screenshot of an unassigned group), each card with the
    /// empty stop / play box above it. The group card's arrow collapses the group (its armies' cards hide) and opens
    /// it again; its disband cross shows while the pointer is over the card. Left-click selects all its divisions,
    /// right-click with whole armies selected moves them into it, the cross disbands the group (its armies stay).
    /// The cards (field marshals and armies) stay centred on the screen; the add-army-group card sticks out to the
    /// left and the add-army card to the right (Centre).
    /// Prototype: Tools/prototypes/armies/render_army_bar.py An army with a front
    /// line gets HOI4's battle plan stop / play buttons above its card (ExecuteBattlePlanCommand); while its
    /// plans run, chevrons scroll over the play button.
    /// View of the UI Presenter pattern: structure is Resources/Hoi4UI/ArmyPanel.uxml, look is
    /// ArmyPanelStyle.uss + Hoi4Theme.uss; the cards themselves are built here, one per army.
    /// </summary>
    public sealed class Hoi4ArmyPanel : MonoBehaviour
    {
        const string Dir = "gfx/interface/armies/";

        UIDocument document;
        VisualElement bar, list, add, addGroup;
        bool dirty = true;
        readonly List<VisualElement> anims = new List<VisualElement>(); // play-button chevrons of running armies
        int animFrame = -1;
        readonly List<VisualElement> cogs = new List<VisualElement>();  // turning cogs of armies on exercise
        readonly HashSet<int> collapsed = new HashSet<int>();           // army groups whose armies are hidden (presentation)
        int cogFrame = -1, trainingVersion = -1;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            if (!Hoi4.Hoi4Scenes.Active) return; // not in other scenes (the engine's StarterKit scene)
            var go = new GameObject("Hoi4ArmyPanel");
            DontDestroyOnLoad(go);
            go.AddComponent<Hoi4ArmyPanel>();
        }

        IEnumerator Start()
        {
            while (Hoi4UnitSelection.Instance == null || Hoi4Armies.Instance == null || Hoi4BattlePlans.Instance == null)
                yield return null;

            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/ArmyPanel");
            var theme = Resources.Load<StyleSheet>("Hoi4UI/Hoi4Theme");
            var style = Resources.Load<StyleSheet>("Hoi4UI/ArmyPanelStyle");
            if (tree == null || theme == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4ArmyPanel: Resources/Hoi4UI/ArmyPanel.uxml or its stylesheets are missing, panel disabled", "game_units");
                yield break;
            }

            // Borrow the panel settings (theme, scaling) of the scene's UI
            PanelSettings settings = null;
            foreach (var doc in FindObjectsByType<UIDocument>())
                if (doc.panelSettings != null) { settings = doc.panelSettings; break; }
            if (settings == null)
            {
                ArchonLogger.LogWarning("Hoi4ArmyPanel: no UIDocument panel settings in the scene, panel disabled", "game_units");
                yield break;
            }
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = settings;
            document.sortingOrder = 45;
            yield return null; // let the document create its root

            var root = document.rootVisualElement;
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Add(theme);
            root.styleSheets.Add(style);
            Hoi4Sprites.ApplyFont(root);

            bar = tree.Instantiate().Q("army-bar");
            list = bar.Q("army-list");
            add = bar.Q("add-army");
            add.RegisterCallback<PointerDownEvent>(OnAddPressed);
            addGroup = bar.Q("add-group");
            addGroup.RegisterCallback<PointerDownEvent>(OnAddGroupPressed);
            Hoi4Sprites.Bind(bar);
            bar.RegisterCallback<GeometryChangedEvent>(_ => Centre());
            list.RegisterCallback<GeometryChangedEvent>(_ => Centre());   // cards moved within the same width
            Hoi4Sprites.Apply(bar.Q("add-frame"), Dir + "frame_0.png");
            root.Add(bar);

            Hoi4UnitSelection.Instance.Changed += OnChanged;
            Hoi4Armies.Instance.Changed += OnChanged;
            Hoi4BattlePlans.Instance.Changed += OnChanged;
        }

        void OnChanged() => dirty = true;

        void OnDestroy()
        {
            if (Hoi4UnitSelection.Instance != null) Hoi4UnitSelection.Instance.Changed -= OnChanged;
            if (Hoi4Armies.Instance != null) Hoi4Armies.Instance.Changed -= OnChanged;
            if (Hoi4BattlePlans.Instance != null) Hoi4BattlePlans.Instance.Changed -= OnChanged;
            Hoi4ScrollCapture.Remove(this);
        }

        static ushort Player
        {
            get
            {
                var p = StarterKit.Initializer.Instance?.PlayerState;
                return p != null && p.HasPlayerCountry ? p.PlayerCountryId : (ushort)0;
            }
        }

        /// <summary>The selected divisions that belong to the player (others can be inspected but not ordered).</summary>
        List<ushort> SelectedOwn(ushort player)
        {
            var result = new List<ushort>();
            var units = Engine.ArchonEngine.Instance?.GameState?.Units;
            if (units == null) return result;
            foreach (ushort id in Hoi4UnitSelection.Instance.Selected)
                if (units.HasUnit(id) && units.GetUnit(id).countryID == player) result.Add(id);
            return result;
        }

        void Update()
        {
            if (bar == null) return;
            if (!Core.Systems.SimulationThread.IsStateAvailable) return; // the hours are still running: this frame reads no game state
            ushort player = Player;
            bar.style.display = player == 0 ? DisplayStyle.None : DisplayStyle.Flex;
            Hoi4ScrollCapture.Report(this, bar);
            if (player == 0) return;
            if (dirty)
            {
                dirty = false;
                Refresh(player);
            }
            if (trainingVersion != Hoi4Training.Version) { trainingVersion = Hoi4Training.Version; dirty = true; }
            // HOI4 GFX_exercise_icon_anim_strip: 20 frames at 7 fps
            int cog = Mathf.FloorToInt(Time.unscaledTime * 7f) % 20;
            if (cog != cogFrame && cogs.Count > 0)
            {
                cogFrame = cog;
                foreach (var c in cogs) Hoi4Sprites.Apply(c, Dir + $"exercise_{cog}.png");
            }
            // HOI4 GFX_active_battleplan_anim: 12 frames at 24 fps
            int frame = Mathf.FloorToInt(Time.unscaledTime * 24f) % 12;
            if (frame != animFrame && anims.Count > 0)
            {
                animFrame = frame;
                foreach (var a in anims) Hoi4Sprites.Apply(a, Dir + $"exec_anim_{frame}.png");
            }
        }

        void Refresh(ushort player)
        {
            var selection = Hoi4UnitSelection.Instance;
            var armies = Hoi4Armies.Instance;

            list.Clear();
            anims.Clear();
            animFrame = -1;
            cogs.Clear();
            cogFrame = -1;
            // the groups, each its field marshal and then its armies, then the armies in no group
            foreach (var group in armies.Groups)
            {
                if (group.Owner != player) continue;
                bool all = group.Armies.Count > 0;
                foreach (int id in group.Armies) if (!WhollySelected(armies.Get(id))) all = false;
                list.Add(GroupCard(group, all));
                if (collapsed.Contains(group.Id)) continue;
                var tint = GroupTint(group);
                for (int i = 0; i < group.Armies.Count; i++)
                {
                    var army = armies.Get(group.Armies[i]);
                    if (army != null) list.Add(Card(army, WhollySelected(army), i == group.Armies.Count - 1 ? "ac-bg-end" : "ac-bg-mid", 1, tint));
                }
            }
            foreach (var army in armies.All)
            {
                if (army.Owner != player || armies.GroupOf(army.Id) != null) continue; // the AI's armies aren't the player's cards
                list.Add(Card(army, WhollySelected(army), "ac-bg-end", 0));
            }

            bool canAdd = SelectedOwn(player).Count > 0;
            Hoi4Sprites.Apply(add, Dir + (canAdd ? "add.png" : "add_grey.png"));
            add.EnableInClassList("hoi4-button", canAdd); // a grey plus doesn't react to the pointer
            bool canGroup = SelectedArmies(player).Count > 0;
            Hoi4Sprites.Apply(addGroup, Dir + (canGroup ? "add_group_0.png" : "add_group_grey.png"));
            addGroup.EnableInClassList("hoi4-button", canGroup);
        }

        /// <summary>Shift the bar (whose left edge is at the screen's middle) so the middle of its cards, field
        /// marshals and armies, is at the screen's middle: the add-army-group card sticks out to the left and the
        /// add-army card to the right. Without cards, the middle of the bar.</summary>
        void Centre()
        {
            float middle = list.childCount > 0 ? list.layout.x + list.layout.width / 2f : bar.layout.width / 2f;
            if (float.IsNaN(middle)) return;
            bar.style.translate = new Translate(-middle, 0);
        }

        static bool WhollySelected(Hoi4Army army)
        {
            if (army == null || army.Units.Count == 0) return false;
            foreach (ushort u in army.Units) if (!Hoi4UnitSelection.Instance.IsSelected(u)) return false;
            return true;
        }

        /// <summary>The player's armies whose divisions are all selected.</summary>
        static List<int> SelectedArmies(ushort player)
        {
            var ids = new List<int>();
            foreach (var a in Hoi4Armies.Instance.All)
                if (a.Owner == player && WhollySelected(a)) ids.Add(a.Id);
            return ids;
        }

        static VisualElement Part(VisualElement parent, string cls, string sprite = null, bool pick = false)
        {
            var e = new VisualElement { pickingMode = pick ? PickingMode.Position : PickingMode.Ignore };
            e.AddToClassList(cls);
            if (sprite != null) Hoi4Sprites.Apply(e, sprite);
            parent.Add(e);
            return e;
        }

        /// <summary>The boxes above a group's cards: the half transparent grey sprites tinted in the group's colour.</summary>
        static Color GroupTint(Hoi4ArmyGroup group) => Hoi4Armies.GroupColor(group, 0.6f);

        /// <summary>An army group's card: the field marshal in the laurel frame, its armies (armies/cap with a
        /// field marshal) under the portrait, the collapse arrow, the empty stop / play box above it.</summary>
        VisualElement GroupCard(Hoi4ArmyGroup group, bool selected)
        {
            var outer = new VisualElement { pickingMode = PickingMode.Ignore };
            outer.AddToClassList("group-card");
            var groupBg = Part(outer, "ac-bg", Dir + "bg_group_1.png");
            groupBg.AddToClassList("ac-bg-group");
            groupBg.style.unityBackgroundImageTintColor = GroupTint(group);
            Part(outer, "ag-exec-bg", Dir + "exec_bg.png");
            var card = Part(outer, "ag-body", pick: true);
            var marshal = Hoi4Commanders.Get(group.Owner, group.Marshal);
            var portrait = Part(card, "ag-portrait");
            var tex = Hoi4UiAssets.Texture(marshal != null ? marshal.Portrait : "gfx/leaders/army/unknown_marshal.png", optional: true);
            if (tex != null) portrait.style.backgroundImage = new StyleBackground(tex);
            Part(card, "ag-frame", Dir + (selected ? "group_frame_1.png" : "group_frame_0.png"));
            // group_marker (0, 18): GFX_group_marker4, the group's colour at the laurel frame's sides
            var marker = Part(card, "ag-marker", Dir + "group_marker.png");
            marker.style.unityBackgroundImageTintColor = Hoi4Armies.GroupColor(group, 0.8f);
            // HOI4: the armies alone while no field marshal leads it; with one, armies / the most he may lead
            var count = new Label(marshal != null ? $"{group.Armies.Count}/{Hoi4Armies.GroupArmiesCap}" : group.Armies.Count.ToString()) { pickingMode = PickingMode.Ignore };
            count.AddToClassList("ag-count");
            card.Add(count);
            // expand (73, -15 of the portrait window): GFX_LG_expand_group_btn, frame 1 (<) while open, 0 (>) collapsed
            bool open = !collapsed.Contains(group.Id);
            var expand = Part(card, "ag-expand", Dir + (open ? "expand_1.png" : "expand_0.png"), pick: true);
            expand.AddToClassList("hoi4-button");
            expand.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button != 0) return;
                if (!collapsed.Remove(group.Id)) collapsed.Add(group.Id);
                dirty = true;
                e.StopPropagation();
            });
            // the disband cross in its place, while the pointer is over the card
            var disband = Part(card, "ag-disband", Dir + "disband.png", pick: true);
            disband.AddToClassList("hoi4-button");
            disband.style.display = DisplayStyle.None;
            disband.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button != 0) return;
                Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(new DisbandArmyGroupCommand { CountryId = Player, GroupId = group.Id }, out _);
                e.StopPropagation();
            });
            card.RegisterCallback<PointerEnterEvent>(_ => { disband.style.display = DisplayStyle.Flex; expand.style.display = DisplayStyle.None; });
            card.RegisterCallback<PointerLeaveEvent>(_ => { disband.style.display = DisplayStyle.None; expand.style.display = DisplayStyle.Flex; });
            card.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button == 0)
                {
                    Hoi4ArmyBadge.ClickedGroup = group.Id;   // the group's header, not its army's
                    Hoi4UnitSelection.Instance.Select(Hoi4Armies.Instance.UnitsOf(group)); // every division of its armies
                }
                else if (e.button == 1)
                {
                    var whole = SelectedArmies(Player);
                    if (whole.Count > 0)
                        Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(new AddToArmyGroupCommand { CountryId = Player, GroupId = group.Id, ArmyIds = whole }, out _);
                }
                e.StopPropagation();
            });
            return outer;
        }

        VisualElement Card(Hoi4Army army, bool selected, string bgClass, int bgFrame, Color? groupTint = null)
        {
            // The card's outer box includes the strip for the play / stop buttons (so the hover check that keeps
            // clicks off the map covers them); the body is the HOI4 card below it
            var outer = new VisualElement { pickingMode = PickingMode.Ignore };
            outer.AddToClassList("army-card");
            var plans = Hoi4BattlePlans.Instance;
            bool exercising = false, untilTrained = false;
            foreach (ushort u in army.Units) { exercising |= Hoi4Training.IsTraining(u); untilTrained |= Hoi4Training.StopsWhenTrained(u); }
            if (exercising) AddExerciseButtons(outer, army, untilTrained); // instead of the plan's play / stop, like HOI4
            else if (plans != null && plans.HasFrontLine(army.Id)) AddExecuteButtons(outer, army, plans.IsExecuting(army.Id));
            else Part(outer, "ac-exec-bg", Dir + "exec_bg.png"); // HOI4: the empty stop / play box is always there

            var bg = Part(outer, "ac-bg", Dir + (bgClass == "ac-bg-end" ? "bg_end_" : "bg_mid_") + bgFrame + ".png");
            bg.AddToClassList(bgClass);
            if (groupTint.HasValue)
            {
                bg.AddToClassList("ac-bg-in-group"); // the whole slot: a group's boxes join into one block
                bg.style.unityBackgroundImageTintColor = groupTint.Value;
            }
            bg.SendToBack();
            var card = new VisualElement { pickingMode = PickingMode.Position };
            card.AddToClassList("ac-body");
            outer.Add(card);

            var portrait = new VisualElement { pickingMode = PickingMode.Ignore };
            portrait.AddToClassList("ac-portrait");
            var general = Hoi4Commanders.Get(army.Owner, army.General);
            if (general != null && Hoi4UiAssets.Texture(general.Portrait, optional: true) is Texture2D face)
                portrait.style.backgroundImage = new StyleBackground(face);
            else Hoi4Sprites.Apply(portrait, Dir + "portrait.png");
            card.Add(portrait);

            var frame = new VisualElement { pickingMode = PickingMode.Ignore };
            frame.AddToClassList("ac-frame");
            Hoi4Sprites.Apply(frame, Dir + (selected ? "frame_1.png" : "frame_0.png"));
            card.Add(frame);

            var marker = Part(card, "ac-marker", Dir + "marker.png");
            marker.style.unityBackgroundImageTintColor = Hoi4Armies.ColorOf(army.Id, 0.8f);

            var count = new Label(army.Units.Count.ToString()) { pickingMode = PickingMode.Ignore };
            count.AddToClassList("ac-count");
            card.Add(count);

            var disband = new VisualElement { pickingMode = PickingMode.Position };
            disband.AddToClassList("ac-disband");
            disband.AddToClassList("hoi4-button");
            Hoi4Sprites.Apply(disband, Dir + "disband.png");
            disband.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button != 0) return;
                Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(new DisbandArmyCommand { CountryId = Player, ArmyId = army.Id }, out _);
                e.StopPropagation();
            });
            card.Add(disband);

            card.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button == 0)
                {
                    Hoi4ArmyBadge.ClickedGroup = 0;
                    Hoi4UnitSelection.Instance.Select(army.Units); // the whole army
                }
                else if (e.button == 1)
                {
                    var own = SelectedOwn(Player);
                    if (own.Count > 0)
                        Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(new AddToArmyCommand { CountryId = Player, ArmyId = army.Id, UnitIds = new System.Collections.Generic.List<ushort>(own) }, out _);
                }
                e.StopPropagation();
            });
            return outer;
        }

        /// <summary>leadergroups.gui btn_stop / btn_execute on their background. Idle: the play button's not-running
        /// frame (1). Running: its plan-in-motion frame (0) over btn_execute_anim, the animated background (12
        /// frames, 24 fps). plan_evaluation sits on the play button: HOI4 shows whether the general is confident in
        /// the plan (! / : / tick); always the tick here.</summary>
        void AddExecuteButtons(VisualElement outer, Hoi4Army army, bool running)
        {
            var bg = new VisualElement { pickingMode = PickingMode.Ignore };
            bg.AddToClassList("ac-exec-bg");
            Hoi4Sprites.Apply(bg, Dir + "exec_bg.png");
            outer.Add(bg);

            var stop = new VisualElement { pickingMode = PickingMode.Position };
            stop.AddToClassList("ac-stop");
            stop.AddToClassList("hoi4-button");
            Hoi4Sprites.Apply(stop, Dir + (running ? "exec_stop_1.png" : "exec_stop_0.png"));
            stop.RegisterCallback<PointerDownEvent>(e => { if (e.button == 0) Run(army, false); e.StopPropagation(); });
            outer.Add(stop);

            if (running)
            {
                var anim = new VisualElement { pickingMode = PickingMode.Ignore }; // under the arrow
                anim.AddToClassList("ac-play-anim");
                outer.Add(anim);
                anims.Add(anim);
            }

            var play = new VisualElement { pickingMode = PickingMode.Position };
            play.AddToClassList("ac-play");
            play.AddToClassList("hoi4-button");
            Hoi4Sprites.Apply(play, Dir + (running ? "exec_play_0.png" : "exec_play_1.png"));
            play.RegisterCallback<PointerDownEvent>(e => { if (e.button == 0) Run(army, true); e.StopPropagation(); });
            outer.Add(play);

            var grade = new VisualElement { pickingMode = PickingMode.Ignore };
            grade.AddToClassList("ac-plan-value");
            Hoi4Sprites.Apply(grade, Dir + "plan_value_3.png");
            outer.Add(grade);
        }

        /// <summary>leadergroups.gui btn_stop_training, training_marker and icn_exercise_stop_at_max: while a
        /// division of the army exercises, the stop button (ends the army's exercise), the turning cog and, when
        /// the exercise ends by itself, the mark on it.</summary>
        void AddExerciseButtons(VisualElement outer, Hoi4Army army, bool untilTrained)
        {
            var bg = new VisualElement { pickingMode = PickingMode.Ignore };
            bg.AddToClassList("ac-exec-bg");
            Hoi4Sprites.Apply(bg, Dir + "exec_bg.png");
            outer.Add(bg);

            var stop = new VisualElement { pickingMode = PickingMode.Position };
            stop.AddToClassList("ac-stop");
            stop.AddToClassList("hoi4-button");
            Hoi4Sprites.Apply(stop, Dir + "exec_stop_1.png");
            stop.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button == 0)
                    Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(
                        new SetTrainingCommand { CountryId = Player, UnitIds = new List<ushort>(army.Units), On = false }, out _);
                e.StopPropagation();
            });
            outer.Add(stop);

            var cog = new VisualElement { pickingMode = PickingMode.Ignore };
            cog.AddToClassList("ac-exercise");
            outer.Add(cog);
            cogs.Add(cog);
            if (!untilTrained) return;
            var mark = new VisualElement { pickingMode = PickingMode.Ignore };
            mark.AddToClassList("ac-exercise-max");
            Hoi4Sprites.Apply(mark, Dir + "exercise_stop_at_max_0.png");
            outer.Add(mark);
        }

        static void Run(Hoi4Army army, bool run) =>
            Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(new ExecuteBattlePlanCommand { CountryId = Player, ArmyId = army.Id, Run = run }, out _);

        void OnAddGroupPressed(PointerDownEvent e)
        {
            if (e.button != 0) return;
            var whole = SelectedArmies(Player);
            if (whole.Count == 0) return;
            Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(new CreateArmyGroupCommand { CountryId = Player, ArmyIds = whole }, out _);
            e.StopPropagation();
        }

        void OnAddPressed(PointerDownEvent e)
        {
            if (e.button != 0) return;
            var own = SelectedOwn(Player);
            if (own.Count == 0) return;
            Engine.ArchonEngine.Instance.GameState.TryExecuteCommand(new CreateArmyCommand { CountryId = Player, UnitIds = new System.Collections.Generic.List<ushort>(own) }, out _);
            e.StopPropagation();
        }
    }
}
