// Commands & Prefills UI (rows, table, apply)
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UITK = UnityEngine.UIElements;
using PUI = global::UI;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        /// <summary>One line of either table: the text and the keys it is on.</summary>
        private sealed class ChatBindRow
        {
            public bool Prefill;
            public UITK.TextField Text;
            public List<string> Chords;
            public UITK.VisualElement Row, Chips;
            public UITK.Label Clash;      // what else its keys do
        }

        private readonly List<ChatBindRow> _cmdRows = new List<ChatBindRow>();
        private readonly List<ChatBindRow> _prefRows = new List<ChatBindRow>();

        // Both lists are game tables (like MATCH HISTORY): the column header names the list.
        private PUI.Table _cmdTable;
        private PUI.Table _prefTable;

        private UITK.VisualElement MakeCommandsTable()
        {
            var wrap = new UITK.VisualElement();
            wrap.Add(GameUI.Note("Pressing an extra command's key sends it to chat. A prefill's key opens chat with the text already typed, so you can finish it."));

            _cmdTable = MakeChatBindTable("EXTRA COMMANDS");
            wrap.Add(_cmdTable);
            var add = GameUI.Row(8f);
            add.style.marginBottom = 22;
            add.Add(GameUI.Button("ADD COMMAND", () => { AddChatBindRow(false, "/", null); OnChatBindsChanged(); }));
            _commandListButton = GameUI.Button("COMMAND LIST", ToggleCommandList);
            _commandListButton.style.marginLeft = 8;
            add.Add(_commandListButton);
            wrap.Add(add);

            _prefTable = MakeChatBindTable("PREFILLS");
            wrap.Add(_prefTable);
            var addPref = GameUI.Button("ADD PREFILL", () => { AddChatBindRow(true, "/", null); OnChatBindsChanged(); });
            addPref.style.alignSelf = UITK.Align.FlexStart;
            addPref.style.marginTop = 8;
            addPref.style.marginBottom = 22;
            wrap.Add(addPref);

            wrap.Add(MakeQuickChats());
            return wrap;
        }

        private static PUI.Table MakeChatBindTable(string title)
        {
            return GameUI.Table(false,
                GameUI.Column("Text", title, grow: 1f),
                GameUI.Column("Keys", "KEYS", grow: 1f),
                GameUI.Column("Actions", "", fit: true));
        }

        private void RefreshPanelCommandFields()
        {
            _cmdRows.Clear();
            _prefRows.Clear();
            _cmdTable?.RowContainer.Clear();
            _prefTable?.RowContainer.Clear();

            for (int i = 0; i < _cmd.extraCommands.Count; i++)
            {
                if (ParseCommandEntryMulti(_cmd.extraCommands[i], out var cc, out var specs))
                    AddChatBindRow(false, cc, specs);
            }

            for (int i = 0; i < _cmd.prefills.Count; i++)
            {
                if (ParsePrefillEntryMulti(_cmd.prefills[i], out var txt, out var specs))
                    AddChatBindRow(true, txt, specs);
            }
            OnChatBindsChanged();
            RefreshQuickChats();
        }

        private ChatBindRow AddChatBindRow(bool prefill, string text, List<string> chords)
        {
            var table = prefill ? _prefTable : _cmdTable;
            var rows = prefill ? _prefRows : _cmdRows;
            if (table == null) return null;

            var row = new ChatBindRow { Prefill = prefill, Chords = new List<string>(chords ?? new List<string>()) };
            var left = MakeChatBindField(text, _ => OnChatBindsChanged(), out row.Text);

            var keys = new UITK.VisualElement();
            keys.style.flexGrow = 1;
            keys.style.flexShrink = 1;
            keys.style.minWidth = 0;
            row.Chips = MakeChipsRoot();
            RefreshChordChips(row.Chords, row.Chips);
            keys.Add(row.Chips);
            row.Clash = GameUI.Note("");
            row.Clash.enableRichText = false;             // has the player's own text in it
            row.Clash.style.color = ClashColor;
            row.Clash.style.opacity = 1f;
            row.Clash.style.marginBottom = 0;
            keys.Add(row.Clash);

            var actions = MakeChatBindActions(
                () => BindChatRow(row),
                () => { GameUI.RemoveRow(table, row.Row); rows.Remove(row); OnChatBindsChanged(); },
                () => { row.Chords.Clear(); RefreshChordChips(row.Chords, row.Chips); OnChatBindsChanged(); });
            row.Row = GameUI.AddRow(table, left, keys, actions);
            rows.Add(row);
            return row;
        }

        private void BindChatRow(ChatBindRow row)
        {
            StartChordCapture(BindTitle(row.Text.value, row.Prefill ? "BIND PREFILL" : "BIND COMMAND"), spec =>
            {
                AddChord(row.Chords, spec, row.Chips);
                OnChatBindsChanged();
            });
        }

        // ------------------------------------------------------------------ keys that do something else too

        // The theme's warning colour (its .toastPanel.warning).
        private static readonly Color ClashColor = new Color(0.902f, 0.627f, 0.235f, 1f);

        // A row was added, removed, renamed or got other keys (here, in POSITIONS or in a key row).
        private void OnChatBindsChanged()
        {
            foreach (var row in _cmdRows) PaintClash(row);
            foreach (var row in _prefRows) PaintClash(row);
            PaintPositionClashes();
            PaintCommandList();
        }

        private void PaintClash(ChatBindRow row)
        {
            var lines = new List<string>();
            foreach (string spec in row.Chords)
            {
                KeyChord chord;
                if (!TryParseChord(spec, out chord)) continue;
                string key = chord.ToString().Replace("Alpha", "").TrimEnd('+');

                var same = RowsOn(row.Prefill ? _prefRows : _cmdRows, chord, row);
                if (same.Count > 0) lines.Add(key + " is also on " + string.Join(", ", same) + ". Only one of them works.");

                var others = RowsOn(row.Prefill ? _cmdRows : _prefRows, chord, row);
                if (ListContainsSpecEquivalent(_cmd.musicPlayPauseKeys, spec)) others.Add("MUSIC PLAY / PAUSE");
                if (ListContainsSpecEquivalent(_cmd.musicNextKeys, spec)) others.Add("MUSIC NEXT");
                if (ListContainsSpecEquivalent(_cmd.musicBackKeys, spec)) others.Add("MUSIC BACK");
                if (ListContainsSpecEquivalent(_cmd.puckCamKeys, spec)) others.Add("PUCK CAM");
                if (ListContainsSpecEquivalent(_cmd.quickChatKeys, spec)) others.Add("MY QUICK CHATS");
                others.AddRange(GameActionsOn(chord));
                others.AddRange(PositionKeysOn(chord));
                if (others.Count > 0) lines.Add(key + " is also " + string.Join(", ", others) + ".");
            }
            row.Clash.text = string.Join("\n", lines);
            row.Clash.style.display = lines.Count > 0 ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
        }

        private static List<string> RowsOn(List<ChatBindRow> rows, KeyChord chord, ChatBindRow except)
        {
            var texts = new List<string>();
            foreach (var row in rows)
            {
                if (row == except || !ListContainsSpecEquivalent(row.Chords, chord.ToString())) continue;
                string text = (row.Text.value ?? "").Trim();
                texts.Add(text.Length > 0 ? text : "an empty row");
            }
            return texts;
        }

        /// <summary>What the game itself does on these keys, by the names in its own key settings.</summary>
        private static List<string> GameActionsOn(KeyChord chord)
        {
            var names = new List<string>();
            try
            {
                foreach (var bind in InputManager.KeyBinds)
                    if (UsesKeyOf(chord, bind.Value.ModifierPath, bind.Value.Path))
                        names.Add(bind.Key == "Debug 1" ? "DEBUG OVERLAY" : bind.Key.ToUpperInvariant());
                // These can't be changed in the game's settings, so they aren't in that list.
                foreach (var action in new[] { InputManager.QuickChat1Action, InputManager.QuickChat2Action, InputManager.QuickChat3Action,
                                               InputManager.QuickChat4Action, InputManager.QuickChat5Action })
                    if (action != null && action.bindings.Count > 0 && UsesKeyOf(chord, null, action.bindings[0].effectivePath))
                        names.Add(action.name.ToUpperInvariant());
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Could not read the game's keys: " + e.Message); }
            return names;
        }

        // Pressing the chord also presses this game bind. Ctrl, Shift and Alt only count when they are
        // the whole chord: by default they are SLIDE, SPRINT and STOP, and every Ctrl+key would clash.
        private static bool UsesKeyOf(KeyChord chord, string modifierPath, string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (!string.IsNullOrEmpty(modifierPath) && !HasKey(chord, modifierPath) && !HasModifier(chord, modifierPath)) return false;
            return HasKey(chord, path) || (chord.Keys.Length == 0 && HasModifier(chord, path));
        }

        private static bool HasKey(KeyChord chord, string path)
        {
            foreach (var key in chord.Keys)
            {
                string mine;
                if (TryGetInputPath(key, out mine) && string.Equals(mine, path, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static bool HasModifier(KeyChord chord, string path)
        {
            return (chord.Ctrl && path.EndsWith("ctrl", StringComparison.OrdinalIgnoreCase))
                || (chord.Shift && path.EndsWith("shift", StringComparison.OrdinalIgnoreCase))
                || (chord.Alt && path.EndsWith("alt", StringComparison.OrdinalIgnoreCase));
        }

        // ------------------------------------------------------------------ a row's parts

        /// <summary>The command / prefill text: the game's text field, without its panel, filling the cell.</summary>
        private static UITK.VisualElement MakeChatBindField(string text, Action<string> onChange, out UITK.TextField field)
        {
            var holder = GameUI.TextFieldInput(null, text, onChange, out field, null, false, "bare", "full");
            holder.style.flexGrow = 1;
            holder.style.flexShrink = 1;
            holder.style.marginRight = 8;
            return holder;
        }

        /// <summary>Rebind popup title: the text being bound, the way the game titles it with the action name.</summary>
        private static string BindTitle(string text, string fallback)
        {
            text = (text ?? "").Trim();
            return text.Length == 0 ? fallback : text.ToUpperInvariant();
        }

        private static UITK.VisualElement MakeChipsRoot()
        {
            var chipsRoot = new UITK.VisualElement();
            chipsRoot.style.flexDirection = UITK.FlexDirection.Row;
            chipsRoot.style.flexWrap = UITK.Wrap.Wrap;
            chipsRoot.style.alignItems = UITK.Align.Center;
            chipsRoot.style.flexGrow = 1;
            chipsRoot.style.flexShrink = 1;
            chipsRoot.style.minWidth = 0;
            return chipsRoot;
        }

        /// <summary>BIND, CLEAR (takes the row's keys off; left out when onClear is null), REMOVE.</summary>
        private static UITK.VisualElement MakeChatBindActions(Action onBind, Action onRemove, Action onClear = null)
        {
            var actions = GameUI.Row();
            actions.Add(GameUI.RowButton("BIND", onBind));
            if (onClear != null)
            {
                var clear = GameUI.RowButton("CLEAR", onClear);
                clear.style.marginLeft = 8;
                actions.Add(clear);
            }
            var remove = GameUI.RowButton("REMOVE", onRemove);
            remove.style.marginLeft = 8;
            actions.Add(remove);
            return actions;
        }

        private void AddChord(List<string> chords, string spec, UITK.VisualElement chipsRoot)
        {
            if (!SpecValid(spec)) return;
            if (ListContainsSpecEquivalent(chords, spec)) return;
            chords.Add(spec);
            RefreshChordChips(chords, chipsRoot);
        }

        private void RefreshChordChips(List<string> chords, UITK.VisualElement chipsRoot)
        {
            chipsRoot.Clear();
            foreach (string spec in chords) chipsRoot.Add(MakeChip(spec));
        }

        private static string JoinComma(List<string> list) => (list == null || list.Count == 0) ? "" : string.Join(", ", list);

        partial void RefreshPanelFields();

        /// <summary>Put the rows into the config. True if that changed anything.</summary>
        private bool TakeChatBinds()
        {
            var commands = new List<string>();
            foreach (var row in _cmdRows)
            {
                var cmd = (row.Text.value ?? "").Trim();
                if (cmd.Length == 0) continue;
                if (!cmd.StartsWith("/")) cmd = "/" + cmd;

                // Strip any :key suffix if user typed it in the text field
                // Keybinds should ONLY come from the BIND button, not typed text
                int colonIdx = cmd.LastIndexOf(':');
                if (colonIdx > 0 && colonIdx < cmd.Length - 1)
                {
                    // Check if everything after : is keybinds (single letters, Ctrl+X, etc)
                    var afterColon = cmd.Substring(colonIdx + 1).Trim();
                    bool looksLikeKeybinds = afterColon.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .All(k => k.Trim().Length <= 10 && !k.Contains(" ") && SpecValid(k));
                    if (looksLikeKeybinds) cmd = cmd.Substring(0, colonIdx).Trim();
                }

                // Without a key it is kept too, for one to be added later. A new row left as it was isn't.
                if (cmd != "/" || row.Chords.Count > 0) commands.Add(cmd + ":" + JoinComma(row.Chords));
            }

            var prefills = new List<string>();
            foreach (var row in _prefRows)
            {
                var text = row.Text.value ?? "";
                bool blank = text.Trim().Length == 0 || text.Trim() == "/";
                if (!text.EndsWith(" ")) text += " ";
                if (!blank || row.Chords.Count > 0) prefills.Add(text + "|" + JoinComma(row.Chords));
            }

            var quickChats = QuickChatsFromRows();
            bool changed = !commands.SequenceEqual(_cmd.extraCommands) || !prefills.SequenceEqual(_cmd.prefills)
                || !quickChats.SequenceEqual(_cmd.quickChats);
            _cmd.extraCommands = commands;
            _cmd.prefills = prefills;
            _cmd.quickChats = quickChats;
            return changed;
        }

        // However the panel is closed (ESC and a click beside it too), the commands and the
        // position settings are kept.
        private void SavePanelEdits()
        {
            if (!IsPanelOpen) return;
            bool changed = TakeChatBinds();
            changed |= TakePositionSettings();
            changed |= TakePositionKeys();
            if (changed) SaveConfigsAndRefresh();
        }

        private bool TryApplyFromPanel()
        {
            try
            {
                TakeChatBinds();
                TakePositionSettings();
                TakePositionKeys();
                return true;
            }
            catch (Exception e) { Debug.LogException(e); SafeEcho("Couldn't save your changes: " + e.Message); return false; }
        }

        /// <summary>Put the POSITIONS rows into the config. True if that changed anything.</summary>
        private bool TakePositionSettings()
        {
            string before = PositionSettingsText(_cmd.positionSettings);

            // Save position settings from rows.
            //
            // Value capture is defensive on purpose: numeric rows (slider + field
            // pair) read BOTH widgets and keep whichever parses as a float. A
            // historical bug let Minimap Vertical save as empty because the slider
            // sometimes reported 0 / NaN while the field showed the typed value
            // — the empty-string check below then dropped the entry entirely.
            _cmd.positionSettings.Clear();
            // Diagnostic logs gated — they spam Player.log on every panel
            // close otherwise. The DROPPED-row warning below stays
            // unconditional because it signals a real bug.
            bool dbg = _cmd.enableDebugLogging;
            if (dbg) Debug.Log($"[PPKB] Saving position settings - row count: {_posSettingRows.Count}");
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            foreach (var row in _posSettingRows.ToList())
            {
                var pos = row.position;
                var dropdownDisplay = row.settingDropdown?.value ?? "FOV";
                var st = StringToSettingType(dropdownDisplay);

                string val = "";
                if (row.valueDropdown != null)
                {
                    // Enum-style controls (Handedness): dropdown carries the value verbatim.
                    val = row.valueDropdown.value ?? "";
                }
                else
                {
                    // Numeric controls: read slider value, but fall back to the text
                    // field if the slider reports a value that diverges from what
                    // the user sees in the field (this happens when the field's
                    // typed value parsed but the slider's SetValueWithoutNotify
                    // didn't take, or vice-versa). Use the field whenever it parses
                    // and differs from the slider's stringified value.
                    float? sliderVal = null;
                    string sliderStr = null;
                    if (row.valueSlider != null)
                    {
                        sliderVal = row.valueSlider.value;
                        sliderStr = sliderVal.Value.ToString(inv);
                    }
                    string fieldStr = row.valueField?.value;
                    bool fieldParses = !string.IsNullOrEmpty(fieldStr)
                        && float.TryParse(fieldStr, System.Globalization.NumberStyles.Float, inv, out float fieldF);

                    if (sliderVal.HasValue && (!fieldParses || sliderStr == fieldStr))
                    {
                        val = sliderStr;
                    }
                    else if (fieldParses)
                    {
                        val = fieldStr;
                    }
                    else if (sliderVal.HasValue)
                    {
                        val = sliderStr;
                    }
                    else if (!string.IsNullOrEmpty(fieldStr))
                    {
                        val = fieldStr;
                    }
                }

                if (dbg)
                    Debug.Log($"[PPKB] Processing row: pos={pos}, dropdown=\"{dropdownDisplay}\", type={st}, " +
                              $"slider={(row.valueSlider != null ? row.valueSlider.value.ToString(inv) : "null")}, " +
                              $"field=\"{row.valueField?.value ?? "null"}\", picked=\"{val}\"");

                // Allow "0" explicitly — `string.IsNullOrEmpty("0")` is already false,
                // but the comment is here because Minimap Vertical's default value
                // IS "0" (top of screen) and we want it to round-trip.
                if (pos != HockeyPosition.None && !string.IsNullOrEmpty(val))
                {
                    _cmd.positionSettings.Add(new PositionSettingEntry
                    {
                        position = pos,
                        settingType = st,
                        value = val
                    });
                    if (dbg) Debug.Log($"[PPKB] Added position setting: {pos} {st} = {val}");
                }
                else
                {
                    // Unconditional — empty val means a row was created but lost
                    // its value somewhere (the historical Minimap Vertical bug).
                    // Keep this loud so silent regressions don't slip in again.
                    Debug.LogWarning($"[PPKB] DROPPED row: pos={pos}, type={st}, val=\"{val}\" " +
                                     $"(slider={row.valueSlider?.value.ToString(inv) ?? "null"}, " +
                                     $"field=\"{row.valueField?.value ?? "null"}\", " +
                                     $"dropdown=\"{row.valueDropdown?.value ?? "null"}\")");
                }
            }
            if (dbg) Debug.Log($"[PPKB] Total position settings to save: {_cmd.positionSettings.Count}");

            return PositionSettingsText(_cmd.positionSettings) != before;
        }

        private static string PositionSettingsText(List<PositionSettingEntry> entries)
        {
            if (entries == null) return string.Empty;
            return string.Join("\n", entries.Select(e => e.position + ":" + e.settingType + ":" + e.value).ToArray());
        }

        private void ResetToDefaultsUI()
        {
            _cmd = new CommandKeybindConfig
            {
                extraCommands = new List<string>(),
                prefills = new List<string>(),

                // Music starts from CommandKeybindConfig's own defaults
                // Customization settings
                enableDonor = false,
                enableColor = false,
                colorHex = "#FFFFFF",

                // Gameplay settings
                enableLiveLogging = true,
                quickChatOldKeyCleared = true,   // nothing old to take off: a 6 bound after this stays

                // Admin settings
                enableAdminSettings = false
            };
            ApplyMusicSettings();
            ApplyChatSettings();
            // The screen layout and the F5 stats go back to the game's own look at once too.
            ApplyHudSettings();
            ApplyArenaSettings();
            PuckCam.Line = _cmd.puckCamLine;
            Perf.LogLongFrames = _cmd.enableDebugLogging;
        }
    }
}
