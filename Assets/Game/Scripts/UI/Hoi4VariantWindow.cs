using System.Collections.Generic;
using Core;
using Hoi4.Production;
using Hoi4.Units;
using UnityEngine;
using UnityEngine.UIElements;
using FP = Core.Data.FixedPoint64;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's Create Variant window (interface/equipmentupgradedesignerwindow.gui), opened by an equipment's
    /// variant button in the production screen's equipment window (Hoi4ProductionPanel owns it and ticks it).
    /// Structure is Resources/Hoi4UI/VariantWindow.uxml, look is VariantWindowStyle.uss.
    /// - An upgrade per corner of the picture (where the gui puts it: Hoi4EquipmentCatalog.UpgradeDef), each with
    ///   - level +. A level cannot go below the equipment's own (a variant of a variant) or above the upgrade's
    ///   maximum. Equipment without upgrades shows none, as in HOI4.
    /// - The paper lists the stats the new levels change, with their new value and an arrow: up or down, green when
    ///   that is better and red when worse (a higher production cost is worse).
    /// - Save costs army experience (Hoi4EquipmentVariants.Cost) and is a CreateEquipmentVariantCommand; it is grey
    ///   while the country lacks the experience. The cost is gold when the country can pay it, white when not.
    /// - With no level raised the button is Rename (a RenameEquipmentCommand, free): grey until the name differs.
    /// - The name starts as the country's short name of the equipment ("Sdkfz 222").
    /// The window is dragged by its title bar. The industrial organisation button is drawn only.
    /// </summary>
    public sealed class Hoi4VariantWindow
    {
        const float TitleBarHeight = 44f;

        // the stats the paper lists, in HOI4's order
        static readonly (string stat, string label)[] StatRows =
        {
            ("soft_attack", "Soft Attack:"), ("hard_attack", "Hard Attack:"), ("maximum_speed", "Max Speed:"),
            ("ap_attack", "Piercing:"), ("air_attack", "Air Attack:"), ("defense", "Defense:"),
            ("breakthrough", "Breakthrough:"), ("armor_value", "Armor:"), ("hardness", "Hardness:"),
            ("reliability", "Reliability:"), ("build_cost_ic", "Production Cost:"),
        };

        readonly GameState gameState;
        readonly VisualElement window, slots, stats, picture, save;
        readonly TextField nameField;
        readonly Label xp, saveCost, saveText;
        string openName; // the name the field started with
        readonly List<Label> levelLabels = new List<Label>();
        readonly List<VisualElement> decButtons = new List<VisualElement>(), incButtons = new List<VisualElement>();
        ushort country;
        string[] upgrades = System.Array.Empty<string>();
        int[] own = System.Array.Empty<int>(), levels = System.Array.Empty<int>();
        bool typing, dragging;
        Vector2 dragOffset;

        public bool IsOpen { get; private set; }
        /// <summary>The equipment the window makes a variant of (null while closed).</summary>
        public string Equipment { get; private set; }
        public VisualElement Root => window;

        /// <summary>The window under ROOT (a panel root with the HOI4 theme and font), hidden; null when its
        /// resources are missing.</summary>
        public static Hoi4VariantWindow Create(VisualElement root, GameState gameState)
        {
            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/VariantWindow");
            var style = Resources.Load<StyleSheet>("Hoi4UI/VariantWindowStyle");
            if (tree == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4VariantWindow: Resources/Hoi4UI/VariantWindow.uxml or its stylesheet is missing, no variants", "game_ui");
                return null;
            }
            root.styleSheets.Add(style);
            return new Hoi4VariantWindow(root, tree.Instantiate().Q("variant-window"), gameState);
        }

        Hoi4VariantWindow(VisualElement root, VisualElement window, GameState gameState)
        {
            this.gameState = gameState;
            this.window = window;
            Hoi4Sprites.Bind(window);
            Hoi4Sprites.Hook(window); // Bind takes the descendants
            root.Add(window);
            slots = window.Q("vw-slots");
            stats = window.Q("vw-stats");
            picture = window.Q("vw-picture");
            save = window.Q("vw-save");
            xp = window.Q<Label>("vw-xp");
            saveCost = window.Q<Label>("vw-save-cost");
            saveText = window.Q<Label>("vw-save-text");
            nameField = window.Q<TextField>("vw-name");
            nameField.RegisterCallback<FocusInEvent>(_ => typing = true);
            nameField.RegisterCallback<FocusOutEvent>(_ => typing = false);
            nameField.RegisterValueChangedCallback(_ => Refresh()); // Rename lights up
            window.Q("vw-close").RegisterCallback<ClickEvent>(_ => Close());
            save.RegisterCallback<ClickEvent>(_ => Save());
            // a click anywhere else in the window ends typing (hotkeys come back: Utils.KeyboardFocus)
            window.RegisterCallback<PointerDownEvent>(evt =>
            {
                for (var e = evt.target as VisualElement; e != null; e = e.parent) if (e == nameField) return;
                nameField.Blur();
            }, TrickleDown.TrickleDown);
            // dragged by the title bar
            window.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0 || evt.target != window || evt.localPosition.y > TitleBarHeight) return;
                dragging = true;
                dragOffset = new Vector2(evt.position.x - window.resolvedStyle.left, evt.position.y - window.resolvedStyle.top);
                window.CapturePointer(evt.pointerId);
            });
            window.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!dragging || !window.HasPointerCapture(evt.pointerId)) return;
                var parent = window.parent.layout;
                window.style.left = Mathf.Clamp(evt.position.x - dragOffset.x, 0f, Mathf.Max(0f, parent.width - window.layout.width));
                window.style.top = Mathf.Clamp(evt.position.y - dragOffset.y, 0f, Mathf.Max(0f, parent.height - TitleBarHeight));
            });
            window.RegisterCallback<PointerUpEvent>(evt =>
            {
                dragging = false;
                if (window.HasPointerCapture(evt.pointerId)) window.ReleasePointer(evt.pointerId);
            });
            window.RegisterCallback<PointerCaptureOutEvent>(_ => dragging = false);
        }

        // ---- open / close -----------------------------------------------------------------------------

        public void Open(ushort country, string equipment)
        {
            this.country = country;
            Equipment = equipment;
            IsOpen = true;
            upgrades = Hoi4EquipmentVariants.Upgrades(equipment);
            own = Hoi4EquipmentVariants.Levels(equipment);
            levels = (int[])own.Clone();
            string tag = gameState.Countries.GetCountryTag(country);
            var entry = Hoi4EquipmentCatalog.Get(equipment);
            // a variant keeps its own name; else the country's short name of the equipment
            openName = entry?.DisplayName ?? Hoi4EquipmentCatalog.ShortName(tag, equipment);
            nameField.SetValueWithoutNotify(openName);
            Hoi4Sprites.Apply(picture, Hoi4EquipmentCatalog.Picture(tag, equipment));
            BuildSlots();
            window.style.display = DisplayStyle.Flex;
            window.BringToFront();
            Refresh();
        }

        public void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            Equipment = null;
            dragging = false;
            nameField.Blur();
            window.style.display = DisplayStyle.None;
        }

        /// <summary>Every frame while open: Escape or Return ends typing in the name field (the owner's Escape then
        /// closes the window on the next press).</summary>
        public void Tick()
        {
            if (!IsOpen || !typing) return;
            if (Input.GetKeyDown(KeyCode.Escape) || Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
            {
                if (Input.GetKeyDown(KeyCode.Escape)) Hoi4Escape.Handled();
                nameField.Blur();
            }
        }

        /// <summary>The player is typing the variant's name (Escape belongs to the field).</summary>
        public bool Typing => IsOpen && typing;

        // ---- upgrades ---------------------------------------------------------------------------------

        void BuildSlots()
        {
            slots.Clear();
            levelLabels.Clear();
            decButtons.Clear();
            incButtons.Clear();
            for (int i = 0; i < upgrades.Length; i++)
            {
                int index = i;
                var def = Hoi4EquipmentCatalog.Upgrade(upgrades[i]);
                var slot = new VisualElement { pickingMode = PickingMode.Ignore };
                slot.AddToClassList("vw-slot");
                // an upgrade the window has no place for stays out of sight but keeps its index
                slot.style.display = def != null ? DisplayStyle.Flex : DisplayStyle.None;
                slot.style.left = def?.SlotX ?? 0;
                slot.style.top = def?.SlotY ?? 0;
                if (def?.Line != null)
                {
                    var line = Hoi4Sprites.Make("vw-line-" + def.Line);
                    line.style.left = def.LineX;
                    line.style.top = def.LineY;
                    slot.Add(line);
                }
                slot.Add(Hoi4Sprites.Make("vw-slot-bg"));
                slot.Add(MakeLabel(def?.Label ?? upgrades[i], "center", "vw-slot-label"));
                var level = MakeLabel("0", "center", "vw-slot-level");
                slot.Add(level);
                var dec = Hoi4Sprites.Make("hoi4-button", "vw-dec");
                dec.pickingMode = PickingMode.Position;
                dec.RegisterCallback<ClickEvent>(_ => Change(index, -1));
                slot.Add(dec);
                var inc = Hoi4Sprites.Make("hoi4-button", "vw-inc");
                inc.pickingMode = PickingMode.Position;
                inc.RegisterCallback<ClickEvent>(_ => Change(index, +1));
                slot.Add(inc);
                levelLabels.Add(level);
                decButtons.Add(dec);
                incButtons.Add(inc);
                slots.Add(slot);
            }
        }

        static Label MakeLabel(string text, params string[] classes)
        {
            var l = new Label(text) { pickingMode = PickingMode.Ignore };
            l.AddToClassList("hoi4-label");
            foreach (string c in classes) l.AddToClassList(c);
            return l;
        }

        int Max(int index) => Hoi4EquipmentCatalog.Upgrade(upgrades[index])?.Max ?? 0;

        void Change(int index, int by)
        {
            int to = Mathf.Clamp(levels[index] + by, own[index], Max(index));
            if (to == levels[index]) return;
            levels[index] = to;
            Refresh();
        }

        /// <summary>No level is raised: the button renames the equipment.</summary>
        bool Renaming => Hoi4EquipmentVariants.Cost(Equipment, levels) == 0;

        bool CanRename => !string.IsNullOrWhiteSpace(nameField.value) && nameField.value.Trim() != openName;

        void Save()
        {
            if (!IsOpen) return;
            bool done;
            if (Renaming)
            {
                if (!CanRename) return;
                done = gameState.TryExecuteCommand(new RenameEquipmentCommand
                    { CountryId = country, Equipment = Equipment, Name = nameField.value.Trim() }, out _);
            }
            else
            {
                if (!Hoi4EquipmentVariants.CanCreate(country, Equipment, levels)) return;
                done = gameState.TryExecuteCommand(new CreateEquipmentVariantCommand
                {
                    CountryId = country, Equipment = Equipment, Name = nameField.value,
                    Levels = Hoi4EquipmentVariants.Pack(levels),
                }, out _);
            }
            if (done) Close();
        }

        // ---- display ----------------------------------------------------------------------------------

        /// <summary>Levels, the changed stats, the experience and the save button. Also called by the owner a few
        /// times a second: the experience changes with the game.</summary>
        public void Refresh()
        {
            if (!IsOpen) return;
            for (int i = 0; i < upgrades.Length; i++)
            {
                levelLabels[i].text = levels[i].ToString();
                decButtons[i].EnableInClassList("disabled", levels[i] <= own[i]);
                incButtons[i].EnableInClassList("disabled", levels[i] >= Max(i));
            }

            var before = Hoi4EquipmentVariants.Stats(Equipment, own);
            var after = Hoi4EquipmentVariants.Stats(Equipment, levels);
            int shown = 0;
            foreach (var (stat, label) in StatRows)
            {
                if (!before.TryGetValue(stat, out FP was) || !after.TryGetValue(stat, out FP now) || was == now) continue;
                if (shown == stats.childCount) stats.Add(MakeStatRow());
                var row = stats[shown++];
                row.style.display = DisplayStyle.Flex;
                row.EnableInClassList("cost", stat == "build_cost_ic");
                row.Q<Label>("label").text = label;
                row.Q<Label>("value").text = Format(stat, now);
                bool up = now > was, good = up != (stat == "build_cost_ic");
                Hoi4Sprites.Apply(row.Q("arrow"), $"gfx/interface/production/stat_{(up ? "up" : "down")}_{(good ? "good" : "bad")}.png");
            }
            for (; shown < stats.childCount; shown++) stats[shown].style.display = DisplayStyle.None;

            int cost = Hoi4EquipmentVariants.Cost(Equipment, levels);
            FP have = Hoi4Experience.Of(country, Hoi4Experience.Kind.Army);
            xp.text = have.ToInt().ToString();
            saveCost.text = cost.ToString();
            bool rename = cost == 0;
            saveText.text = rename ? "Rename" : "Save";
            save.EnableInClassList("rename", rename);
            saveCost.EnableInClassList("lack", have < FP.FromInt(cost)); // white; gold when the country can pay
            save.EnableInClassList("disabled", rename ? !CanRename : !Hoi4EquipmentVariants.CanCreate(country, Equipment, levels));
        }

        static VisualElement MakeStatRow()
        {
            var row = new VisualElement { pickingMode = PickingMode.Ignore };
            row.AddToClassList("vw-stat");
            row.Add(Hoi4Sprites.Make("vw-stat-icon"));
            var label = MakeLabel("", "vw-stat-label");
            label.name = "label";
            row.Add(label);
            var value = MakeLabel("", "right", "vw-stat-value");
            value.name = "value";
            row.Add(value);
            var arrow = new VisualElement { name = "arrow", pickingMode = PickingMode.Ignore };
            arrow.AddToClassList("spr");
            arrow.AddToClassList("vw-stat-arrow");
            row.Add(arrow);
            return row;
        }

        /// <summary>HOI4's figures: "6.1" (cut, not rounded), "8.8 km/h", "76.0%", a cost "3.15".</summary>
        static string Format(string stat, FP value)
        {
            float v = value.ToFloat();
            string Cut(float x) => (Mathf.Floor(x * 10f + 0.01f) / 10f).ToString("0.0");
            switch (stat)
            {
                case "build_cost_ic": return v.ToString("0.00");
                case "reliability":
                case "hardness": return Cut(v * 100f) + "%";
                case "maximum_speed": return Cut(v) + " km/h";
                default: return Cut(v);
            }
        }
    }
}
