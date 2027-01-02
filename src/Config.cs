using System;
using System.Collections.Generic;

namespace PoncePuck.Keybinds
{
    // Position enum for the 6 hockey positions (plus Spectator for streamers / setup)
    public enum HockeyPosition
    {
        None = 0,
        LeftWing = 1,      // LW
        Center = 2,        // C
        RightWing = 3,     // RW
        LeftDefense = 4,   // LD
        RightDefense = 5,  // RD
        Goalie = 6,        // G
        Spectator = 7      // SPEC
    }

    // Setting types that can be overridden per position
    public enum PositionSettingType
    {
        FOV = 0,
        CameraAngle = 1,
        Handedness = 2,
        StickSensitivity = 3,
        LookSensitivity = 4,
        ChatOpacity = 5,
        ChatScale = 6,
        MinimapOpacity = 7,
        MinimapBackgroundOpacity = 8,
        MinimapHorizontalPosition = 9,
        MinimapVerticalPosition = 10,
        MinimapScale = 11
    }

    // A single position setting override entry
    [Serializable]
    public class PositionSettingEntry
    {
        public HockeyPosition position = HockeyPosition.None;
        public PositionSettingType settingType = PositionSettingType.FOV;
        public string value = "";  // String value that gets parsed based on settingType
    }

    // Config for all position-specific settings (kept for migration, use CommandKeybindConfig.positionSettings instead)
    [Serializable]
    public class PositionSettingsConfig
    {
        public List<PositionSettingEntry> entries = new List<PositionSettingEntry>();
    }

    [Serializable]
    public class CommandKeybindConfig
    {
        public List<string> extraCommands = new List<string>(); // "/vs:J"
        public List<string> prefills = new List<string>();      // "<text>|<KEY>": KEY opens chat pre-filled with <text>

        // The player's own page in the game's quick chat box: "ALL|gg", "TEAM|man on"
        public List<string> quickChats = new List<string> { "ALL|ggs", "TEAM|gpas!" };
        // Keys that open it: none until the player picks one (1 to 5 open the game's own pages)
        public List<string> quickChatKeys = new List<string>();
        // Key 6 opened it by default until 2026-12-22; that old default is taken off once
        public bool quickChatOldKeyCleared;
        // Typing / in chat lists the commands, and the players for a command that needs one (default on)
        public bool suggestCommands = true;

        // Position-specific settings stored as strings: "POSITION:SETTINGTYPE:VALUE"
        // e.g., "RW:FOV:90", "G:Handedness:Left"
        public List<string> positionSettingsRaw = new List<string>();

        // Game keys per position: "POSITION|ACTION|MODIFIER|KEY", e.g. "G|Stop||<Mouse>/leftButton"
        public List<string> positionKeys = new List<string>();

        // The position whose settings a pulled goalie gets (/gpull): "C", "LD"..., "" for the player's usual settings
        public string pulledGoaliePosition = "";

        // Runtime-only parsed list (not serialized)
        [NonSerialized]
        public List<PositionSettingEntry> positionSettings = new List<PositionSettingEntry>();

        // Call this after loading to parse raw strings into entries
        public void ParsePositionSettings()
        {
            positionSettings = new List<PositionSettingEntry>();
            foreach (var raw in positionSettingsRaw)
            {
                var parts = raw.Split(':');
                if (parts.Length >= 3)
                {
                    var entry = new PositionSettingEntry
                    {
                        position = ParsePosition(parts[0]),
                        settingType = ParseSettingType(parts[1]),
                        value = parts[2]
                    };
                    if (entry.position != HockeyPosition.None)
                        positionSettings.Add(entry);
                }
            }
        }
        
        // Call this before saving to convert entries back to raw strings
        public void SerializePositionSettings()
        {
            positionSettingsRaw = new List<string>();
            foreach (var entry in positionSettings)
            {
                if (entry.position != HockeyPosition.None && !string.IsNullOrEmpty(entry.value))
                {
                    var posStr = PositionToShortString(entry.position);
                    var typeStr = SettingTypeToString(entry.settingType);
                    positionSettingsRaw.Add($"{posStr}:{typeStr}:{entry.value}");
                }
                else
                {
                    // Surfaces silent drops — useful when an entry was added to
                    // positionSettings but lost on the way to disk (the classic
                    // Minimap Vertical save bug).
                    UnityEngine.Debug.LogWarning(
                        $"[PPKB] SerializePositionSettings DROPPED entry: pos={entry.position}, " +
                        $"type={entry.settingType}, value=\"{entry.value ?? "<null>"}\"");
                }
            }
        }
        
        internal static HockeyPosition ParsePosition(string s)
        {
            switch (s.ToUpper())
            {
                case "LW": return HockeyPosition.LeftWing;
                case "C": return HockeyPosition.Center;
                case "RW": return HockeyPosition.RightWing;
                case "LD": return HockeyPosition.LeftDefense;
                case "RD": return HockeyPosition.RightDefense;
                case "G": return HockeyPosition.Goalie;
                case "SPEC": return HockeyPosition.Spectator;
                default: return HockeyPosition.None;
            }
        }
        
        private static PositionSettingType ParseSettingType(string s)
        {
            switch (s.ToUpper())
            {
                case "FOV": return PositionSettingType.FOV;
                case "CAMERAANGLE": return PositionSettingType.CameraAngle;
                case "HANDEDNESS": return PositionSettingType.Handedness;
                case "STICKSENSITIVITY": return PositionSettingType.StickSensitivity;
                case "LOOKSENSITIVITY": return PositionSettingType.LookSensitivity;
                case "CHATOPACITY": return PositionSettingType.ChatOpacity;
                case "CHATSCALE": return PositionSettingType.ChatScale;
                case "MINIMAPOPACITY": return PositionSettingType.MinimapOpacity;
                case "MINIMAPBACKGROUNDOPACITY": return PositionSettingType.MinimapBackgroundOpacity;
                case "MINIMAPHORIZONTALPOSITION": return PositionSettingType.MinimapHorizontalPosition;
                case "MINIMAPVERTICALPOSITION": return PositionSettingType.MinimapVerticalPosition;
                case "MINIMAPSCALE": return PositionSettingType.MinimapScale;
                default: return PositionSettingType.FOV;
            }
        }
        
        internal static string PositionToShortString(HockeyPosition pos)
        {
            switch (pos)
            {
                case HockeyPosition.LeftWing: return "LW";
                case HockeyPosition.Center: return "C";
                case HockeyPosition.RightWing: return "RW";
                case HockeyPosition.LeftDefense: return "LD";
                case HockeyPosition.RightDefense: return "RD";
                case HockeyPosition.Goalie: return "G";
                case HockeyPosition.Spectator: return "SPEC";
                default: return "NONE";
            }
        }
        
        private static string SettingTypeToString(PositionSettingType type)
        {
            switch (type)
            {
                case PositionSettingType.FOV: return "FOV";
                case PositionSettingType.CameraAngle: return "CameraAngle";
                case PositionSettingType.Handedness: return "Handedness";
                case PositionSettingType.StickSensitivity: return "StickSensitivity";
                case PositionSettingType.LookSensitivity: return "LookSensitivity";
                case PositionSettingType.ChatOpacity: return "ChatOpacity";
                case PositionSettingType.ChatScale: return "ChatScale";
                case PositionSettingType.MinimapOpacity: return "MinimapOpacity";
                case PositionSettingType.MinimapBackgroundOpacity: return "MinimapBackgroundOpacity";
                case PositionSettingType.MinimapHorizontalPosition: return "MinimapHorizontalPosition";
                case PositionSettingType.MinimapVerticalPosition: return "MinimapVerticalPosition";
                case PositionSettingType.MinimapScale: return "MinimapScale";
                default: return "FOV";
            }
        }

        // Persisted settings
        public bool enableTagCustomization = false;  // Enable tag/color customization (default disabled)
        public bool enableAdminSettings = false;  // Enable admin menu (default disabled)
        public bool enableColor = false;
        public string colorHex = "#FFFFFF";

        // Legacy compatibility (can be removed in future)
        public bool enableDonor { get => enableTagCustomization; set => enableTagCustomization = value; }

        // Scoreboard/Scorebug customization settings
        public bool enableLiveLogging = true;  // Enable live logging functionality (default on)

        // Back / play-pause / next on the game's music toast, plus Spotify / YouTube Music (default on)
        public bool enableMusicControls = true;
        // The game's music stops when play starts and comes back for the break, as in the base game (default on)
        public bool pauseGameMusicDuringPlay = true;
        // Your own music (Spotify, YouTube Music...) pauses when play starts and comes back for the break (default off)
        public bool pauseMyMusicDuringPlay = false;
        // Game songs in random order, as in the base game (default on); off: down the MUSIC tab's list
        public bool shuffleSongs = true;
        // SPOTIFY / YOUTUBE on the toast; off: no button, and the toast leaves that app alone (default on)
        public bool showSpotify = true;
        public bool showYouTube = true;
        // The player's own songs play on other people's servers, for them only (default off: the server's music)
        public bool mySongsOnServers = false;
        // Game music and radio come from the arena's speakers in a match, as in the base game (default on)
        public bool arenaMusicSpeakers = true;
        // Keys for the music, like "Ctrl+N"; none by default
        public List<string> musicPlayPauseKeys = new List<string>();
        public List<string> musicNextKeys = new List<string>();
        public List<string> musicBackKeys = new List<string>();
        // The toast follows your own music as soon as it starts playing; off: only when picked (default on)
        public bool switchToMyMusic = true;
        // The game's music fills in while your own music is paused (default off: paused means quiet)
        public bool gameMusicWhenMinePaused = false;
        // The toast pops up on song changes during a match, like the game's (default on)
        public bool songPopupsInMatches = true;
        // Internet radio as another music to pick on the toast (default off)
        public bool enableRadio = false;
        // The music that plays when the game starts (default: the game's own songs, as in the game)
        public StartupMusic startupMusic = StartupMusic.Game;
        // The radio station that played last, where START WITH RADIO begins
        public string radioLastStation = "";
        // Internet radio stations for the toast, "Name|URL" (Icecast / Shoutcast MP3)
        public List<string> radioStations = new List<string>
        {
            "Groove Salad|https://ice1.somafm.com/groovesalad-128-mp3",
            "Drone Zone|https://ice1.somafm.com/dronezone-128-mp3",
            "Space Station|https://ice1.somafm.com/spacestation-128-mp3",
            "Secret Agent|https://ice1.somafm.com/secretagent-128-mp3",
            "DEF CON Radio|https://ice1.somafm.com/defcon-128-mp3"
        };

        // @mentions in chat: the list on @, highlights and the sound (default on)
        public bool enableMentions = true;
        public bool mentionSound = true;
        public float mentionVolume = 0.6f;   // about as loud as the game's chat sound; 1 is three times that
        // @everyone, @red, @blue... count as mentioning you (default on)
        public bool mentionGroups = true;

        // Keys that switch the puck cam on and off, for spectators and goalies
        public List<string> puckCamKeys = new List<string> { "B" };
        // How far up the ice the puck has to be for a goalie to get it (off: wherever it is)
        public PuckCamLine puckCamLine = PuckCamLine.RedLine;

        // The game's F5 stats; the defaults are the game's own look (bottom right, 60% black box)
        public ScreenCorner statsCorner = ScreenCorner.BottomRight;
        public float statsOpacity = 1f;
        public float statsBackgroundOpacity = 0.6f;
        // One small line with the frame rate and ping in place of the simple stats box (default off)
        public bool statsFpsPingOnly = false;
        // The stats' text: the game's own look, or one high-contrast colour for all of it
        public StatsTextColor statsTextColor = StatsTextColor.Game;
        // The main menu's IP ADDRESS / PORT / PASSWORD / JOIN SERVER / HOST SERVER box, which the game
        // shows while the F5 stats are on (default on, as in the game)
        public bool statsServerPanel = true;
        // How much of the screen's width the game's UI uses, centred, for ultrawide screens (100: all of it)
        public float uiWidthPercent = 100f;
        // The corner of the game's music player (default: the game's own, bottom right)
        public ScreenCorner musicCorner = ScreenCorner.BottomRight;
        // The HUD's look from before B323: the scorebug, or all of it (default off: the game's own look)
        public RetroLook retroLook = RetroLook.Off;
        // Only the rink is drawn, nothing outside the boards (default off, as in the game)
        public bool hideArena = false;

        // Debug settings
        public bool enableDebugLogging = false;  // Enable debug logging (default off)

        // Helper methods for position settings
        public float? GetFOVForPosition(HockeyPosition pos) { return GetNumber(pos, PositionSettingType.FOV); }
        public float? GetCameraAngleForPosition(HockeyPosition pos) { return GetNumber(pos, PositionSettingType.CameraAngle); }
        public float? GetStickSensitivityForPosition(HockeyPosition pos) { return GetNumber(pos, PositionSettingType.StickSensitivity); }
        public float? GetLookSensitivityForPosition(HockeyPosition pos) { return GetNumber(pos, PositionSettingType.LookSensitivity); }
        public float? GetChatOpacityForPosition(HockeyPosition pos) { return GetNumber(pos, PositionSettingType.ChatOpacity); }
        public float? GetChatScaleForPosition(HockeyPosition pos) { return GetNumber(pos, PositionSettingType.ChatScale); }
        public float? GetMinimapOpacityForPosition(HockeyPosition pos) { return GetNumber(pos, PositionSettingType.MinimapOpacity); }
        public float? GetMinimapBackgroundOpacityForPosition(HockeyPosition pos) { return GetNumber(pos, PositionSettingType.MinimapBackgroundOpacity); }
        public float? GetMinimapHorizontalPositionForPosition(HockeyPosition pos) { return GetNumber(pos, PositionSettingType.MinimapHorizontalPosition); }
        public float? GetMinimapVerticalPositionForPosition(HockeyPosition pos) { return GetNumber(pos, PositionSettingType.MinimapVerticalPosition); }
        public float? GetMinimapScaleForPosition(HockeyPosition pos) { return GetNumber(pos, PositionSettingType.MinimapScale); }

        public string GetHandednessForPosition(HockeyPosition pos)
        {
            foreach (var e in positionSettings)
                if (e.position == pos && e.settingType == PositionSettingType.Handedness)
                    return e.value;
            return null;
        }

        private float? GetNumber(HockeyPosition pos, PositionSettingType type)
        {
            foreach (var e in positionSettings)
            {
                float value;
                if (e.position == pos && e.settingType == type && TryParseNumber(e.value, out value)) return value;
            }
            return null;
        }

        /// <summary>
        /// Setting values are saved as "1.8" whatever the PC's region. Reading them with the
        /// region's own format broke decimals where the separator is a comma (French Canada,
        /// most of Europe): "1.8" didn't parse there, or parsed as 18. Read the saved format
        /// first, and the region's format only for values an older version wrote that way.
        /// </summary>
        public static bool TryParseNumber(string text, out float value)
        {
            return float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value)
                || float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out value);
        }
    }


}
