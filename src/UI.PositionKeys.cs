// POSITIONS tab: each position's own game keys (PositionKeys.cs), in a table under its settings.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UITK = UnityEngine.UIElements;
using PUI = global::UI;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        private sealed class PositionKeyRow
        {
            public HockeyPosition Position;
            public string Modifier, Path;      // Path is null until a key is picked
            public string Interactions;        // null until a type is picked
            public UITK.DropdownField Action, Type;
            public PUI.ControlText Key;
            public UITK.VisualElement Row;
        }

        private readonly List<PositionKeyRow> _posKeyRows = new List<PositionKeyRow>();

        private UITK.VisualElement MakePositionKeys(HockeyPosition pos)
        {
            var wrap = new UITK.VisualElement();
            var table = GameUI.Table(false,
                GameUI.Column("Action", "KEYBINDS", grow: 1f),
                GameUI.Column("Key", "KEY / TYPE", grow: 1f),
                GameUI.Column("Actions", "", fit: true));
            table.name = "keys_" + pos;
            wrap.Add(table);

            var add = GameUI.Button("ADD KEYBIND", () =>
            {
                string free = PositionKeyActions().FirstOrDefault(name => !HasPositionKeyRow(pos, name, null));
                if (free != null) AddPositionKeyRow(pos, free, null, null, null);
            });
            add.style.alignSelf = UITK.Align.FlexStart;
            add.style.marginTop = 10;
            add.style.marginBottom = 10;
            wrap.Add(add);
            return wrap;
        }

        /// <summary>The actions in the game's own key settings, except the debug overlay's.</summary>
        private static List<string> PositionKeyActions()
        {
            return InputManager.KeyBinds.Keys.Where(name => !name.StartsWith("Debug")).ToList();
        }

        // The names the game's own key settings use.
        private static string TypeName(KeyBindInteraction type)
        {
            switch (type)
            {
                case KeyBindInteraction.Release: return "RELEASE";
                case KeyBindInteraction.DoublePress: return "DOUBLE PRESS";
                case KeyBindInteraction.Hold: return "HOLD";
                case KeyBindInteraction.Continuous: return "CONTINUOUS";
                case KeyBindInteraction.Toggle: return "TOGGLE";
                default: return "PRESS";
            }
        }

        private static readonly KeyBindInteraction[] PressTypes = { KeyBindInteraction.Press, KeyBindInteraction.Release, KeyBindInteraction.DoublePress, KeyBindInteraction.Hold };
        private static readonly KeyBindInteraction[] HoldTypes = { KeyBindInteraction.Continuous, KeyBindInteraction.Toggle };

        /// <summary>Whether the action is a press (Jump) or lasts (Stop), which decides its types.
        /// Only the action's row in the game's settings knows; null if that isn't there.</summary>
        private static KeyBindInteractionType? PositionKeyKind(string action)
        {
            var settings = PoncePuck.Compat.Game.Settings;
            if (settings == null || settings.View == null || string.IsNullOrEmpty(action)) return null;
            var input = UITK.UQueryExtensions.Q(settings.View, action.Replace(" ", "") + "KeyBindInput");
            var field = input == null ? null : input as PUI.KeyBindField ?? UITK.UQueryExtensions.Q<PUI.KeyBindField>(input);
            return field == null ? (KeyBindInteractionType?)null : field.InteractionType;
        }

        private bool HasPositionKeyRow(HockeyPosition pos, string action, PositionKeyRow except)
        {
            return _posKeyRows.Any(r => r != except && r.Position == pos && r.Action.value == action);
        }

        private void RefreshPositionKeyRows()
        {
            _posKeyRows.Clear();
            foreach (var entry in PositionKeys.Parse(_cmd.positionKeys))
                AddPositionKeyRow(entry.Position, entry.Action, entry.Modifier, entry.Path.Length == 0 ? null : entry.Path, entry.Interactions);
        }

        private void AddPositionKeyRow(HockeyPosition pos, string action, string modifier, string path, string interactions)
        {
            if (!_positionContents.TryGetValue(pos, out var content)) return;
            var table = UITK.UQueryExtensions.Q<PUI.Table>(content, "keys_" + pos);
            if (table == null || HasPositionKeyRow(pos, action, null)) return;

            var row = new PositionKeyRow { Position = pos, Modifier = modifier, Path = path, Interactions = interactions };
            row.Action = new UITK.DropdownField { choices = PositionKeyActions() };
            row.Action.SetValueWithoutNotify(action);
            row.Action.style.flexGrow = 1;
            row.Action.style.marginRight = GAP;
            UITK.INotifyValueChangedExtensions.RegisterValueChangedCallback(row.Action, evt =>
            {
                // One key per action
                if (HasPositionKeyRow(pos, evt.newValue, row)) row.Action.SetValueWithoutNotify(evt.previousValue);
                PaintPositionKey(row, actionChanged: true);
            });

            row.Type = new UITK.DropdownField();
            UITK.INotifyValueChangedExtensions.RegisterValueChangedCallback(row.Type, evt =>
            {
                foreach (var type in PressTypes.Concat(HoldTypes))
                    if (TypeName(type) == evt.newValue) row.Interactions = InputUtils.GetInteractionFromKeyBindInteraction(type);
                PaintPositionKey(row);
            });

            // The type goes under the key: the panel is too narrow for a column of its own.
            var key = new UITK.VisualElement();
            key.style.flexGrow = 1;
            key.style.flexShrink = 1;
            key.style.flexBasis = 0;
            key.style.minWidth = 0;
            key.style.marginRight = GAP;
            row.Key = new PUI.ControlText();
            row.Key.style.alignSelf = UITK.Align.FlexStart;
            row.Key.style.marginBottom = 6;
            key.Add(row.Key);
            key.Add(row.Type);

            var actions = MakeChatBindActions(
                () => StartGameKeyCapture(row.Action.value, (newModifier, newPath) =>
                {
                    row.Modifier = newModifier;
                    row.Path = newPath;
                    PaintPositionKey(row);
                }),
                () => { GameUI.RemoveRow(table, row.Row); _posKeyRows.Remove(row); });

            row.Row = GameUI.AddRow(table, row.Action, key, actions);
            _posKeyRows.Add(row);
            PaintPositionKey(row);
        }

        // Until a key or type is picked: the player's usual one.
        private static void PaintPositionKey(PositionKeyRow row, bool actionChanged = false)
        {
            string modifier = row.Modifier, path = row.Path;
            KeyBind own;
            InputManager.KeyBinds.TryGetValue(row.Action.value ?? "", out own);

            var kind = PositionKeyKind(row.Action.value);
            var types = kind == KeyBindInteractionType.Hold ? HoldTypes : PressTypes;
            // The new action may not have the old one's type
            if (actionChanged && row.Interactions != null
                && !types.Any(t => InputUtils.GetInteractionFromKeyBindInteraction(t) == row.Interactions))
                row.Interactions = null;
            row.Type.choices = types.Select(TypeName).ToList();
            row.Type.SetValueWithoutNotify(TypeName(InputUtils.GetKeyBindInteractionFromInteraction(
                row.Interactions ?? own?.Interactions ?? "", kind ?? KeyBindInteractionType.Press)));
            row.Type.SetEnabled(kind.HasValue);

            if (path == null && own != null)
            {
                modifier = own.ModifierPath;
                path = own.Path;
            }
            row.Key.Text = PUI.ControlText.FormatControls(new[] { modifier, path }.Where(p => !string.IsNullOrEmpty(p)).ToList());
        }

        /// <summary>Put the KEYBINDS rows into the config. True if that changed anything.</summary>
        private bool TakePositionKeys()
        {
            // A row without a key or type of its own does nothing, so it isn't kept.
            var keys = _posKeyRows.Where(r => r.Path != null || r.Interactions != null)
                .Select(r => PositionKeys.Format(new PositionKeys.Entry { Position = r.Position, Action = r.Action.value, Modifier = r.Modifier, Path = r.Path, Interactions = r.Interactions }))
                .ToList();
            bool changed = !keys.SequenceEqual(_cmd.positionKeys);
            _cmd.positionKeys = keys;
            return changed;
        }

        // ------------------------------------------------------------------ picking a key
        //
        // The game's own rebinder and popup, so everything its settings take works here too (the
        // scroll wheel, a modifier). It is a second rebinder: the game's would save the key.

        private KeyBindRebinder _keyRebinder;
        private string _keyRebindAction;
        private bool _keyRebindEnded;
        private KeyBindRebindState? _keyRebindPicked;

        private void StartGameKeyCapture(string action, Action<string, string> onPicked)
        {
            KeyBind own;
            if (_isCapturing || action == null || !InputManager.KeyBinds.TryGetValue(action, out own)) return;

            _keyRebindAction = action;
            _keyRebindEnded = false;
            _keyRebindPicked = null;
            _keyRebinder = new KeyBindRebinder();
            _keyRebinder.Confirmed += state => { _keyRebindPicked = state; _keyRebindEnded = true; };
            _keyRebinder.Cancelled += state => _keyRebindEnded = true;

            _isCapturing = true;
            HidePanelDuringCapture(true);
            ForceCleanupUI();
            PoncePuck.Compat.MouseCapture.Hold(PanelCaptureToken);

            _keyRebinder.Start(action, own.IsComposite);
            EventManager.Trigger(new KeyBindRebindStart(action, own.IsComposite));   // opens the popup
            StartCoroutine(GameKeyCaptureRoutine(onPicked));
        }

        // The rebinder ends before Update. Waiting for the coroutine keeps _isCapturing on through
        // that Update, or the ESC that cancels the popup would close the panel as well.
        private IEnumerator GameKeyCaptureRoutine(Action<string, string> onPicked)
        {
            while (_isCapturing && !_keyRebindEnded) yield return null;

            var picked = _keyRebindPicked;
            EndGameKeyCapture();
            if (_isCapturing) CancelChordCapture();    // brings the panel back
            if (picked.HasValue) onPicked(picked.Value.ModifierPath ?? "", picked.Value.Path);
        }

        private void EndGameKeyCapture()
        {
            if (_keyRebinder == null) return;
            var rebinder = _keyRebinder;
            _keyRebinder = null;
            if (!_keyRebindEnded) rebinder.Dispose();
            EventManager.Trigger(new KeyBindRebindCancel(_keyRebindAction));   // closes the popup
        }
    }
}
