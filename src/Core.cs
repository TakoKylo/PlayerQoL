using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Unity.Netcode;
using UnityEngine;
using UITK = UnityEngine.UIElements;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner : MonoBehaviour
    {
        // --- paths (new ModHub/PlayerQoL structure)
        private static string GameDir  => Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        private static string ConfigDir => Path.Combine(GameDir, "config");
        private static string ModHubDir => Path.Combine(ConfigDir, "ModHub");
        internal static string PlayerQoLDir => Path.Combine(ModHubDir, "PlayerQoL");
        
        // Current config paths (ModHub/PlayerQoL)
        private static string CmdPath    => Path.Combine(PlayerQoLDir, "PlayerQoL.Settings.json");
        private static string LocalMutePath => Path.Combine(PlayerQoLDir, "PonceLocalMute.json");

        // Our settings were in this file before. The Ponce Arena mod uses it too, and each of its
        // saves dropped the settings it doesn't know, so now we only read it once (EnsureConfigs).
        private static string SharedCmdPath => Path.Combine(PlayerQoLDir, "PonceKeybinds.Commands.json");

        // Legacy paths (config/playerinput) for migration
        private static string LegacyPlayerInputDir => Path.Combine(ConfigDir, "playerinput");
        private static string LegacyCmdPath    => Path.Combine(LegacyPlayerInputDir, "PonceKeybinds.Commands.json");
        private static string LegacyLocalMutePath => Path.Combine(LegacyPlayerInputDir, "PonceLocalMute.json");
        
        // Old paths for very old migration (direct in config/)
        private static string OldCmdPath    => Path.Combine(ConfigDir, "PonceKeybinds.Commands.json");
        private static string OldLocalMutePath => Path.Combine(ConfigDir, "PonceLocalMute.json");
        private static string OldPositionSettingsPath => Path.Combine(ConfigDir, "PoncePosition.Settings.json");


        // configs
        private CommandKeybindConfig _cmd   = new CommandKeybindConfig();
        
        // Public accessors
        public CommandKeybindConfig CommandConfig => _cmd;

        // Static helper for conditional debug logging
        public static void DebugLog(string message)
        {
            var runner = UnityEngine.Object.FindAnyObjectByType<KeybindRunner>();
            if (runner?._cmd?.enableDebugLogging == true)
            {
                Debug.Log(message);
            }
        }

        public static void EnsureConfigs()
        {
            try
            {
                Directory.CreateDirectory(ConfigDir);
                Directory.CreateDirectory(ModHubDir);
                Directory.CreateDirectory(PlayerQoLDir);
                
                // Migrate an old mute file to the new ModHub/PlayerQoL location
                MigrateMuteFileToModHub();

                if (!File.Exists(CmdPath))
                {
                    // Settings from before we had our own file, newest place first
                    string before = new[] { SharedCmdPath, LegacyCmdPath, OldCmdPath }.FirstOrDefault(File.Exists);
                    if (before != null)
                    {
                        AtomicWrite(CmdPath, File.ReadAllText(before));
                        Debug.Log($"[PPKB] Copied the settings from {before} to {CmdPath}");
                    }
                    else
                    {
                        var c = new CommandKeybindConfig();
                        c.extraCommands.Add("/vs:J");
                        c.extraCommands.Add("/vw:K");
                        c.extraCommands.Add("/s:G");
                        // new fields already have sane defaults
                        AtomicWrite(CmdPath, JsonUtility.ToJson(c, true));
                        Debug.Log("[PPKB] Created default command config: " + CmdPath);
                    }
                }

            }
            catch (Exception e) { Debug.LogException(e); }
        }
        
        private static void MigrateMuteFileToModHub()
        {
            try
            {
                // Migrate from config/playerinput (legacy) to ModHub/PlayerQoL
                if (File.Exists(LegacyLocalMutePath) && !File.Exists(LocalMutePath))
                {
                    File.Copy(LegacyLocalMutePath, LocalMutePath);
                    Debug.Log($"[PPKB] Migrated local mute config to {PlayerQoLDir}");
                }
                
                // Also check very old paths (direct in config/)
                if (File.Exists(OldLocalMutePath) && !File.Exists(LocalMutePath))
                {
                    File.Copy(OldLocalMutePath, LocalMutePath);
                    Debug.Log($"[PPKB] Migrated local mute config from old location to {PlayerQoLDir}");
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[PPKB] Failed to migrate configs: {e.Message}");
            }
        }

        internal static void AtomicWrite(string path, string content)
        {
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, content);
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }

        private void Awake()
        {
            Debug.Log($"[PPKB] Using config: {CmdPath}");

            EnsureConfigs(); // Create default configs if they don't exist
            LoadConfigs();   // Then load the configs

            RebuildLookups();
            ResetInputActions();
            ApplyGameInputRebindings();
            SendHelloRoleAware();
            RefreshSuppression();
            HookPositionChangeEvents();
            TryHookNavMenus();
            RepairUINavigateIfBroken();
        }

        private void LoadConfigs()
        {
            try
            {
                if (File.Exists(CmdPath))     _cmd    = JsonUtility.FromJson<CommandKeybindConfig>(File.ReadAllText(CmdPath)) ?? new CommandKeybindConfig();
                if (_cmd == null)    _cmd    = new CommandKeybindConfig();

                if (_cmd.prefills == null)
                {
                    _cmd.prefills = new List<string>();
                }

                if (_cmd.positionKeys == null) _cmd.positionKeys = new List<string>();
                if (_cmd.puckCamKeys == null) _cmd.puckCamKeys = new List<string>();
                if (_cmd.quickChats == null) _cmd.quickChats = new List<string>();
                if (_cmd.quickChatKeys == null) _cmd.quickChatKeys = new List<string>();
                // Key 6 used to open the quick chats by default; now no key does until one is picked.
                // Take the old default off once, so a 6 bound after this stays.
                if (!_cmd.quickChatOldKeyCleared)
                {
                    _cmd.quickChatOldKeyCleared = true;
                    if (_cmd.quickChatKeys.Count == 1 && _cmd.quickChatKeys[0] == "6") _cmd.quickChatKeys.Clear();
                }
                ApplyMusicSettings();
                ApplyChatSettings();
                ApplyHudSettings();
                ApplyArenaSettings();
                PuckCam.Line = _cmd.puckCamLine;
                Perf.LogLongFrames = _cmd.enableDebugLogging;

                // Parse position settings from raw strings
                _cmd.ParsePositionSettings();
                Debug.Log($"[PPKB] Loaded {_cmd.positionSettings.Count} position settings from {_cmd.positionSettingsRaw?.Count ?? 0} raw entries");

                // Migrate old position settings file if it exists
                if (File.Exists(OldPositionSettingsPath))
                {
                    try
                    {
                        var oldSettings = JsonUtility.FromJson<PositionSettingsConfig>(File.ReadAllText(OldPositionSettingsPath));
                        if (oldSettings?.entries != null && oldSettings.entries.Count > 0 && _cmd.positionSettings.Count == 0)
                        {
                            _cmd.positionSettings.AddRange(oldSettings.entries);
                            Debug.Log($"[PPKB] Migrated {oldSettings.entries.Count} position settings from old file");
                        }
                        File.Delete(OldPositionSettingsPath);
                        Debug.Log("[PPKB] Deleted old position settings file");
                    }
                    catch { }
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                // Keep a copy of a file that can't be read: the next save writes over it.
                try { File.Copy(CmdPath, CmdPath + ".bad", true); } catch { }
            }
        }

        private void ApplyChatSettings()
        {
            Mentions.SoundOn = _cmd.mentionSound;
            Mentions.Volume = Mathf.Clamp01(_cmd.mentionVolume);
            Mentions.Groups = _cmd.mentionGroups;
            Mentions.Enabled = _cmd.enableMentions;
            ChatPicker.SuggestCommands = _cmd.suggestCommands;
        }

        /// <summary>Hand the SCREEN and F5 stats settings to HudLayout, and the old HUD look to RetroHud.</summary>
        private void ApplyHudSettings()
        {
            HudLayout.Corner = Enum.IsDefined(typeof(ScreenCorner), _cmd.statsCorner) ? _cmd.statsCorner : ScreenCorner.BottomRight;
            HudLayout.Opacity = Mathf.Clamp(_cmd.statsOpacity, 0.1f, 1f);
            HudLayout.Background = Mathf.Clamp01(_cmd.statsBackgroundOpacity);
            HudLayout.FpsPingOnly = _cmd.statsFpsPingOnly;
            HudLayout.TextColor = Enum.IsDefined(typeof(StatsTextColor), _cmd.statsTextColor) ? _cmd.statsTextColor : StatsTextColor.Game;
            HudLayout.ServerPanel = _cmd.statsServerPanel;
            HudLayout.UiWidth = Mathf.Clamp(_cmd.uiWidthPercent, HudLayout.MinUiWidth, 100f);
            HudLayout.MusicCorner = Enum.IsDefined(typeof(ScreenCorner), _cmd.musicCorner) ? _cmd.musicCorner : ScreenCorner.BottomRight;
            HudLayout.Changed();
            RetroHud.Look = Enum.IsDefined(typeof(RetroLook), _cmd.retroLook) ? _cmd.retroLook : RetroLook.Off;
        }

        private void ApplyArenaSettings()
        {
            ArenaHider.On = _cmd.hideArena;
            ArenaHider.Changed();
        }

        /// <summary>Hand the MUSIC > OPTIONS to the music toast.</summary>
        private void ApplyMusicSettings()
        {
            if (_cmd.musicPlayPauseKeys == null) _cmd.musicPlayPauseKeys = new List<string>();
            if (_cmd.musicNextKeys == null) _cmd.musicNextKeys = new List<string>();
            if (_cmd.musicBackKeys == null) _cmd.musicBackKeys = new List<string>();
            MusicToast.SetShuffleSongs(_cmd.shuffleSongs);
            MusicToast.SetSpotify(_cmd.showSpotify);
            MusicToast.SetYouTube(_cmd.showYouTube);
            MusicToast.SetArenaSound(_cmd.arenaMusicSpeakers);
            MusicToast.SetEnabled(_cmd.enableMusicControls);
            MusicToast.SetMySongsOnServers(_cmd.mySongsOnServers);
            MusicToast.SetPauseGameMusicDuringPlay(_cmd.pauseGameMusicDuringPlay);
            MusicToast.SetPauseMyMusicDuringPlay(_cmd.pauseMyMusicDuringPlay);
            MusicToast.SwitchToMyMusic = _cmd.switchToMyMusic;
            MusicToast.GameMusicWhenMinePaused = _cmd.gameMusicWhenMinePaused;
            MusicToast.SongPopupsInMatches = _cmd.songPopupsInMatches;
            MusicToast.SetRadioStations(_cmd.radioStations);
            MusicToast.SetRadioEnabled(_cmd.enableRadio);
            MusicToast.Startup = Enum.IsDefined(typeof(StartupMusic), _cmd.startupMusic) ? _cmd.startupMusic : StartupMusic.Game;
            MusicToast.LastStationUrl = _cmd.radioLastStation;
            MusicToast.StationChanged = url =>
            {
                _cmd.radioLastStation = url ?? "";
                SaveConfigSoon();
            };
        }

        // A value that changes while playing (the last radio station) is written once, a moment
        // after it stops changing and never while the puck is live: a file write can take a while
        // (an antivirus scans it), and skipping through stations would write on every press.
        private float _configSaveAt = -1f;

        private void SaveConfigSoon() { _configSaveAt = Time.unscaledTime + 3f; }

        // From Update.
        private void TickConfigSave()
        {
            if (_configSaveAt < 0f || Time.unscaledTime < _configSaveAt) return;
            try { if (GlobalStateManager.GameState.Phase == GamePhase.Play) return; } catch { }
            _configSaveAt = -1f;
            SaveConfigFile();
        }

        // The mod or the game is closing: a change still waiting is written now.
        private void FlushConfigSave()
        {
            if (_configSaveAt < 0f) return;
            _configSaveAt = -1f;
            SaveConfigFile();
        }

        // Only the file: none of SaveConfigsAndRefresh's rebuilding of keys and position settings.
        private void SaveConfigFile()
        {
            try
            {
                if (_cmd.positionSettings == null) _cmd.positionSettings = new List<PositionSettingEntry>();
                _cmd.SerializePositionSettings();
                AtomicWrite(CmdPath, JsonUtility.ToJson(_cmd, true));
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Could not save the config: " + e.Message); }
        }

        public void SaveConfigsAndRefresh()
        {
            try
            {
                Directory.CreateDirectory(ModHubDir);
                Directory.CreateDirectory(PlayerQoLDir);

                // Ensure positionSettings list is not null before serialization
                if (_cmd.positionSettings == null)
                    _cmd.positionSettings = new List<PositionSettingEntry>();
                
                // Serialize position settings to raw strings for JSON
                _cmd.SerializePositionSettings();

                // Debug: log position settings before save
                Debug.Log($"[PPKB] Saving {_cmd.positionSettings.Count} position settings as {_cmd.positionSettingsRaw.Count} raw strings");
                foreach (var raw in _cmd.positionSettingsRaw)
                {
                    Debug.Log($"[PPKB]   - {raw}");
                }
                
                string cmdJson = JsonUtility.ToJson(_cmd, true);
                Debug.Log($"[PPKB] Commands JSON to write ({cmdJson.Length} chars)");
                AtomicWrite(CmdPath, cmdJson);
                _configSaveAt = -1f;     // a waiting change went into this write too

                RebuildLookups();
                ResetInputActions();
                ApplyGameInputRebindings();
                SendHelloRoleAware();
                RefreshSuppression();
                HookPositionChangeEvents();
                
                // Re-apply position settings if currently playing (in case settings were modified)
                ReapplyCurrentPositionSettings();
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        // Public method to send chat messages (used by admin menu)
        public void SendChatMessage(string message)
        {
            TrySendChat(message);
        }
    }
}
