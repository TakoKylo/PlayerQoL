// KeybindRunner.UI.Settings.cs
using System;
using UnityEngine;
using UITK = UnityEngine.UIElements;
using UnityEngine.UIElements;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        // ---------- helpers ----------

        // Dark-gray pill button with white text and white-on-black hover. Used for dialog
        // buttons elsewhere, and as the fallback when the game's own button template is missing.
        internal static void StyleConfigButton(UITK.Button button)
        {
            if (button == null) return;
            button.style.backgroundColor = new StyleColor(new Color(0.25f, 0.25f, 0.25f));
            button.style.color = Color.white;
            button.style.unityTextAlign = TextAnchor.MiddleCenter;
            button.style.fontSize = 16;
            button.style.paddingTop = 6;
            button.style.paddingBottom = 6;
            button.style.paddingLeft = 14;
            button.style.paddingRight = 14;
            button.style.borderTopWidth = 0;
            button.style.borderBottomWidth = 0;
            button.style.borderLeftWidth = 0;
            button.style.borderRightWidth = 0;
            button.RegisterCallback<UITK.MouseEnterEvent>(_ =>
            {
                button.style.backgroundColor = Color.white;
                button.style.color = Color.black;
            });
            button.RegisterCallback<UITK.MouseLeaveEvent>(_ =>
            {
                button.style.backgroundColor = new StyleColor(new Color(0.25f, 0.25f, 0.25f));
                button.style.color = Color.white;
            });
        }

        // SETTINGS tab, laid out like the game's SETTINGS window: a heading per group and one game
        // row per option. Grouped by what they change: the screen, the F5 stats, chat, the puck cam,
        // music, admin, then the logs.
        // Saves after a slider is dragged wait a moment, on _settingsSectionVE: it stays in the
        // panel when this tab is built again (on opening the panel or the tab), the sliders don't.
        private void ShowSettingsTab()
        {
            if (_settingsSectionVE == null) _settingsSectionVE = new UITK.VisualElement();
            _settingsSectionVE.Clear();

            _settingsSectionVE.Add(MakeScreenSection());
            _settingsSectionVE.Add(GameUI.Note("UI WIDTH is for ultrawide screens: the game's HUD and menus stay in the middle of the screen, in this share of its width. FIT 16:9 works it out for your screen, about 75% on 21:9 and 50% on 32:9. Names over players and dimmed backgrounds still use the whole screen. The music player slides in from the side of its corner."));

            _settingsSectionVE.Add(MakeStatsSection());
            _settingsSectionVE.Add(GameUI.Note("Press " + HudLayout.StatsKey + " in game to switch the stats between off, simple and advanced, or pick one under SHOW. FPS AND PING ONLY turns the simple stats into one small line."));

            _settingsSectionVE.Add(MakeChatSection());
            _settingsSectionVE.Add(GameUI.Note("Type / in chat to see the commands. After a command that needs a player, like /vk, the list shows the players, and picking one fills in their Steam ID (that works even for names with spaces). Type @ to mention a player or a team, or click a player on the scoreboard and choose MENTION."));

            var keys = GameUI.Table(false,
                GameUI.Column("Action", "PUCK CAM", grow: 1f), GameUI.Column("Keys", "", grow: 1f), GameUI.Column("Actions", "", fit: true));
            AddKeyRow(keys, "FOLLOW THE PUCK", _cmd.puckCamKeys);
            _settingsSectionVE.Add(keys);
            _settingsSectionVE.Add(GameUI.Note("Spectators and goalies can switch to a camera that follows the puck, like the jumbotron. Press the key again to switch back. As a goalie you only get it while the puck is in the other team's half, and you keep control of your player. Click a key to remove it."));

            // Music has its own options window in the MUSIC tab; this only leads there.
            var musicOptions = GameUI.Button("MUSIC OPTIONS", GoToMusicOptions);
            musicOptions.style.alignSelf = UITK.Align.FlexStart;
            _settingsSectionVE.Add(GameUI.Section("MUSIC", musicOptions));
            _settingsSectionVE.Add(GameUI.Note("The other music settings are in the MUSIC tab, under OPTIONS. The music player's corner is under SCREEN LAYOUT."));

            _settingsSectionVE.Add(GameUI.Section("ADMIN",
                GameUI.ToggleInput("ENABLE MUTEMOD COMMANDS", _cmd.enableAdminSettings, enabled =>
                {
                    _cmd.enableAdminSettings = enabled;
                    SetAdminEnabled(enabled);
                    SaveConfigsAndRefresh();
                })));
            _settingsSectionVE.Add(GameUI.Note("MuteMod commands only work on servers that run MuteMod. For admin commands, right-click a player on the scoreboard."));

            _settingsSectionVE.Add(GameUI.Section("LOGS",
                GameUI.ToggleInput("LIVE LOGGING", _cmd.enableLiveLogging, on =>
                {
                    _cmd.enableLiveLogging = on;
                    Debug.Log($"[Settings] Live logging {(on ? "enabled" : "disabled")}");
                    SaveConfigsAndRefresh();
                }),
                GameUI.ToggleInput("DEBUG LOGGING", _cmd.enableDebugLogging, on =>
                {
                    Perf.LogLongFrames = _cmd.enableDebugLogging = on;
                    SaveConfigsAndRefresh();
                })));
            _settingsSectionVE.Add(GameUI.Note("Both write to the game's log file, Player.log. LIVE LOGGING records the players you meet and your mute list. DEBUG LOGGING adds more detail for tracking down problems, including every stutter (a frame over 50 ms) and how much of it was this mod."));
        }

        // In DebugMode's order (Off, Simple, Advanced), and ScreenCorner's.
        private static readonly System.Collections.Generic.List<string> StatsModeChoices =
            new System.Collections.Generic.List<string> { "OFF", "SIMPLE", "ADVANCED" };
        private static readonly System.Collections.Generic.List<string> CornerChoices =
            new System.Collections.Generic.List<string> { "BOTTOM RIGHT", "BOTTOM LEFT", "TOP RIGHT", "TOP LEFT" };

        private static string CornerName(ScreenCorner corner)
        {
            return CornerChoices[Mathf.Clamp((int)corner, 0, CornerChoices.Count - 1)];
        }

        // Where the game's UI sits: UI WIDTH for ultrawide screens, and the music player's corner.
        private UITK.VisualElement MakeScreenSection()
        {
            UITK.Slider width = null;
            UITK.DropdownField musicCorner;
            UITK.IVisualElementScheduledItem save = null;
            var slider = GameUI.SliderInput("UI WIDTH (%)", HudLayout.MinUiWidth, 100f, _cmd.uiWidthPercent, 0, v =>
            {
                HudLayout.UiWidth = _cmd.uiWidthPercent = v;
                // This panel moves too: not until the slider is let go, or it runs from the pointer.
                HudLayout.HoldLayersWhileDragging();
                HudLayout.Changed();
                // Saved when the dragging is over.
                if (save == null) save = _settingsSectionVE.schedule.Execute(SaveConfigsAndRefresh);
                save.ExecuteLater(500);
            }, out width);
            var buttons = GameUI.Row();
            buttons.Add(GameUI.Button("FIT 16:9", () => width.value = HudLayout.Fit16By9()));
            var full = GameUI.Button("FULL WIDTH", () => width.value = 100f);
            full.style.marginLeft = 8;
            buttons.Add(full);
            var corner = GameUI.DropdownInput("MUSIC PLAYER", CornerChoices, CornerName(_cmd.musicCorner), v =>
            {
                int i = CornerChoices.IndexOf(v);
                if (i < 0) return;
                HudLayout.MusicCorner = _cmd.musicCorner = (ScreenCorner)i;
                HudLayout.Changed();
                SaveConfigsAndRefresh();
            }, out musicCorner);
            return GameUI.Section("SCREEN LAYOUT", slider, buttons, corner);
        }

        // The game's F5 stats: show them from here, and where and how they sit.
        private UITK.VisualElement MakeStatsSection()
        {
            UITK.DropdownField modeField, cornerField;
            UITK.Slider opacity = null, background = null;
            UITK.IVisualElementScheduledItem save = null;
            Action saveLater = () =>
            {
                // Saved when the dragging is over.
                if (save == null) save = _settingsSectionVE.schedule.Execute(SaveConfigsAndRefresh);
                save.ExecuteLater(500);
            };

            var rows = new System.Collections.Generic.List<UITK.VisualElement>();
            int mode = (int)HudLayout.StatsMode;
            if (HudLayout.CanShowStats && mode >= 0 && mode < StatsModeChoices.Count)
            {
                rows.Add(GameUI.DropdownInput("SHOW", StatsModeChoices, StatsModeChoices[mode], v =>
                {
                    int i = StatsModeChoices.IndexOf(v);
                    if (i >= 0) HudLayout.SetStatsMode((DebugMode)i);
                }, out modeField));
                // F5 still works with the panel open; follow it. This runs while the row is in the
                // panel, also with the panel closed, until the tab is built again (a cheap check).
                var field = modeField;
                field.schedule.Execute(() =>
                {
                    int now = (int)HudLayout.StatsMode;
                    if (now >= 0 && now < StatsModeChoices.Count && field.value != StatsModeChoices[now])
                        field.SetValueWithoutNotify(StatsModeChoices[now]);
                }).Every(250);
            }
            rows.Add(GameUI.DropdownInput("CORNER", CornerChoices, CornerName(_cmd.statsCorner), v =>
            {
                int i = CornerChoices.IndexOf(v);
                if (i < 0) return;
                HudLayout.Corner = _cmd.statsCorner = (ScreenCorner)i;
                HudLayout.Changed();
                SaveConfigsAndRefresh();
            }, out cornerField));
            rows.Add(GameUI.ToggleInput("FPS AND PING ONLY", _cmd.statsFpsPingOnly, on =>
            {
                HudLayout.FpsPingOnly = _cmd.statsFpsPingOnly = on;
                HudLayout.Changed();
                SaveConfigsAndRefresh();
            }));
            rows.Add(GameUI.ToggleInput("MENU JOIN / HOST PANEL", _cmd.statsServerPanel, on =>
            {
                HudLayout.ServerPanel = _cmd.statsServerPanel = on;
                HudLayout.Changed();
                SaveConfigsAndRefresh();
            }));
            rows.Add(GameUI.SliderInput("OPACITY", 0.1f, 1f, _cmd.statsOpacity, 2, v =>
            {
                HudLayout.Opacity = _cmd.statsOpacity = v;
                HudLayout.Changed();
                saveLater();
            }, out opacity));
            rows.Add(GameUI.SliderInput("BACKGROUND OPACITY", 0f, 1f, _cmd.statsBackgroundOpacity, 2, v =>
            {
                HudLayout.Background = _cmd.statsBackgroundOpacity = v;
                HudLayout.Changed();
                saveLater();
            }, out background));
            return GameUI.Section("STATS OVERLAY (" + HudLayout.StatsKey + ")", rows.ToArray());
        }

        // Typing in chat (the / and @ lists) and @mentions, in one group.
        private UITK.VisualElement MakeChatSection()
        {
            float lastPlayed = 0f;
            UITK.Slider slider = null;
            UITK.IVisualElementScheduledItem save = null;
            return GameUI.Section("CHAT",
                GameUI.ToggleInput("SUGGEST COMMANDS AND PLAYERS", _cmd.suggestCommands, on =>
                {
                    ChatPicker.SuggestCommands = _cmd.suggestCommands = on;
                    SaveConfigsAndRefresh();
                }),
                GameUI.ToggleInput("@MENTIONS IN CHAT", _cmd.enableMentions, on =>
                {
                    Mentions.Enabled = _cmd.enableMentions = on;
                    SaveConfigsAndRefresh();
                }),
                GameUI.ToggleInput("INCLUDE @EVERYONE AND TEAMS", _cmd.mentionGroups, on =>
                {
                    Mentions.Groups = _cmd.mentionGroups = on;
                    SaveConfigsAndRefresh();
                }),
                GameUI.ToggleInput("MENTION SOUND", _cmd.mentionSound, on =>
                {
                    Mentions.SoundOn = _cmd.mentionSound = on;
                    if (on) Mentions.PlaySound();
                    SaveConfigsAndRefresh();
                }),
                GameUI.SliderInput("MENTION VOLUME", 0f, 1f, _cmd.mentionVolume, 2, v =>
                {
                    Mentions.Volume = _cmd.mentionVolume = v;
                    // Saved when the dragging is over.
                    if (save == null) save = _settingsSectionVE.schedule.Execute(SaveConfigsAndRefresh);
                    save.ExecuteLater(500);
                    // To hear it while dragging, not on every step.
                    if (Time.realtimeSinceStartup - lastPlayed < 0.4f) return;
                    lastPlayed = Time.realtimeSinceStartup;
                    Mentions.PlaySound();
                }, out slider));
        }

        private void SetAdminEnabled(bool enabled)
        {
            // Admin panel automatically works when toggle is on - it checks KeybindRunner.AdminModeEnabled
            Debug.Log($"[KeybindRunner] Admin mode {(enabled ? "enabled" : "disabled")} - right-click scoreboard players to use admin menu");
        }
    }
}
