using System;
using Core.Systems;
using Hoi4.SaveLoad;
using UnityEngine;
using UnityEngine.UIElements;

namespace Hoi4.UI
{
    /// <summary>
    /// GAME: HOI4's Save Game and Load Game windows (interface/ingamemenu.gui ingamemenu_save / ingamemenu_load), opened
    /// from the escape menu and drawn over it. The local saves, newest first, a row each (savegame_item: the player's
    /// flag, the file name, the game date, Delete). Saving: the file name (HOI4's TAG_YYYY_MM_DD_HH, a row's name when
    /// one is clicked) and Save. Loading: a row picked (a double click loads it) and Load. Delete asks first (Delete
    /// file, the confirmation popup). Cloud is greyed out; HOI4's red ! (a save from another mod set-up) never shows.
    /// Structure is Resources/Hoi4UI/SaveWindow.uxml, look is SaveWindowStyle.uss; Hoi4Saves does the work.
    /// </summary>
    public sealed class Hoi4SaveWindow
    {
        readonly VisualElement window, action;
        readonly ScrollView list;
        readonly TextField fileName;
        readonly Label actionText;
        readonly Action closeMenu;
        bool saving;
        string picked;
        VisualElement pickedRow;

        static readonly string[] Months =
            { "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December" };

        public bool IsOpen { get; private set; }

        public Hoi4SaveWindow(VisualElement root, VisualTreeAsset tree, Action closeMenu)
        {
            this.closeMenu = closeMenu;
            window = tree.Instantiate().Q("save-window");
            Hoi4Sprites.Bind(window);
            root.Add(window);
            list = window.Q<ScrollView>("sw-list");
            Hoi4Scrollbar.Apply(list);
            fileName = window.Q<TextField>("sw-filename");
            action = window.Q("sw-action");
            actionText = window.Q<Label>("sw-action-text");
            window.Q("sw-back").RegisterCallback<ClickEvent>(_ => Close());
            action.RegisterCallback<ClickEvent>(_ => Act());
            fileName.RegisterCallback<KeyDownEvent>(e =>
            {
                if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) Act();
            }, TrickleDown.TrickleDown);
            fileName.RegisterValueChangedCallback(_ => UpdateAction());
            window.style.display = DisplayStyle.None;
        }

        public void Open(bool save)
        {
            saving = save;
            IsOpen = true;
            picked = null;
            pickedRow = null;
            window.EnableInClassList("load", !save);
            Text("sw-local-text", "MENU_BAR_LOCALGAMES");
            Text("sw-cloud-text", "MENU_BAR_CLOUDGAMES");
            Text("sw-filename-label", "MENU_BAR_SAVE_GAME_FILENAME");
            Text("sw-back-text", "BACK");
            actionText.text = Hoi4Text.Get(save ? "MENU_BAR_SAVE" : "MENU_BAR_LOAD");
            if (save) fileName.SetValueWithoutNotify(Hoi4Saves.DefaultName());
            Fill();
            UpdateAction();
            window.style.display = DisplayStyle.Flex; // the name field isn't focused: HOI4 waits for a click
        }

        public void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            fileName.Blur();
            window.style.display = DisplayStyle.None;
        }

        void Text(string name, string key) => window.Q<Label>(name).text = Hoi4Text.Get(key);

        void Fill()
        {
            list.Clear();
            foreach (var (name, meta) in Hoi4Saves.List())
                list.Add(Row(name, meta));
        }

        VisualElement Row(string name, Core.SaveLoad.SaveMetadata? meta)
        {
            var row = Hoi4Sprites.Make("sw-row");
            row.pickingMode = PickingMode.Position;
            string tag = meta?.playerTag;
            if (!string.IsNullOrEmpty(tag))
            {
                var flag = new VisualElement { pickingMode = PickingMode.Ignore };
                flag.AddToClassList("sw-flag");
                var tex = Hoi4UiAssets.Texture(Hoi4Flags.Path("gfx/interface/stateview/flags/", tag), optional: true);
                if (tex != null) flag.style.backgroundImage = new StyleBackground(tex);
                row.Add(flag);
            }
            row.Add(Hoi4Sprites.Make("sw-flag-frame"));
            row.Add(Label("sw-name", name));
            row.Add(Label("sw-date", meta.HasValue && meta.Value.gameTimeHours > 0 ? Date(meta.Value.gameTimeHours) : ""));
            var delete = Hoi4Sprites.Make("hoi4-button", "sw-delete");
            delete.pickingMode = PickingMode.Position;
            delete.RegisterCallback<ClickEvent>(e => { e.StopPropagation(); AskDelete(name); });
            row.Add(delete);
            row.RegisterCallback<ClickEvent>(e =>
            {
                Pick(name, row);
                if (!saving && e.clickCount == 2) Act();
            });
            return row;
        }

        static Label Label(string cls, string text)
        {
            var l = new Label(text) { pickingMode = PickingMode.Ignore };
            l.AddToClassList("hoi4-label");
            l.AddToClassList(cls);
            return l;
        }

        /// <summary>HOI4's save date: "2:00, 1 July, 1936".</summary>
        static string Date(long totalHours)
        {
            var t = GameTime.FromTotalHours(totalHours);
            return $"{t.Hour}:00, {t.Day} {Months[Mathf.Clamp(t.Month, 1, 12) - 1]}, {t.Year}";
        }

        void Pick(string name, VisualElement row)
        {
            pickedRow?.RemoveFromClassList("picked");
            picked = name;
            pickedRow = row;
            row.AddToClassList("picked");
            if (saving) fileName.SetValueWithoutNotify(name);
            UpdateAction();
        }

        void UpdateAction()
        {
            bool can = saving ? Hoi4Saves.CleanName(fileName.value) != null : picked != null;
            action.EnableInClassList("disabled", !can);
        }

        void AskDelete(string name)
        {
            var dialog = Hoi4ConfirmDialog.Instance;
            if (dialog == null) return;
            dialog.Show(Hoi4Text.Get("CONFIRMDELETETITLE"), $"{name}.{Hoi4Saves.Extension}", () =>
            {
                Hoi4Saves.Delete(name);
                if (picked == name) { picked = null; pickedRow = null; }
                Fill();
                UpdateAction();
            });
        }

        void Act()
        {
            if (action.ClassListContains("disabled")) return;
            string name = saving ? Hoi4Saves.CleanName(fileName.value) : picked;
            Close();
            closeMenu();
            if (saving) Hoi4Saves.Save(name);
            else Hoi4Saves.Load(name);
        }
    }
}
