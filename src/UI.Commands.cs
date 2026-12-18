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
        private class CmdRow { public UITK.TextField text; public List<string> chords = new List<string>(); public UITK.VisualElement chips; public UITK.VisualElement row; }
        private class PrefRow { public UITK.TextField text; public List<string> chords = new List<string>(); public UITK.VisualElement chips; public UITK.VisualElement row; }

        private readonly List<CmdRow> _cmdRows = new List<CmdRow>();
        private readonly List<PrefRow> _prefRows = new List<PrefRow>();

        // Both lists are game tables (like MATCH HISTORY): the column header names the list.
        private PUI.Table _cmdTable;
        private PUI.Table _prefTable;

        private UITK.VisualElement MakeCommandsTable()
        {
            var wrap = new UITK.VisualElement();
            wrap.Add(GameUI.Note("Extra commands are sent to chat when you press their keys. Prefills open chat with the text already typed in."));

            _cmdTable = MakeChatBindTable("EXTRA COMMANDS");
            wrap.Add(_cmdTable);
            var addCmd = GameUI.Button("ADD COMMAND", () => AddCommandRow("/", new List<string>()));
            addCmd.style.alignSelf = UITK.Align.FlexStart;
            addCmd.style.marginTop = 8;
            addCmd.style.marginBottom = 22;
            wrap.Add(addCmd);

            _prefTable = MakeChatBindTable("PREFILLS");
            wrap.Add(_prefTable);
            var addPref = GameUI.Button("ADD PREFILL", () => AddPrefillRow("/", new List<string>()));
            addPref.style.alignSelf = UITK.Align.FlexStart;
            addPref.style.marginTop = 8;
            addPref.style.marginBottom = 22;
            wrap.Add(addPref);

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
                    AddCommandRow(cc, specs);
            }

            for (int i = 0; i < _cmd.prefills.Count; i++)
            {
                if (ParsePrefillEntryMulti(_cmd.prefills[i], out var txt, out var specs))
                    AddPrefillRow(txt, specs);
            }
        }

        private void AddPrefillRow(string text, List<string> chordSpecs)
        {
            if (_prefTable == null) return;
            var model = new PrefRow { chords = new List<string>(chordSpecs ?? new List<string>()) };
            UITK.VisualElement row = null;

            UITK.TextField field;
            var left = MakeChatBindField(text, out field);
            var chipsRoot = MakeChipsRoot();
            var actions = MakeChatBindActions(
                () => StartChordCapture(BindTitle(field.value, "BIND PREFILL"), spec => AddChord(model.chords, spec, chipsRoot)),
                () => { GameUI.RemoveRow(_prefTable, row); _prefRows.Remove(model); });

            model.chips = chipsRoot;
            RefreshChordChips(model.chords, chipsRoot);

            row = GameUI.AddRow(_prefTable, left, chipsRoot, actions);
            model.text = field; model.row = row;
            _prefRows.Add(model);
        }

        private void AddCommandRow(string cmd, List<string> chordSpecs)
        {
            if (_cmdTable == null) return;
            var model = new CmdRow { chords = new List<string>(chordSpecs ?? new List<string>()) };
            UITK.VisualElement row = null;

            UITK.TextField field;
            var left = MakeChatBindField(cmd, out field);
            var chipsRoot = MakeChipsRoot();
            var actions = MakeChatBindActions(
                () => StartChordCapture(BindTitle(field.value, "BIND COMMAND"), spec => AddChord(model.chords, spec, chipsRoot)),
                () => { GameUI.RemoveRow(_cmdTable, row); _cmdRows.Remove(model); });

            model.chips = chipsRoot;
            RefreshChordChips(model.chords, chipsRoot);

            row = GameUI.AddRow(_cmdTable, left, chipsRoot, actions);
            model.text = field; model.row = row;
            _cmdRows.Add(model);
        }

        /// <summary>The command / prefill text: the game's text field, without its panel, filling the cell.</summary>
        private static UITK.VisualElement MakeChatBindField(string text, out UITK.TextField field)
        {
            var holder = GameUI.TextFieldInput(null, text, null, out field, null, false, "bare", "full");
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

        private static UITK.VisualElement MakeChatBindActions(Action onBind, Action onRemove)
        {
            var actions = GameUI.Row();
            var bind = GameUI.RowButton("BIND", onBind);
            var remove = GameUI.RowButton("REMOVE", onRemove);
            remove.style.marginLeft = 8;
            actions.Add(bind);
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
            for (int i = 0; i < chords.Count; i++)
            {
                var idx = i;
                chipsRoot.Add(MakeChip(chords[i], () =>
                {
                    if (idx >= 0 && idx < chords.Count)
                    {
                        chords.RemoveAt(idx);
                        RefreshChordChips(chords, chipsRoot);
                    }
                }));
            }
        }

        private static string JoinComma(List<string> list) => (list == null || list.Count == 0) ? "" : string.Join(", ", list);

        partial void RefreshPanelFields();

        private bool TryApplyFromPanel()
        {
            try
            {
                _cmd.extraCommands = new List<string>();
                foreach (var row in _cmdRows.ToList())
                {
                    var cmd = row.text?.value?.Trim();
                    if (string.IsNullOrEmpty(cmd)) continue;
                    if (!cmd.StartsWith("/")) cmd = "/" + cmd.TrimStart('/');
                    
                    // Strip any :key suffix if user typed it in the text field
                    // Keybinds should ONLY come from the BIND button, not typed text
                    int colonIdx = cmd.LastIndexOf(':');
                    if (colonIdx > 0 && colonIdx < cmd.Length - 1)
                    {
                        // Check if everything after : looks like keybinds (single letters, Ctrl+X, etc)
                        var afterColon = cmd.Substring(colonIdx + 1).Trim();
                        bool looksLikeKeybinds = afterColon.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .All(k => k.Trim().Length <= 10 && !k.Contains(" "));
                        if (looksLikeKeybinds)
                        {
                            cmd = cmd.Substring(0, colonIdx).Trim();
                        }
                    }
                    
                    var csv = JoinComma(row.chords);
                    if (!string.IsNullOrEmpty(csv)) _cmd.extraCommands.Add(cmd + ":" + csv);
                }

                _cmd.prefills = new List<string>();
                foreach (var row in _prefRows.ToList())
                {
                    var text = (row.text?.value ?? "");
                    if (!text.EndsWith(" ")) text += " ";
                    var csv = JoinComma(row.chords);
                    if (!string.IsNullOrEmpty(csv)) _cmd.prefills.Add(text + "|" + csv);
                }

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

                return true;
            }
            catch (Exception e) { Debug.LogException(e); SafeEcho("Error applying UI changes: " + e.Message); return false; }
        }

        private void ResetToDefaultsUI()
        {
            _cmd = new CommandKeybindConfig
            {
                extraCommands = new List<string>(),
                prefills = new List<string>(),

                // Customization settings
                enableDonor = false,
                enableColor = false,
                colorHex = "#FFFFFF",

                // Gameplay settings
                enableRecentPlayers = true,
                enableLiveLogging = true,
                enableMusicControls = true,
                pauseGameMusicDuringPlay = true,
                pauseMyMusicDuringPlay = false,
                switchToMyMusic = true,
                gameMusicWhenMinePaused = false,
                songPopupsInMatches = true,

                // Admin settings
                enableAdminSettings = false
            };
            ApplyMusicSettings();
        }
    }
}
