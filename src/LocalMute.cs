// Unity 6000.0.44f1 / .NET 4.8 / C# 7.3
// Refs: 0Harmony.dll, Unity.Netcode.Runtime.dll, UnityEngine*.dll, UnityEngine.UIElementsModule.dll, Newtonsoft.Json.dll
//
// Local (client-only) text/voice mute with per-player VOIP volume slider.
// - LEFT-CLICK a scoreboard row => opens our overlay menu (drawn ON TOP of the scoreboard).
// - One menu at a time; opening another closes the previous. Click outside or hide the scoreboard -> closes.
// - Slider drags properly (we mask scoreboard clicks while a menu is open so UI Toolkit events reach the slider).
// - “View profile” tries UIScoreboard internal method, then Steam overlay, then web.
// - Name strike only (no emojis, no number changes).
// - With the Ponce Arena mod on, scoreboard clicks and names are left to it (see IsArenaRow).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.UIElements;
using PoncePuck.LocalMute;
using System.Collections;
using UnityEngine.Rendering;
using UnityEngine.UI;
using System.Drawing.Printing;
using Steamworks;

#region Config / Store
namespace PoncePuck.LocalMute
{
    // ------------------------------- Config / Store -------------------------------
    [Serializable]
    public class PlayerInfo
    {
    public string steamId = "";
    public string playerName = "";
    public string playerNumber = ""; // Jersey number
    public string profileUrl = "";
    public string notes = "";
    public DateTime dateAdded = DateTime.Now;
    public DateTime lastSeen = DateTime.Now; // Last time the player was encountered
    public string lastServerSeen = ""; // Last server the player was seen on
    }

    [Serializable]
    public class LocalMuteConfig
    {
        public HashSet<ulong> Text = new HashSet<ulong>();
        public HashSet<ulong> Voice = new HashSet<ulong>();
        public Dictionary<ulong, int> VoiceVolumePercent = new Dictionary<ulong, int>(); // 0..200
        public List<PlayerInfo> SavedPlayers = new List<PlayerInfo>(); // Renamed from SavedPlayers
        public List<PlayerInfo> BlockedPlayers = new List<PlayerInfo>();
        public List<PlayerInfo> RecentPlayers = new List<PlayerInfo>(); // Last 50 players encountered
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, string> Notes; // where notes were before their own file (see LocalMuteStore.LoadNotes)
        public int Version = 9; // Increment version for new fields
    }

    public static class LocalMuteStore
    {
        private static string _configPath;
        private static DateTime _lastWrite;
        public static LocalMuteConfig Config { get; private set; } = new LocalMuteConfig();

        public static string ConfigPath
        {
            get
            {
                if (string.IsNullOrEmpty(_configPath))
                {
                    // Use ModHub/PlayerQoL config directory
                    string gameDir = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, ".."));
                    string configDir = Path.Combine(gameDir, "config");
                    string modHubDir = Path.Combine(configDir, "ModHub");
                    string playerQoLDir = Path.Combine(modHubDir, "PlayerQoL");
                    Directory.CreateDirectory(modHubDir);
                    Directory.CreateDirectory(playerQoLDir);
                    _configPath = Path.Combine(playerQoLDir, "PonceLocalMute.json");
                }
                return _configPath;
            }
        }

        public static void EnsureLoaded()
        {
            try
            {
                // Migrate from old locations if needed
                string gameDir = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, ".."));
                string configDir = Path.Combine(gameDir, "config");
                
                // Old location (direct in config/)
                string oldPath = Path.Combine(configDir, "PonceLocalMute.json");
                // Legacy location (config/playerinput/)
                string legacyPath = Path.Combine(configDir, "playerinput", "PonceLocalMute.json");
                
                if (File.Exists(legacyPath) && !File.Exists(ConfigPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
                    File.Copy(legacyPath, ConfigPath);
                    Debug.Log($"[LocalMute] Migrated config to ModHub/PlayerQoL");
                }
                else if (File.Exists(oldPath) && !File.Exists(ConfigPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
                    File.Copy(oldPath, ConfigPath);
                    Debug.Log($"[LocalMute] Migrated config from old location to ModHub/PlayerQoL");
                }
                
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
                if (!File.Exists(ConfigPath)) SaveAtomic();
                Load();
                LoadNotes();
            }
            catch (Exception e) { Debug.LogError("[LocalMute] EnsureLoaded failed: " + e); }
        }

        public static void Load()
        {
            try
            {
                var json = File.ReadAllText(ConfigPath);
                Config = JsonConvert.DeserializeObject<LocalMuteConfig>(json) ?? new LocalMuteConfig();
                _lastWrite = File.GetLastWriteTimeUtc(ConfigPath);
                
                // Migration: Set lastSeen to dateAdded for existing players that don't have lastSeen
                bool needsMigration = false;
                foreach (var player in Config.SavedPlayers)
                {
                    if (player.lastSeen == DateTime.MinValue || player.lastSeen.Year < 2020)
                    {
                        player.lastSeen = player.dateAdded;
                        needsMigration = true;
                    }
                }
                foreach (var player in Config.BlockedPlayers)
                {
                    if (player.lastSeen == DateTime.MinValue || player.lastSeen.Year < 2020)
                    {
                        player.lastSeen = player.dateAdded;
                        needsMigration = true;
                    }
                }
                foreach (var player in Config.RecentPlayers)
                {
                    if (player.lastSeen == DateTime.MinValue || player.lastSeen.Year < 2020)
                    {
                        player.lastSeen = player.dateAdded;
                        needsMigration = true;
                    }
                }
                
                if (needsMigration)
                {
                    LogHelper.Log("[LocalMute] Migrated existing players: set lastSeen to dateAdded");
                    SaveAtomic(); // Save migrated data
                }
                
                LogHelper.Log($"[LocalMute] Loaded: text={Config.Text.Count}, voice={Config.Voice.Count}, vols={Config.VoiceVolumePercent.Count}");
            }
            catch (Exception e)
            {
                Debug.LogError("[LocalMute] Load failed: " + e);
                // Go on with the lists already in memory, and keep a copy of the file: the next save
                // writes over it.
                try
                {
                    File.Copy(ConfigPath, ConfigPath + ".bad", true);
                    _lastWrite = File.GetLastWriteTimeUtc(ConfigPath);
                }
                catch { }
            }
        }

        public static void SaveAtomic()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath));
                var tmp = ConfigPath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(Config, Formatting.Indented));
                if (File.Exists(ConfigPath)) File.Replace(tmp, ConfigPath, null);
                else File.Move(tmp, ConfigPath);
                _lastWrite = File.GetLastWriteTimeUtc(ConfigPath);
            }
            catch (Exception e) { Debug.LogError("[LocalMute] SaveAtomic failed: " + e); }
        }

        public static void HotReloadIfChanged()
        {
            try
            {
                if (!File.Exists(ConfigPath)) return;
                var wt = File.GetLastWriteTimeUtc(ConfigPath);
                if (wt > _lastWrite) Load();
            }
            catch (Exception e) { Debug.LogError("[LocalMute] HotReloadIfChanged failed: " + e); }
        }

        public static bool IsTextMuted(ulong sid) => sid != 0 && Config.Text.Contains(sid);
        public static bool IsVoiceMuted(ulong sid) => sid != 0 && Config.Voice.Contains(sid);

        /// <summary>True when the username matches a blocked player (used as a fallback for
        /// chat messages that arrive without the sender's SteamID).</summary>
        public static bool IsNameBlocked(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return Config.BlockedPlayers.Any(p =>
                string.Equals(p.playerName, name, StringComparison.OrdinalIgnoreCase));
        }

        public static int GetVoiceVolume(ulong sid)
        {
            if (sid == 0) return 100;
            return Config.VoiceVolumePercent.TryGetValue(sid, out var v) ? Mathf.Clamp(v, 0, 200) : 100;
        }

        public static void SetVoiceVolume(ulong sid, int pct)
        {
            if (sid == 0) return;
            Config.VoiceVolumePercent[sid] = Mathf.Clamp(pct, 0, 200);
            SaveAtomic();
        }

        public static void ToggleFullMute(ulong sid, bool muted)
        {
            if (sid == 0) return;
            if (muted) { Config.Text.Add(sid); Config.Voice.Add(sid); }
            else { Config.Text.Remove(sid); Config.Voice.Remove(sid); }
            SaveAtomic();
        }

        // Social management methods
        public static void AddToSaved(string steamId, string playerName, string profileUrl, string playerNumber = "")
        {
            if (string.IsNullOrEmpty(steamId)) return;
            
            // Remove from blocked if present
            Config.BlockedPlayers.RemoveAll(p => p.steamId == steamId);
            
            // Check if already in Saved
            if (Config.SavedPlayers.Any(p => p.steamId == steamId)) return;
            
            // Get current server name
            string serverName = "";
            try { serverName = GetCurrentServerName(); } catch { }
            
            // Add to Saved
            Config.SavedPlayers.Add(new PlayerInfo
            {
                steamId = steamId,
                playerName = playerName,
                playerNumber = playerNumber,
                profileUrl = profileUrl,
                dateAdded = DateTime.Now,
                lastSeen = DateTime.Now,
                lastServerSeen = serverName,
            });
            
            SaveAtomic();
            RefreshKeybindRunnerUI();
            
            // Refresh scoreboard underline
            if (ulong.TryParse(steamId, out ulong sid))
            {
                ScoreboardUtil.RefreshRowForSteamId(sid);
            }
        }

        public static void RemoveFromSaved(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            Config.SavedPlayers.RemoveAll(p => p.steamId == steamId);
            SaveAtomic();
            RefreshKeybindRunnerUI();
            
            // Refresh scoreboard underline
            if (ulong.TryParse(steamId, out ulong sid))
            {
                ScoreboardUtil.RefreshRowForSteamId(sid);
            }
        }

        public static void AddToBlocked(string steamId, string playerName, string profileUrl)
        {
            if (string.IsNullOrEmpty(steamId))
            {
                Debug.LogWarning("[PPKB] AddToBlocked: steamId is null or empty");
                return;
            }

            // Get player number and server name if available
            string playerNum = "?";
            string serverName = "";
            try
            {
                // B1572: players come from PlayerRegistry; Number is a plain int now.
                if (ulong.TryParse(steamId, out ulong steamIdUlong))
                {
                    var player = PoncePuck.Compat.Game.Players.FirstOrDefault(p => RosterSnapshot.GetSteamId(p) == steamIdUlong);
                    if (player != null)
                    {
                        playerNum = player.Number.ToString();
                    }
                }
                serverName = GetCurrentServerName();
            }
            catch { }

            Debug.Log($"[PPKB] AddToBlocked called for: #{playerNum} {playerName} (SteamID: {steamId})");

            // Remove from saved if present
            Config.SavedPlayers.RemoveAll(p => p.steamId == steamId);

            // Check if already blocked
            if (Config.BlockedPlayers.Any(p => p.steamId == steamId))
            {
                Debug.Log($"[PPKB] Player #{playerNum} {playerName} is already in BlockedPlayers list");
                return;
            }
            
            // Add to blocked
            Config.BlockedPlayers.Add(new PlayerInfo
            {
                steamId = steamId,
                playerName = playerName,
                playerNumber = playerNum,
                profileUrl = profileUrl,
                dateAdded = DateTime.Now,
                lastSeen = DateTime.Now,
                lastServerSeen = serverName,
            });
            
            Debug.Log($"[PPKB] Added #{playerNum} {playerName} to BlockedPlayers. Total blocked: {Config.BlockedPlayers.Count}");
            
            SaveAtomic();
            RefreshKeybindRunnerUI();
            
            // Refresh scoreboard styling
            if (ulong.TryParse(steamId, out ulong sid))
            {
                ScoreboardUtil.RefreshRowForSteamId(sid);
            }
        }

        public static void RemoveFromBlocked(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            Config.BlockedPlayers.RemoveAll(p => p.steamId == steamId);
            SaveAtomic();
            RefreshKeybindRunnerUI();
            
            // Refresh scoreboard styling
            if (ulong.TryParse(steamId, out ulong sid))
            {
                ScoreboardUtil.RefreshRowForSteamId(sid);
            }
        }

        public static bool IsSaved(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return false;
            return Config.SavedPlayers.Any(p => p.steamId == steamId);
        }

        public static bool IsBlocked(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return false;
            return Config.BlockedPlayers.Any(p => p.steamId == steamId);
        }

        public static bool IsAdminModeEnabled()
        {
            try
            {
                // Only check for config toggle
                return PoncePuck.Keybinds.KeybindRunner.AdminModeEnabled;
            }
            catch (Exception e)
            {
                Debug.LogError($"[LocalMute] IsAdminModeEnabled error: {e}");
                return false;
            }
        }

        public static void TrackAllCurrentPlayers()
        {
            try
            {
                // B1572: all players come from the static PlayerRegistry
                var allPlayers = PoncePuck.Compat.Game.Players;
                if (allPlayers == null || allPlayers.Count == 0)
                {
                    LogHelper.Log("[LocalMute] No players to track");
                    return;
                }

                int tracked = 0;
                foreach (var player in allPlayers)
                {
                    if (player == null) continue;
                    
                    var sid = RosterSnapshot.GetSteamId(player);
                    if (sid == 0) continue;

                    var playerName = PoncePuck.Compat.Game.Username(player);
                    if (string.IsNullOrEmpty(playerName)) continue;

                    string playerNum = player.Number.ToString();
                    LogHelper.Log($"[LocalMute] Tracking player #{playerNum} {playerName} (SteamID: {sid})");

                    TrackRecentPlayer(sid.ToString(), playerName, $"https://steamcommunity.com/profiles/{sid}");
                    tracked++;
                }

                LogHelper.Log($"[LocalMute] Tracked {tracked} players (will save when leaving server)");
                // Note: Don't save here - save happens when leaving server
            }
            catch (Exception e)
            {
                Debug.LogError("[LocalMute] TrackAllCurrentPlayers error: " + e);
            }
        }

        public static void TrackRecentPlayer(string steamId, string playerName, string profileUrl)
        {
            if (string.IsNullOrEmpty(steamId) || string.IsNullOrEmpty(playerName)) return;

            // Get player number and server name if available
            string playerNum = "";
            string serverName = "";
            try
            {
                // B1572: players come from PlayerRegistry; Number is a plain int now.
                if (ulong.TryParse(steamId, out ulong steamIdUlong))
                {
                    var player = PoncePuck.Compat.Game.Players.FirstOrDefault(p => RosterSnapshot.GetSteamId(p) == steamIdUlong);
                    if (player != null)
                    {
                        playerNum = player.Number.ToString();
                    }
                }
                
                // Get current server name
                serverName = GetCurrentServerName();
            }
            catch { }

            // Update player name in Saved list if they're there
            var savedPlayer = Config.SavedPlayers.FirstOrDefault(p => p.steamId == steamId);
            if (savedPlayer != null)
            {
                if (savedPlayer.playerName != playerName)
                {
                    LogHelper.Log($"[LocalMute] Updating saved player name: #{playerNum} {savedPlayer.playerName} -> {playerName}");
                    savedPlayer.playerName = playerName;
                }
                // Update player number, server, and last seen time
                savedPlayer.playerNumber = playerNum;
                savedPlayer.lastServerSeen = serverName;
                savedPlayer.lastSeen = DateTime.Now;
                return; // Don't add to recent if in saved
            }

            // Update player name in Blocked list if they're there
            var blockedPlayer = Config.BlockedPlayers.FirstOrDefault(p => p.steamId == steamId);
            if (blockedPlayer != null)
            {
                if (blockedPlayer.playerName != playerName)
                {
                    LogHelper.Log($"[LocalMute] Updating blocked player name: #{playerNum} {blockedPlayer.playerName} -> {playerName}");
                    blockedPlayer.playerName = playerName;
                }
                // Update player number, server, and last seen time
                blockedPlayer.playerNumber = playerNum;
                blockedPlayer.lastServerSeen = serverName;
                blockedPlayer.lastSeen = DateTime.Now;
                return; // Don't add to recent if blocked
            }

            // Remove existing entry from recent if present (to update timestamp and move to front)
            var existingCount = Config.RecentPlayers.RemoveAll(p => p.steamId == steamId);
            
            // Add to front of list (silently - no per-player logs)
            Config.RecentPlayers.Insert(0, new PlayerInfo
            {
                steamId = steamId,
                playerName = playerName,
                playerNumber = playerNum,
                profileUrl = profileUrl,
                dateAdded = DateTime.Now,
                lastSeen = DateTime.Now,
                lastServerSeen = serverName,
            });

            // Keep only last 50 players
            while (Config.RecentPlayers.Count > 50)
            {
                Config.RecentPlayers.RemoveAt(Config.RecentPlayers.Count - 1);
            }

            // Note: Save is handled when leaving server, not on every player track
        }

        public static void RemoveFromRecent(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            Config.RecentPlayers.RemoveAll(p => p.steamId == steamId);
            SaveAtomic();
            RefreshKeybindRunnerUI();
        }

        // ---- notes ----

        // Notes by SteamID, for any player. They have a file of their own because the Ponce Arena
        // mod shares the mute file, and each of its saves dropped them.
        private static Dictionary<string, string> _notes = new Dictionary<string, string>();
        private static string NotesPath => Path.Combine(Path.GetDirectoryName(ConfigPath), "PlayerQoL.Notes.json");

        // Ponce Arena puts this in a blocked record's notes to know the block came from its site.
        private const string ArenaBlockMark = "poncepuck.net";

        /// <summary>
        /// Read the notes. The first time there is no notes file: they come from the mute file.
        /// </summary>
        private static void LoadNotes()
        {
            try
            {
                if (File.Exists(NotesPath))
                {
                    _notes = JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(NotesPath))
                        ?? new Dictionary<string, string>();
                    Config.Notes = null;
                    return;
                }

                _notes = Config.Notes ?? new Dictionary<string, string>();
                // The oldest notes are only on the saved and blocked records.
                foreach (var p in Config.SavedPlayers.Concat(Config.BlockedPlayers))
                {
                    if (string.IsNullOrEmpty(p?.steamId) || string.IsNullOrEmpty(p.notes) || p.notes == ArenaBlockMark) continue;
                    if (!_notes.ContainsKey(p.steamId)) _notes[p.steamId] = p.notes;
                }
                // They leave the mute file only once they are safely in their own.
                if (_notes.Count == 0 || SaveNotes()) Config.Notes = null;
            }
            catch (Exception e)
            {
                Debug.LogError("[LocalMute] Could not read the notes: " + e);
                // Keep a copy of a file that can't be read: the next note saved writes over it.
                try { File.Copy(NotesPath, NotesPath + ".bad", true); } catch { }
            }
        }

        private static bool SaveNotes()
        {
            try
            {
                PoncePuck.Keybinds.KeybindRunner.AtomicWrite(NotesPath, JsonConvert.SerializeObject(_notes, Formatting.Indented));
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("[LocalMute] Could not save the notes: " + e);
                return false;
            }
        }

        /// <summary>
        /// Store notes on any player, saved / blocked or not. Does not refresh the panel (safe to
        /// call while it is being used).
        /// </summary>
        public static void SetPlayerNotes(string steamId, string notes)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            if (string.IsNullOrEmpty(notes)) _notes.Remove(steamId);
            else _notes[steamId] = notes;
            SaveNotes();
        }

        public static string GetPlayerNotes(string steamId)
        {
            string notes;
            return !string.IsNullOrEmpty(steamId) && _notes.TryGetValue(steamId, out notes) ? notes ?? "" : "";
        }

        public static void RefreshKeybindRunnerUI()
        {
            try
            {
                var keybindRunner = UnityEngine.Object.FindAnyObjectByType<PoncePuck.Keybinds.KeybindRunner>();
                if (keybindRunner != null)
                {
                    keybindRunner.RefreshUI();
                }
            }
            catch (System.Exception e)
            {
                Debug.LogError($"[LocalMute] Failed to refresh KeybindRunner UI: {e.Message}");
            }
        }

        // Returns the current server name or address, or empty string if not available
        public static string GetCurrentServerName()
        {
            try
            {
                // BEST: the server's own advertised name. B1572 mirrors the synced Server struct
                // into GlobalStateManager.Server, so it is available on every client even before
                // the scoreboard has been opened and styled.
                try
                {
                    string advertised = PoncePuck.Compat.Game.ServerName;
                    if (!string.IsNullOrWhiteSpace(advertised))
                        return advertised.Trim();
                }
                catch { }

                // NEXT: the scoreboard header, which UIScoreboard.StyleServer fills from that same value.
                string scoreboardName = ScoreboardUtil.GetServerNameFromScoreboard();
                if (!string.IsNullOrEmpty(scoreboardName))
                {
                    return scoreboardName;
                }

                // FALLBACK: the endpoint we're actually connected to. UnityTransport exposes this
                // as a public ConnectionData struct field with Address/Port - there is no
                // "ConnectionAddress" member, so the old lookup here never matched and every
                // player ended up with the next fallback's value instead.
                var nm = Unity.Netcode.NetworkManager.Singleton;
                if (nm != null && nm.IsClient)
                {
                    var transport = nm.NetworkConfig?.NetworkTransport;
                    if (transport != null)
                    {
                        var cd = transport.GetType()
                            .GetField("ConnectionData", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                            ?.GetValue(transport);
                        if (cd != null)
                        {
                            var cdType = cd.GetType();
                            string addr = cdType.GetField("Address")?.GetValue(cd) as string;
                            object port = cdType.GetField("Port")?.GetValue(cd);
                            if (!string.IsNullOrEmpty(addr))
                                return port != null ? $"{addr}:{port}" : addr;
                        }
                    }
                }
            }
            catch { }
            // Deliberately NO GameObject-name fallback. NetworkManager's GameObject is called
            // "Network Manager", so returning nm.name stored that literal string as the last-seen
            // server for every player. An empty string means "unknown", which the UI renders as a dash.
            return "";
        }

        // Values previously written by the nm.name fallback described above. They are meaningless
        // as server names, so treat them as unknown instead of showing them to the user.
        public static string CleanServerName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            string t = name.Trim();
            if (t.Equals("Network Manager", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("NetworkManager", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("UnknownServer", StringComparison.OrdinalIgnoreCase))
                return "";
            return t;
        }
    }

    // Helper class for conditional logging
    public static class LogHelper
    {
        public static void Log(string message)
        {
            if (IsLiveLoggingEnabled())
            {
                Debug.Log(message);
            }
        }

        public static void LogWarning(string message)
        {
            if (IsLiveLoggingEnabled())
            {
                Debug.LogWarning(message);
            }
        }

        private static bool IsLiveLoggingEnabled()
        {
            try
            {
                var kbRunner = UnityEngine.Object.FindAnyObjectByType<PoncePuck.Keybinds.KeybindRunner>();
                return kbRunner != null && kbRunner.CommandConfig.enableLiveLogging;
            }
            catch
            {
                return true; // Default to enabled if we can't check
            }
        }
    }
    #endregion
    #region Mod Entry
    // ------------------------------- Mod Entry -------------------------------
    // NOTE: This class is now integrated into the main keybinds mod entry point
    // The IPuckMod interface is handled by PoncePuck_Keybinds_ClientMod in Client.Entry.cs
    public sealed class LocalMuteClientMod
    {
        // ------------------------------- Patches -------------------------------
        public static void Patch_Chat_Receive(Harmony h)
        {
            try
            {
                // B310: chat receive is ChatManager.Server_SendChatMessageRpc(ChatMessage, RpcParams)
                // (private). Suppress muted senders here so the message never reaches AddChatMessage.
                var target = AccessTools.Method(typeof(ChatManager), "Server_SendChatMessageRpc");
                if (target == null) { Debug.LogError("[LocalMute] Could not find ChatManager.Server_SendChatMessageRpc"); return; }
                h.Patch(target, prefix: new HarmonyMethod(typeof(LocalMuteClientMod), nameof(Chat_Receive_Prefix)));
                LogHelper.Log("[LocalMute] Patched ChatManager.Server_SendChatMessageRpc");
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Patch_Chat_Receive failed: " + e); }
        }

        public static void Patch_Voice_Receive(Harmony h)
        {
            try
            {
                var t = typeof(PlayerVoiceRecorder);
                var target = AccessTools.Method(t, "Server_VoiceDataRpc", new[] { typeof(byte[]) });
                if (target == null) { Debug.LogError("[LocalMute] Could not find PlayerVoiceRecorder.Server_VoiceDataRpc"); return; }
                h.Patch(target, prefix: new HarmonyMethod(typeof(LocalMuteClientMod), nameof(Voice_Receive_Prefix)));
                LogHelper.Log("[LocalMute] Patched PlayerVoiceRecorder.Server_VoiceDataRpc");
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Patch_Voice_Receive failed: " + e); }
        }

        public static void Patch_Chat_LocalCommands(Harmony h)
        {
            try
            {
                // B310: Client_SendChatMessage moved from UIChat to ChatManager
                var tChatMgr = typeof(ChatManager);
                var m = AccessTools.Method(tChatMgr, "Client_SendChatMessage", new[] { typeof(string), typeof(bool), typeof(bool) });
                if (m != null)
                {
                    h.Patch(m, prefix: new HarmonyMethod(typeof(LocalMuteClientMod), nameof(Chat_LocalCommand_Prefix)));
                    Debug.Log("[LocalMute] Patched ChatManager.Client_SendChatMessage (local commands)");
                }
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Patch_Chat_LocalCommands failed: " + e); }
        }

        public static void Patch_Chat_AddMessage(Harmony h)
        {
            // B1572: ChatManager.AddChatMessage(ChatMessage) is the single entry point that puts a
            // message in ChatRegistry (network, system and local messages all go through it), so
            // the mute filter lives there.
            try
            {
                var add = AccessTools.Method(typeof(ChatManager), "AddChatMessage", new[] { typeof(ChatMessage) });
                if (add == null)
                    Debug.LogError("[LocalMute] Could not find ChatManager.AddChatMessage(ChatMessage)");
                else
                {
                    // Last-line text-mute enforcement (suppresses muted/blocked senders even when the
                    // RPC-level prefix doesn't catch the message, e.g. server mods that relay chat
                    // without the sender's SteamID).
                    h.Patch(add, prefix: new HarmonyMethod(typeof(LocalMuteClientMod), nameof(Chat_AddMessage_Prefix)));
                    Debug.Log("[LocalMute] Patched ChatManager.AddChatMessage (mute filter)");
                }
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Patch_Chat_AddMessage (filter) failed: " + e); }
        }

        public static void Patch_Scoreboard_UI(Harmony h)
        {
            try
            {
                // B1572: the scoreboard is a data-bound table. UIScoreboard.Render() reconciles one
                // row per player and rewrites every cell (name text, classes) each time it runs, so
                // a postfix on Render is the single point for (re)applying our row styling and click
                // hooks. Menus are closed from LocalMuteRunner.Update once the scoreboard is hidden.
                var render = AccessTools.Method(typeof(UIScoreboard), "Render");
                if (render == null) { Debug.LogError("[LocalMute] Could not find UIScoreboard.Render"); return; }
                h.Patch(render, postfix: new HarmonyMethod(typeof(LocalMuteClientMod), nameof(Scoreboard_Render_Postfix)));
                Debug.Log("[LocalMute] Patched UIScoreboard.Render");
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Patch_Scoreboard_UI failed: " + e); }
        }

        // ------------------------------- RPC Prefixes -------------------------------
        // B310: ChatManager.Server_SendChatMessageRpc(ChatMessage chatMessage, RpcParams rpcParams)
        // The ChatMessage carries SteamID/Username/IsSystem directly, so we filter without parsing strings.
        public static bool Chat_Receive_Prefix(ChatMessage chatMessage)
        {
            try
            {
                // System messages: still apply the safe-echo filter for other server mods that
                // emit command echos. Real system messages from this game's ChatManager pass through.
                if (chatMessage.IsSystem)
                {
                    var content = chatMessage.Content.ToString();
                    if (IsSafeEchoFromOtherMod(content)) return false;
                    return true;
                }

                // Player message: drop it if the sender is text-muted.
                if (chatMessage.SteamID.HasValue)
                {
                    var sidStr = chatMessage.SteamID.Value.ToString();
                    if (ulong.TryParse(sidStr, out var sid) && LocalMuteStore.IsTextMuted(sid))
                    {
                        Debug.Log($"[LocalMute] Suppressed chat RPC from muted SteamID {sid}");
                        return false;
                    }
                }
                return true;
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Chat_Receive_Prefix error: " + e); return true; }
        }

        
        // Prefix patch for ChatManager.AddChatMessage - last line of defence for text mutes.
        // Returning false skips the original, so the message never reaches ChatRegistry / a chat row.
        public static bool Chat_AddMessage_Prefix(ChatMessage chatMessage)
        {
            try
            {
                if (chatMessage == null || chatMessage.IsSystem) return true;

                // Primary: suppress by SteamID (normal player messages carry the sender's id).
                if (chatMessage.SteamID.HasValue)
                {
                    var sidStr = chatMessage.SteamID.Value.ToString();
                    if (ulong.TryParse(sidStr, out var sid) && LocalMuteStore.IsTextMuted(sid))
                    {
                        Debug.Log($"[LocalMute] Suppressed chat row from muted SteamID {sid}");
                        return false;
                    }
                }

                // Fallback: suppress by username for messages relayed without a SteamID
                // (some server mods rebroadcast player chat themselves).
                string uname = chatMessage.Username.HasValue ? chatMessage.Username.Value.ToString() : null;
                if (!string.IsNullOrEmpty(uname) && LocalMuteStore.IsNameBlocked(uname))
                {
                    Debug.Log($"[LocalMute] Suppressed chat row from blocked name '{uname}'");
                    return false;
                }
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Chat_AddMessage_Prefix error: " + e); }
            return true;
        }

        // Helper to detect safe echo messages from other server mods
        private static bool IsSafeEchoFromOtherMod(string message)
        {
            if (string.IsNullOrEmpty(message)) return false;
            
            // Common safe echo patterns from server mods:
            // "✅ <command>" - success echo
            // "❌ <command>" - error echo
            // "⚠️ <command>" - warning echo
            // "<SERVER>" prefix
            // "Adjusted client..." - server adjustment messages
            // "Disabled/Enabled..." - server state messages
            // "Command /... not recognized" - command not found messages
            // Messages that echo back commands without player names
            
            // Check for emoji indicators
            if (message.StartsWith("✅") || message.StartsWith("❌") || message.StartsWith("⚠️"))
            {
                return true;
            }
            
            // Check for <SERVER> prefix
            if (message.StartsWith("<SERVER>") || message.StartsWith("[SERVER]"))
            {
                return true;
            }
            
            // Check for "Command /... not recognized" messages (case insensitive)
            string lower = message.ToLower();
            if (lower.StartsWith("command /") && lower.Contains("not recognized"))
            {
                return true;
            }
            
            // Check for server adjustment messages
            if (lower.StartsWith("adjusted client") || 
                lower.StartsWith("disabled ") ||
                lower.StartsWith("enabled ") ||
                lower.StartsWith("set ") ||
                lower.Contains("wrote client config"))
            {
                return true;
            }
            
            // Check for common server command echoes without player context
            // Usually these don't have a colon (no "PlayerName: message" format)
            if (!message.Contains(":"))
            {
                // Check if it looks like a command echo (starts with /)
                string trimmed = message.Trim();
                if (trimmed.StartsWith("/") || trimmed.StartsWith("Command:"))
                {
                    return true;
                }
            }
            
            return false;
        }

        public static bool Voice_Receive_Prefix(PlayerVoiceRecorder __instance, byte[] voiceData)
        {
            try
            {
                // Recorder may sit on a child of the Player object, so search upwards too.
                var player = __instance ? (__instance.GetComponent<Player>() ?? __instance.GetComponentInParent<Player>()) : null;
                ulong steam = RosterSnapshot.GetSteamId(player);
                
                // Track voice activity for indicators
                if (player != null && steam != 0)
                {
                    string playerName = PoncePuck.Compat.Game.Username(player);
                    PlayerTypingDetector.UpdateVoiceActivity(steam, playerName);
                }
                
                if (LocalMuteStore.IsVoiceMuted(steam)) return false;
                VoiceUtil.ApplyVolumeForPlayer(player, steam);
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Voice_Receive_Prefix error: " + e); }
            return true;
        }

        /// <summary>
        /// Count visible characters that will be sent in chat message.
        /// Strips rich text tags like <color>, <b>, <i>, <size>, etc. but keeps the text content.
        /// This prevents anti-cheat bans from messages that appear short but have hidden rich text.
        /// </summary>
        private static int CountVisibleCharacters(string message)
        {
            if (string.IsNullOrEmpty(message)) return 0;
            
            var sb = new System.Text.StringBuilder();
            bool inTag = false;
            
            foreach (char c in message)
            {
                if (c == '<')
                {
                    inTag = true;
                    continue;
                }
                if (c == '>')
                {
                    inTag = false;
                    continue;
                }
                if (!inTag)
                {
                    sb.Append(c);
                }
            }
            
            return sb.Length;
        }

        // B310: AddChatMessage helper - uses ChatManager to display local messages
        private static void AddLocalChatMessage(ChatManager chatMgr, string text)
        {
            // CreateSystem stamps the message time; an unstamped row counts as already
            // expired and would be faded out the moment it appears.
            chatMgr.AddChatMessage(ChatMessage.CreateSystem(text));
        }

        // B310: ChatManager.Client_SendChatMessage(string content, bool isQuickChat, bool isTeamChat)
        public static bool Chat_LocalCommand_Prefix(ChatManager __instance, ref string content, bool isQuickChat, bool isTeamChat)
        {
            // Keep 'message' as local alias for body compatibility
            ref string message = ref content;
            try
            {
                if (string.IsNullOrEmpty(message)) return true;

                // CRITICAL: Check character limit to prevent anti-cheat bans
                // Count actual characters that will be sent (strip rich text tags but keep visible text)
                int actualLength = CountVisibleCharacters(message);
                if (actualLength > 128)
                {
                    AddLocalChatMessage(__instance, $"<b><color=#FF0000>[Error]</color></b> Not sent: {actualLength} characters, and the limit is 128. The anti-cheat bans you for longer messages.");
                    return false; // Block the message
                }

                // Regular chat (non-command) goes through untouched.
                if (message[0] != '/')
                {
                    return true;
                }

                // It's a command - parse it
                var parts = message.Split(new[] { ' ' }, 3, StringSplitOptions.RemoveEmptyEntries);
                var cmd = parts[0].ToLowerInvariant();

                // Handle our local mute commands
                if (cmd != "/lmute" && cmd != "/lunmute" && cmd != "/lmuted" && cmd != "/lm" && cmd != "/lum") 
                    return true;

                var roster = RosterSnapshot.Build();

                if (cmd == "/lmuted")
                {
                    string fmt(ulong id) => id.ToString();
                    var textList = string.Join(", ", LocalMuteStore.Config.Text.Select(fmt));
                    var voiceList = string.Join(", ", LocalMuteStore.Config.Voice.Select(fmt));
                    AddLocalChatMessage(__instance, $"<b><color=#FF9500>[LocalMute]</color></b> Text: {textList}  |  Voice: {voiceList}");
                    return false;
                }

                if (parts.Length < 2)
                {
                    AddLocalChatMessage(__instance, "<b><color=#FF9500>[LocalMute]</color></b> Usage: /lmute <name|#num|steamId>  |  /lunmute <name|#num|steamId>");
                    return false;
                }

                var token = parts[1];
                if (!roster.ResolveToken(token, out var pinfo))
                {
                    if (ulong.TryParse(token, out var rawSid) && rawSid != 0)
                        pinfo = new RosterSnapshot.PlayerInfo { SteamId = rawSid, Name = "(offline)" };
                    else { AddLocalChatMessage(__instance, "<b><color=#FF9500>[LocalMute]</color></b> Player not found."); return false; }
                }

                if (cmd == "/lm" || cmd == "/lmute")
                {
                    LocalMuteStore.ToggleFullMute(pinfo.SteamId, true);
                    AddLocalChatMessage(__instance, $"<b><color=#FF9500>[LocalMute]</color></b> Muted <b>{pinfo.DisplayHeader}</b> for you only (chat and voice).");
                }
                else
                {
                    LocalMuteStore.ToggleFullMute(pinfo.SteamId, false);
                    AddLocalChatMessage(__instance, $"<b><color=#FF9500>[LocalMute]</color></b> Unmuted <b>{pinfo.DisplayHeader}</b>.");
                }

                ScoreboardUtil.RefreshRowForSteamId(pinfo.SteamId);
                return false;
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Chat_LocalCommand_Prefix error: " + e); return true; }
        }

        // ------------------------------- Scoreboard hooks -------------------------------
        // Postfix on UIScoreboard.Render(): the game has just reconciled one row per player and
        // rewritten every cell, so re-apply our per-row hooks and name styling.
        public static void Scoreboard_Render_Postfix(UIScoreboard __instance)
        {
            long t = PoncePuck.Keybinds.Perf.Start();
            try
            {
                var players = PoncePuck.Compat.Game.Players;
                for (int i = 0; i < players.Count; i++)
                {
                    try { Scoreboard_UpdatePlayerUI(__instance, players[i]); }
                    catch (Exception e) { Debug.LogError("[LocalMute] Scoreboard row update error: " + e); }
                }
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Scoreboard_Render_Postfix error: " + e); }
            PoncePuck.Keybinds.Perf.Stop("scoreboard rows", t);
        }

        internal static void Scoreboard_UpdatePlayerUI(UIScoreboard ui, Player player)
        {
            if (!player) return;
            var sid = RosterSnapshot.GetSteamId(player);
            var row = ScoreboardUtil.GetPlayerRow(ui, player);
            if (row == null) return;
            
            // Track recent players silently (update config only, no UI refresh)
            if (sid != 0)
            {
                var playerName = PoncePuck.Compat.Game.Username(player);
                if (!string.IsNullOrEmpty(playerName))
                {
                    // Track player in config (no UI refresh - user clicks Update button to see changes)
                    LocalMuteStore.TrackRecentPlayer(sid.ToString(), playerName, $"https://steamcommunity.com/profiles/{sid}");
                }
            }

            // The Ponce Arena mod is on: its menus and its name colors are the ones to show.
            if (ScoreboardUtil.IsArenaRow(row)) return;

            // LEFT click opens menu (and prevents default profile-open on left click)
            ScoreboardUtil.BindLeftClickOpensMenu(ui, row, player);
            // RIGHT click opens admin menu (if enabled)
            ScoreboardUtil.BindRightClickOpensAdminMenu(ui, row, player);

            // Name-only strike while muted and underline while saved
            bool isMuted = LocalMuteStore.IsTextMuted(sid) || LocalMuteStore.IsVoiceMuted(sid);
            bool isSaved = LocalMuteStore.IsSaved(sid.ToString());
            ScoreboardUtil.ApplyPlayerStyling_NameOnly(row, player, isMuted, isSaved);
        }

    }
    #endregion
    #region RosterSnapshot
    // ------------------------------- Roster Snapshot -------------------------------
    internal class RosterSnapshot
    {
        public class PlayerInfo
        {
            public ulong SteamId;
            public string Name;
            public int Number;
            public PlayerTeam Team;
            public string DisplayHeader => $"#{Number:D2} {Name}";
        }

        public readonly List<PlayerInfo> Players = new List<PlayerInfo>();

        public static RosterSnapshot Build()
        {
            var snap = new RosterSnapshot();
            try
            {
                // B1572: PlayerRegistry lists every player on both host and clients (the old
                // ConnectedClientsList walk only saw the full roster on the host).
                foreach (var p in PoncePuck.Compat.Game.Players)
                {
                    if (!p) continue;
                    string uname = PoncePuck.Compat.Game.Username(p);
                    snap.Players.Add(new PlayerInfo
                    {
                        SteamId = GetSteamId(p),
                        Name = string.IsNullOrEmpty(uname) ? "(?)" : uname,
                        Number = p.Number,
                        Team = p.Team
                    });
                }
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Roster build error: " + e); }
            return snap;
        }

        public static ulong GetSteamId(Player p)
        {
            try
            {
                // B1572: Player.SteamId is a plain string (empty until the server has synced it).
                if (p != null && ulong.TryParse(p.SteamId, out var val)) return val;
            }
            catch { }
            return 0UL;
        }

        public bool ResolveToken(string token, out PlayerInfo info)
        {
            info = null; if (string.IsNullOrEmpty(token)) return false;
            var t = token.Trim(); if (t.StartsWith("#")) t = t.Substring(1);
            if (t.Length <= 3 && int.TryParse(t, out var num)) { info = Players.FirstOrDefault(p => p.Number == num); if (info != null) return true; }
            if (ulong.TryParse(token, out var sid)) { info = Players.FirstOrDefault(p => p.SteamId == sid); if (info != null) return true; }
            var want = t.ToLowerInvariant();
            // Extract username (strip rich text AND prefixes like [D], [Donor], [A], [Admin])
            info = Players.FirstOrDefault(p => {
                if (p.Name == null) return false;
                var plainName = ExtractUsername(p.Name);
                return plainName.Equals(t, StringComparison.OrdinalIgnoreCase) || 
                       plainName.ToLowerInvariant().StartsWith(want);
            });
            return info != null;
        }
        
        // Helper to extract username from display name (removes rich text tags and prefixes)
        public static string ExtractUsername(string displayName)
        {
            if (string.IsNullOrEmpty(displayName)) return displayName;
            
            // First strip rich text tags like <color=#FF0000>, <i>, <b>, etc.
            var sb = new System.Text.StringBuilder();
            bool inTag = false;
            foreach (var ch in displayName)
            {
                if (ch == '<') { inTag = true; continue; }
                if (ch == '>') { inTag = false; continue; }
                if (!inTag) sb.Append(ch);
            }
            string withoutRichText = sb.ToString();
            
            // Then remove ALL bracket tags: [TEAM], [Admin], [A], [D], [M], [Mod], etc (loop until no more brackets)
            string result = withoutRichText.Trim();
            while (result.StartsWith("["))
            {
                int closeBracket = result.IndexOf(']');
                if (closeBracket > 0 && closeBracket < result.Length - 1)
                {
                    result = result.Substring(closeBracket + 1).Trim();
                }
                else
                {
                    break; // Malformed bracket, stop
                }
            }
            
            // Remove #number prefix (like "#62 Amikiir" -> "Amikiir")
            if (result.StartsWith("#"))
            {
                int spaceIndex = result.IndexOf(' ');
                if (spaceIndex > 0 && spaceIndex < result.Length - 1)
                {
                    result = result.Substring(spaceIndex + 1).Trim();
                }
            }
            
            // Remove unicode emojis and special symbols (♠, ✧, ◈, ♥, etc.)
            // Filter out characters > U+007F (extended ASCII) that are not letters
            var cleanSb = new System.Text.StringBuilder();
            foreach (var ch in result)
            {
                // Keep ASCII printable characters and extended letters (like accented characters)
                if (ch <= 127 || char.IsLetter(ch) || char.IsWhiteSpace(ch))
                {
                    cleanSb.Append(ch);
                }
            }
            result = cleanSb.ToString().Trim();
            
            return result;
        }
    }

    // ------------------------------- Runner -------------------------------

    public class LocalMuteRunner : MonoBehaviour
    {
        public static LocalMuteRunner Instance { get; private set; }
        private bool _wasInGame = false;
        private bool _clientEventsHooked = false;
        private float _nextPoll;
        

        void Awake()
        { 
            Instance = this;
        }
        
        void OnDestroy()
        {
            UnhookClientEvents();
        }
        
        public static void Run(IEnumerator co) { if (Instance) Instance.StartCoroutine(co); }
        

        void Update()
        {
            // Hook events once EventManager is available
            if (!_clientEventsHooked)
            {
                HookClientEvents();
            }
            try
            {
                // Reduce poll frequency to 2 seconds (was 0.5s) - only for voice/config/scoreboard
                if (Time.unscaledTime >= _nextPoll)
                {
                    _nextPoll = Time.unscaledTime + 2.0f;
                    long t = PoncePuck.Keybinds.Perf.Start();
                    LocalMuteStore.HotReloadIfChanged();
                    VoiceUtil.ApplyVolumeToAll();
                    PlayerTypingDetector.Poll();
                    PoncePuck.Keybinds.Perf.Stop("mute list check", t);
                }
            }
            catch (System.OverflowException) { /* Suppress Unity networking buffer overflow errors */ }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"[LocalMute] Error in Update: {ex.Message}");
            }
        }
        
        private Action<ClientConnected> _onClientConnected;
        private Action<ClientStopped> _onClientStopped;

        private void HookClientEvents()
        {
            try
            {
                // B1572: typed events. Keep the delegate instances so Unsubscribe can find them.
                if (_onClientConnected == null) _onClientConnected = OnClientConnected;
                if (_onClientStopped == null) _onClientStopped = OnClientDisconnected;
                EventManager.Subscribe(_onClientConnected);
                EventManager.Subscribe(_onClientStopped);
                _clientEventsHooked = true;
            }
            catch { }
        }
        
        private void UnhookClientEvents()
        {
            if (!_clientEventsHooked) return;
            try
            {
                if (_onClientConnected != null) EventManager.Unsubscribe(_onClientConnected);
                if (_onClientStopped != null) EventManager.Unsubscribe(_onClientStopped);
                _clientEventsHooked = false;
            }
            catch { }
        }
        
        private void OnClientConnected(ClientConnected message)
        {
            if (!_wasInGame)
            {
                Debug.Log("[LocalMute] Joined server - tracking all players");
                StartCoroutine(TrackAllPlayersDelayed());
                _wasInGame = true;
            }
        }
        
        private void OnClientDisconnected(ClientStopped message)
        {
            if (_wasInGame)
            {
                Debug.Log("[LocalMute] Left server - saving recent players");
                LocalMuteStore.SaveAtomic();
                _wasInGame = false;
            }
        }

        private IEnumerator TrackAllPlayersDelayed()
        {
            // Wait a bit for all players to spawn
            yield return new WaitForSeconds(2f);
            LocalMuteStore.TrackAllCurrentPlayers();
        }
        
    }

    #endregion
    #region Voice helpers
    // ------------------------------- Voice helpers -------------------------------
    // ------------------------------- LocalMuteGainFilter -------------------------------
    internal sealed class LocalMuteGainFilter : MonoBehaviour
    {
        // thread-safe enough for UI changes
        public volatile float Gain = 1f; // 1 = no change

        void OnAudioFilterRead(float[] data, int channels)
        {
            var g = Gain;
            if (g <= 1f || data == null) return; // <=100% uses normal volume path
            for (int i = 0; i < data.Length; i++)
            {
                // Allows amplification while preventing harsh clipping
                data[i] = SoftLimit.Apply(data[i] * g, 1f);
            }
        }
    }

    internal static class SoftLimit
    {
        /// <summary>The sample as it is up to 80% of the ceiling, then bent so that it never goes over it.</summary>
        public static float Apply(float sample, float ceiling)
        {
            float knee = 0.8f * ceiling, size = System.Math.Abs(sample);
            if (size <= knee) return sample;
            float room = ceiling - knee;
            float limited = knee + room * (float)System.Math.Tanh((size - knee) / room);
            return sample < 0f ? -limited : limited;
        }
    }

    internal static class VoiceUtil
    {
        private static readonly Dictionary<int, float> BaseVolumes = new Dictionary<int, float>();

        private static UnityEngine.Component GetVoiceAudioSourceForPlayer(Player player)
        {
            try
            {
                var body = player ? player.PlayerBody : null; // PlayerBodyV2
                if (body == null) return null;

                var prop = body.GetType().GetProperty("VoiceAudioSource", BindingFlags.Instance | BindingFlags.Public);
                if (prop != null)
                {
                    var a = prop.GetValue(body, null) as UnityEngine.Component;
                    if (a != null) return a;
                }
                var fld = body.GetType().GetField("voiceAudioSource", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (fld != null)
                {
                    var a = fld.GetValue(body) as UnityEngine.Component;
                    if (a != null) return a;
                }

                var audioType = typeof(UnityEngine.Component).Assembly.GetType("UnityEngine.AudioSource");
                if (audioType != null)
                    return (UnityEngine.Component)body.GetComponent(audioType) ?? (UnityEngine.Component)body.GetComponentInChildren(audioType, true);
            }
            catch { }
            return null;
        }

        private static float GetBaseVolume(UnityEngine.Component audioSrc)
        {
            if (audioSrc == null) return 1f;
            // B1572 (Unity 6.x): Object.GetInstanceID() is obsolete-as-error. The hash code is a stable
            // per-object identity for the lifetime of the AudioSource, which is all this cache needs.
            int id = audioSrc.GetHashCode();
            if (BaseVolumes.TryGetValue(id, out var v) && v > 0f) return v;

            float current = 1f;
            try
            {
                var t = audioSrc.GetType();
                var prop = t.GetProperty("volume", BindingFlags.Instance | BindingFlags.Public);
                if (prop != null && prop.CanRead) current = Convert.ToSingle(prop.GetValue(audioSrc, null));
                else
                {
                    var field = t.GetField("volume", BindingFlags.Instance | BindingFlags.Public);
                    if (field != null) current = Convert.ToSingle(field.GetValue(audioSrc));
                }
            }
            catch { current = 1f; }

            current = Mathf.Clamp01(current);
            BaseVolumes[id] = current;
            return current;
        }

        private static void SetSourceVolume(UnityEngine.Component audioSrc, float vol01)
        {
            if (audioSrc == null) return;
            try
            {
                var t = audioSrc.GetType();
                var prop = t.GetProperty("volume", BindingFlags.Instance | BindingFlags.Public);
                if (prop != null && prop.CanWrite) { prop.SetValue(audioSrc, Mathf.Clamp01(vol01), null); return; }
                var field = t.GetField("volume", BindingFlags.Instance | BindingFlags.Public);
                if (field != null) field.SetValue(audioSrc, Mathf.Clamp01(vol01));
            }
            catch (Exception e) { Debug.LogError("[LocalMute] SetSourceVolume failed: " + e); }
        }

        private static LocalMuteGainFilter EnsureGainFilter(UnityEngine.Component audioSrc)
        {
            if (audioSrc == null) return null;
            var go = audioSrc.gameObject;
            var f = go.GetComponent<LocalMuteGainFilter>();
            if (f == null) f = go.AddComponent<LocalMuteGainFilter>();
            return f;
        }

        public static void ApplyVolumeForPlayer(Player player, ulong sid)
        {
            var audio = GetVoiceAudioSourceForPlayer(player);
            if (audio == null) return;

            float baseVol = GetBaseVolume(audio);               // saved 0..1
            float pct = Mathf.Clamp(LocalMuteStore.GetVoiceVolume(sid), 0, 200);
            float gainRaw = pct / 100f;

            // Apply 2.5x multiplier for amplification above 100%
            if (gainRaw > 1f)
            {
                gainRaw = 1f + (gainRaw - 1f) * 2.5f;
            }

            // <=100%: use normal AudioSource volume (no filter gain)
            // >100% : keep source at baseVol, add post gain via filter
            float srcVol = baseVol * Mathf.Min(1f, gainRaw);
            SetSourceVolume(audio, srcVol);

            var filter = EnsureGainFilter(audio);
            if (filter != null) filter.Gain = Mathf.Max(1f, gainRaw);
        }

        private static UnityEngine.Component FindAudioSourceFromRecorder(PlayerVoiceRecorder rec)
        {
            if (!rec) return null;
            // The body's voice source, not just any AudioSource on it: wind, ice and grunts have theirs.
            var src = GetVoiceAudioSourceForPlayer(rec.GetComponent<Player>());

            // Make sure effects aren’t bypassed (so our filter runs)
            TryDisableBypassEffects(src);
            return src;
        }

        private static void TryDisableBypassEffects(UnityEngine.Component src)
        {
            if (src == null) return;
            try
            {
                var t = src.GetType();
                var bypass = t.GetProperty("bypassEffects", BindingFlags.Instance | BindingFlags.Public);
                if (bypass != null && bypass.CanWrite) bypass.SetValue(src, false, null);
            }
            catch { }
        }

        // >>> NEW main entry used by the prefix
        public static void ApplyVolumeForRecorder(PlayerVoiceRecorder rec, ulong sid)
        {
            var audio = FindAudioSourceFromRecorder(rec);
            if (audio == null) return;

            float baseVol = GetBaseVolume(audio);                  // your cached 0..1
            float pct = Mathf.Clamp(LocalMuteStore.GetVoiceVolume(sid), 0, 200);
            float gain = pct / 100f;

            // Apply 2.5x multiplier for amplification above 100%
            if (gain > 1f)
            {
                gain = 1f + (gain - 1f) * 2.5f;
            }

            // <=100%: just use AudioSource volume; >100%: keep source at base, add gain post-mix
            float srcVol = baseVol * Mathf.Min(1f, gain);
            SetSourceVolume(audio, srcVol);

            var filter = EnsureGainFilter(audio);
            if (filter != null) filter.Gain = Mathf.Max(1f, gain);
        }
        
        // === PERFORMANCE: Cache PlayerVoiceRecorder lookup ===
        private static PlayerVoiceRecorder[] _cachedRecorders;
        private static float _nextRecorderCacheRefresh;
        private const float RECORDER_CACHE_INTERVAL = 2.0f;
        
        private static PlayerVoiceRecorder[] GetCachedRecorders()
        {
            float now = Time.unscaledTime;
            if (_cachedRecorders == null || now >= _nextRecorderCacheRefresh)
            {
                _nextRecorderCacheRefresh = now + RECORDER_CACHE_INTERVAL;
                _cachedRecorders = UnityEngine.Object.FindObjectsByType<PlayerVoiceRecorder>();
            }
            return _cachedRecorders ?? new PlayerVoiceRecorder[0];
        }

        // Replace your “apply to all” methods with recorder-based passes
        public static void ApplyVolumeToAll()
        {
            try
            {
                var recs = GetCachedRecorders();
                foreach (var r in recs)
                {
                    if (r == null) continue;
                    var p = r.GetComponent<Player>();
                    var sid = RosterSnapshot.GetSteamId(p);
                    ApplyVolumeForRecorder(r, sid);
                }
            }
            catch (Exception e) { Debug.LogError("[LocalMute] ApplyVolumeToAll error: " + e); }
        }

        public static void ApplyVolumeToAllForSteamId(ulong sid)
        {
            try
            {
                var recs = GetCachedRecorders();
                foreach (var r in recs)
                {
                    if (r == null) continue;
                    var p = r.GetComponent<Player>();
                    if (RosterSnapshot.GetSteamId(p) == sid)
                        ApplyVolumeForRecorder(r, sid);
                }
            }
            catch (Exception e) { Debug.LogError("[LocalMute] ApplyVolumeToAllForSteamId error: " + e); }
        }
    }
}
#endregion
#region Message helpers
// ------------------------------- Chat helpers (chat prefill, Tab swallow) -------------------------------

internal static class ChatPrefillUtil
{

    // Right Arrow -> jump caret to end (and clear any selection)
    public static void InstallRightArrowJumpToEnd(UnityEngine.UIElements.TextField tf)
    {
        if (tf == null) return;
        if (tf.userData as string == "LM_RightHooked") return;

        tf.userData = "LM_RightHooked";

        tf.RegisterCallback<KeyDownEvent>(e =>
        {
            if (e.keyCode == KeyCode.RightArrow)
            {
                int len = tf.value?.Length ?? 0;
                tf.cursorIndex = len;
                tf.selectIndex = len; // no highlight
                e.StopPropagation();
            }
        }, TrickleDown.TrickleDown);
    }
        public static void InstallTabSwallow(VisualElement ve)
    {
        if (ve == null) return;
        if (ve.userData as string == "LM_TabHooked") return;

        ve.userData = "LM_TabHooked";
        ve.focusable = true;                  // needs focusable to receive KeyDownEvent
        ve.pickingMode = PickingMode.Position;

        ve.RegisterCallback<KeyDownEvent>(e =>
        {
            if (e.keyCode == KeyCode.Tab)
            {
                e.StopImmediatePropagation(); // prevent scoreboard/chat default Tab behavior
            }
        }, TrickleDown.TrickleDown);
    }

    public static bool TryOpenChatAndSet(string text)
    {
        try
        {
            Debug.Log($"[LocalMute] Trying direct chat manipulation with text: '{text}'");
            var chat = PoncePuck.Compat.Game.Chat;
            if (chat == null) 
            {
                Debug.Log("[LocalMute] UIChat not found");
                return false;
            }
            Debug.Log("[LocalMute] UIChat found, attempting to set text...");

            // B1572: open the input the same way the chat key does (ChatInputRequested); that
            // focuses the view and shows + clears the text field, which we then fill in.
            if (!PoncePuck.Compat.Game.OpenChatInput(false))
            {
                Debug.Log("[LocalMute] Chat input could not be opened (chat unavailable right now)");
                return false;
            }

            var tf = PoncePuck.Compat.Game.ChatTextField;
            if (tf != null)
            {
                void Apply()
                {
                    tf.value = text;
                    FocusEndNoSelect(tf);           // ⬅️ caret at end, no selection
                    InstallRightArrowJumpToEnd(tf);
                    InstallTabSwallow(tf);        // swallow Tab while typing
                }
                
                void InstallTabSwallow(UnityEngine.UIElements.TextField textField)
                {
                    if (textField == null) return;
                    if (textField.userData as string == "LM_TabSwallow") return;
                    textField.userData = "LM_TabSwallow";
                    textField.RegisterCallback<KeyDownEvent>(e =>
                    {
                        if (e.keyCode == KeyCode.Tab)
                        {
                            e.StopPropagation();
                        }
                    }, TrickleDown.TrickleDown);
                }
            
                // do it now and next tick in case chat UI overwrites once on focus
                Apply();
                tf.schedule.Execute(Apply).ExecuteLater(0);
                return true;
            }
        }
        catch { }
        return false;
    }
public static void FocusEndNoSelect(UnityEngine.UIElements.TextField tf)
{
    if (tf == null) return;

    // 1) Don’t auto-select all on focus
    try { tf.selectAllOnFocus = false; } catch {} // (exists on TextInputBaseField in Unity 6)

    void MoveEnd()
    {
        int len = tf.value?.Length ?? 0;
        tf.cursorIndex = len;
        tf.selectIndex = len; // no highlight
    }

    // 2) Do it now, and again after focus settles
    tf.Focus();
    MoveEnd();
    tf.schedule.Execute(MoveEnd).ExecuteLater(0);
    tf.schedule.Execute(MoveEnd).ExecuteLater(50);    // one more frame for stubborn UIs

    // 3) If the game re-focuses the field later, keep forcing end
    tf.RegisterCallback<FocusInEvent>(_ => MoveEnd(), TrickleDown.TrickleDown);
}

    public static System.Collections.IEnumerator DelayedPrefill(string text)
    {
        // Wait for Tab to be released before proceeding (using Input System)
        Debug.Log("[LocalMute] Waiting for Tab to be released...");
        
        // Check if Input System is available
        UnityEngine.InputSystem.Keyboard keyboard = null;
        bool useInputSystem = false;
        
        try
        {
            keyboard = UnityEngine.InputSystem.Keyboard.current;
            useInputSystem = keyboard != null;
        }
        catch (System.Exception e)
        {
            Debug.Log($"[LocalMute] Input System not available: {e.Message}");
            useInputSystem = false;
        }
        
        if (useInputSystem && keyboard != null)
        {
            // Wait for Tab release using Input System
            while (keyboard.tabKey.isPressed)
            {
                yield return null; // Wait one frame
            }
            Debug.Log("[LocalMute] Tab released (Input System)");
            yield return new WaitForSeconds(0.1f); // Small additional delay
        }
        else
        {
            // Fallback to timed delay if Input System fails
            Debug.Log("[LocalMute] Using fallback delay");
            yield return new WaitForSeconds(0.5f); // Longer delay as fallback
        }
        
        Debug.Log($"[LocalMute] Attempting delayed prefill: '{text}'");
        
        bool success = PoncePuck.Keybinds.KeybindRunner.OpenChatWithPrefill(text) || TryOpenChatAndSet(text);
        if (success)
        {
            Debug.Log("[LocalMute] Delayed prefill successful");
        }
        else
        {
            Debug.LogWarning("[LocalMute] Delayed prefill failed");
        }
    }

    }
#endregion
#region UI helpers / ScoreboardUtil
// ------------------------------- UI helpers (overlay & scoreboard) -------------------------------
internal static class ScoreboardUtil
{

    // (Reference: same approach as your Keybinds panel to normalize text & foreground UI.)  // :contentReference[oaicite:2]{index=2}

    // ===== Strip [D] and [A] tags from player names for admin commands =====
    internal static string StripAdminTags(string playerName)
    {
        if (string.IsNullOrEmpty(playerName)) return playerName;
        
        // Remove [D] and [A] tags (case-insensitive, with or without spaces)
        playerName = System.Text.RegularExpressions.Regex.Replace(playerName, @"\[D\]\s*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        playerName = System.Text.RegularExpressions.Regex.Replace(playerName, @"\[A\]\s*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        
        return playerName.Trim();
    }

    // ===== Extract server name from scoreboard UI =====
    public static string GetServerNameFromScoreboard()
    {
        try
        {
            var scoreboard = PoncePuck.Compat.Game.Scoreboard;
            if (scoreboard != null)
            {
                // B1572: the scoreboard is a UI.Window whose Title is filled from Server.Name by
                // UIScoreboard.StyleServer (or the literal "SERVER" when the player has turned on
                // "hide server identity" - that is not a name, so treat it as unknown).
                var window = AccessTools.Field(typeof(UIScoreboard), "scoreboard")?.GetValue(scoreboard) as global::UI.Window;
                string title = window != null ? window.Title : null;
                if (!string.IsNullOrEmpty(title) && !(SettingsManager.HideServerIdentity && title == "SERVER"))
                    return StripRichTextTags(title);
            }
        }
        catch (Exception e) 
        { 
            Debug.LogWarning($"[LocalMute] GetServerNameFromScoreboard failed: {e.Message}");
        }
        return "";
    }

    private static string StripRichTextTags(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var sb = new System.Text.StringBuilder(s.Length);
        bool tag = false;
        foreach (var ch in s)
        {
            if (ch == '<') { tag = true; continue; }
            if (ch == '>') { tag = false; continue; }
            if (!tag) sb.Append(ch);
        }
        return sb.ToString();
    }

    // ===== scoreboard menus: the game's own dropdown (UIContextMenu) =====
    // LEFT click opens the game's player items (VIEW STEAM PROFILE, MUTE, VOTE KICK, and KICK / BAN
    // for moderators, exactly as its right-click menu has them) plus ours: SAVE, BLOCK and
    // NOTES & VOLUME. RIGHT click is the game's own menu, or, with admin mode on, the admin
    // commands. Every item acts at once, like the game's own items (no confirmation popups).

    private static readonly MethodInfo _gameItemsMethod =
        typeof(UIScoreboard).GetMethod("GetPlayerContextMenuItems", BindingFlags.Static | BindingFlags.NonPublic);

    private static readonly string[] MuteDurations = { "1m", "5m", "10m", "30m", "1h", "2h", "6h", "12h", "1d", "3d", "1w", "2w", "4w" };

    // The items the game's own scoreboard menu would show for this player.
    private static List<ContextMenuItem> GameItems(Player player)
    {
        try
        {
            var items = _gameItemsMethod != null ? _gameItemsMethod.Invoke(null, new object[] { player }) as List<ContextMenuItem> : null;
            if (items != null) return items;
        }
        catch (Exception e) { Debug.LogWarning("[LocalMute] Game scoreboard menu items unavailable: " + e.Message); }
        return PlayerContextMenuUtils.CreateProfileMenu(player.SteamId);
    }

    private static void OpenGameMenu(UIScoreboard ui, VisualElement row, Vector2 position, List<ContextMenuItem> items)
    {
        if (items == null || items.Count == 0) return;
        try { EventManager.Trigger(new ContextMenuOpenRequested(ui, position, items, row)); }
        catch (Exception e) { Debug.LogError("[LocalMute] Could not open the scoreboard menu: " + e); }
    }

    public static void OpenPlayerMenu(UIScoreboard ui, VisualElement row, Player player, Vector2 position)
    {
        if (!player) return;
        var items = GameItems(player);

        string steamId = player.SteamId;
        ulong sid;
        if (!player.IsLocalPlayer && !player.IsBot && ulong.TryParse(steamId, out sid) && sid != 0)
        {
            string name = PoncePuck.Compat.Game.Username(player);
            if (string.IsNullOrEmpty(name)) name = "Unknown";
            string profileUrl = "https://steamcommunity.com/profiles/" + steamId;
            string number = "";
            try { int n = player.Number; if (n > 0 && n < 100) number = n.ToString(); } catch { }

            bool saved = LocalMuteStore.IsSaved(steamId);
            bool blocked = LocalMuteStore.IsBlocked(steamId) || (LocalMuteStore.IsTextMuted(sid) && LocalMuteStore.IsVoiceMuted(sid));

            if (!blocked)
                items.Add(new ContextMenuItem(saved ? "UNSAVE" : "SAVE", () =>
                {
                    if (LocalMuteStore.IsSaved(steamId)) LocalMuteStore.RemoveFromSaved(steamId);
                    else LocalMuteStore.AddToSaved(steamId, name, profileUrl, number);
                    AfterSocialChange(sid);
                }));
            if (!saved)
                items.Add(new ContextMenuItem(blocked ? "UNBLOCK" : "BLOCK", () =>
                {
                    if (blocked)
                    {
                        LocalMuteStore.ToggleFullMute(sid, false);
                        LocalMuteStore.RemoveFromBlocked(steamId);
                    }
                    else
                    {
                        LocalMuteStore.ToggleFullMute(sid, true);
                        LocalMuteStore.AddToBlocked(steamId, name, profileUrl);
                    }
                    AfterSocialChange(sid);
                }));
            int jersey = -1;
            try { jersey = player.Number; } catch { }
            if (PoncePuck.Keybinds.Mentions.Enabled && !blocked)
                items.Add(new ContextMenuItem("MENTION", () =>
                {
                    if (player) LocalMuteRunner.Run(ChatPrefillUtil.DelayedPrefill("@" + PoncePuck.Keybinds.Mentions.NameFor(player) + " "));
                }));
            items.Add(new ContextMenuItem("NOTES & VOLUME", () =>
                PoncePuck.Keybinds.KeybindRunner.Instance?.OpenPlayerDetails(steamId, name, jersey)));
        }

        OpenGameMenu(ui, row, position, items);
    }

    public static void OpenAdminMenu(UIScoreboard ui, VisualElement row, Player player, Vector2 position)
    {
        if (!player) return;
        string name = StripAdminTags(PoncePuck.Compat.Game.Username(player) ?? "");
        if (string.IsNullOrEmpty(name)) name = "Unknown";

        var items = new List<ContextMenuItem>();
        // KICK / BAN are the game's own (it gives them to server admins as well as moderators).
        if (CanModerate(player))
        {
            items.Add(new ContextMenuItem("KICK", () => { if (player) EventManager.Trigger(new KickRequested(player)); }));
            items.Add(new ContextMenuItem("BAN", () => { if (player) EventManager.Trigger(new BanRequested(player)); }));
        }
        items.Add(new ContextMenuItem("MUTE...", () => OpenMuteDurations(ui, row, position, name)));
        items.Add(new ContextMenuItem("UNMUTE", () => SendChatCommand("/unmute " + name)));
        items.Add(new ContextMenuItem("INFO", () => SendChatCommand("/whoami " + name)));
        items.Add(new ContextMenuItem("FREEZE", () => SendChatCommand("/freeze " + name)));
        items.Add(new ContextMenuItem("UNFREEZE", () => SendChatCommand("/unfreeze " + name)));
        items.Add(new ContextMenuItem("SWAP", () => LocalMuteRunner.Run(ChatPrefillUtil.DelayedPrefill("/swap " + name + " "))));
        items.Add(new ContextMenuItem("CHANGE TEAM", () => LocalMuteRunner.Run(ChatPrefillUtil.DelayedPrefill("/ct " + name + " "))));
        OpenGameMenu(ui, row, position, items);
    }

    // Second dropdown in the same place: pick how long to mute for.
    private static void OpenMuteDurations(UIScoreboard ui, VisualElement row, Vector2 position, string name)
    {
        var items = new List<ContextMenuItem>();
        foreach (var d in MuteDurations)
        {
            string duration = d;
            items.Add(new ContextMenuItem("MUTE " + duration.ToUpperInvariant(), () => SendChatCommand("/mute " + name + " " + duration)));
        }
        OpenGameMenu(ui, row, position, items);
    }

    // Same rule as the game's scoreboard uses for its KICK / BAN items.
    private static bool CanModerate(Player player)
    {
        try
        {
            var local = PlayerRegistry.LocalPlayer;
            return local && PlayerUtils.HasPermission(local, PlayerPermission.Moderator)
                && PlayerModerationUtils.GetRequestOutcome(local, player) == ModerationRequestOutcome.Allowed;
        }
        catch { return false; }
    }

    private static void AfterSocialChange(ulong sid)
    {
        RefreshRowForSteamId(sid);
        try { PoncePuck.Keybinds.KeybindRunner.Instance?.RefreshUI(); } catch { }
    }

    public static VisualElement GetPlayerRow(UIScoreboard ui, Player player)
    {
        // B1572: rows live in UIScoreboard.playerRows (TableRows<Player>), keyed by Player.
        return PoncePuck.Compat.Game.ScoreboardRow(ui, player);
    }

    // A scoreboard row is created for one Player and reused for that player until they leave
    // (TableRows is keyed by Player), so the row -> player link can be recorded once.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<VisualElement, Player> _rowPlayers =
        new System.Runtime.CompilerServices.ConditionalWeakTable<VisualElement, Player>();

    private static void RememberRowPlayer(VisualElement row, Player player)
    {
        if (row == null || !player) return;
        Player existing;
        if (_rowPlayers.TryGetValue(row, out existing))
        {
            if (ReferenceEquals(existing, player)) return;
            _rowPlayers.Remove(row);
        }
        _rowPlayers.Add(row, player);
    }

    private static Player GetRowPlayer(VisualElement row)
    {
        Player p;
        return row != null && _rowPlayers.TryGetValue(row, out p) && p ? p : null;
    }

    // ===== giving way to the Ponce Arena mod =====
    // Ponce Arena has its own player menu, admin menu and name colors on the scoreboard, and puts
    // these two classes on every row it has hooked. Those rows are left to it. Our handlers can be
    // on the same row, because we may load first and it can be switched on later, so they check on
    // every click.
    private const string ArenaLeftClickMark = "LM_LeftClickBound";
    private const string ArenaRightClickMark = "LM_RightClickBound";

    // Our own marks. They must differ from Ponce Arena's: it skips a row that already has its marks,
    // so its menus never opened while both mods used the same names.
    private const string LeftClickMark = "PPKB_LeftClickBound";
    private const string RightClickMark = "PPKB_RightClickBound";

    public static bool IsArenaRow(VisualElement row)
    {
        return row != null && (row.ClassListContains(ArenaLeftClickMark) || row.ClassListContains(ArenaRightClickMark));
    }

    // LEFT click opens our player menu; swallow the game's own left-click handling on the row
    public static void BindLeftClickOpensMenu(UIScoreboard ui, VisualElement row, Player rowPlayer)
    {
        if (row == null) return;
        RememberRowPlayer(row, rowPlayer);
        if (row.ClassListContains(LeftClickMark)) return;

        void Swallow(VisualElement ve)
        {
            ve.RegisterCallback<PointerDownEvent>((PointerDownEvent e) =>
            {
                if (e.button != (int)MouseButton.LeftMouse || IsArenaRow(row)) return;
                e.StopImmediatePropagation(); e.StopPropagation();
            }, TrickleDown.TrickleDown);

            ve.RegisterCallback<ClickEvent>((ClickEvent e) =>
            {
                if (IsArenaRow(row)) return;
                e.StopImmediatePropagation(); e.StopPropagation();
            }, TrickleDown.TrickleDown);
        }
        Swallow(row);
        foreach (var c in row.Children()) Swallow(c);

        row.RegisterCallback<PointerUpEvent>((PointerUpEvent ev) =>
        {
            if (ev.button != (int)MouseButton.LeftMouse || IsArenaRow(row)) return;
            try
            {
                var player = GetRowPlayer(row);
                if (player != null) OpenPlayerMenu(ui, row, player, ev.position);
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Scoreboard player menu failed: " + e); }
            ev.StopPropagation();
        });

        row.AddToClassList(LeftClickMark);
    }

    public static void BindRightClickOpensAdminMenu(UIScoreboard ui, VisualElement row, Player rowPlayer)
    {
        if (row == null) return;
        RememberRowPlayer(row, rowPlayer);
        if (row.ClassListContains(RightClickMark)) return;

        // The game opens its own menu on right-click, from a PointerUp handler on this same row.
        // Register on the trickle-down phase so that, while admin mode is on, the admin menu
        // replaces it; with admin mode off the event is left alone and the game's menu opens.
        row.RegisterCallback<PointerUpEvent>((PointerUpEvent ev) =>
        {
            if (ev.button != (int)MouseButton.RightMouse || IsArenaRow(row)) return;
            if (!LocalMuteStore.IsAdminModeEnabled()) return;
            try
            {
                var player = GetRowPlayer(row);
                if (player != null) OpenAdminMenu(ui, row, player, ev.position);
            }
            catch (Exception e) { Debug.LogError("[LocalMute] Scoreboard admin menu failed: " + e); }
            ev.StopImmediatePropagation();
            ev.StopPropagation();
        }, TrickleDown.TrickleDown);

        row.AddToClassList(RightClickMark);
    }

    private static void SendChatCommand(string command)
    {
        try
        {
            var keybindRunner = UnityEngine.Object.FindAnyObjectByType<PoncePuck.Keybinds.KeybindRunner>();
            if (keybindRunner != null)
            {
                keybindRunner.SendChatMessage(command);
                Debug.Log($"[LocalMute] Sent command via KeybindRunner: {command}");
            }
            else
            {
                Debug.LogWarning("[LocalMute] KeybindRunner not found, cannot send command");
            }
        }
        catch (Exception e)
        {
            Debug.LogError($"[LocalMute] Failed to send command '{command}': {e}");
        }
    }

    public static void RefreshRowForSteamId(ulong sid)
    {
        try
        {
            var ui = PoncePuck.Compat.Game.Scoreboard;
            if (ui == null) return;
            foreach (var p in PoncePuck.Compat.Game.Players)
            {
                if (!p) continue;
                if (RosterSnapshot.GetSteamId(p) == sid)
                {
                    LocalMuteClientMod.Scoreboard_UpdatePlayerUI(ui, p);
                    break;
                }
            }
        }
        catch (Exception e) { Debug.LogError("[LocalMute] RefreshRowForSteamId error: " + e); }
    }

    // Our "locally muted" decoration around the scoreboard name. Kept as an exact prefix/suffix so
    // it can be removed again without touching any rich text that is part of the name itself.
    private const string MutedNamePrefix = "<color=#808080><s>";
    private const string MutedNameSuffix = "</s></color>";

    public static void ApplyPlayerStyling_NameOnly(VisualElement row, Player player, bool muted, bool saved)
    {
        try
        {
            if (row == null || !player) return;

            // B1572: the name cell holds a Label named "UsernameLabel" (next to the mute and
            // supporter icons). Fall back to the longest label for safety if that ever changes.
            var nameLabel = row.Q<Label>("UsernameLabel");
            if (nameLabel == null)
            {
                var labels = row.Query<Label>().ToList();
                if (labels == null || labels.Count == 0) return;
                nameLabel = labels.OrderByDescending(l => (l.text ?? "").Length).FirstOrDefault();
            }
            if (nameLabel == null) return;

            // Remove our previous styling. The game rewrites this label on every scoreboard render,
            // so this only matters when we restyle between renders (e.g. right after a mute toggle).
            string cleanText = nameLabel.text ?? "";
            if (cleanText.StartsWith(MutedNamePrefix, StringComparison.Ordinal) &&
                cleanText.EndsWith(MutedNameSuffix, StringComparison.Ordinal) &&
                cleanText.Length >= MutedNamePrefix.Length + MutedNameSuffix.Length)
            {
                cleanText = cleanText.Substring(MutedNamePrefix.Length,
                    cleanText.Length - MutedNamePrefix.Length - MutedNameSuffix.Length);
            }

            // Saved players always appear normal; muted/blocked players get strikethrough + grey.
            string wanted = (!saved && muted) ? MutedNamePrefix + cleanText + MutedNameSuffix : cleanText;
            if (!string.Equals(nameLabel.text, wanted, StringComparison.Ordinal))
                nameLabel.text = wanted;
            nameLabel.style.opacity = 1f;
        }
        catch (Exception e) { Debug.LogError("[LocalMute] ApplyPlayerStyling_NameOnly error: " + e); }
    }

    // Public profile open with fallbacks (scoreboard -> Steam overlay -> web)
}
public static class PlayerTypingDetector
{
    // Track which players are currently typing or talking
    private static Dictionary<ulong, PlayerActivity> _playerActivities = new Dictionary<ulong, PlayerActivity>();
    private static Dictionary<ulong, float> _lastVoiceActivity = new Dictionary<ulong, float>();
    
    public class PlayerActivity
    {
        public string PlayerName;
        public bool IsTyping;
        public bool IsTalking;
        public float LastTypingTime;
        public float LastTalkingTime;
    }
    
    public static void UpdateVoiceActivity(ulong steamId, string playerName)
    {
        _lastVoiceActivity[steamId] = Time.time;
        
        if (!_playerActivities.ContainsKey(steamId))
        {
            _playerActivities[steamId] = new PlayerActivity { PlayerName = playerName };
        }
        else if (string.IsNullOrEmpty(_playerActivities[steamId].PlayerName))
        {
            _playerActivities[steamId].PlayerName = playerName;
        }
        
        _playerActivities[steamId].IsTalking = true;
        _playerActivities[steamId].LastTalkingTime = Time.time;
    }
    
    private static Player[] _cachedPlayers;
    private static float _lastPlayerCacheTime = 0f;
    private const float PLAYER_CACHE_INTERVAL = 2.0f; // Cache players for 2 seconds
    
    public static void Poll()
    {
        try
        {
            float currentTime = Time.time;
            var playersToRemove = new List<ulong>();
            
            // Cache player list to avoid expensive FindObjectsByType calls every 0.5s
            if (_cachedPlayers == null || currentTime - _lastPlayerCacheTime > PLAYER_CACHE_INTERVAL)
            {
                _cachedPlayers = UnityEngine.Object.FindObjectsByType<Player>();
                _lastPlayerCacheTime = currentTime;
            }
            
            var activePlayers = new HashSet<ulong>();
            
            // One-time diagnostic logging - DISABLED to reduce console spam
            //if (!_hasLoggedPlayerStructure && _cachedPlayers != null && _cachedPlayers.Length > 0)
            //{
            //    LogPlayerStructure(_cachedPlayers[0]);
            //    _hasLoggedPlayerStructure = true;
            //}
            
            if (_cachedPlayers != null)
            {
                foreach (var p in _cachedPlayers)
                {
                    if (p == null) continue; // Player might have disconnected
                    
                    ulong sid = RosterSnapshot.GetSteamId(p);
                    if (sid == 0) continue;
                    
                    activePlayers.Add(sid);
                    bool isTyping = IsTyping(p);
                    bool isTalking = IsTalking(p); // Check actual PlayerVoiceRecorder.IsRecording
                    string playerName = PoncePuck.Compat.Game.Username(p);
                    
                    if (!_playerActivities.ContainsKey(sid))
                    {
                        _playerActivities[sid] = new PlayerActivity { PlayerName = playerName };
                    }
                    else if (string.IsNullOrEmpty(_playerActivities[sid].PlayerName))
                    {
                        _playerActivities[sid].PlayerName = playerName;
                    }
                    
                    // Update typing status
                    if (isTyping)
                    {
                        _playerActivities[sid].IsTyping = true;
                        _playerActivities[sid].LastTypingTime = currentTime;
                    }
                    else if (currentTime - _playerActivities[sid].LastTypingTime > 1.0f)
                    {
                        _playerActivities[sid].IsTyping = false;
                    }
                    
                    // Update talking status from direct check
                    if (isTalking)
                    {
                        _playerActivities[sid].IsTalking = true;
                        _playerActivities[sid].LastTalkingTime = currentTime;
                    }
                    else if (currentTime - _playerActivities[sid].LastTalkingTime > 0.5f)
                    {
                        _playerActivities[sid].IsTalking = false;
                    }
                }
            }
            
            // Update voice/talking status based on recent activity
            foreach (var kvp in _playerActivities)
            {
                ulong sid = kvp.Key;
                var activity = kvp.Value;
                
                // Check if voice activity is recent (within last 0.5 seconds)
                if (_lastVoiceActivity.ContainsKey(sid))
                {
                    if (currentTime - _lastVoiceActivity[sid] > 0.5f)
                    {
                        activity.IsTalking = false;
                    }
                }
                else
                {
                    activity.IsTalking = false;
                }
                
                // Remove inactive players
                if (!activity.IsTyping && !activity.IsTalking)
                {
                    if (!activePlayers.Contains(sid) || 
                        (currentTime - activity.LastTypingTime > 2.0f && currentTime - activity.LastTalkingTime > 2.0f))
                    {
                        playersToRemove.Add(sid);
                    }
                }
            }
            
            // Clean up inactive players
            foreach (var sid in playersToRemove)
            {
                _playerActivities.Remove(sid);
                _lastVoiceActivity.Remove(sid);
            }
        }
        catch (Exception e)
        {
            Debug.LogError($"[LocalMute] PlayerTypingDetector.Poll error: {e}");
        }
    }
    
    private static bool IsTyping(Player p)
    {
        // NOTE: The game doesn't network-sync typing status across players.
        // We can only detect LOCAL player typing by checking UIChat focus.
        // Remote player typing detection would require the game to add network sync.
        
        // For now, we'll return false since there's no per-player typing indicator
        // The voice detection works great though via PlayerVoiceRecorder.IsRecording!
        return false;
        
        // Alternative approach: Check if this is the local player and UIChat is focused
        // But that would only show YOUR typing, not others' typing
    }
    
    // Check if a player is talking by examining their PlayerVoiceRecorder component
    private static bool IsTalking(Player p)
    {
        try
        {
            var recorder = p.GetComponent<PlayerVoiceRecorder>();
            if (recorder != null)
            {
                // Use the actual field name from the game's source code
                return recorder.IsRecording;
            }
        }
        catch { }
        return false;
    }

    
    // Method 2: Check UIChat for active typing (alternative approach)
    private static HashSet<ulong> CheckUIChatForTyping()
    {
        var typingPlayers = new HashSet<ulong>();
        try
        {
            var chat = UnityEngine.Object.FindAnyObjectByType<UIChat>(UnityEngine.FindObjectsInactive.Include);
            if (chat == null) return typingPlayers;
            
            var chatType = chat.GetType();
            
            // Look for input field or text field that might indicate typing
            var inputField = chatType.GetField("_inputField", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? chatType.GetField("inputField", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? chatType.GetField("m_inputField", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            
            if (inputField != null)
            {
                var input = inputField.GetValue(chat);
                if (input != null)
                {
                    // Check if the chat is focused/active
                    var isFocused = false;
                    
                    // Try UIToolkit TextField
                    if (input is UnityEngine.UIElements.TextField textField)
                    {
                        isFocused = textField.focusController?.focusedElement == textField;
                    }
                    // Try legacy InputField
                    else
                    {
                        var focusedProp = input.GetType().GetProperty("isFocused", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (focusedProp != null && focusedProp.PropertyType == typeof(bool))
                            isFocused = (bool)focusedProp.GetValue(input);
                    }
                    
                    if (isFocused)
                    {
                        // The local player is typing - we'd need to get local player's Steam ID
                        // This is less useful for remote player detection but good for local
                    }
                }
            }
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[LocalMute] CheckUIChatForTyping error: {e}");
        }
        
        return typingPlayers;
    }
    
    // Diagnostic: Log Player class structure once to help find typing-related fields
    private static void LogPlayerStructure(Player player)
    {
        try
        {
            var playerType = player.GetType();
            Debug.Log($"[PlayerTypingDetector] === Player Class Structure Analysis ===");
            Debug.Log($"[PlayerTypingDetector] Full Type Name: {playerType.FullName}");
            
            // Log all fields
            var fields = playerType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Debug.Log($"[PlayerTypingDetector] === Fields ({fields.Length}) ===");
            foreach (var field in fields)
            {
                var typeName = field.FieldType.Name;
                if (field.Name.ToLower().Contains("typ") || 
                    field.Name.ToLower().Contains("chat") || 
                    field.Name.ToLower().Contains("input") ||
                    field.Name.ToLower().Contains("voice") ||
                    field.Name.ToLower().Contains("talk"))
                {
                    Debug.Log($"[PlayerTypingDetector] *** {field.Name} : {typeName} (potential match!)");
                }
                else if (field.FieldType == typeof(bool) || typeName.Contains("NetworkVariable"))
                {
                    Debug.Log($"[PlayerTypingDetector] {field.Name} : {typeName}");
                }
            }
            
            // Log all properties
            var properties = playerType.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Debug.Log($"[PlayerTypingDetector] === Properties ({properties.Length}) ===");
            foreach (var prop in properties)
            {
                var typeName = prop.PropertyType.Name;
                if (prop.Name.ToLower().Contains("typ") || 
                    prop.Name.ToLower().Contains("chat") || 
                    prop.Name.ToLower().Contains("input") ||
                    prop.Name.ToLower().Contains("voice") ||
                    prop.Name.ToLower().Contains("talk"))
                {
                    Debug.Log($"[PlayerTypingDetector] *** {prop.Name} : {typeName} (potential match!)");
                }
                else if (prop.PropertyType == typeof(bool) || typeName.Contains("NetworkVariable"))
                {
                    Debug.Log($"[PlayerTypingDetector] {prop.Name} : {typeName}");
                }
            }
            
            Debug.Log($"[PlayerTypingDetector] === End of Player Structure ===");
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[PlayerTypingDetector] LogPlayerStructure error: {e}");
        }
    }
}
#endregion




