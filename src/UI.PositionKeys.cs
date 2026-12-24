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
            public UITK.Label Clash;           // what else its key does while the position is played
        }

        private readonly List<PositionKeyRow> _posKeyRows = new List<PositionKeyRow>();

        private UITK.VisualElement MakePositionKeys(HockeyPosition pos)
        {
            var wrap = new UITK.VisualElement();
            // The action's name needs more room than a key and its type ("Blade Angle Down").
            var table = GameUI.Table(false,
                GameUI.Column("Action", "KEYBINDS", grow: 1.3f),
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
            if (string.IsNullOrEmpty(action)) return null;
            // An action's kind never changes, and finding its row searches all of SETTINGS.
            KeyBindInteractionType known;
            if (_keyKinds.TryGetValue(action, out known)) return known;
            var settings = PoncePuck.Compat.Game.Settings;
            if (settings == null || settings.View == null) return null;
            var input = UITK.UQueryExtensions.Q(settings.View, action.Replace(" ", "") + "KeyBindInput");
            var field = input == null ? null : input as PUI.KeyBindField ?? UITK.UQueryExtensions.Q<PUI.KeyBindField>(input);
            if (field == null) return null;
            _keyKinds[action] = field.InteractionType;
            return field.InteractionType;
        }

        private static readonly Dictionary<string, KeyBindInteractionType> _keyKinds = new Dictionary<string, KeyBindInteractionType>();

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
            FitDropdown(row.Action);
            UITK.INotifyValueChangedExtensions.RegisterValueChangedCallback(row.Action, evt =>
            {
                // One key per action
                if (HasPositionKeyRow(pos, evt.newValue, row)) row.Action.SetValueWithoutNotify(evt.previousValue);
                PaintPositionKey(row, actionChanged: true);
                OnChatBindsChanged();
            });

            row.Type = new UITK.DropdownField();
            row.Type.style.flexGrow = 1;
            // The theme's small size (its small buttons, BIND and REMOVE): the type is the lesser
            // half of the cell, and DOUBLE PRESS fits beside the key at it.
            row.Type.style.fontSize = 16;
            FitDropdown(row.Type);
            UITK.INotifyValueChangedExtensions.RegisterValueChangedCallback(row.Type, evt =>
            {
                foreach (var type in PressTypes.Concat(HoldTypes))
                    if (TypeName(type) == evt.newValue) row.Interactions = InputUtils.GetInteractionFromKeyBindInteraction(type);
                PaintPositionKey(row);
            });

            // Key, then its type, on one line, as in the game's own key settings; a clash goes under them.
            var key = new UITK.VisualElement();
            key.style.flexGrow = 1;
            key.style.flexShrink = 1;
            key.style.flexBasis = 0;
            key.style.minWidth = 0;
            key.style.marginRight = GAP;
            var line = GameUI.Row();
            row.Key = new PUI.ControlText();
            row.Key.style.flexShrink = 0;
            row.Key.style.flexWrap = UITK.Wrap.NoWrap;
            row.Key.style.marginRight = GAP;
            line.Add(row.Key);
            line.Add(row.Type);
            key.Add(line);
            row.Clash = GameUI.Note("");
            row.Clash.enableRichText = false;             // can hold the player's own command text
            row.Clash.style.color = ClashColor;
            row.Clash.style.opacity = 1f;
            row.Clash.style.marginBottom = 0;
            row.Clash.style.display = UITK.DisplayStyle.None;
            key.Add(row.Clash);

            var actions = MakeChatBindActions(
                () => StartGameKeyCapture(row.Action.value, (newModifier, newPath) =>
                {
                    row.Modifier = newModifier;
                    row.Path = newPath;
                    PaintPositionKey(row);
                    OnChatBindsChanged();
                }),
                () => { GameUI.RemoveRow(table, row.Row); _posKeyRows.Remove(row); OnChatBindsChanged(); });

            row.Row = GameUI.AddRow(table, row.Action, key, actions);
            _posKeyRows.Add(row);
            PaintPositionKey(row);
            PaintPositionClashes();
        }

        // ------------------------------------------------------------------ keys that do something else too
        //
        // The same warning as the COMMANDS rows, the other way round: a key a position gives a game
        // action that another game action, or one of this mod's keys, also uses while that position
        // is played. Both would happen on it.

        private void PaintPositionClashes()
        {
            foreach (var row in _posKeyRows) PaintPositionClash(row);
        }

        private void PaintPositionClash(PositionKeyRow row)
        {
            if (row.Clash == null) return;
            var others = new List<string>();
            // A row on the player's usual key changes nothing about what that key does.
            if (row.Path != null)
            {
                foreach (var bind in InputManager.KeyBinds)
                {
                    if (bind.Key == row.Action.value) continue;
                    // The other action's key while this position is played: its own row's, or the usual one.
                    string modifier = bind.Value.ModifierPath, path = bind.Value.Path;
                    var theirs = _posKeyRows.Find(r => r != row && r.Position == row.Position && r.Path != null && r.Action.value == bind.Key);
                    if (theirs != null) { modifier = theirs.Modifier; path = theirs.Path; }
                    if (SameGameKey(row.Modifier, row.Path, modifier, path))
                        others.Add(bind.Key == "Debug 1" ? "DEBUG OVERLAY" : bind.Key.ToUpperInvariant());
                }
                // These can't be changed in the game's settings, so they aren't in that list.
                foreach (var action in new[] { InputManager.QuickChat1Action, InputManager.QuickChat2Action, InputManager.QuickChat3Action,
                                               InputManager.QuickChat4Action, InputManager.QuickChat5Action })
                    if (action != null && action.bindings.Count > 0 && SameGameKey(row.Modifier, row.Path, null, action.bindings[0].effectivePath))
                        others.Add(action.name.ToUpperInvariant());
                others.AddRange(ModKeysOn(row.Modifier, row.Path));
            }
            row.Clash.text = others.Count > 0 ? "Also " + string.Join(", ", others) + ". Both happen on this key." : "";
            row.Clash.style.display = others.Count > 0 ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
        }

        // Two game keys that go off together: the same key, and the same modifier or none on one of
        // them (a bind without one also goes off with it held).
        private static bool SameGameKey(string modifierA, string pathA, string modifierB, string pathB)
        {
            if (string.IsNullOrEmpty(pathA) || string.IsNullOrEmpty(pathB)) return false;
            if (!string.Equals(pathA, pathB, StringComparison.OrdinalIgnoreCase)) return false;
            return string.IsNullOrEmpty(modifierA) || string.IsNullOrEmpty(modifierB)
                || string.Equals(modifierA, modifierB, StringComparison.OrdinalIgnoreCase);
        }

        // This mod's own keys on a game key, named as the COMMANDS warnings name them.
        private List<string> ModKeysOn(string modifier, string path)
        {
            var names = new List<string>();
            foreach (var rows in new[] { _cmdRows, _prefRows })
                foreach (var r in rows)
                    if (AnyChordOn(r.Chords, modifier, path))
                    {
                        string text = (r.Text.value ?? "").Trim();
                        names.Add(text.Length > 0 ? text : (r.Prefill ? "A PREFILL" : "A COMMAND"));
                    }
            if (AnyChordOn(_cmd.musicPlayPauseKeys, modifier, path)) names.Add("MUSIC PLAY / PAUSE");
            if (AnyChordOn(_cmd.musicNextKeys, modifier, path)) names.Add("MUSIC NEXT");
            if (AnyChordOn(_cmd.musicBackKeys, modifier, path)) names.Add("MUSIC BACK");
            if (AnyChordOn(_cmd.puckCamKeys, modifier, path)) names.Add("PUCK CAM");
            if (AnyChordOn(_cmd.quickChatKeys, modifier, path)) names.Add("MY QUICK CHATS");
            return names;
        }

        private static bool AnyChordOn(List<string> specs, string modifier, string path)
        {
            if (specs == null) return false;
            foreach (string spec in specs)
            {
                KeyChord chord;
                if (TryParseChord(spec, out chord) && UsesKeyOf(chord, modifier, path)) return true;
            }
            return false;
        }

        /// <summary>For the COMMANDS warnings: the position keys a chord is on, as "STOP AS GOALIE".
        /// The rows as they stand in the panel, or the saved ones before POSITIONS is built.</summary>
        private List<string> PositionKeysOn(KeyChord chord)
        {
            var names = new List<string>();
            var entries = _positionContents.Count > 0
                ? _posKeyRows.Where(r => r.Path != null).Select(r => new PositionKeys.Entry { Position = r.Position, Action = r.Action.value, Modifier = r.Modifier, Path = r.Path })
                : PositionKeys.Parse(_cmd.positionKeys).Where(e => !string.IsNullOrEmpty(e.Path));
            foreach (var e in entries)
                if (UsesKeyOf(chord, e.Modifier, e.Path))
                    names.Add((e.Action ?? "").ToUpperInvariant() + " AS " + PositionToString(e.Position).ToUpperInvariant());
            return names;
        }

        // A dropdown in a narrow cell: it may shrink, and a value too long for it ends in "…"
        // instead of running into the next column.
        private static void FitDropdown(UITK.DropdownField dropdown)
        {
            dropdown.style.flexShrink = 1;
            dropdown.style.minWidth = 0;
            var input = UITK.UQueryExtensions.Q(dropdown, className: "unity-base-field__input");
            if (input != null) input.style.minWidth = 0;
            var text = UITK.UQueryExtensions.Q<UITK.TextElement>(dropdown, className: "unity-base-popup-field__text");
            if (text == null) return;
            text.style.flexShrink = 1;
            text.style.minWidth = 0;
            text.style.overflow = UITK.Overflow.Hidden;
            text.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            text.style.textOverflow = UITK.TextOverflow.Ellipsis;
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
