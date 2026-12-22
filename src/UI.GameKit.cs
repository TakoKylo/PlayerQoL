// Game UI kit: the PLAYER QOL panel is built from the game's own controls (Puck.UI.dll), the
// same ones the MATCH HISTORY window is made of: Window, Table / TableColumn / TableRows,
// StatBlock, Badge, ResultBadge, LoadingBody and the UniversalButton. The game styles all of
// them through its global PuckTheme, so they look like the game's windows wherever they sit
// in the UI tree.
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;
using PUI = global::UI;

namespace PoncePuck.Keybinds
{
    internal static class GameUI
    {
        // The UniversalButton template the game's context menu builds its items from.
        private static readonly FieldInfo ButtonAssetField =
            typeof(UIContextMenu).GetField("universalButtonAsset", BindingFlags.Instance | BindingFlags.NonPublic);
        private static UITK.VisualTreeAsset _buttonAsset;

        private static UITK.VisualTreeAsset ButtonAsset
        {
            get
            {
                if (_buttonAsset == null && ButtonAssetField != null)
                {
                    try
                    {
                        var menu = PoncePuck.Compat.Game.View<UIContextMenu>();
                        if (menu != null) _buttonAsset = ButtonAssetField.GetValue(menu) as UITK.VisualTreeAsset;
                    }
                    catch { }
                }
                return _buttonAsset;
            }
        }

        /// <summary>The game's UniversalButton template (null until the UI has loaded).</summary>
        public static UITK.VisualTreeAsset UniversalButtonTemplate { get { return ButtonAsset; } }

        /// <summary>
        /// A game button (UniversalButton from the game's template). Falls back to a plain styled
        /// Button if the template can't be found.
        /// </summary>
        public static UITK.Button Button(string text, Action onClick, bool primary = false, bool small = false)
        {
            UITK.Button button = null;
            var asset = ButtonAsset;
            if (asset != null)
            {
                try
                {
                    var ub = asset.Instantiate().Q<PUI.UniversalButton>();
                    if (ub != null)
                    {
                        ub.RemoveFromHierarchy();
                        ub.LabelText = text;
                        ub.Size = small ? PUI.UniversalButtonSize.Small : PUI.UniversalButtonSize.Medium;
                        ub.ButtonStyle = primary ? PUI.UniversalButtonStyle.Primary : PUI.UniversalButtonStyle.Default;
                        button = ub;
                    }
                }
                catch (Exception e) { Debug.LogWarning("[PPKB] Game button template failed: " + e.Message); }
            }
            if (button == null)
            {
                button = new UITK.Button { text = text };
                KeybindRunner.StyleConfigButton(button);
            }
            if (onClick != null) button.clicked += onClick;
            return button;
        }

        /// <summary>Primary (highlighted) look, used for the chosen filter / position button.</summary>
        public static void SetPrimary(UITK.Button button, bool primary)
        {
            var ub = button as PUI.UniversalButton;
            if (ub != null)
            {
                ub.ButtonStyle = primary ? PUI.UniversalButtonStyle.Primary : PUI.UniversalButtonStyle.Default;
            }
            else if (button != null)
            {
                button.style.backgroundColor = primary ? new StyleColor(Color.white) : new StyleColor(new Color(0.25f, 0.25f, 0.25f));
                button.style.color = primary ? Color.black : Color.white;
            }
        }

        // The theme's shade for controls that sit on a table row (the key boxes in its keybind
        // settings rows); the default button grey is the row's own colour.
        private static readonly Color RowControlColor = new Color(0.176f, 0.176f, 0.176f, 1f);

        /// <summary>
        /// A small game button for inside a table row: the darker in-row shade at rest, and the
        /// theme's own white hover fill (the inline colour is lifted while hovered).
        /// </summary>
        public static UITK.Button RowButton(string text, Action onClick)
        {
            var button = Button(text, onClick, small: true);
            if (button is PUI.UniversalButton)
            {
                button.style.backgroundColor = RowControlColor;
                button.RegisterCallback<PointerEnterEvent>(_ => button.style.backgroundColor = StyleKeyword.Null);
                button.RegisterCallback<PointerLeaveEvent>(_ => button.style.backgroundColor = RowControlColor);
            }
            return button;
        }

        public static PUI.TableColumn Column(string name, string title, float width = 0f, float grow = 0f,
                                             bool fit = false, bool sortable = false, bool descending = false)
        {
            var column = new PUI.TableColumn { name = name };
            column.Title = title ?? "";
            if (width > 0f) column.Width = width;
            if (grow > 0f)
            {
                column.Grow = grow;
                // Grow from zero, not from the title's width, so the columns split the row by
                // their grow alone and a longer title doesn't push the next column along.
                column.style.flexBasis = 0;
            }
            if (fit) column.Fit = true;
            if (sortable) column.Sortable = true;
            if (descending) column.DefaultSortDirection = PUI.TableSortDirection.Descending;
            return column;
        }

        public static PUI.Table Table(bool interactive, params PUI.TableColumn[] columns)
        {
            var table = new PUI.Table { Interactive = interactive };
            for (int i = 0; i < columns.Length; i++) table.Add(columns[i]); // Table.Add puts columns in its header
            return table;
        }

        /// <summary>
        /// Add a hand-built row to a game Table: one cell per column, laid out by the column the
        /// same way TableRows does it. Used for rows that hold editable controls.
        /// </summary>
        public static UITK.VisualElement AddRow(PUI.Table table, params UITK.VisualElement[] contents)
        {
            var row = new UITK.VisualElement();
            row.AddToClassList("table-row");
            var columns = table.GetColumns();
            for (int i = 0; i < columns.Count; i++)
            {
                var cell = new PUI.ChildClassifier { name = columns[i].name };
                cell.AddToClassList("table-cell");
                cell.style.flexDirection = FlexDirection.Row;
                cell.style.alignItems = Align.Center;
                columns[i].ApplyLayout(cell);
                if (columns[i].Grow > 0f) cell.style.flexBasis = 0;   // same as the header (see Column)
                if (i < contents.Length && contents[i] != null) cell.Add(contents[i]);
                row.Add(cell);
            }
            table.RowContainer.Add(row);
            // "fit" columns size to their widest cell, so they need to know about this row's cells
            for (int i = 0; i < columns.Count; i++)
                if (columns[i].Fit) columns[i].RegisterCell(row[i]);
            return row;
        }

        /// <summary>Take a row made by AddRow out of its table again.</summary>
        public static void RemoveRow(PUI.Table table, UITK.VisualElement row)
        {
            if (row == null) return;
            if (table != null)
            {
                var columns = table.GetColumns();
                for (int i = 0; i < columns.Count && i < row.childCount; i++)
                    if (columns[i].Fit) columns[i].UnregisterCell(row[i]);
            }
            row.RemoveFromHierarchy();
        }

        // ---------------- inputs: the game's SliderInput / ToggleInput / TextFieldInput templates ----------------
        //
        // The game's SETTINGS rows are template instances:
        //   TemplateContainer (.small etc.) > #SliderInput.slider-input > Slider#Slider.input-panel
        //   TemplateContainer               > #ToggleInput.toggle-input > Toggle#Toggle.input-panel
        //   TemplateContainer               > #TextFieldInput.text-field-input > TextField#TextField.input-panel
        // and the theme styles them through those classes. Building the same tree gives the
        // game's own slider, checkbox and text field. Look classes the theme knows, set on the outer element:
        //   "small" narrow input, "full" input fills the row (no label), "bare" no panel
        //   background or padding (for rows that already sit on a panel, like table cells).

        /// <summary>The game's slider with its number field. decimals &lt; 0 leaves the value unrounded.</summary>
        public static UITK.VisualElement SliderInput(string label, float low, float high, float value, int decimals,
                                                     Action<float> onChange, out UITK.Slider slider,
                                                     bool showInputField = true, params string[] looks)
        {
            var holder = Holder(looks);
            var input = new UITK.VisualElement { name = "SliderInput" };
            input.AddToClassList("slider-input");
            holder.Add(input);

            var s = new UITK.Slider(string.IsNullOrEmpty(label) ? null : label, low, high) { name = "Slider" };
            s.AddToClassList("input-panel");
            s.showInputField = showInputField;
            s.SetValueWithoutNotify(Round(Mathf.Clamp(value, Mathf.Min(low, high), Mathf.Max(low, high)), decimals));
            s.RegisterValueChangedCallback(evt =>
            {
                // Dragging gives long fractions, which the number field would show as typed.
                float v = Round(evt.newValue, decimals);
                if (v != evt.newValue) s.SetValueWithoutNotify(v);
                onChange?.Invoke(v);
            });
            input.Add(s);
            slider = s;
            return holder;
        }

        /// <summary>The game's checkbox row.</summary>
        public static UITK.VisualElement ToggleInput(string label, bool value, Action<bool> onChange, params string[] looks)
        {
            var holder = Holder(looks);
            var input = new UITK.VisualElement { name = "ToggleInput" };
            input.AddToClassList("toggle-input");
            holder.Add(input);

            var t = new UITK.Toggle(string.IsNullOrEmpty(label) ? null : label) { name = "Toggle" };
            t.AddToClassList("input-panel");
            t.SetValueWithoutNotify(value);
            if (onChange != null) t.RegisterValueChangedCallback(evt => onChange(evt.newValue));
            input.Add(t);
            return holder;
        }

        /// <summary>The game's text field row (#TextFieldInput.text-field-input), with Unity's placeholder.</summary>
        public static UITK.VisualElement TextFieldInput(string label, string value, Action<string> onChange,
                                                        out UITK.TextField field, string placeholder = null,
                                                        bool multiline = false, params string[] looks)
        {
            var holder = Holder(looks);
            var input = new UITK.VisualElement { name = "TextFieldInput" };
            input.AddToClassList("text-field-input");
            holder.Add(input);

            var f = new UITK.TextField(string.IsNullOrEmpty(label) ? null : label) { name = "TextField", multiline = multiline };
            f.AddToClassList("input-panel");
            f.SetValueWithoutNotify(value ?? "");
            if (!string.IsNullOrEmpty(placeholder))
            {
                f.textEdition.placeholder = placeholder;
                f.textEdition.hidePlaceholderOnFocus = false;
            }
            if (multiline) f.style.whiteSpace = WhiteSpace.Normal;
            if (onChange != null) f.RegisterValueChangedCallback(evt => onChange(evt.newValue ?? ""));
            input.Add(f);
            if (looks != null && Array.IndexOf(looks, "bare") >= 0) OneShade(f);
            field = f;
            return holder;
        }

        // The theme paints a bare text field's box twice: grey (45,45,45, its rule for every text
        // field) and the text inside it again in black 40% (its bare rule). Keep one shade: the black
        // 40% its other bare inputs use, like the sliders in a table row.
        private static void OneShade(UITK.TextField field)
        {
            var box = field.Q(className: "unity-base-field__input");
            if (box == null) return;
            box.style.backgroundColor = new Color(0f, 0f, 0f, 0.4f);
            foreach (var child in box.Children()) child.style.backgroundColor = Color.clear;
        }

        /// <summary>The game's dropdown row (#DropdownInput.dropdown-input > DropdownField#Dropdown.input-panel).</summary>
        public static UITK.VisualElement DropdownInput(string label, List<string> choices, string value,
                                                       Action<string> onChange, out UITK.DropdownField field,
                                                       params string[] looks)
        {
            var holder = Holder(looks);
            var input = new UITK.VisualElement { name = "DropdownInput" };
            input.AddToClassList("dropdown-input");
            holder.Add(input);

            var d = new UITK.DropdownField(string.IsNullOrEmpty(label) ? null : label) { name = "Dropdown" };
            d.AddToClassList("input-panel");
            d.choices = choices ?? new List<string>();
            d.SetValueWithoutNotify(value);
            if (onChange != null) d.RegisterValueChangedCallback(evt => onChange(evt.newValue));
            input.Add(d);
            field = d;
            return holder;
        }

        private static UITK.VisualElement Holder(string[] looks)
        {
            var holder = new UITK.VisualElement();
            if (looks != null) foreach (var c in looks) if (!string.IsNullOrEmpty(c)) holder.AddToClassList(c);
            return holder;
        }

        private static float Round(float value, int decimals)
        {
            return decimals < 0 ? value : (float)Math.Round(value, decimals);
        }

        /// <summary>
        /// A settings group like the game's SETTINGS lists: a heading, then rows 8px apart.
        /// </summary>
        public static UITK.VisualElement Section(string title, params UITK.VisualElement[] rows)
        {
            var wrap = new UITK.VisualElement();
            wrap.style.marginBottom = 16;
            if (!string.IsNullOrEmpty(title))
            {
                var heading = new UITK.Label(title);
                heading.style.marginBottom = 8;
                wrap.Add(heading);
            }
            var section = new PUI.ChildClassifier();
            section.AddToClassList("settings-section");
            for (int i = 0; i < rows.Length; i++)
            {
                if (rows[i] == null) continue;
                if (i < rows.Length - 1) rows[i].style.marginBottom = 8;
                section.Add(rows[i]);
            }
            wrap.Add(section);
            return wrap;
        }

        public static PUI.StatBlock Stat(string caption, string value)
        {
            return new PUI.StatBlock { Caption = caption ?? "", Value = value ?? "-" };
        }

        public static PUI.Badge Badge(string text)
        {
            return new PUI.Badge { text = text ?? "" };
        }

        /// <summary>Small grey explanatory line.</summary>
        public static UITK.Label Note(string text)
        {
            var label = new UITK.Label(text);
            label.style.fontSize = 12;   // half the theme's 24px text
            label.style.opacity = 0.7f;
            label.style.whiteSpace = WhiteSpace.Normal;
            label.style.marginTop = 4;
            label.style.marginBottom = 8;
            return label;
        }

        /// <summary>A horizontal row that lays its children out left to right.</summary>
        public static UITK.VisualElement Row(float marginTop = 0f, bool wrap = false)
        {
            var row = new UITK.VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;
            if (wrap) row.style.flexWrap = Wrap.Wrap;
            if (marginTop > 0f) row.style.marginTop = marginTop;
            return row;
        }

        // ---------------- time formatting (same as the game's MATCH HISTORY) ----------------

        public static string TimeAgo(double unixMilliseconds)
        {
            if (unixMilliseconds <= 0) return "-";
            try { return TimeUtils.HumanizeRelativeTime(TimeUtils.GetTime(unixMilliseconds)).ToUpperInvariant(); }
            catch { return "-"; }
        }

        public static string Date(double unixMilliseconds)
        {
            if (unixMilliseconds <= 0) return "-";
            try { return TimeUtils.HumanizeDate(TimeUtils.GetTime(unixMilliseconds).LocalDateTime).ToUpperInvariant(); }
            catch { return "-"; }
        }

        public static double ToUnixMs(DateTime time)
        {
            if (time == default(DateTime)) return 0;
            try { return new DateTimeOffset(time).ToUnixTimeMilliseconds(); }
            catch { return 0; }
        }
    }
}
