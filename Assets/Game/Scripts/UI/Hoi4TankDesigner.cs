using System.Collections.Generic;
using Core;
using Hoi4.Production;
using Hoi4.Units;
using UnityEngine;
using UnityEngine.UIElements;
using FP = Core.Data.FixedPoint64;
using Design = Hoi4.Production.Hoi4TankDesigns.Design;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's tank designer (interface/tank_designer_view.gui), opened by a tank design's variant button in the
    /// production screen's equipment window (Hoi4ProductionPanel owns it and ticks it). Structure is
    /// Resources/Hoi4UI/TankDesigner.uxml, look is TankDesignerStyle.uss; the rules are Hoi4TankDesigns' (checked
    /// against HOI4 in Tools/prototypes/tanks/render_designer.py, which also draws this screen).
    /// - It starts from one of the country's own designs and saves a new one (SaveTankDesignCommand) for army
    ///   experience; with nothing changed the button renames the design (RenameEquipmentCommand).
    /// - Role dropdown: the current role gold, the open ones white, the closed ones red with a cross (the design's
    ///   modules must fit that chassis and one must allow the role).
    /// - Module slots around the blueprint (the slot's part of it lights up under the pointer). A click opens the
    ///   module list over the left side: the slot's categories first when it takes several, then the researched
    ///   modules of one, with what each costs; the ones that do not fit are crossed out. The pointer on a module
    ///   previews its stats; a click fits it and goes back. A slot that need not be filled can be emptied.
    /// - Engine and armour levels: up to what the country's technologies allow, gold when changed.
    /// - The paper: the design's stats, with an arrow where they differ from the design it started from.
    /// - Where HOI4 shows the conversion cost: why the design cannot be saved.
    /// Drawn only: the 3d model (the design's picture instead), the niche, design files, duplicate / auto design,
    /// the industrial organisation and the equipment comparison.
    /// </summary>
    public sealed class Hoi4TankDesigner
    {
        const string Dir = "gfx/interface/tankdesigner/";

        static readonly (string title, (string stat, string label)[] rows)[] Columns =
        {
            ("base", new[] { ("maximum_speed", "Max Speed:"), ("reliability", "Reliability:") }),
            ("combat", new[] { ("soft_attack", "Soft Attack:"), ("hard_attack", "Hard Attack:"), ("ap_attack", "Piercing:"),
                               ("hardness", "Hardness:"), ("armor_value", "Armor:"), ("breakthrough", "Breakthrough:"),
                               ("defense", "Defense:"), ("air_attack", "Air Attack:") }),
            ("misc", new[] { ("fuel_consumption", "Fuel Usage:") }),
        };

        readonly GameState gameState;
        readonly VisualElement window, slotsBox, rolesBox, selector, save, blueprint, blueprintSlot, resources;
        readonly ScrollView selectorList;
        readonly TextField nameField;
        readonly Label xp, saveCost, saveText, problem, cost;
        readonly List<(string slot, VisualElement element)> slotButtons = new List<(string, VisualElement)>();
        ushort country;
        string tag, openName, slotsType;
        Design baseDesign, design, preview;
        string pickSlot, pickCategory; // the module list: its slot, and the category shown (null: the categories)
        bool typing;

        public bool IsOpen { get; private set; }
        /// <summary>The design the designer started from (null while closed).</summary>
        public string Equipment { get; private set; }
        public VisualElement Root => window;
        public bool Typing => IsOpen && typing;

        /// <summary>The equipment is a tank design of the country's own: its variant button opens the designer.</summary>
        public static bool Designs(string tag, string equipment)
        {
            var e = Hoi4EquipmentCatalog.Get(equipment);
            return e?.Design != null && e.Owner == tag && Hoi4TankDesigns.IsKnownType(e.Design.Type);
        }

        public static Hoi4TankDesigner Create(VisualElement root, GameState gameState)
        {
            var tree = Resources.Load<VisualTreeAsset>("Hoi4UI/TankDesigner");
            var style = Resources.Load<StyleSheet>("Hoi4UI/TankDesignerStyle");
            if (tree == null || style == null)
            {
                ArchonLogger.LogWarning("Hoi4TankDesigner: Resources/Hoi4UI/TankDesigner.uxml or its stylesheet is missing, no tank designer", "game_ui");
                return null;
            }
            root.styleSheets.Add(style);
            return new Hoi4TankDesigner(root, tree.Instantiate().Q("tank-designer"), gameState);
        }

        Hoi4TankDesigner(VisualElement root, VisualElement window, GameState gameState)
        {
            this.gameState = gameState;
            this.window = window;
            Hoi4Sprites.Bind(window);
            Hoi4Sprites.Hook(window);
            root.Add(window);
            slotsBox = window.Q("td-slots");
            rolesBox = window.Q("td-roles");
            selector = window.Q("td-selector");
            selectorList = window.Q<ScrollView>("td-selector-list");
            Hoi4Scrollbar.Apply(selectorList);
            save = window.Q("td-save");
            blueprint = window.Q("td-blueprint");
            blueprintSlot = window.Q("td-blueprint-slot");
            resources = window.Q("td-resources");
            xp = window.Q<Label>("td-xp");
            saveCost = window.Q<Label>("td-save-cost");
            saveText = window.Q<Label>("td-save-text");
            problem = window.Q<Label>("td-problem");
            cost = window.Q<Label>("td-cost");
            nameField = window.Q<TextField>("td-name");
            nameField.RegisterCallback<FocusInEvent>(_ => typing = true);
            nameField.RegisterCallback<FocusOutEvent>(_ => typing = false);
            nameField.RegisterValueChangedCallback(_ => RefreshSave());
            window.RegisterCallback<PointerDownEvent>(evt =>
            {
                for (var e = evt.target as VisualElement; e != null; e = e.parent) if (e == nameField) return;
                nameField.Blur();
            }, TrickleDown.TrickleDown);
            window.Q("td-close").RegisterCallback<ClickEvent>(_ => Close());
            window.Q("td-reset").RegisterCallback<ClickEvent>(_ => Reset());
            window.Q("td-role-box").RegisterCallback<ClickEvent>(_ => ShowRoles(rolesBox.resolvedStyle.display == DisplayStyle.None));
            window.Q("td-selector-back").RegisterCallback<ClickEvent>(_ => Back());
            save.RegisterCallback<ClickEvent>(_ => Save());
            for (int i = 0; i < Hoi4TankDesigns.DesignerUpgrades.Length; i++)
            {
                int index = i;
                window.Q($"td-up-dec-{i}").RegisterCallback<ClickEvent>(_ => ChangeLevel(index, -1));
                window.Q($"td-up-inc-{i}").RegisterCallback<ClickEvent>(_ => ChangeLevel(index, +1));
            }
        }

        // ---- open / close -----------------------------------------------------------------------------

        public void Open(ushort country, string equipment)
        {
            var entry = Hoi4EquipmentCatalog.Get(equipment);
            if (entry?.Design == null) return;
            this.country = country;
            tag = gameState.Countries.GetCountryTag(country);
            Equipment = equipment;
            IsOpen = true;
            baseDesign = entry.Design;
            design = baseDesign.Clone();
            preview = null;
            openName = Hoi4EquipmentCatalog.Name(tag, equipment);
            nameField.SetValueWithoutNotify(openName);
            string picture = Hoi4EquipmentCatalog.Picture(tag, equipment);
            Hoi4Sprites.Apply(window.Q("td-icon"), picture);
            Hoi4Sprites.Apply(window.Q("td-view"), picture);
            // the upgrades' names (here, not at start: the tank data may not be loaded then)
            for (int i = 0; i < Hoi4TankDesigns.DesignerUpgrades.Length; i++)
                window.Q<Label>($"td-up-name-{i}").text = Hoi4TankDesigns.UpgradeLabel(Hoi4TankDesigns.DesignerUpgrades[i]);
            ShowRoles(false);
            CloseSelector();
            window.style.display = DisplayStyle.Flex;
            window.BringToFront();
            Refresh();
        }

        public void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            Equipment = null;
            nameField.Blur();
            window.style.display = DisplayStyle.None;
        }

        /// <summary>Escape: closes the role list or steps back in the module list. False when there was nothing to
        /// step back from (the owner then closes the designer).</summary>
        public bool Back()
        {
            if (rolesBox.resolvedStyle.display != DisplayStyle.None) { ShowRoles(false); return true; }
            if (pickSlot == null) return false;
            if (pickCategory != null && Hoi4TankDesigns.SlotCategoriesWithModules(country, design, pickSlot, baseDesign).Count > 1) { pickCategory = null; FillSelector(); }
            else CloseSelector();
            return true;
        }

        /// <summary>Every frame while open: Escape or Return ends typing in the name field.</summary>
        public void Tick()
        {
            if (!IsOpen || !typing) return;
            if (Input.GetKeyDown(KeyCode.Escape) || Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
            {
                if (Input.GetKeyDown(KeyCode.Escape)) Hoi4Escape.Handled();
                nameField.Blur();
            }
        }

        void Reset()
        {
            design = baseDesign.Clone();
            preview = null;
            nameField.SetValueWithoutNotify(openName);
            ShowRoles(false);
            CloseSelector();
            Refresh();
        }

        // ---- role -------------------------------------------------------------------------------------

        /// <summary>GFX_land_equipment_role_icons: 0 anti-tank, 1 artillery, 2 anti-air, 5 amphibious, 6 light, 7
        /// medium, 8 heavy tank, 9 flame.</summary>
        static int RoleFrame(string type)
        {
            switch (Hoi4TankDesigns.RoleOf(type))
            {
                case "anti_tank": return 0;
                case "artillery": return 1;
                case "anti_air": return 2;
                case "amphibious": return 5;
                case "flame": return 9;
            }
            string archetype = Hoi4TankDesigns.ArchetypeOf(type) ?? "";
            return archetype.StartsWith("light") ? 6 : archetype.StartsWith("medium") ? 7 : 8;
        }

        static string RoleLabel(string type)
        {
            switch (Hoi4TankDesigns.RoleOf(type))
            {
                case "anti_tank": return "Tank Destroyer";
                case "artillery": return "Artillery";
                case "anti_air": return "Anti-Air";
                default: return Hoi4TankDesigns.ArchetypeLabel(Hoi4TankDesigns.ArchetypeOf(type));
            }
        }

        void ShowRoles(bool show)
        {
            rolesBox.style.display = show ? DisplayStyle.Flex : DisplayStyle.None;
            if (!show) return;
            rolesBox.Clear();
            string current = Hoi4TankDesigns.RoleOf(design.Type);
            foreach (string role in Hoi4TankDesigns.DesignerRoles)
            {
                string type = Hoi4TankDesigns.RoleType(design.Type, role);
                if (type == null) continue;
                bool open = role == current || Hoi4TankDesigns.RoleOpen(country, design, role);
                var e = new VisualElement { pickingMode = open ? PickingMode.Position : PickingMode.Ignore };
                e.AddToClassList("td-role-entry");
                e.EnableInClassList("current", role == current);
                e.EnableInClassList("closed", !open);
                var bg = Hoi4Sprites.Make("td-role-entry-bg");
                if (open) bg.AddToClassList("hoi4-button");
                e.Add(bg);
                var icon = new VisualElement { pickingMode = PickingMode.Ignore };
                icon.AddToClassList("spr");
                icon.AddToClassList("td-role-entry-icon");
                Hoi4Sprites.Apply(icon, $"{Dir}role_{RoleFrame(type)}.png");
                e.Add(icon);
                e.Add(MakeLabel(RoleLabel(type), "td-role-entry-name"));
                e.Add(Hoi4Sprites.Make("td-role-entry-forbidden"));
                if (open)
                    e.RegisterCallback<ClickEvent>(evt =>
                    {
                        evt.StopPropagation();
                        design.Type = type;
                        ShowRoles(false);
                        Refresh();
                    });
                rolesBox.Add(e);
            }
            rolesBox.BringToFront();
        }

        // ---- slots and levels -------------------------------------------------------------------------

        void BuildSlots()
        {
            slotsType = design.Type;
            slotsBox.Clear();
            slotButtons.Clear();
            foreach (var (slot, _, x, y) in Hoi4TankDesigns.SlotsOf(design.Type))
            {
                string name = slot;
                var e = new VisualElement { pickingMode = PickingMode.Position, tooltip = Hoi4TankDesigns.SlotLabel(slot) };
                e.AddToClassList("td-slot");
                e.style.left = x;
                e.style.top = y;
                var bg = Hoi4Sprites.Make("hoi4-button", "td-slot-bg");
                e.Add(bg);
                var icon = new VisualElement { name = "icon", pickingMode = PickingMode.Ignore };
                icon.AddToClassList("spr");
                icon.AddToClassList("td-slot-icon");
                e.Add(icon);
                e.Add(Hoi4Sprites.Make("td-slot-invalid"));
                e.RegisterCallback<ClickEvent>(_ => OpenSelector(name));
                e.RegisterCallback<PointerEnterEvent>(_ => LightSlot(name));
                e.RegisterCallback<PointerLeaveEvent>(_ => LightSlot(null));
                slotsBox.Add(e);
                slotButtons.Add((slot, e));
            }
        }

        /// <summary>A blueprint picture of the chassis (SUFFIX "" or "_slot"): the country's own first.</summary>
        string BlueprintPath(string suffix)
        {
            string archetype = Hoi4TankDesigns.ArchetypeOf(design.Type);
            string own = $"{Dir}blueprints/{archetype}{suffix}_{tag?.ToLowerInvariant()}.png";
            if (tag != null && Hoi4UiAssets.Texture(own, true) != null) return own;
            string generic = $"{Dir}blueprints/{archetype}{suffix}.png";
            return Hoi4UiAssets.Texture(generic, true) != null ? generic : null;
        }

        void LightSlot(string slot) => Hoi4Sprites.Apply(blueprintSlot, slot != null ? BlueprintPath("_" + slot) : null);

        void ChangeLevel(int index, int by)
        {
            string upgrade = Hoi4TankDesigns.DesignerUpgrades[index];
            int to = Mathf.Clamp(design.Level(upgrade) + by, 0, Hoi4TankDesigns.UpgradeCapFor(upgrade, country));
            if (to == design.Level(upgrade)) return;
            design.SetLevel(upgrade, to);
            Refresh();
        }

        // ---- module list ------------------------------------------------------------------------------

        void OpenSelector(string slot)
        {
            ShowRoles(false);
            pickSlot = slot;
            // categories without a module the country may use are hidden; with one left the list opens on it
            var categories = Hoi4TankDesigns.SlotCategoriesWithModules(country, design, slot, baseDesign);
            pickCategory = categories.Count == 1 ? categories[0] : null;
            selector.style.display = DisplayStyle.Flex;
            selector.BringToFront();
            FillSelector();
        }

        void CloseSelector()
        {
            pickSlot = pickCategory = null;
            preview = null;
            selector.style.display = DisplayStyle.None;
        }

        void FillSelector()
        {
            selectorList.Clear();
            string fitted = design.Module(pickSlot);
            Hoi4Sprites.Apply(selector.Q("td-selector-icon"), fitted != null ? $"{Dir}modules/{fitted}.png" : $"{Dir}slot_empty.png");
            selector.Q<Label>("td-selector-title").text =
                $"<color=#F7D45A>Module Slot:</color> {Hoi4TankDesigns.SlotLabel(pickSlot)}\nSelect a Module:";
            bool required = false;
            foreach (var (slot, req, _, _) in Hoi4TankDesigns.SlotsOf(design.Type)) if (slot == pickSlot) required = req;
            string was = baseDesign.Module(pickSlot);
            if (pickCategory == null)
            {
                // HOI4 lists Remove first, beside the categories, when a slot that need not be filled has a module
                if (!required && fitted != null)
                    selectorList.Add(Pickable(MakeEntry($"{Dir}remove.png", "Remove", Hoi4TankDesigns.ModuleXp(was, null), "to remove", true), null));
                foreach (string category in Hoi4TankDesigns.SlotCategoriesWithModules(country, design, pickSlot, baseDesign))
                {
                    string c = category;
                    var e = MakeEntry($"{Dir}modules/{category}.png", Hoi4TankDesigns.CategoryLabel(category), -1, null, true);
                    e.AddToClassList("category");
                    e.RegisterCallback<ClickEvent>(_ => { pickCategory = c; FillSelector(); });
                    selectorList.Add(e);
                }
                return;
            }
            foreach (var (module, fits) in Hoi4TankDesigns.ModulesFor(country, design, pickSlot, pickCategory, baseDesign))
            {
                var e = MakeEntry($"{Dir}modules/{module}.png", Hoi4TankDesigns.ModuleLabel(module),
                                  Hoi4TankDesigns.ModuleXp(was, module), was == null ? "to add" : "to replace", fits);
                selectorList.Add(fits ? Pickable(e, module) : e);
            }
            if (selectorList.childCount == 0)
                selectorList.Add(MakeLabel("No module of this kind is researched.", "td-module-name"));
        }

        /// <summary>The pointer on the entry previews the module's stats and cost; a click fits it.</summary>
        VisualElement Pickable(VisualElement e, string module)
        {
            e.RegisterCallback<PointerEnterEvent>(_ =>
            {
                Engine.ArchonEngine.Instance?.GameState?.Time?.JoinNow(); // the figures read the country: wait for the hour that is out
                preview = design.Clone();
                preview.SetModule(pickSlot, module);
                Hoi4TankDesigns.SettleRole(preview);
                RefreshFigures();
            });
            e.RegisterCallback<PointerLeaveEvent>(_ => { Engine.ArchonEngine.Instance?.GameState?.Time?.JoinNow(); preview = null; RefreshFigures(); });
            e.RegisterCallback<ClickEvent>(_ =>
            {
                design.SetModule(pickSlot, module);
                Hoi4TankDesigns.SettleRole(design);   // a role it no longer qualifies for falls back to the plain tank
                CloseSelector();
                Refresh();
            });
            return e;
        }

        /// <summary>A module list entry: a category (XP below 0: no cost line) or a module with "Costs * N to replace".</summary>
        static VisualElement MakeEntry(string icon, string name, int xp, string what, bool fits)
        {
            var e = new VisualElement { pickingMode = fits ? PickingMode.Position : PickingMode.Ignore };
            e.AddToClassList("td-module");
            e.EnableInClassList("invalid", !fits);
            var bg = Hoi4Sprites.Make("td-module-bg");
            if (fits) bg.AddToClassList("hoi4-button");
            e.Add(bg);
            var picture = new VisualElement { pickingMode = PickingMode.Ignore };
            picture.AddToClassList("spr");
            picture.AddToClassList("td-module-icon");
            Hoi4Sprites.Apply(picture, Hoi4UiAssets.Texture(icon, true) != null ? icon : null);
            e.Add(picture);
            e.Add(MakeLabel(name, "td-module-name"));
            if (xp >= 0)
            {
                var line = new VisualElement { pickingMode = PickingMode.Ignore };
                line.AddToClassList("td-module-cost");
                Label Text(string t, bool gold = false)
                {
                    var l = new Label(t) { pickingMode = PickingMode.Ignore };
                    l.AddToClassList("td-module-cost-text");
                    if (gold) l.AddToClassList("gold");
                    return l;
                }
                line.Add(Text("Costs"));
                var star = Hoi4Sprites.Make("td-module-cost-icon");
                line.Add(star);
                line.Add(Text(xp.ToString(), true));
                line.Add(Text(" " + what));
                e.Add(line);
            }
            e.Add(Hoi4Sprites.Make("td-module-invalid"));
            return e;
        }

        static Label MakeLabel(string text, params string[] classes)
        {
            var l = new Label(text) { pickingMode = PickingMode.Ignore };
            l.AddToClassList("hoi4-label");
            foreach (string c in classes) l.AddToClassList(c);
            return l;
        }

        // ---- save -------------------------------------------------------------------------------------

        /// <summary>The button renames only when the design is unchanged and a new name was typed; otherwise it is
        /// Save (greyed while there is nothing to save).</summary>
        bool Renaming => baseDesign.Same(design) && CanRename;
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
                if (!Hoi4TankDesigns.CanSave(country, Equipment, design)) return;
                done = gameState.TryExecuteCommand(new SaveTankDesignCommand
                {
                    CountryId = country, Base = Equipment, Name = nameField.value, Type = design.Type,
                    Modules = Hoi4TankDesigns.Pack(design.Modules), Upgrades = Hoi4TankDesigns.PackUpgrades(design.Upgrades),
                }, out _);
            }
            if (done) Close();
        }

        // ---- display ----------------------------------------------------------------------------------

        /// <summary>Everything: the role, the blueprint, the slots, the levels and the figures.</summary>
        void Refresh()
        {
            if (!IsOpen) return;
            if (slotsType != design.Type) BuildSlots();
            Hoi4Sprites.Apply(window.Q("td-role-icon"), $"{Dir}role_{RoleFrame(design.Type)}.png");
            window.Q<Label>("td-role-text").text = RoleLabel(design.Type);
            window.Q<Label>("td-type").text = Hoi4TankDesigns.TypeLabel(design.Type);
            Hoi4Sprites.Apply(blueprint, BlueprintPath(""));
            foreach (var (slot, e) in slotButtons)
            {
                string module = design.Module(slot);
                Hoi4Sprites.Apply(e.Q("icon"), module != null ? $"{Dir}modules/{module}.png" : $"{Dir}slot_empty.png");
                e.EnableInClassList("invalid", module != null && !Hoi4TankDesigns.ModuleFits(design, slot, module));
                e.tooltip = module != null ? $"{Hoi4TankDesigns.SlotLabel(slot)}: {Hoi4TankDesigns.ModuleLabel(module)}" : Hoi4TankDesigns.SlotLabel(slot);
            }
            for (int i = 0; i < Hoi4TankDesigns.DesignerUpgrades.Length; i++)
            {
                string upgrade = Hoi4TankDesigns.DesignerUpgrades[i];
                int level = design.Level(upgrade);
                var label = window.Q<Label>($"td-up-level-{i}");
                label.text = level.ToString();
                label.EnableInClassList("changed", level != baseDesign.Level(upgrade));
                window.Q($"td-up-dec-{i}").EnableInClassList("disabled", level <= 0);
                window.Q($"td-up-inc-{i}").EnableInClassList("disabled", level >= Hoi4TankDesigns.UpgradeCapFor(upgrade, country));
            }
            RefreshFigures();
        }

        /// <summary>The stats, costs and save button of the design, or of the module under the pointer. Also called
        /// by the owner a few times a second: the army experience changes with the game.</summary>
        public void RefreshFigures()
        {
            if (!IsOpen) return;
            var shown = preview ?? design;
            var now = Hoi4TankDesigns.StatsOf(shown) ?? new Dictionary<string, FP>();
            var was = Hoi4TankDesigns.StatsOf(baseDesign) ?? new Dictionary<string, FP>();
            for (int c = 0; c < Columns.Length; c++)
            {
                var box = window.Q($"td-stats-{c}");
                var rows = Columns[c].rows;
                while (box.childCount < rows.Length) box.Add(MakeStatRow());
                for (int i = 0; i < rows.Length; i++)
                {
                    var (stat, label) = rows[i];
                    FP value = now.TryGetValue(stat, out var v) ? v : FP.Zero, old = was.TryGetValue(stat, out var o) ? o : FP.Zero;
                    var row = box[i];
                    row.Q<Label>("label").text = label;
                    row.Q<Label>("value").text = Format(stat, value);
                    var arrow = row.Q("arrow");
                    arrow.style.display = value != old ? DisplayStyle.Flex : DisplayStyle.None;
                    if (value == old) continue;
                    bool up = value > old, good = up != (stat == "fuel_consumption");
                    Hoi4Sprites.Apply(arrow, $"gfx/interface/production/stat_{(up ? "up" : "down")}_{(good ? "good" : "bad")}.png");
                }
            }
            float ic = now.TryGetValue("build_cost_ic", out var costIc) ? costIc.ToFloat() : 0f;
            cost.text = ic.ToString("0.00");
            ShowResources(Hoi4TankDesigns.TypeResources(shown.Type));
            RefreshSave();
        }

        void RefreshSave()
        {
            if (!IsOpen) return;
            var shown = preview ?? design;
            int xpCost = Hoi4TankDesigns.DesignXp(baseDesign, shown);
            FP have = Hoi4Experience.Of(country, Hoi4Experience.Kind.Army);
            xp.text = have.ToInt().ToString();
            saveCost.text = xpCost.ToString();
            bool rename = Renaming && preview == null;
            saveText.text = rename ? "Rename" : "Save";
            save.EnableInClassList("rename", rename);
            saveCost.EnableInClassList("lack", have < FP.FromInt(xpCost));
            save.EnableInClassList("disabled", rename ? !CanRename : !Hoi4TankDesigns.CanSave(country, Equipment, design));
            problem.text = rename ? "" : Hoi4TankDesigns.Problem(country, design, baseDesign) ?? "";
        }

        void ShowResources(IReadOnlyDictionary<string, int> uses)
        {
            resources.Clear();
            if (uses == null) return;
            var order = Hoi4.Map.Hoi4StateData.ResourceOrder;
            for (int i = 0; i < order.Length; i++)
            {
                if (!uses.TryGetValue(order[i], out int n) || n <= 0) continue;
                var amount = new Label(n.ToString()) { pickingMode = PickingMode.Ignore };
                amount.AddToClassList("td-resource-amount");
                resources.Add(amount);
                var icon = new VisualElement { pickingMode = PickingMode.Ignore };
                icon.AddToClassList("td-resource-icon");
                Hoi4Sprites.Apply(icon, $"gfx/interface/stateview/resources_{i}.png");
                resources.Add(icon);
            }
        }

        static VisualElement MakeStatRow()
        {
            var row = new VisualElement { pickingMode = PickingMode.Ignore };
            row.AddToClassList("td-stat");
            var label = MakeLabel("", "td-stat-label");
            label.name = "label";
            row.Add(label);
            var value = MakeLabel("", "right", "td-stat-value");
            value.name = "value";
            row.Add(value);
            var arrow = new VisualElement { name = "arrow", pickingMode = PickingMode.Ignore };
            arrow.AddToClassList("spr");
            arrow.AddToClassList("td-stat-arrow");
            row.Add(arrow);
            return row;
        }

        /// <summary>HOI4's figures: "15.7" (cut, not rounded), "8.5 km/h", "89.5%", fuel "2.15".</summary>
        static string Format(string stat, FP value)
        {
            float v = value.ToFloat();
            string Cut(float x) => (Mathf.Floor(x * 10f + 0.01f) / 10f).ToString("0.0");
            switch (stat)
            {
                case "fuel_consumption": return v.ToString("0.00");
                case "reliability":
                case "hardness": return Cut(v * 100f) + "%";
                case "maximum_speed": return Cut(v) + " km/h";
                default: return Cut(v);
            }
        }
    }
}
