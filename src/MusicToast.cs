// The game's music toast (UIMusicPlayer, bottom right) with one set of back / play-pause / next
// buttons for whichever music is on:
//   - GAME MUSIC: the game's own songs.
//   - YOUR MUSIC: whatever Windows says is playing (Spotify, YouTube Music in a browser, any
//     player), read and driven through WindowsMedia. The toast shows its song, artist and cover,
//     and the game's music goes quiet while it plays. The sound comes from the app itself.
//   - RADIO (off unless turned on in the settings): internet radio (RadioStream), played from the
//     game's own music speakers. NEXT / BACK step through the stations.
// Each can pause for play and come back for the break: the game's music by default (as in the
// base game), your own music only if asked (PAUSE GAME MUSIC / PAUSE MY MUSIC DURING PLAY).
// While the main or pause menu is open the toast stays up with a row below: a volume slider for the music
// that is on (the game's music volume, or the app's level in the Windows mixer), then GAME /
// SPOTIFY / YOUTUBE / RADIO to pick the music (opens the app or site if it isn't playing yet).
// A settings button opens PLAYER QOL > MUSIC > OPTIONS, which has MUSIC CONTROLS (turns all of this
// off) and the options below.
// Without a mouse to press anything (popping up in a match) the buttons are left out: it is the game's
// own toast then, cover, song and artist, with the progress bar under it.
//
// Who controls the game's music (B1692):
//   - menus: the player's own playlist (MusicPlayback, local). All three buttons work.
//   - hosting (practice or an own server): the host is the music server (MusicSession), so the
//     buttons drive the session, like the /music chat command does. Everyone hears the change.
//   - someone else's server: the server picks the music, so the buttons are hidden for game
//     music (the game hides its NEXT there too), unless MY SONGS ON SERVERS plays the player's own
//     songs there instead (MusicToast.Songs.cs).
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;
using PUI = global::UI;

namespace PoncePuck.Keybinds
{
    /// <summary>MUSIC > OPTIONS > START WITH: the music that plays when the game starts.</summary>
    public enum StartupMusic
    {
        Game = 0,      // the game's own songs, as in the game
        Radio = 1,     // the station that played last
        Spotify = 2,
        YouTube = 3,
        Nothing = 4
    }

    internal static partial class MusicToast
    {
        private const string ExtrasName = "PQMusicExtras";

        private enum Mode { None, Local, Host, Remote }
        private enum Source { Game, Yours, Radio }

        // ---- game members the toast needs (private in the game) ----
        private static readonly FieldInfo AudioInstanceField =
            AccessTools.Field(typeof(NetworkBehaviourSingleton<AudioManager>), "instance");
        private static readonly FieldInfo IsPausedField = AccessTools.Field(typeof(MusicPlayback), "isPaused");
        private static readonly FieldInfo LoadSongCoroutineField = AccessTools.Field(typeof(MusicPlayback), "loadSongCoroutine");
        private static readonly MethodInfo PauseMethod = AccessTools.Method(typeof(MusicPlayback), "Pause");
        private static readonly FieldInfo LibrarySongsField = AccessTools.Field(typeof(SongLibrary), "songs");
        private static readonly FieldInfo LibraryPlayedCountField = AccessTools.Field(typeof(SongLibrary), "playedCount");
        private static readonly FieldInfo SpotifyTextureField = AccessTools.Field(typeof(UIMusicPlayer), "spotifyTexture");
        private static readonly FieldInfo DefaultCoverField = AccessTools.Field(typeof(UIMusicPlayer), "defaultCoverTexture");
        private static readonly FieldInfo VisibleUntilField = AccessTools.Field(typeof(UIMusicPlayer), "visibleUntil");
        private static readonly FieldInfo PointerOverField = AccessTools.Field(typeof(UIMusicPlayer), "isPointerOverMusicPlayer");
        private static readonly MethodInfo ShowTemporarilyMethod = AccessTools.Method(typeof(UIMusicPlayer), "ShowTemporarily");
        private static readonly MethodInfo MarkDirtyMethod = AccessTools.Method(typeof(UIView), "MarkDirty");
        private static readonly FieldInfo SessionHeldField = AccessTools.Field(typeof(MusicSession), "isHeld");
        // The game's music speakers: MusicPlayback.output (MusicOutput) holds them. In the menus
        // it is the AudioManager's own source; in an arena, the arena's music speakers.
        private static readonly FieldInfo MusicOutputField = AccessTools.Field(typeof(MusicPlayback), "output");
        private static readonly FieldInfo ActiveSourcesField = AccessTools.Field(typeof(MusicOutput), "activeSources");
        private static readonly FieldInfo AllSourcesField = AccessTools.Field(typeof(MusicOutput), "allSources");
        private static readonly FieldInfo BaseVolumesField = AccessTools.Field(typeof(MusicOutput), "baseVolumesBySource");

        // ---- what is injected into the current toast ----
        private static UIMusicPlayer _ui;
        private static UITK.VisualElement _attemptedView;   // the toast tree last injected into (or tried)
        private static UITK.VisualElement _view;
        private static UITK.VisualElement _gameNextContainer;
        private static readonly List<UITK.VisualElement> _added = new List<UITK.VisualElement>();
        private static PUI.UniversalButton _back, _playPause, _next, _settings;
        private static UITK.VisualElement _controls;
        private static PUI.UniversalButton _pickGame, _pickSpotify, _pickYouTube, _pickRadio;
        private static UITK.VisualElement _extras;
        private static UITK.Slider _volume;
        // Moving the slider wins over the level read back for a moment (Windows reports it late).
        private static float _volumeChangedAt = -100f;
        // Plays RADIO: one speaker per game music speaker, fed by _feed.
        private static RadioFeed _feed;
        private static readonly List<AudioSource> _streamSpeakers = new List<AudioSource>();
        private static readonly List<AudioSource> _mirroredSources = new List<AudioSource>();
        // Game music speakers muted while other music plays (restored when it stops).
        private static readonly List<AudioSource> _mutedGameSources = new List<AudioSource>();
        private static PUI.Marquee _name;
        private static UITK.Label _artist;
        private static PUI.Icon _cover;
        private static PUI.Crossfade _subtitle;
        private static UITK.VisualElement _link;
        private static bool? _shownPlaying;
        private static bool _renderedYours;

        // ---- music state ----
        private static Source _source = Source.Game;
        private static bool _yoursWasPlaying;
        // With PAUSE MY MUSIC DURING PLAY, YOUR MUSIC stops when play starts and comes back for the
        // break after, like the game's own music, unless the player paused it themselves in between.
        private static bool _wasInPlay;
        private static bool _pausedForPlay;
        // MUSIC > OPTIONS > PAUSE GAME MUSIC / PAUSE MY MUSIC DURING PLAY.
        private static bool _pauseGameDuringPlay = true;
        private static bool _pauseMineDuringPlay;
        // After asking YOUR MUSIC to play, the game's music stays quiet until Windows reports it
        // playing, so the two don't overlap for a moment.
        private static float _expectYoursUntil;
        // While a song changes, apps report "changing" or briefly "paused". YOUR MUSIC counts as
        // on until it has been quiet this long, so the game's music doesn't slip in on a skip.
        private const float YoursQuietSeconds = 2f;
        private static float _yoursOnAt = -100f;
        // Mid-skip, browsers can drop their media session for a moment: YOUR MUSIC stays the
        // toast's music (with its last song shown) until it has been gone this long too.
        private static float _yoursSeenAt = -100f;
        private static NowPlaying _lastYours;
        // After GAME MUSIC is picked, readings that still say "playing" are stale for a moment.
        private static float _ignoreYoursUntil;
        // SPOTIFY / YOUTUBE MUSIC opened the app or site: the toast follows it once it plays, even
        // with SWITCH TO MY MUSIC off.
        private static float _switchOnPlayUntil;
        private static string _shownKey;          // what the toast last showed for YOUR MUSIC
        private static Texture2D _yoursCover;
        private static int _yoursCoverVersion = -1;

        // ---- START WITH ----
        /// <summary>MUSIC > OPTIONS > START WITH.</summary>
        public static StartupMusic Startup = StartupMusic.Game;
        /// <summary>The station that played last (saved), where START WITH RADIO begins.</summary>
        public static string LastStationUrl;
        /// <summary>A different station started: the runner saves it as the last one.</summary>
        public static Action<string> StationChanged;
        // Once per run of the game: a static, so turning the mod off and on again doesn't repeat it.
        private static bool _startupDone;
        private static float _startupSince = -1f;

        // ---- RADIO ----
        private static RadioStation _radioStation;
        private static int _radioIndex;
        private static string _radioKey;         // what the toast last showed for RADIO
        private static bool _radioPausedForPlay;
        private static bool _radioEnabled;

        // Song ids in the order they played, newest last, for BACK.
        private static readonly List<string> _history = new List<string>();
        private static string _lastSeenSongId;
        // Songs stepped back from, newest last, for NEXT; dropped once a song plays that the
        // buttons didn't pick.
        private static readonly List<string> _forward = new List<string>();
        private static string _navTarget;
        // Paused with the toast's own button in the menus: the game hides the toast whenever
        // nothing plays, so it is kept up until the music plays again.
        private static bool _userPausedLocal;
        // Where the toast sat among its siblings before it was lifted above the pause menu.
        private static int _restoreIndex = -1;
        private static bool _wasMenuOpen;

        private static Texture2D _playIcon, _pauseIcon, _settingsIcon, _youTubeIcon;

        private static bool _enabled = true;

        /// <summary>MUSIC > OPTIONS > MUSIC CONTROLS. Off leaves the game's toast untouched.</summary>
        public static bool Enabled { get { return _enabled; } }

        /// <summary>On: the toast follows your own music as soon as it starts playing. Off: only once
        /// it is picked in the pause menu, and other media (videos, podcasts) is left alone.</summary>
        public static bool SwitchToMyMusic { get; set; } = true;

        /// <summary>On: the game's music fills in while your own music is paused. Off: paused is quiet.</summary>
        public static bool GameMusicWhenMinePaused { get; set; }

        /// <summary>Off: during a match the toast doesn't pop up on song changes, only in the pause menu.</summary>
        public static bool SongPopupsInMatches { get; set; } = true;

        private static bool _spotifyOn = true, _youTubeOn = true;

        /// <summary>MUSIC > OPTIONS > SPOTIFY. Off: no button, and the toast leaves Spotify alone.</summary>
        public static void SetSpotify(bool on) { _spotifyOn = on; }

        /// <summary>MUSIC > OPTIONS > YOUTUBE: the same for browsers and any other player.</summary>
        public static void SetYouTube(bool on) { _youTubeOn = on; }

        /// <summary>What Windows says is playing, if it is an app the toast is to follow. With it
        /// turned off it counts as not there, so the toast goes back to the game's music.</summary>
        private static NowPlaying YourMedia
        {
            get
            {
                var now = WindowsMedia.Current;
                return !now.HasSession || (now.IsSpotify ? _spotifyOn : _youTubeOn) ? now : NowPlaying.None;
            }
        }

        /// <summary>MUSIC > OPTIONS > INTERNET RADIO: adds RADIO to the music to pick from.
        /// Turning it off while the radio plays goes back to the game's music.</summary>
        public static void SetRadioEnabled(bool on)
        {
            if (on == _radioEnabled) return;
            _radioEnabled = on;
            if (!on && _source == Source.Radio) SetSource(Source.Game);
        }

        /// <summary>"Name|URL" strings from the config into stations; a bad line is skipped.</summary>
        public static List<RadioStation> ParseRadioStations(List<string> lines)
        {
            var stations = new List<RadioStation>();
            if (lines == null) return stations;
            foreach (string line in lines)
            {
                if (string.IsNullOrEmpty(line)) continue;
                int split = line.IndexOf('|');
                if (split <= 0 || split >= line.Length - 1) continue;
                stations.Add(new RadioStation(line.Substring(0, split).Trim(), line.Substring(split + 1).Trim()));
            }
            return stations;
        }

        /// <summary>The stations to pick from. The one that's on keeps its place when the list around
        /// it changes, so play, NEXT and BACK go on from it.</summary>
        public static void SetRadioStations(List<string> lines)
        {
            var stations = ParseRadioStations(lines);
            RadioStream.SetStations(stations);
            int at = _radioStation != null ? stations.FindIndex(s => s.Url == _radioStation.Url) : -1;
            if (at >= 0) _radioIndex = at;
        }

        /// <summary>On: YOUR MUSIC and the radio pause when play starts and come back for the break.
        /// Turning it off mid-play brings back music that was paused for this play.</summary>
        public static void SetPauseMyMusicDuringPlay(bool pause)
        {
            _pauseMineDuringPlay = pause;
            if (pause) return;
            if (_radioPausedForPlay)
            {
                _radioPausedForPlay = false;
                if (_enabled && _source == Source.Radio && _radioStation != null) RadioStream.Start(_radioStation);
            }
            if (!_pausedForPlay) return;
            _pausedForPlay = false;
            var now = YourMedia;
            if (_enabled && now.HasSession && !now.IsPlaying)
            {
                WindowsMedia.Send(MediaCommand.Play);
                ExpectYours();
            }
        }

        /// <summary>On (the base game): the game's music stops when play starts. Off: it keeps playing
        /// for this player only; the server still pauses it for everyone else. Applies at once if
        /// changed mid-play.</summary>
        public static void SetPauseGameMusicDuringPlay(bool pause)
        {
            if (pause == _pauseGameDuringPlay) return;
            _pauseGameDuringPlay = pause;
            try { ApplyGameMusicPlayRule(); }
            catch (Exception e) { Debug.LogWarning("[PPKB] Music toast: " + e.Message); }
        }

        public static void SetEnabled(bool on)
        {
            if (on == _enabled) return;
            _enabled = on;
            if (on && !_arenaSound) ReattachSpeakers();
            if (on) WindowsMedia.Start();
            else
            {
                WindowsMedia.Stop();
                Remove();
            }
        }

        // ------------------------------------------------------------------ hooks

        public static void Patch(Harmony h)
        {
            TryPatch(h, AccessTools.PropertyGetter(typeof(UIMusicPlayer), "ShouldBeVisible"), null, nameof(ShouldBeVisible_Postfix));
            TryPatch(h, AccessTools.PropertyGetter(typeof(UIMusicPlayer), "ShowTransition"), null, nameof(ShowTransition_Postfix));
            TryPatch(h, AccessTools.Method(typeof(UIMusicPlayer), "Render"), nameof(Render_Prefix), nameof(Render_Postfix));
            // Game music through play (PAUSE GAME MUSIC DURING PLAY off).
            TryPatch(h, AccessTools.Method(typeof(MusicPlayback), "ApplyMusicState", new[] { typeof(MusicState), typeof(bool) }),
                     nameof(ApplyMusicState_Prefix), null);
            TryPatch(h, AccessTools.Method(typeof(MusicPlayback), "AttachSpeakers"), nameof(AttachSpeakers_Prefix), null);
            TryPatch(h, AccessTools.Method(typeof(MusicPlayback), "ClearPlayback"), nameof(ClearPlayback_Prefix), null);
            TryPatch(h, AccessTools.Method(typeof(MusicSession), "Server_PlayNextSong"), nameof(Server_PlayNextSong_Prefix), null);
        }

        private static void TryPatch(Harmony h, MethodBase target, string prefix, string postfix)
        {
            try
            {
                if (target == null) { Debug.LogWarning("[PPKB] Music toast: a game method to hook is missing"); return; }
                h.Patch(target,
                    prefix: prefix != null ? new HarmonyMethod(typeof(MusicToast), prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(typeof(MusicToast), postfix) : null);
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Music toast patch failed: " + e.Message); }
        }

        private static void ShouldBeVisible_Postfix(UIMusicPlayer __instance, ref bool __result)
        {
            if (!PoncePuck_Keybinds_ClientMod.IsModEnabled || !_enabled) return;
            try
            {
                if (IsMenuOpen) { __result = true; return; }
                // SONG POPUPS IN MATCHES off: down while playing (the game has the mouse). Menus
                // and the pause menu still show it.
                if (!SongPopupsInMatches && !GlobalStateManager.UIState.IsMouseRequired) { __result = false; return; }
                if (_source != Source.Game)
                {
                    // Like the game does for its songs: up for a while after a change, and while hovered.
                    bool recent = VisibleUntilField != null && TimeManager.AppTime < (double)VisibleUntilField.GetValue(__instance);
                    bool hovered = PointerOverField != null && (bool)PointerOverField.GetValue(__instance);
                    bool present = _source == Source.Radio
                        ? RadioStream.Status == RadioStatus.Playing : YoursPresent(YourMedia);
                    __result = present && (recent || hovered);
                    return;
                }
                // Paused with its own button: kept up so it can be played again, unless the pull tab
                // put it away after that pause (the game would show it again only once something plays).
                var state = GlobalStateManager.MusicPlaybackState;
                if (!__result && _userPausedLocal && !_pausedTuckedAway && state.HasSongs && !state.IsServerDriven && SettingsManager.MusicVolume > 0f)
                    __result = true;
            }
            catch { }
        }

        // For YOUR MUSIC and RADIO the toast shows that music, and the game's own drawing is
        // skipped, so its song's name and cover never show in between.
        private static bool Render_Prefix(UIMusicPlayer __instance)
        {
            if (!_enabled || __instance != _ui || _name == null) return true;
            if (_source == Source.Yours)
            {
                _renderedYours = true;
                RenderYours(__instance);
                return false;
            }
            if (_source == Source.Radio)
            {
                _renderedYours = true;
                RenderRadio(__instance);
                return false;
            }
            return true;
        }

        // Back on game music: give the game its song link and artist / link cycling again.
        private static void Render_Postfix(UIMusicPlayer __instance)
        {
            if (__instance != _ui || _source != Source.Game || !_renderedYours) return;
            _renderedYours = false;
            if (_link != null) _link.style.display = StyleKeyword.Null;
            var song = GlobalStateManager.MusicPlaybackState.Song;
            if (_subtitle != null) { _subtitle.SetCycling(song != null && !string.IsNullOrEmpty(song.Link)); _subtitle.Show(0); }
        }

        private static void RenderYours(UIMusicPlayer __instance)
        {
            try
            {
                var now = ShownYours(YourMedia);
                _name.Text = _notice ?? (!string.IsNullOrEmpty(now.Title) ? now.Title.ToUpper() : "YOUR MUSIC");
                if (_artist != null) _artist.text = !string.IsNullOrEmpty(now.Artist) ? now.Artist.ToUpper() : AppName(now);
                if (_cover != null)
                {
                    if (_yoursCover != null) _cover.Texture = new StyleBackground(_yoursCover);
                    else if (DefaultCoverField != null) _cover.Texture = (StyleBackground)DefaultCoverField.GetValue(__instance);
                }
                if (_link != null) _link.style.display = DisplayStyle.None;
                if (_subtitle != null) { _subtitle.SetCycling(false); _subtitle.Show(0); }
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Music toast render: " + e.Message); }
        }

        private static void RenderRadio(UIMusicPlayer __instance)
        {
            try
            {
                var station = RadioStream.Current;
                string title = RadioStream.Title;
                _name.Text = !string.IsNullOrEmpty(title) ? title.ToUpper()
                    : station != null ? station.Name.ToUpper() : "RADIO";
                if (_artist != null) _artist.text = station != null ? station.Name.ToUpper() : "INTERNET RADIO";
                if (_cover != null && DefaultCoverField != null)
                    _cover.Texture = (StyleBackground)DefaultCoverField.GetValue(__instance);
                if (_link != null) _link.style.display = DisplayStyle.None;
                if (_subtitle != null) { _subtitle.SetCycling(false); _subtitle.Show(0); }
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Music toast render: " + e.Message); }
        }

        // ---- the game's music speakers ----
        // Game music goes quiet by muting its own speakers, not the music mixer: in an arena the
        // music plays from the arena's speakers, and the music streamed in here goes through the
        // same mixer, so muting the mixer would silence it too.

        private static MusicOutput GameMusicOutput()
        {
            try
            {
                var am = Audio;
                return am != null && am.Music != null && MusicOutputField != null
                    ? MusicOutputField.GetValue(am.Music) as MusicOutput : null;
            }
            catch { return null; }
        }

        /// <summary>The game's music speakers: the ones playing (active) or all of them.</summary>
        private static List<AudioSource> GameMusicSources(bool active)
        {
            var output = GameMusicOutput();
            var field = active ? ActiveSourcesField : AllSourcesField;
            if (output == null || field == null) return new List<AudioSource>();
            try
            {
                var list = field.GetValue(output) as List<AudioSource>;
                return list != null ? new List<AudioSource>(list) : new List<AudioSource>();
            }
            catch { return new List<AudioSource>(); }
        }

        private static void MuteGameMusic(bool mute)
        {
            if (mute)
            {
                foreach (var source in GameMusicSources(false))
                {
                    if (source == null || source.mute) continue;
                    source.mute = true;
                    if (!_mutedGameSources.Contains(source)) _mutedGameSources.Add(source);
                }
            }
            else if (_mutedGameSources.Count > 0)
            {
                foreach (var source in _mutedGameSources) if (source != null) source.mute = false;
                _mutedGameSources.Clear();
            }
        }

        // A game speaker's volume before the game's fades (MusicOutput keeps it once it has faded).
        private static float BaseVolume(MusicOutput output, AudioSource source)
        {
            try
            {
                var volumes = BaseVolumesField != null && output != null
                    ? BaseVolumesField.GetValue(output) as Dictionary<AudioSource, float> : null;
                float volume;
                if (volumes != null && volumes.TryGetValue(source, out volume)) return volume;
            }
            catch { }
            return source.volume;
        }

        // ---- game music through play (PAUSE GAME MUSIC DURING PLAY off) ----
        // When play starts the server pauses the music for everyone (StandardGameMode.IsMusicPhase).
        // This player ignores that pause before it is applied, so the music never stops and the toast
        // doesn't pop up for it. The server's state stays paused; at the break it resumes the same
        // song (already playing here) or starts the next one, which plays here as usual.

        private static bool KeepsGameMusicThroughPlay
        {
            get { return !_pauseGameDuringPlay && _enabled && PoncePuck_Keybinds_ClientMod.IsModEnabled; }
        }

        private static GamePhase Phase
        {
            get
            {
                try { return GlobalStateManager.GameState.Phase; }
                catch { return GamePhase.None; }
            }
        }

        private static bool SessionHeld(MusicSession session)
        {
            try { return session != null && SessionHeldField != null && (bool)SessionHeldField.GetValue(session); }
            catch { return false; }
        }

        private static bool ApplyMusicState_Prefix(MusicPlayback __instance, ref MusicState musicState, bool hasNewPosition)
        {
            if (_applyingHere) return true;
            try
            {
                var here = Audio;
                if (here != null && here.Music == __instance)
                {
                    NoteServerState(here, musicState, hasNewPosition);
                    if (OwnSongsHere(here)) return false;
                }
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Music toast: " + e.Message); }
            KeepThroughPlay(__instance, ref musicState, hasNewPosition);
            return true;
        }

        private static void KeepThroughPlay(MusicPlayback __instance, ref MusicState musicState, bool hasNewPosition)
        {
            try
            {
                // Only a plain pause of the song already playing here (Server_SetPlaying(false)).
                if (!KeepsGameMusicThroughPlay || musicState.IsPlaying || hasNewPosition || musicState.SongId.IsEmpty) return;
                // The pause can arrive just before this client sees the phase change from FaceOff to Play.
                var phase = Phase;
                if (phase != GamePhase.Play && phase != GamePhase.FaceOff) return;
                var state = GlobalStateManager.MusicPlaybackState;
                if (!state.IsPlaying || state.Song == null || state.Song.Id != musicState.SongId.ToString()) return;
                var am = Audio;
                if (am == null || am.Music != __instance) return;
                // The host paused it on purpose (/music pause or the toast's button).
                if (am.IsMusicServer && SessionHeld(am.Session)) return;
                musicState.IsPlaying = true;
            }
            catch { }
        }

        // On someone else's server, a song that runs out during play would leave silence until the
        // break (the server, paused, picks nothing): play the next one here instead.
        private static bool ClearPlayback_Prefix(MusicPlayback __instance)
        {
            try
            {
                var am = Audio;
                // Own songs: joining a server doesn't stop the song, and after one comes the next.
                if (!_applyingHere && am != null && am.Music == __instance && OwnSongsHere(am))
                {
                    if (__instance.HasSongEnded()) __instance.SelectNextSong();
                    return false;
                }
                if (!KeepsGameMusicThroughPlay || Phase != GamePhase.Play) return true;
                if (am == null || am.Music != __instance || !am.IsServerDriven || am.IsMusicServer) return true;
                if (am.MusicState.Value.IsPlaying || !__instance.HasSongEnded() || !am.Library.HasSongs) return true;
                __instance.SelectNextSong();
                return false;
            }
            catch { return true; }
        }

        // Hosting: a song that runs out during play would make the session start the next one for
        // everyone, in the middle of play. Play it for the host only.
        private static bool Server_PlayNextSong_Prefix(MusicSession __instance)
        {
            try
            {
                if (!KeepsGameMusicThroughPlay || Phase != GamePhase.Play || __instance.IsPlaying) return true;
                var am = Audio;
                if (am == null || am.Session != __instance || am.Music == null || !am.Music.HasSongEnded()) return true;
                am.Music.SelectNextSong();
                return false;
            }
            catch { return true; }
        }

        // PAUSE GAME MUSIC DURING PLAY changed mid-play: stop or start the music now.
        private static void ApplyGameMusicPlayRule()
        {
            if (!_enabled || Phase != GamePhase.Play) return;
            var am = Audio;
            if (am == null || am.Music == null || !am.IsServerDriven || OwnSongsHere(am)) return;   // own songs: TickOwnSongs
            var server = am.MusicState.Value;
            if (server.IsPlaying || server.SongId.IsEmpty) return;   // the server isn't pausing it for play
            bool audible = GlobalStateManager.MusicPlaybackState.IsPlaying;
            if (_pauseGameDuringPlay)
            {
                if (audible) PauseMethod.Invoke(am.Music, null);
            }
            else if (!audible && !(am.IsMusicServer && SessionHeld(am.Session)))
            {
                am.Music.TryContinue();
            }
        }

        // YOUR MUSIC as the toast shows it: the latest reading that has a song in it.
        private static NowPlaying ShownYours(NowPlaying now)
        {
            if (now.HasSession && !string.IsNullOrEmpty(now.Title)) return now;
            return _lastYours ?? now;
        }

        private static bool YoursPresent(NowPlaying now)
        {
            return now.HasSession || Time.unscaledTime - _yoursSeenAt < YoursQuietSeconds;
        }

        // Notes each new song for BACK. BACK drops the current song from the list before it plays
        // the previous one; the current one stays "seen", so it isn't noted again in between.
        private static void TrackSong(Song song)
        {
            if (song == null || string.IsNullOrEmpty(song.Id) || song.Id == _lastSeenSongId) return;
            _lastSeenSongId = song.Id;
            if (song.Id != _navTarget) _forward.Clear();
            _navTarget = null;
            if (_history.Count > 0 && _history[_history.Count - 1] == song.Id) return;
            _history.Add(song.Id);
            if (_history.Count > 50) _history.RemoveAt(0);
        }

        /// <summary>Every frame: find / refresh the toast, and keep the buttons in step with the music.</summary>
        internal static void Tick()
        {
            if (!_enabled) return;
            var state = GlobalStateManager.MusicPlaybackState;
            TrackSong(state.Song);

            if (!_startupDone) TickStartup();

            var now = YourMedia;
            UpdateSource(now);
            UpdateRadioOutput();
            TickOwnSongs(state);

            var ui = PoncePuck.Compat.Game.View<UIMusicPlayer>();
            if (ui == null || !ui.IsInitialized) return;
            if (ui.View != _attemptedView) Inject(ui);
            if (_back == null) return;

            var am = Audio;
            var mode = ModeOf(am);
            if (mode != Mode.Local || state.IsPlaying) _userPausedLocal = false;

            bool canControl, playing;
            if (_source == Source.Yours)
            {
                canControl = YoursPresent(now);
                // Keep the icon through a session gap; "changing" is a song change, still playing.
                playing = now.HasSession ? now.IsPlaying || now.Status == MediaStatus.Changing : _shownPlaying ?? false;
                UpdateYoursDisplay(now);
            }
            else if (_source == Source.Radio)
            {
                canControl = RadioStream.Stations.Count > 0;
                playing = RadioStream.Status == RadioStatus.Playing;
                UpdateRadioDisplay();
            }
            else
            {
                canControl = state.HasSongs && (mode == Mode.Local || mode == Mode.Host);
                // Hosting, the session can be paused for play while the music keeps playing here.
                playing = state.IsPlaying || (mode == Mode.Host && am.Session.IsPlaying);
            }
            SetShown(_back.parent, canControl);
            SetShown(_playPause.parent, canControl);
            SetShown(_next.parent, canControl);
            UpdateShuffle(now, canControl);
            if (mode == Mode.Local || mode == Mode.Host) KeepOrder(am, state.Song);
            UpdateTab();
            UpdateControls();

            if (_shownPlaying != playing)
            {
                _shownPlaying = playing;
                _playPause.Texture = new StyleBackground(playing ? PauseIcon : PlayIcon);
            }

            UpdateProgress(now, am, mode, state.Song);

            bool paused = IsMenuOpen;
            SetShown(_extras, paused);
            if (paused)
            {
                GameUI.SetPrimary(_pickGame, _source == Source.Game);
                GameUI.SetPrimary(_pickSpotify, _source == Source.Yours && now.IsSpotify);
                GameUI.SetPrimary(_pickYouTube, _source == Source.Yours && !now.IsSpotify);
                GameUI.SetPrimary(_pickRadio, _source == Source.Radio);
                SetShown(_pickSpotify.parent, _spotifyOn);
                SetShown(_pickYouTube.parent, _youTubeOn);
                SetShown(_pickRadio.parent, _radioEnabled);
                SyncVolume(now);
            }
            if (paused != _wasMenuOpen)
            {
                _wasMenuOpen = paused;
                KeepAbovePauseMenu(paused);
            }
        }

        // The buttons are there while the mouse is free (menus, pause menu), not while the game has it.
        private static void UpdateControls()
        {
            // On its way out it stays as it was: closing the pause menu takes the mouse away at once,
            // and the toast would fall together while it is still sliding off.
            if (!_ui.IsVisible && _view.style.display.value != DisplayStyle.None) return;
            SetShown(_controls, GlobalStateManager.UIState.IsMouseRequired);
        }

        // The slider shows the volume of the music that is on: the game's music volume setting (game
        // music and RADIO), or the app's level in the Windows volume mixer (YOUR MUSIC). Greyed out
        // while the app has no audio to set.
        private static void SyncVolume(NowPlaying now)
        {
            if (_volume == null) return;
            bool yours = _source == Source.Yours;
            bool usable = !yours || now.HasVolume;
            if (_volume.enabledSelf != usable) _volume.SetEnabled(usable);
            if (Time.unscaledTime - _volumeChangedAt < 1.5f || !usable) return;
            float level = yours ? now.Volume : SettingsManager.MusicVolume;
            level = Mathf.Round(Mathf.Clamp01(level) * 100f) / 100f;
            if (Mathf.Abs(_volume.value - level) > 0.001f) _volume.SetValueWithoutNotify(level);
        }

        private static void OnVolumeChanged(float value)
        {
            _volumeChangedAt = Time.unscaledTime;
            if (_source == Source.Yours) WindowsMedia.SetVolume(value);
            // The same request the game's SETTINGS slider sends, so it is saved and shown there too.
            else EventManager.Trigger(new SettingsMusicVolumeChangeRequested(value));
        }

        // YOUR MUSIC takes over when it starts playing, and hands back when its app closes or
        // GAME MUSIC is picked.
        private static void UpdateSource(NowPlaying now)
        {
            bool yoursPlaying = now.HasSession && (now.IsPlaying || now.Status == MediaStatus.Changing);
            float time = Time.unscaledTime;
            if (now.HasSession) _yoursSeenAt = time;
            if (now.HasSession && !string.IsNullOrEmpty(now.Title)) _lastYours = now;
            if (yoursPlaying && time >= _ignoreYoursUntil) _yoursOnAt = time;
            bool yoursOn = time - _yoursOnAt < YoursQuietSeconds;
            var before = _source;
            if (yoursPlaying && !_yoursWasPlaying && (SwitchToMyMusic || time < _switchOnPlayUntil))
            {
                _switchOnPlayUntil = 0f;
                SetSource(Source.Yours);
            }
            // RADIO keeps the toast until the user picks something else (even if the app is closed).
            if (_source != Source.Radio && !YoursPresent(now)) { SetSource(Source.Game); _pausedForPlay = false; _lastYours = null; }
            _yoursWasPlaying = yoursPlaying;
            if (_source != before) { _volumeChangedAt = -100f; Redraw(true); }

            FollowGamePhase(now, yoursOn);

            // Only music the toast is following quiets the game's; other media is left alone.
            bool radioOn = _source == Source.Radio
                && (RadioStream.Status == RadioStatus.Playing || RadioStream.Status == RadioStatus.Connecting);
            // A paused radio is quiet like paused YOUR MUSIC; one that failed gives the game's back.
            bool radioQuiet = _source == Source.Radio && !GameMusicWhenMinePaused
                && RadioStream.Status != RadioStatus.Failed;
            // Every frame: an arena swaps the game's speakers when it loads.
            MuteGameMusic(radioOn || radioQuiet
                || (_source == Source.Yours && (yoursOn || time < _expectYoursUntil || !GameMusicWhenMinePaused)));
        }

        // The game stops its music for the Play phase and plays it in every break (warmup,
        // faceoff, goals, replays, intermission, game over); see StandardGameMode.IsMusicPhase.
        private static void FollowGamePhase(NowPlaying now, bool yoursPlaying)
        {
            bool inPlay;
            try { inPlay = GlobalStateManager.GameState.Phase == GamePhase.Play; }
            catch { return; }
            if (inPlay == _wasInPlay) return;
            _wasInPlay = inPlay;
            if (inPlay)
            {
                if (yoursPlaying && _source == Source.Yours && _pauseMineDuringPlay)
                {
                    WindowsMedia.Send(MediaCommand.Pause);
                    _pausedForPlay = true;
                }
                if (_source == Source.Radio && _pauseMineDuringPlay && RadioStream.Status == RadioStatus.Playing)
                {
                    RadioStream.Stop();
                    _radioPausedForPlay = true;
                }
            }
            else
            {
                if (_pausedForPlay)
                {
                    _pausedForPlay = false;
                    if (now.HasSession && !now.IsPlaying)
                    {
                        WindowsMedia.Send(MediaCommand.Play);
                        ExpectYours();
                    }
                }
                if (_radioPausedForPlay)
                {
                    _radioPausedForPlay = false;
                    if (_radioStation != null) RadioStream.Start(_radioStation);
                }
            }
        }

        private static void ExpectYours()
        {
            _expectYoursUntil = Time.unscaledTime + 2f;
        }

        // Refresh the toast when YOUR MUSIC's song, cover or play state changes.
        private static void UpdateYoursDisplay(NowPlaying now)
        {
            var shown = ShownYours(now);
            if (shown.CoverVersion != _yoursCoverVersion)
            {
                _yoursCoverVersion = shown.CoverVersion;
                if (_yoursCover != null) UnityEngine.Object.Destroy(_yoursCover);
                _yoursCover = null;
                if (shown.Cover != null)
                {
                    var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                    if (texture.LoadImage(shown.Cover, true)) _yoursCover = texture;
                    else UnityEngine.Object.Destroy(texture);
                }
                _shownKey = null;
            }
            string key = shown.App + "\n" + shown.Title + "\n" + shown.Artist;
            bool playing = now.HasSession ? now.IsPlaying : shown.IsPlaying;
            string keyWithState = key + "\n" + playing;
            if (keyWithState != _shownKey)
            {
                bool newSong = _shownKey == null || !_shownKey.StartsWith(key + "\n", StringComparison.Ordinal);
                _shownKey = keyWithState;
                Redraw(newSong || playing);
            }
            // The game shows its song's link when the artist line is hovered; nothing to link here.
            if (_subtitle != null && _subtitle.ActiveIndex != 0) _subtitle.Show(0);
        }

        // Refresh the toast when RADIO's song title changes.
        private static void UpdateRadioDisplay()
        {
            string title = RadioStream.Title ?? string.Empty;
            if (title != _radioKey)
            {
                _radioKey = title;
                Redraw(true);
            }
            // The game shows its song's link when the artist line is hovered; nothing to link here.
            if (_subtitle != null && _subtitle.ActiveIndex != 0) _subtitle.Show(0);
        }

        // Re-render the toast; optionally show it for a while like a new game song does.
        private static void Redraw(bool show)
        {
            if (_ui == null) return;
            try
            {
                if (show && ShowTemporarilyMethod != null) ShowTemporarilyMethod.Invoke(_ui, null);
                if (MarkDirtyMethod != null) MarkDirtyMethod.Invoke(_ui, null);
            }
            catch { }
        }

        /// <summary>Take the injected controls out again and give the game its music back. waitForRadio
        /// (the mod itself is going) also waits a short while for the radio's threads to end; turning
        /// MUSIC CONTROLS off doesn't, so the game never freezes on a station that is still connecting.</summary>
        internal static void Remove(bool waitForRadio = false)
        {
            Cleanup();
            _attemptedView = null;
            _source = Source.Game;
            _yoursWasPlaying = false;
            _pausedForPlay = false;
            _expectYoursUntil = 0f;
            _yoursOnAt = -100f;
            _yoursSeenAt = -100f;
            _lastYours = null;
            _switchOnPlayUntil = 0f;
            StopOwnSongs();
            GiveBackSpeakers();
            if (waitForRadio) RadioStream.Shutdown(2000);
            else RadioStream.Stop();
            DestroyStreamOutput();
            _radioStation = null;
            _radioPausedForPlay = false;
            _radioKey = null;
            MuteGameMusic(false);
            if (_yoursCover != null) UnityEngine.Object.Destroy(_yoursCover);
            _yoursCover = null;
            _yoursCoverVersion = -1;
        }

        private static void Cleanup()
        {
            try
            {
                KeepAbovePauseMenu(false);
                foreach (var e in _added) e.RemoveFromHierarchy();
                if (_gameNextContainer != null) _gameNextContainer.style.display = StyleKeyword.Null;
                if (_link != null) _link.style.display = StyleKeyword.Null;
                if (_controls != null) _controls.style.display = StyleKeyword.Null;
            }
            catch { }
            bool redraw = _ui != null;
            _added.Clear();
            _view = null; _gameNextContainer = null;
            _shuffle = _back = _playPause = _next = _settings = null;
            ClearTab(); _controls = null;
            _pickGame = _pickSpotify = _pickYouTube = null;
            _extras = null; _volume = null; _shownPlaying = null;
            ClearProgress();
            _pickGame = _pickSpotify = _pickYouTube = _pickRadio = null;
            _name = null; _artist = null; _cover = null; _subtitle = null; _link = null;
            _userPausedLocal = false; _pausedTuckedAway = false; _wasMenuOpen = false; _shownKey = null;
            if (redraw) { Redraw(false); _ui = null; }
        }

        // ------------------------------------------------------------------ building

        private static void Inject(UIMusicPlayer ui)
        {
            Cleanup();
            _attemptedView = ui.View;
            _ui = ui;
            _view = ui.View;
            _restoreIndex = -1;
            try
            {
                var player = _view.Q("MusicPlayer");
                var controls = player != null ? player.Q("Controls") : null;
                _gameNextContainer = controls != null ? controls.Q("NextUniversalButtonContainer") : null;
                var gameNext = _gameNextContainer != null ? _gameNextContainer.Q<PUI.UniversalButton>() : null;
                if (gameNext == null) { Debug.LogWarning("[PPKB] Music toast: no NEXT button found"); return; }

                _name = player.Q<PUI.Marquee>("NameMarquee");
                _artist = player.Q<UITK.Label>("ArtistLabel");
                var coverContainer = player.Q("CoverIconContainer");
                _cover = coverContainer != null ? coverContainer.Q<PUI.Icon>() : null;
                _subtitle = player.Q<PUI.Crossfade>("SubtitleCrossfade");
                _link = player.Q("LinkUniversalButtonContainer");

                // The same UniversalButton template and look as the game's NEXT button.
                var template = (_gameNextContainer as UITK.TemplateContainer)?.templateSource ?? GameUI.UniversalButtonTemplate;
                if (template == null) { Debug.LogWarning("[PPKB] Music toast: no button template"); return; }
                var skipNext = gameNext.Texture;

                // Ours go after the game's (hidden) NEXT so the last visible one keeps the
                // theme's last-child spacing.
                _shuffle = IconButton(template, gameNext, new StyleBackground(ShuffleIcon), OnShuffle, controls);
                _back = IconButton(template, gameNext, skipNext, OnBack, controls);
                MirrorIcon(_back);
                _playPause = IconButton(template, gameNext, new StyleBackground(PlayIcon), OnPlayPause, controls);
                _next = IconButton(template, gameNext, skipNext, OnNext, controls);
                _settings = IconButton(template, gameNext, new StyleBackground(SettingsIcon), OpenSettings, controls);
                if (_shuffle == null || _back == null || _playPause == null || _next == null || _settings == null) { Cleanup(); return; }
                _controls = controls;
                _gameNextContainer.style.display = DisplayStyle.None;

                BuildTab(player);
                BuildProgress(player);
                BuildExtras(ui, player, template);
                if (_source == Source.Yours) Redraw(false);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[PPKB] Music toast controls failed: " + e.Message);
                Cleanup();
            }
        }

        private static void BuildExtras(UIMusicPlayer ui, UITK.VisualElement player, UITK.VisualTreeAsset template)
        {
            _extras = new UITK.VisualElement { name = ExtrasName };
            // Lines up with the toast's content (padding 8 16 8 8 in the theme).
            _extras.style.paddingLeft = 8;
            _extras.style.paddingRight = 16;
            _extras.style.paddingBottom = 8;
            _extras.style.display = DisplayStyle.None;

            // The volume of the music that is on (left), then which music the toast plays.
            var row = new UITK.VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;

            var volume = GameUI.SliderInput(null, 0f, 1f, SettingsManager.MusicVolume, 2, OnVolumeChanged,
                                            out _volume, false, "bare", "full");
            volume.style.flexGrow = 1;
            volume.style.flexShrink = 1;
            volume.style.minWidth = 0;
            row.Add(volume);

            StyleBackground spotifyIcon = default(StyleBackground);
            try { if (SpotifyTextureField != null) spotifyIcon = (StyleBackground)SpotifyTextureField.GetValue(ui); } catch { }
            _pickGame = TextButton(template, "GAME", default(StyleBackground), PickGameMusic, row);
            _pickSpotify = TextButton(template, "SPOTIFY", spotifyIcon, PickSpotify, row);
            _pickYouTube = TextButton(template, "YOUTUBE", new StyleBackground(YouTubeMusicIcon), PickYouTubeMusic, row);
            _pickRadio = TextButton(template, "RADIO", default(StyleBackground), PickRadio, row);
            // Spacing on the left of each button, so hiding RADIO (the last one) leaves no gap.
            for (int i = 1; i < row.childCount; i++) { row[i].style.marginLeft = 8; row[i].style.flexShrink = 0; }
            _extras.Add(row);

            player.Add(_extras);
            _added.Add(_extras);
        }

        /// <summary>An icon-only button with the look of the game's NEXT button, in its own template container.</summary>
        private static PUI.UniversalButton IconButton(UITK.VisualTreeAsset template, PUI.UniversalButton look,
                                                      StyleBackground icon, Action onClick, UITK.VisualElement into)
        {
            var container = template.Instantiate();
            var ub = container.Q<PUI.UniversalButton>();
            if (ub == null) return null;
            ub.ButtonStyle = look.ButtonStyle;
            ub.HoverStyle = look.HoverStyle;
            ub.Size = look.Size;
            ub.Padding = look.Padding;
            ub.LabelText = null;
            ub.Texture = icon;
            ub.clicked += () => Safe(onClick);
            into.Add(container);
            _added.Add(container);
            return ub;
        }

        private static PUI.UniversalButton TextButton(UITK.VisualTreeAsset template, string text, StyleBackground icon,
                                                      Action onClick, UITK.VisualElement into)
        {
            var container = template.Instantiate();
            var ub = container.Q<PUI.UniversalButton>();
            if (ub == null) return null;
            ub.ButtonStyle = PUI.UniversalButtonStyle.Default;
            ub.Size = PUI.UniversalButtonSize.Small;
            ub.IconPosition = PUI.UniversalButtonIconPosition.BeforeText;
            ub.Texture = icon;
            ub.LabelText = text;
            ub.clicked += () => Safe(onClick);
            into.Add(container);
            return ub;
        }

        // BACK is the game's skip_next icon turned around.
        private static void MirrorIcon(PUI.UniversalButton button)
        {
            if (button == null) return;
            var icon = button.Q<PUI.Icon>();
            if (icon != null) icon.style.scale = new Scale(new Vector3(-1f, 1f, 1f));
        }

        private static void SetShown(UITK.VisualElement e, bool shown)
        {
            if (e == null) return;
            var want = shown ? DisplayStyle.Flex : DisplayStyle.None;
            if (e.style.display.value != want || e.style.display.keyword != StyleKeyword.Undefined) e.style.display = want;
        }

        private static void Safe(Action action)
        {
            try { action(); }
            catch (Exception e) { Debug.LogWarning("[PPKB] Music toast: " + e.Message); }
        }

        // ------------------------------------------------------------------ radio output

        // Every frame: keep the in-game speakers for RADIO in step with the game's own.
        private static void UpdateRadioOutput()
        {
            if (_source != Source.Radio || RadioStream.Status != RadioStatus.Playing) { DestroyStreamOutput(); return; }
            int rate = RadioStream.SampleRate > 0 ? RadioStream.SampleRate : 44100;
            if (_feed == null || _feed.Rate != rate)
            {
                DestroyStreamOutput();
                _feed = new RadioFeed(rate);
            }
            if (MirrorGameSpeakers()) _feed.Restart();
            if (_feed.Fill(_streamSpeakers)) _feed.Play(_streamSpeakers);
        }

        // One stream speaker per game music speaker, set up the same way (mixer group, position in
        // the arena, 3D settings, volume), so the music sounds like the game's own and the game's
        // music volume applies to it. Rebuilt when the game's speakers change (an arena loads);
        // true when that happened.
        private static bool MirrorGameSpeakers()
        {
            var output = GameMusicOutput();
            var sources = GameMusicSources(true);
            sources.RemoveAll(s => s == null);

            bool same = _streamSpeakers.Count > 0 && _streamSpeakers.TrueForAll(s => s != null)
                        && sources.Count == _mirroredSources.Count;
            for (int i = 0; same && i < sources.Count; i++) same = sources[i] == _mirroredSources[i];
            if (same)
            {
                // A fallback speaker (no game speakers found) follows the music volume by hand.
                if (sources.Count == 0) _streamSpeakers[0].volume = SettingsManager.MusicVolume;
                return false;
            }

            DestroyStreamSpeakers();
            _mirroredSources.AddRange(sources);
            try
            {
                if (sources.Count == 0)
                {
                    // No game speakers to copy: one plain speaker on the music volume.
                    var speaker = NewStreamSpeaker(null);
                    speaker.volume = SettingsManager.MusicVolume;
                    UnityEngine.Object.DontDestroyOnLoad(speaker.gameObject);
                    AddStreamSpeaker(speaker);
                    return true;
                }
                foreach (var source in sources)
                {
                    var speaker = NewStreamSpeaker(source.transform);
                    speaker.outputAudioMixerGroup = source.outputAudioMixerGroup;
                    speaker.spatialBlend = source.spatialBlend;
                    speaker.spatialize = source.spatialize;
                    speaker.panStereo = source.panStereo;
                    speaker.spread = source.spread;
                    speaker.dopplerLevel = 0f;   // it changes the speed, and the speakers have to stay in step
                    speaker.reverbZoneMix = source.reverbZoneMix;
                    speaker.priority = source.priority;
                    speaker.rolloffMode = source.rolloffMode;
                    speaker.minDistance = source.minDistance;
                    speaker.maxDistance = source.maxDistance;
                    if (source.rolloffMode == AudioRolloffMode.Custom)
                        speaker.SetCustomCurve(AudioSourceCurveType.CustomRolloff, source.GetCustomCurve(AudioSourceCurveType.CustomRolloff));
                    speaker.bypassEffects = source.bypassEffects;
                    speaker.bypassListenerEffects = source.bypassListenerEffects;
                    speaker.bypassReverbZones = source.bypassReverbZones;
                    speaker.volume = BaseVolume(output, source);
                    AddStreamSpeaker(speaker);
                }
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Music toast stream speakers: " + e.Message); }
            return true;
        }

        private static AudioSource NewStreamSpeaker(Transform parent)
        {
            var gameObject = new GameObject("PQ_MusicStream");
            if (parent != null) gameObject.transform.SetParent(parent, false);
            var speaker = gameObject.AddComponent<AudioSource>();
            speaker.playOnAwake = false;
            speaker.spatialBlend = 0f;
            return speaker;
        }

        private static void AddStreamSpeaker(AudioSource speaker)
        {
            speaker.clip = _feed.Clip;
            speaker.loop = true;
            _streamSpeakers.Add(speaker);
        }

        private static void DestroyStreamSpeakers()
        {
            foreach (var speaker in _streamSpeakers)
            {
                if (speaker == null) continue;
                try
                {
                    speaker.Stop();
                    UnityEngine.Object.Destroy(speaker.gameObject);
                }
                catch { }
            }
            _streamSpeakers.Clear();
            _mirroredSources.Clear();
        }

        // Another output device (headphones plugged in): Unity stops every speaker and empties clips
        // made in code. The next frame makes new ones, and the radio goes on.
        internal static void OnAudioDeviceChanged(bool deviceWasChanged)
        {
            Safe(DestroyStreamOutput);
        }

        private static void DestroyStreamOutput()
        {
            if (_feed == null && _streamSpeakers.Count == 0) return;
            DestroyStreamSpeakers();
            if (_feed != null && _feed.Clip != null) UnityEngine.Object.Destroy(_feed.Clip);
            _feed = null;
        }

        // The root layout has the toast after the scene dim and the pause menu, so it already draws
        // on top. If a game update ever moves it under them, lift it while the pause menu is open.
        private static void KeepAbovePauseMenu(bool paused)
        {
            var view = _view;
            var parent = view != null ? view.parent : null;
            if (parent == null) return;
            if (paused)
            {
                int mine = parent.IndexOf(view), top = -1;
                var pauseMenu = PoncePuck.Compat.Game.View<UIPauseMenu>();
                var pauseView = pauseMenu != null ? pauseMenu.View : null;
                var dim = parent.Q("SceneDim");
                if (pauseView != null && pauseView.parent == parent) top = Math.Max(top, parent.IndexOf(pauseView));
                if (dim != null && dim.parent == parent) top = Math.Max(top, parent.IndexOf(dim));
                if (top > mine)
                {
                    _restoreIndex = mine;
                    view.PlaceInFront(parent[top]);
                }
            }
            else if (_restoreIndex >= 0)
            {
                int index = _restoreIndex;
                _restoreIndex = -1;
                view.RemoveFromHierarchy();
                parent.Insert(Math.Min(index, parent.childCount), view);
            }
        }

        // ------------------------------------------------------------------ picking the music

        private static void PickGameMusic()
        {
            var now = YourMedia;
            if (now.IsPlaying) WindowsMedia.Send(MediaCommand.Pause);
            // Pausing takes a moment to show up; don't let the "still playing" reading switch back.
            _yoursWasPlaying = true;
            _pausedForPlay = false;
            _expectYoursUntil = 0f;
            _yoursOnAt = -100f;
            _ignoreYoursUntil = Time.unscaledTime + 1.5f;
            _switchOnPlayUntil = 0f;
            SetSource(Source.Game);
        }

        private static void PickSpotify()
        {
            var now = YourMedia;
            if (now.HasSession && now.IsSpotify) UseYours(now);
            // The desktop app registers the spotify: link type; without it, open the web player.
            else OpenToPlay(HasLinkType("spotify") ? "spotify:" : "https://open.spotify.com");
        }

        private static void PickYouTubeMusic()
        {
            var now = YourMedia;
            // A browser's media session doesn't say which site it is, so any non-Spotify one counts.
            if (now.HasSession && !now.IsSpotify) UseYours(now);
            else OpenToPlay("https://music.youtube.com");
        }

        // Open the app or site; whatever starts playing in the next couple of minutes is the music
        // that was picked, so the toast follows it.
        private static void OpenToPlay(string url)
        {
            _switchOnPlayUntil = Time.unscaledTime + 120f;
            Application.OpenURL(url);
        }

        // The toast's settings button: PLAYER QOL on its MUSIC tab, with the options out.
        private static void OpenSettings()
        {
            var runner = KeybindRunner.Instance;
            if (runner != null) runner.OpenMusicOptions();
        }

        private static void UseYours(NowPlaying now)
        {
            if (!now.IsPlaying) { WindowsMedia.Send(MediaCommand.Play); ExpectYours(); }
            _pausedForPlay = false;
            SetSource(Source.Yours);
        }

        // RADIO: pause the app if it is playing (as GAME MUSIC does), then start the station.
        private static void PickRadio()
        {
            if (!_radioEnabled) return;
            if (RadioStream.Stations.Count == 0) { OpenSettings(); return; }   // where stations are found
            var now = YourMedia;
            if (now.IsPlaying) WindowsMedia.Send(MediaCommand.Pause);
            _yoursWasPlaying = true;
            _pausedForPlay = false;
            _expectYoursUntil = 0f;
            _yoursOnAt = -100f;
            _ignoreYoursUntil = Time.unscaledTime + 1.5f;
            _switchOnPlayUntil = 0f;
            SetSource(Source.Radio);
            StartRadio(_radioIndex);
        }

        private static void StartRadio(int index)
        {
            var stations = RadioStream.Stations;
            if (stations.Count == 0) return;
            _radioIndex = ((index % stations.Count) + stations.Count) % stations.Count;
            _radioStation = stations[_radioIndex];
            if (_radioStation.Url != LastStationUrl)
            {
                LastStationUrl = _radioStation.Url;
                try { StationChanged?.Invoke(LastStationUrl); }
                catch (Exception e) { Debug.LogWarning("[PPKB] Could not save the radio station: " + e.Message); }
            }
            _radioKey = null;
            _radioPausedForPlay = false;
            RadioStream.Start(_radioStation);
        }

        // START WITH, once, in the menus after the game starts. The game starts its own songs by
        // itself; this switches away from them the way the toast's buttons do.
        private static void TickStartup()
        {
            var am = Audio;
            var mode = ModeOf(am);
            if (mode == Mode.None) return;                   // the game's music isn't up yet
            float time = Time.unscaledTime;
            if (_startupSince < 0f) _startupSince = time;
            // Straight onto a server from the start: that server's music, not this.
            if (mode != Mode.Local || am.IsServerDriven) { _startupDone = true; return; }

            switch (Startup)
            {
                case StartupMusic.Nothing:
                    // Paused as soon as the first song plays (it is still loading before that).
                    if (GlobalStateManager.MusicPlaybackState.IsPlaying)
                    {
                        PauseMethod.Invoke(am.Music, null);
                        _startupDone = true;
                    }
                    else if (time - _startupSince > 30f) _startupDone = true;
                    return;

                case StartupMusic.Radio:
                    // Picking RADIO pauses an app that is playing: Windows has to have said so first.
                    if (!WindowsMedia.HasRead && time - _startupSince < 5f) return;
                    _startupDone = true;
                    if (!_radioEnabled) return;
                    var stations = RadioStream.Stations;
                    if (stations.Count == 0) return;
                    _radioIndex = 0;
                    for (int i = 0; i < stations.Count; i++)
                        if (stations[i].Url == LastStationUrl) { _radioIndex = i; break; }
                    PickRadio();
                    return;

                case StartupMusic.Spotify:
                case StartupMusic.YouTube:
                    // Before Windows has answered, every app looks closed, and picking would open
                    // one that is already running.
                    if (!WindowsMedia.HasRead && time - _startupSince < 5f) return;
                    _startupDone = true;
                    // Playing if it is open, opened if not: the same as its button.
                    if (Startup == StartupMusic.Spotify) { if (_spotifyOn) PickSpotify(); }
                    else if (_youTubeOn) PickYouTubeMusic();
                    return;

                default:
                    _startupDone = true;
                    return;
            }
        }

        /// <summary>Play one of the saved stations now (TUNE in the settings).</summary>
        public static void TuneTo(string url)
        {
            if (!_enabled || !_radioEnabled) return;
            var stations = RadioStream.Stations;
            for (int i = 0; i < stations.Count; i++)
            {
                if (stations[i].Url != url) continue;
                _radioIndex = i;
                PickRadio();
                return;
            }
        }

        private static void SetSource(Source source)
        {
            if (_source == source) return;
            // Leaving a music also stops what only it was playing.
            if (_source == Source.Radio) RadioStream.Stop();
            _radioPausedForPlay = false;
            DestroyStreamOutput();
            _source = source;
            _shownKey = null;
            _radioKey = null;
            _shownPlaying = null;
            _volumeChangedAt = -100f;   // the slider shows the new music's volume straight away
            Redraw(true);
        }

        private static string AppName(NowPlaying now)
        {
            if (now.IsSpotify) return "SPOTIFY";
            string app = now.App ?? string.Empty;
            int dot = app.LastIndexOf('.');
            if (dot > 0 && app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) app = app.Substring(0, dot);
            return app.ToUpper();
        }

        private static bool HasLinkType(string scheme)
        {
            if (Application.platform != RuntimePlatform.WindowsPlayer) return false;
            try
            {
                using (var key = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(scheme))
                    return key != null && key.GetValue("URL Protocol") != null;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------ the buttons

        private static AudioManager Audio
        {
            get
            {
                try { return AudioInstanceField != null ? AudioInstanceField.GetValue(null) as AudioManager : null; }
                catch { return null; }
            }
        }

        private static Mode ModeOf(AudioManager am)
        {
            if (am == null || am.Music == null || am.Session == null) return Mode.None;
            if (am.IsMusicServer) return Mode.Host;
            if (am.IsServerDriven && !OwnSongsHere(am)) return Mode.Remote;
            return Mode.Local;
        }

        private static void OnPlayPause()
        {
            if (_source == Source.Radio)
            {
                _radioPausedForPlay = false;
                if (RadioStream.Status == RadioStatus.Playing) RadioStream.Stop();
                else StartRadio(_radioIndex);
                return;
            }
            if (_source == Source.Yours)
            {
                // The player's own choice wins over following the game's breaks.
                _pausedForPlay = false;
                if (!YourMedia.IsPlaying) ExpectYours();
                WindowsMedia.Send(MediaCommand.TogglePlayPause);
                return;
            }
            var am = Audio;
            switch (ModeOf(am))
            {
                case Mode.Local:
                    if (GlobalStateManager.MusicPlaybackState.IsPlaying)
                    {
                        PauseMethod.Invoke(am.Music, null);
                        _userPausedLocal = true;
                        // A new pause: kept up until the tab puts it away, if it shows now. Paused
                        // with a music key while it is away, it stays away.
                        _pausedTuckedAway = _ui == null || !_ui.IsVisible;
                    }
                    else
                    {
                        WantLocalMusic(am);
                        bool loading = LoadSongCoroutineField.GetValue(am.Music) != null;
                        // While a song loads, un-pausing is enough: it starts once it is ready.
                        if (loading || !am.Music.TryContinue())
                        {
                            IsPausedField.SetValue(am.Music, false);
                            if (!loading) am.Music.SelectNextSong();
                        }
                    }
                    break;
                case Mode.Host:
                    bool audible = GlobalStateManager.MusicPlaybackState.IsPlaying;
                    if (am.Session.IsPlaying || audible)
                    {
                        // Hold (not just pause) so the next break doesn't start it again, as /music pause does.
                        am.Session.Server_Hold();
                        // Kept playing through play here while the session was already paused: the
                        // hold changes nothing on the network, so stop it here as well.
                        if (audible) PauseMethod.Invoke(am.Music, null);
                    }
                    else if (am.Session.HasSong) am.Session.Server_SetPlaying(true);
                    else am.Session.Server_PlayNextSong();
                    break;
            }
        }

        private static void OnNext()
        {
            if (_source == Source.Radio) { StartRadio(_radioIndex + 1); return; }
            if (_source == Source.Yours) { ExpectYours(); WindowsMedia.Send(MediaCommand.Next); return; }
            var am = Audio;
            var mode = ModeOf(am);
            if (mode != Mode.Local && mode != Mode.Host) return;
            // After BACK, NEXT goes forward again through the songs stepped back from.
            while (_forward.Count > 0)
            {
                var song = am.Library.Find(_forward[_forward.Count - 1]);
                _forward.RemoveAt(_forward.Count - 1);
                if (song != null && PlaySong(am, song, mode == Mode.Host)) return;
            }
            switch (mode)
            {
                case Mode.Local:
                    // A skip plays the next song even when paused.
                    WantLocalMusic(am);
                    IsPausedField.SetValue(am.Music, false);
                    am.Music.SelectNextSong();
                    break;
                case Mode.Host:
                    am.Session.Server_PlayNextSong();
                    break;
            }
        }

        private static void OnBack()
        {
            if (_source == Source.Radio) { StartRadio(_radioIndex - 1); return; }
            if (_source == Source.Yours) { ExpectYours(); WindowsMedia.Send(MediaCommand.Previous); return; }
            var am = Audio;
            var mode = ModeOf(am);
            if (mode != Mode.Local && mode != Mode.Host) return;
            bool host = mode == Mode.Host;
            if (TryPrevious(am, host)) return;
            // Nothing before it: start this song again.
            var current = GlobalStateManager.MusicPlaybackState.Song;
            if (current == null) return;
            if (host) am.Session.Server_Seek(0f);
            else { WantLocalMusic(am); PlayAt(am, current, 0f, true); }
        }

        /// <summary>Play the song before the current one, if it is still in the library.</summary>
        private static bool TryPrevious(AudioManager am, bool host)
        {
            while (_history.Count >= 2)
            {
                var previous = am.Library.Find(_history[_history.Count - 2]);
                if (previous == null) { _history.RemoveAt(_history.Count - 2); continue; }

                // Drop the current song, so the previous one is last again and a further BACK
                // goes one more song back; NEXT can come back to it.
                _forward.Add(_history[_history.Count - 1]);
                _history.RemoveAt(_history.Count - 1);
                return PlaySong(am, previous, host);
            }
            return false;
        }

        /// <summary>Play this song from the start: through the session when hosting, else locally.</summary>
        private static bool PlaySong(AudioManager am, Song song, bool host)
        {
            _navTarget = song.Id;
            if (host)
            {
                am.Session.Server_PlaySong(song);
                return true;
            }
            // Local: make it the library's next song, then skip to it (plays even when paused).
            if (!MakeNextSong(am.Library, song)) return false;
            WantLocalMusic(am);
            IsPausedField.SetValue(am.Music, false);
            am.Music.SelectNextSong();
            return true;
        }

        // The player asked for music: own songs then also play on if play is under way.
        private static void WantLocalMusic(AudioManager am)
        {
            _userPausedLocal = false;
            _ownPlayThrough = OwnSongsHere(am) && Phase == GamePhase.Play;
        }

        private static bool MakeNextSong(SongLibrary library, Song song)
        {
            var songs = LibrarySongsField != null ? LibrarySongsField.GetValue(library) as List<Song> : null;
            if (songs == null || LibraryPlayedCountField == null) return false;
            int index = songs.IndexOf(song);
            if (index < 0) return false;
            int played = (int)LibraryPlayedCountField.GetValue(library);
            songs.RemoveAt(index);
            if (index < played) played--;
            songs.Insert(played, song);
            LibraryPlayedCountField.SetValue(library, played);
            return true;
        }

        // ------------------------------------------------------------------ icons

        // The game ships skip_next only, so play and pause are drawn here: white like the game's
        // icons (the theme tints them), and filling the image like its skip_next does.
        private static Texture2D PlayIcon
        {
            get { return _playIcon ?? (_playIcon = DrawIcon("play", (x, y) => InTriangle(x, y, 0.14f, 0.04f, 0.14f, 0.96f, 0.92f, 0.5f))); }
        }

        private static Texture2D PauseIcon
        {
            get { return _pauseIcon ?? (_pauseIcon = DrawIcon("pause", (x, y) => InRect(x, y, 0.12f, 0.04f, 0.40f, 0.96f) || InRect(x, y, 0.60f, 0.04f, 0.88f, 0.96f))); }
        }

        // The YouTube Music logo drawn the way the game's Spotify icon is: a white disc with the
        // logo's ring and play triangle cut out (the theme tints it with the button's text). The
        // ring is a little thicker than the logo's so it survives at button size; mipmapped for
        // the same reason.
        private static Texture2D YouTubeMusicIcon
        {
            get { return _youTubeIcon ?? (_youTubeIcon = DrawIcon("youtube_music", InYouTubeMusicLogo, 128, true)); }
        }

        private static bool InYouTubeMusicLogo(float x, float y)
        {
            float dx = x - 0.5f, dy = y - 0.5f;
            float r = Mathf.Sqrt(dx * dx + dy * dy);
            if (r > 0.49f) return false;
            if (r >= 0.205f && r <= 0.27f) return false;                                  // ring
            if (InTriangle(x, y, 0.41f, 0.37f, 0.41f, 0.63f, 0.635f, 0.5f)) return false; // play
            return true;
        }

        private static Texture2D SettingsIcon
        {
            get { return _settingsIcon ?? (_settingsIcon = DrawIcon("settings", InGear)); }
        }

        // A gear: a ring around a hole, with eight teeth narrowing a little toward their tips.
        private static bool InGear(float x, float y)
        {
            const float hole = 0.14f, body = 0.32f, tip = 0.47f, baseHalfWidth = 0.068f, tipHalfWidth = 0.05f;
            float dx = x - 0.5f, dy = y - 0.5f;
            float r = Mathf.Sqrt(dx * dx + dy * dy);
            if (r < hole || r > tip) return false;
            if (r <= body) return true;
            for (int k = 0; k < 8; k++)
            {
                float a = k * Mathf.PI / 4f;
                float along = dx * Mathf.Cos(a) + dy * Mathf.Sin(a);
                float across = -dx * Mathf.Sin(a) + dy * Mathf.Cos(a);
                float halfWidth = baseHalfWidth - (along - body) / (tip - body) * (baseHalfWidth - tipHalfWidth);
                if (along > 0f && Mathf.Abs(across) <= halfWidth) return true;
            }
            return false;
        }

        /// <summary>Draws a white shape given in 0-1 coordinates (y down), 4x4 supersampled.</summary>
        private static Texture2D DrawIcon(string name, Func<float, float, bool> inside, int size = 96, bool mipmaps = false)
        {
            const int samples = 4;
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, mipmaps)
            {
                name = "PQ_" + name,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            var pixels = new Color32[size * size];
            for (int py = 0; py < size; py++)
            {
                for (int px = 0; px < size; px++)
                {
                    int hits = 0;
                    for (int sy = 0; sy < samples; sy++)
                    {
                        for (int sx = 0; sx < samples; sx++)
                        {
                            float x = (px + (sx + 0.5f) / samples) / size;
                            // Texture rows go bottom-up; the shapes are given top-down.
                            float y = 1f - (py + (sy + 0.5f) / samples) / size;
                            if (inside(x, y)) hits++;
                        }
                    }
                    pixels[py * size + px] = new Color32(255, 255, 255, (byte)(255 * hits / (samples * samples)));
                }
            }
            texture.SetPixels32(pixels);
            texture.Apply(mipmaps, true);
            return texture;
        }

        private static bool InRect(float x, float y, float left, float top, float right, float bottom)
        {
            return x >= left && x <= right && y >= top && y <= bottom;
        }

        private static bool InTriangle(float x, float y, float ax, float ay, float bx, float by, float cx, float cy)
        {
            float d1 = (x - bx) * (ay - by) - (ax - bx) * (y - by);
            float d2 = (x - cx) * (by - cy) - (bx - cx) * (y - cy);
            float d3 = (x - ax) * (cy - ay) - (cx - ax) * (y - ay);
            bool negative = d1 < 0 || d2 < 0 || d3 < 0;
            bool positive = d1 > 0 || d2 > 0 || d3 > 0;
            return !(negative && positive);
        }
    }

    /// <summary>RADIO as one short AudioClip that is played round and round while the music is
    /// written into it just ahead, as the game does with its songs. All speakers (an arena has
    /// four) play this one clip and are started together, so they are one sound; a clip each would
    /// be the same music several times, a moment apart.</summary>
    internal sealed class RadioFeed
    {
        private const int ClipSeconds = 10, AheadSeconds = 3;

        public readonly int Rate;
        public readonly AudioClip Clip;
        public bool Started { get; private set; }

        private readonly int _size;          // the clip's length in samples
        private readonly float[] _chunk;     // a twentieth of a second, stereo
        private long _played, _written;      // samples since the start
        private int _at;                     // where in the clip the speakers were last seen
        private double _startsAt;
        private float _checkedAt;

        public RadioFeed(int rate)
        {
            Rate = rate;
            _size = rate * ClipSeconds;
            _chunk = new float[rate / 20 * 2];
            Clip = AudioClip.Create("PQ_Radio", _size, 2, rate, false);
        }

        /// <summary>Other speakers: begin again with what the station sends next.</summary>
        public void Restart()
        {
            Started = false;
            _played = _written = 0;
            _at = 0;
        }

        /// <summary>Every frame: write what the station has sent. True once there is enough to start.</summary>
        public bool Fill(List<AudioSource> speakers)
        {
            if (Started && speakers.Count > 0 && speakers[0] != null) Follow(speakers);
            if (_written < _played) _written = _played;     // the game stood still for longer than was written
            while (_written - _played < Rate * AheadSeconds && RadioStream.Read(_chunk)) Write();
            if (!Started) return _written >= Rate;
            // The station has stopped sending: silence, or the old music would come round again.
            if (_written - _played < Rate / 4)
            {
                Array.Clear(_chunk, 0, _chunk.Length);
                while (_written - _played < Rate / 2) Write();
            }
            return false;
        }

        /// <summary>Start all speakers at the same moment, from the start of the clip.</summary>
        public void Play(List<AudioSource> speakers)
        {
            Started = true;
            _startsAt = AudioSettings.dspTime + 0.1;
            foreach (var speaker in speakers) if (speaker != null) speaker.PlayScheduled(_startsAt);
        }

        private void Follow(List<AudioSource> speakers)
        {
            if (AudioSettings.dspTime < _startsAt) return;
            int at = speakers[0].timeSamples;
            int moved = at - _at;
            if (moved < 0) moved += _size;                  // came round
            if (moved > _size / 2 && Time.unscaledDeltaTime < 1f) return;   // not a real step
            _played += moved;
            _at = at;
            if (Time.unscaledTime - _checkedAt < 2f) return;
            _checkedAt = Time.unscaledTime;
            for (int i = 1; i < speakers.Count; i++)
            {
                if (speakers[i] == null || !speakers[i].isPlaying) continue;
                int apart = Mathf.Abs(speakers[i].timeSamples - speakers[0].timeSamples);
                if (Mathf.Min(apart, _size - apart) > Rate / 50) speakers[i].timeSamples = speakers[0].timeSamples;
            }
        }

        private void Write()
        {
            Clip.SetData(_chunk, (int)(_written % _size));  // goes on at the start when it reaches the end
            _written += _chunk.Length / 2;
        }
    }

    /// <summary>Drives <see cref="MusicToast"/> each frame and runs the Windows media session reader.</summary>
    internal sealed class MusicToastRunner : MonoBehaviour
    {
        // The game is closing: OnQuitting has already waited for the threads.
        private static bool _quitting;

        private void OnEnable()
        {
            WindowsMedia.Logger = message => Debug.LogWarning(message);
            RadioStream.Logger = message => Debug.LogWarning(message);
            RadioDirectory.Logger = message => Debug.LogWarning(message);
            AudioSettings.OnAudioConfigurationChanged += MusicToast.OnAudioDeviceChanged;
            Application.quitting -= OnQuitting;
            Application.quitting += OnQuitting;
            if (MusicToast.Enabled) WindowsMedia.Start();
        }

        private void OnDisable()
        {
            AudioSettings.OnAudioConfigurationChanged -= MusicToast.OnAudioDeviceChanged;
            WindowsMedia.Stop();
            // Only the mod going away waits for the radio's threads. This also runs when Update
            // turns the runner off after an error, where the game must not stop for a station
            // that is still connecting, and at quit, where OnQuitting has already waited.
            MusicToast.Remove(!_quitting && !PoncePuck_Keybinds_ClientMod.IsModEnabled);
        }

        // The quit hook stays while the runner exists, also once an error has turned it off
        // (MUSIC CONTROLS can start the media session again after that).
        private void OnDestroy()
        {
            Application.quitting -= OnQuitting;
        }

        // The game waits for every thread to end before it closes, with no time limit, so a radio
        // station that is still connected, or the media session's worker in the middle of a call,
        // would keep it open. End them first.
        private static void OnQuitting()
        {
            _quitting = true;
            try { RadioStream.Shutdown(2000); }
            catch (Exception e) { Debug.LogWarning("[PPKB] Radio close: " + e.Message); }
            try { WindowsMedia.Shutdown(1500); }
            catch (Exception e) { Debug.LogWarning("[PPKB] Media session close: " + e.Message); }
        }

        private void Update()
        {
            long t = Perf.Start();
            try { MusicToast.Tick(); }
            catch (Exception e)
            {
                Debug.LogWarning("[PPKB] Music toast: " + e.Message);
                enabled = false;
            }
            Perf.Stop("music player", t);
        }
    }
}
