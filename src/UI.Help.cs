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

        // SETTINGS tab, laid out like the game's SETTINGS window: a heading per group and one
        // game checkbox row (ToggleInput) per option.
        private void ShowSettingsTab()
        {
            if (_settingsSectionVE == null) _settingsSectionVE = new UITK.VisualElement();
            _settingsSectionVE.Clear();
            _settingsSectionVE.Add(GameUI.Section("GENERAL",
                GameUI.ToggleInput("LIVE LOGGING", _cmd.enableLiveLogging, on =>
                {
                    _cmd.enableLiveLogging = on;
                    Debug.Log($"[Settings] Live logging {(on ? "enabled" : "disabled")}");
                    SaveConfigsAndRefresh();
                })));
            _settingsSectionVE.Add(GameUI.Note("LIVE LOGGING writes the players you meet and your mute list to the game's log file, Player.log."));
            // Options without a place in their own tab go here: PLAYERS is all list.
            _settingsSectionVE.Add(GameUI.Section("PLAYERS",
                GameUI.ToggleInput("SHOW RECENT PLAYERS", _cmd.enableRecentPlayers, on =>
                {
                    _cmd.enableRecentPlayers = on;
                    SaveConfigsAndRefresh();
                    RefreshUI();
                })));
            _settingsSectionVE.Add(GameUI.Note("When this is off, the PLAYERS tab lists only the players you saved or blocked."));
            _settingsSectionVE.Add(GameUI.Section("TYPING IN CHAT",
                GameUI.ToggleInput("SUGGEST COMMANDS AND PLAYERS", _cmd.suggestCommands, on =>
                {
                    ChatPicker.SuggestCommands = _cmd.suggestCommands = on;
                    SaveConfigsAndRefresh();
                })));
            _settingsSectionVE.Add(GameUI.Note("Type / in chat to see the commands. After a command that needs a player, like /vk, the list shows the players. Picking one fills in their Steam ID, which works even for names with spaces."));
            _settingsSectionVE.Add(MakeMentionsSection());
            _settingsSectionVE.Add(GameUI.Note("Type @ in chat to pick a player or a team, or click a player on the scoreboard and choose MENTION."));
            var keys = GameUI.Table(false,
                GameUI.Column("Action", "PUCK CAM", grow: 1f), GameUI.Column("Keys", "", grow: 1f), GameUI.Column("Actions", "", fit: true));
            AddKeyRow(keys, "FOLLOW THE PUCK", _cmd.puckCamKeys);
            _settingsSectionVE.Add(keys);
            _settingsSectionVE.Add(GameUI.Note("Spectators and goalies can switch to a camera that follows the puck, like the jumbotron. Press the key again to switch back. As a goalie you only get it while the puck is in the other team's half, and you keep control of your player. Click a key to remove it."));
            // Music has its own options window in the MUSIC tab; this only leads there.
            var musicOptions = GameUI.Button("MUSIC OPTIONS", GoToMusicOptions);
            musicOptions.style.alignSelf = UITK.Align.FlexStart;
            _settingsSectionVE.Add(GameUI.Section("MUSIC", musicOptions));
            _settingsSectionVE.Add(GameUI.Note("The music settings live in the MUSIC tab, under OPTIONS."));
            _settingsSectionVE.Add(GameUI.Section("ADMIN",
                GameUI.ToggleInput("ENABLE MUTEMOD COMMANDS", _cmd.enableAdminSettings, enabled =>
                {
                    _cmd.enableAdminSettings = enabled;
                    SetAdminEnabled(enabled);
                    SaveConfigsAndRefresh();
                })));
            _settingsSectionVE.Add(GameUI.Note("MuteMod commands only work on servers that run MuteMod. For admin commands, right-click a player on the scoreboard."));
            _settingsSectionVE.Add(GameUI.Section("DEBUG",
                GameUI.ToggleInput("DEBUG LOGGING", _cmd.enableDebugLogging, on =>
                {
                    _cmd.enableDebugLogging = on;
                    SaveConfigsAndRefresh();
                })));
            _settingsSectionVE.Add(GameUI.Note("Writes more detail to Player.log, for tracking down problems."));
        }

        private UITK.VisualElement MakeMentionsSection()
        {
            float lastPlayed = 0f;
            UITK.Slider slider = null;
            UITK.IVisualElementScheduledItem save = null;
            return GameUI.Section("MENTIONS",
                GameUI.ToggleInput("@MENTIONS IN CHAT", _cmd.enableMentions, on =>
                {
                    Mentions.Enabled = _cmd.enableMentions = on;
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
                    if (save == null) save = slider.schedule.Execute(SaveConfigsAndRefresh);
                    save.ExecuteLater(500);
                    // To hear it while dragging, not on every step.
                    if (Time.realtimeSinceStartup - lastPlayed < 0.4f) return;
                    lastPlayed = Time.realtimeSinceStartup;
                    Mentions.PlaySound();
                }, out slider),
                GameUI.ToggleInput("INCLUDE @EVERYONE AND TEAMS", _cmd.mentionGroups, on =>
                {
                    Mentions.Groups = _cmd.mentionGroups = on;
                    SaveConfigsAndRefresh();
                }));
        }

        private void SetAdminEnabled(bool enabled)
        {
            // Admin panel automatically works when toggle is on - it checks KeybindRunner.AdminModeEnabled
            Debug.Log($"[KeybindRunner] Admin mode {(enabled ? "enabled" : "disabled")} - right-click scoreboard players to use admin menu");
        }
    }
}
