// KeybindRunner.UI.Settings.cs
using System;
using System.Collections.Generic;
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
        // row per option. Grouped by what they change: the screen, the HUD's look, the arena, the F5 stats, chat, the puck cam,
        // music, admin, then the logs.
        // Saves after a slider is dragged wait a moment, on _settingsSectionVE: it stays in the
        // panel when this tab is built again (on opening the panel or the tab), the sliders don't.
        private void ShowSettingsTab()
        {
            if (_settingsSectionVE == null) _settingsSectionVE = new UITK.VisualElement();
            _settingsSectionVE.Clear();

            _settingsSectionVE.Add(MakeScreenSection());
            _settingsSectionVE.Add(GameUI.Note("UI WIDTH is for ultrawide screens. It keeps the game's HUD and menus in the middle of the screen, using this much of its width. FIT 16:9 sets the right width for your screen, about 75% on 21:9 and 50% on 32:9. Names over players and dimmed backgrounds still cover the whole screen. The music player stays in the middle area, in the corner you pick in MUSIC > OPTIONS."));

            _settingsSectionVE.Add(GameUI.Section("OLD HUD LOOK",
                GameUI.DropdownInput("OLD HUD", RetroLookChoices, RetroLookChoices[Mathf.Clamp((int)_cmd.retroLook, 0, RetroLookChoices.Count - 1)], v =>
                {
                    int i = RetroLookChoices.IndexOf(v);
                    if (i < 0) return;
                    RetroHud.Look = _cmd.retroLook = (RetroLook)i;
                    SaveConfigsAndRefresh();
                }, out _)));
            _settingsSectionVE.Add(GameUI.Note("Brings back the look the game had before the B323 update. SCOREBUG changes the score, clock and period at the top: the old font, sizes and colors, with the shadows behind the numbers. FULL RETRO also changes the chat, your speed and stamina, the goal messages and the Tab scoreboard. Only you see it. With Stats Tooltip UI, FULL RETRO replaces its scoreboard look and keeps its stat cards, and SCOREBUG leaves its scoreboard as it is."));

            _settingsSectionVE.Add(GameUI.Section("ARENA",
                GameUI.ToggleInput("HIDE THE ARENA", _cmd.hideArena, on =>
                {
                    ArenaHider.On = _cmd.hideArena = on;
                    ArenaHider.Changed();
                    SaveConfigsAndRefresh();
                })));
            _settingsSectionVE.Add(GameUI.Note("Hides everything outside the boards: the building, the crowd and seats, the banners, scoreboards and speakers, and arenas from scenery mods. The ice, boards, glass and nets stay. It can also raise your frame rate. Only you see it, and turning it off brings everything straight back."));

            _settingsSectionVE.Add(MakeStatsSection());
            _settingsSectionVE.Add(GameUI.Note("Press " + HudLayout.StatsKey + " in game to switch the stats between off, simple and advanced, or pick one under SHOW. FPS AND PING shows the simple stats as one small line, and " + HudLayout.StatsKey + " keeps that style. Every TEXT COLOR except GAME is high contrast: the text is fully bright with a dark outline, so it's easier to read over the ice."));

            _settingsSectionVE.Add(MakeChatSection());
            _settingsSectionVE.Add(GameUI.Note("Type / in chat to see the commands. After a command that needs a player, like /vk, the list shows the players, and picking one fills in their Steam ID (that works even for names with spaces). Type @ to mention a player or a team, or click a player on the scoreboard and choose MENTION. With the Ponce Arena mod on, the scoreboard opens that mod's menus instead."));

            var keys = GameUI.Table(false,
                GameUI.Column("Action", "PUCK CAM", grow: 1f), GameUI.Column("Keys", "", grow: 1f), GameUI.Column("Actions", "", fit: true));
            AddKeyRow(keys, "FOLLOW THE PUCK", _cmd.puckCamKeys);
            _settingsSectionVE.Add(keys);
            var line = GameUI.DropdownInput("GOALIE: ONLY PAST", PuckCamLineChoices, PuckCamLineChoices[Mathf.Clamp((int)_cmd.puckCamLine, 0, 2)], v =>
            {
                int i = PuckCamLineChoices.IndexOf(v);
                if (i < 0) return;
                PuckCam.Line = _cmd.puckCamLine = (PuckCamLine)i;
                SaveConfigsAndRefresh();
            }, out _);
            line.style.marginTop = 8f;
            _settingsSectionVE.Add(line);
            _settingsSectionVE.Add(GameUI.Note("Spectators and goalies can switch to a camera that follows the puck, like the jumbotron. Press the key again to switch back. As a goalie you keep control of your player, and you get your own view back when the puck comes your way: RED LINE shows the puck cam while the puck is in the other team's half, BLUE LINE only while it is in the offensive zone, and OFF all the time."));

            // Music has its own options window in the MUSIC tab; this only leads there.
            var musicOptions = GameUI.Button("MUSIC OPTIONS", GoToMusicOptions);
            musicOptions.style.alignSelf = UITK.Align.FlexStart;
            _settingsSectionVE.Add(GameUI.Section("MUSIC", musicOptions));
            _settingsSectionVE.Add(GameUI.Note("All the music settings, including the music player's corner, are in the MUSIC tab under OPTIONS."));

            _settingsSectionVE.Add(GameUI.Section("ADMIN",
                GameUI.ToggleInput("ENABLE MUTEMOD COMMANDS", _cmd.enableAdminSettings, enabled =>
                {
                    _cmd.enableAdminSettings = enabled;
                    SetAdminEnabled(enabled);
                    SaveConfigsAndRefresh();
                })));
            _settingsSectionVE.Add(GameUI.Note("MuteMod commands only work on servers that run MuteMod. For admin commands, right-click a player on the scoreboard. With the Ponce Arena mod on, the scoreboard opens that mod's menus instead."));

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
            _settingsSectionVE.Add(GameUI.Note("Both write to the game's log file, Player.log. LIVE LOGGING records the players you meet and your mute list. DEBUG LOGGING adds more detail for tracking down problems, including every stutter (a frame over 50 ms) and how much of each one came from this mod."));

            _settingsSectionVE.Add(MakeContributors());
        }

        // In the order of RetroLook.
        private static readonly List<string> RetroLookChoices = new List<string> { "OFF", "SCOREBUG", "FULL RETRO" };

        // In the order of PuckCamLine.
        private static readonly List<string> PuckCamLineChoices = new List<string> { "OFF", "RED LINE", "BLUE LINE" };

        // ---------- contributors ----------

        // Steam name and SteamID64, from their profile links (steamcommunity.com/id/Amikiir,
        // /id/_vyth_, /id/oomtm450). The ID keeps working when someone renames their custom link.
        private static readonly string[][] Contributors =
        {
            new[] { "Amikiir", "76561198067045734" },
            new[] { "_Vyth_", "76561198120665103" },
            new[] { "oomtm450", "76561198025378067" },
        };

        // Last in SETTINGS: a game table like PUCK CAM's, one row per person.
        private UITK.VisualElement MakeContributors()
        {
            var table = GameUI.Table(false,
                GameUI.Column("Name", "CONTRIBUTORS", grow: 1f),
                GameUI.Column("Actions", "", fit: true));
            foreach (var person in Contributors)
            {
                string steamId = person[1];
                GameUI.AddRow(table, new UITK.Label(person[0]), GameUI.RowButton("STEAM PROFILE", () => OpenContributor(steamId)));
            }
            table.style.marginBottom = 16;
            return table;
        }

        // In the Steam overlay, like STEAM PROFILE in PLAYERS; in the browser when the overlay is off.
        private static void OpenContributor(string steamId)
        {
            try
            {
                if (SteamIntegrationManager.IsOverlayEnabled) SteamIntegrationManager.OpenOverlayToUser(steamId);
                else Application.OpenURL("https://steamcommunity.com/profiles/" + steamId);
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Could not open the Steam profile: " + e.Message); }
        }

        // SHOW: the game's DebugMode (Off, Simple, Advanced), with Simple as one line or as the box.
        private static readonly System.Collections.Generic.List<string> StatsModeChoices =
            new System.Collections.Generic.List<string> { "OFF", "FPS AND PING", "SIMPLE", "ADVANCED" };

        private string StatsShowName()
        {
            switch (HudLayout.StatsMode)
            {
                case DebugMode.Simple: return StatsModeChoices[_cmd.statsFpsPingOnly ? 1 : 2];
                case DebugMode.Advanced: return StatsModeChoices[3];
                default: return StatsModeChoices[0];
            }
        }

        private void SetFpsPingOnly(bool on)
        {
            if (_cmd.statsFpsPingOnly == on) return;
            HudLayout.FpsPingOnly = _cmd.statsFpsPingOnly = on;
            HudLayout.Changed();
            SaveConfigsAndRefresh();
        }

        // In StatsTextColor's order.
        private static readonly System.Collections.Generic.List<string> StatsColorChoices =
            new System.Collections.Generic.List<string> { "GAME", "WHITE", "YELLOW", "GREEN", "CYAN" };
        // In ScreenCorner's order.
        internal static readonly System.Collections.Generic.List<string> CornerChoices =
            new System.Collections.Generic.List<string> { "BOTTOM RIGHT", "BOTTOM LEFT", "TOP RIGHT", "TOP LEFT" };

        private static string CornerName(ScreenCorner corner)
        {
            return CornerChoices[Mathf.Clamp((int)corner, 0, CornerChoices.Count - 1)];
        }

        // Where the game's UI sits: UI WIDTH for ultrawide screens.
        private UITK.VisualElement MakeScreenSection()
        {
            UITK.Slider width = null;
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
            return GameUI.Section("SCREEN LAYOUT", slider, buttons);
        }

        // Where the music player sits on the screen; in MUSIC > OPTIONS.
        private UITK.VisualElement MakeMusicCornerRow()
        {
            return GameUI.DropdownInput("CORNER", CornerChoices, CornerName(_cmd.musicCorner), v =>
            {
                int i = CornerChoices.IndexOf(v);
                if (i < 0) return;
                HudLayout.MusicCorner = _cmd.musicCorner = (ScreenCorner)i;
                HudLayout.Changed();
                SaveConfigsAndRefresh();
            }, out _);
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
            if (HudLayout.CanShowStats)
            {
                // One choice for what shows: FPS AND PING is the game's simple stats as one line,
                // so it can't be picked together with SIMPLE.
                rows.Add(GameUI.DropdownInput("SHOW", StatsModeChoices, StatsShowName(), v =>
                {
                    switch (StatsModeChoices.IndexOf(v))
                    {
                        case 0: HudLayout.SetStatsMode(DebugMode.Off); break;
                        case 1: SetFpsPingOnly(true); HudLayout.SetStatsMode(DebugMode.Simple); break;
                        case 2: SetFpsPingOnly(false); HudLayout.SetStatsMode(DebugMode.Simple); break;
                        case 3: HudLayout.SetStatsMode(DebugMode.Advanced); break;
                    }
                }, out modeField));
                // F5 still works with the panel open; follow it. This runs while the row is in the
                // panel, also with the panel closed, until the tab is built again (a cheap check).
                var field = modeField;
                field.schedule.Execute(() =>
                {
                    string now = StatsShowName();
                    if (field.value != now) field.SetValueWithoutNotify(now);
                }).Every(250);
            }
            else
            {
                // Without SHOW (the game changed), the one-line choice still needs a place.
                rows.Add(GameUI.ToggleInput("FPS AND PING ONLY", _cmd.statsFpsPingOnly, SetFpsPingOnly));
            }
            rows.Add(GameUI.DropdownInput("CORNER", CornerChoices, CornerName(_cmd.statsCorner), v =>
            {
                int i = CornerChoices.IndexOf(v);
                if (i < 0) return;
                HudLayout.Corner = _cmd.statsCorner = (ScreenCorner)i;
                HudLayout.Changed();
                SaveConfigsAndRefresh();
            }, out cornerField));
            int color = Mathf.Clamp((int)_cmd.statsTextColor, 0, StatsColorChoices.Count - 1);
            rows.Add(GameUI.DropdownInput("TEXT COLOR", StatsColorChoices, StatsColorChoices[color], v =>
            {
                int i = StatsColorChoices.IndexOf(v);
                if (i < 0) return;
                HudLayout.TextColor = _cmd.statsTextColor = (StatsTextColor)i;
                HudLayout.Changed();
                SaveConfigsAndRefresh();
            }, out _));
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
            UITK.VisualElement sound = null, volume = null;
            // One choice: off, or what counts as mentioning you. @everyone and teams can't count
            // with mentions off, so they aren't a toggle of their own.
            var mentions = GameUI.DropdownInput("@MENTIONS", MentionChoices, MentionName(), v =>
            {
                int i = MentionChoices.IndexOf(v);
                if (i < 0) return;
                Mentions.Enabled = _cmd.enableMentions = i > 0;
                if (i > 0) Mentions.Groups = _cmd.mentionGroups = i == 2;
                sound.SetEnabled(i > 0);
                volume.SetEnabled(i > 0);
                SaveConfigsAndRefresh();
            }, out _);
            sound = GameUI.ToggleInput("MENTION SOUND", _cmd.mentionSound, on =>
            {
                Mentions.SoundOn = _cmd.mentionSound = on;
                if (on) Mentions.PlaySound();
                SaveConfigsAndRefresh();
            });
            volume = GameUI.SliderInput("MENTION VOLUME", 0f, 1f, _cmd.mentionVolume, 2, v =>
            {
                Mentions.Volume = _cmd.mentionVolume = v;
                // Saved when the dragging is over.
                if (save == null) save = _settingsSectionVE.schedule.Execute(SaveConfigsAndRefresh);
                save.ExecuteLater(500);
                // To hear it while dragging, not on every step.
                if (Time.realtimeSinceStartup - lastPlayed < 0.4f) return;
                lastPlayed = Time.realtimeSinceStartup;
                Mentions.PlaySound();
            }, out slider);
            sound.SetEnabled(_cmd.enableMentions);
            volume.SetEnabled(_cmd.enableMentions);
            return GameUI.Section("CHAT",
                GameUI.ToggleInput("SUGGEST COMMANDS AND PLAYERS", _cmd.suggestCommands, on =>
                {
                    ChatPicker.SuggestCommands = _cmd.suggestCommands = on;
                    SaveConfigsAndRefresh();
                }),
                mentions, sound, volume);
        }

        // @MENTIONS: off, your name only, or your name, @everyone and the teams (@red, @blue, ...).
        private static readonly System.Collections.Generic.List<string> MentionChoices =
            new System.Collections.Generic.List<string> { "OFF", "MY NAME", "NAME, TEAMS, @EVERYONE" };

        private string MentionName()
        {
            return MentionChoices[!_cmd.enableMentions ? 0 : _cmd.mentionGroups ? 2 : 1];
        }

        private void SetAdminEnabled(bool enabled)
        {
            // Admin panel automatically works when toggle is on - it checks KeybindRunner.AdminModeEnabled
            Debug.Log($"[KeybindRunner] Admin mode {(enabled ? "enabled" : "disabled")} - right-click scoreboard players to use admin menu");
        }
    }
}
