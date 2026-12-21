// The songs in the player's own Music folder: playing them on any server, seeking, the progress
// bar on the toast, and what the MUSIC tab needs to list and play them.
//
// MY SONGS ON SERVERS: on someone else's server the server picks the music, and a client plays it
// by applying the server's MusicState (MusicPlayback.ApplyMusicState). With the option on that
// state is ignored here and the player's own playlist goes on, just as in the menus. Only this
// player hears it. The breaks are followed here instead (TickOwnSongs), and so is the goal song:
// the server's state still tells when its song drops, and an own song's drop is lined up with that.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

namespace PoncePuck.Keybinds
{
    internal static partial class MusicToast
    {
        private static readonly MethodInfo ApplyStateMethod =
            AccessTools.Method(typeof(MusicPlayback), "ApplyMusicState", new[] { typeof(MusicState), typeof(bool) });
        private static readonly FieldInfo AppliedSequenceField = AccessTools.Field(typeof(MusicPlayback), "appliedSequence");
        private static readonly FieldInfo AppliedPositionField = AccessTools.Field(typeof(MusicPlayback), "appliedPositionSequence");
        private static readonly FieldInfo DropField = AccessTools.Field(typeof(Song), "<DropPosition>k__BackingField");
        private static readonly FieldInfo ConfigPathField = AccessTools.Field(typeof(Song), "configFilePath");
        private static readonly Func<MusicPlayback, float> LengthOf = MakeLengthOf();

        private static Func<MusicPlayback, float> MakeLengthOf()
        {
            try
            {
                var getter = AccessTools.PropertyGetter(typeof(MusicPlayback), "Length");
                return (Func<MusicPlayback, float>)Delegate.CreateDelegate(typeof(Func<MusicPlayback, float>), getter);
            }
            catch { return music => 0f; }
        }

        // ------------------------------------------------------------------ own songs on servers

        private static bool _mySongsOnServers;
        private static bool _ownActive;            // own songs are playing on this server right now
        private static bool _applyingHere;         // a state of ours is being applied, not the server's
        private static bool _ownPlayThrough;       // the player pressed play during play: don't pause it again
        private static float _ownRetryAt;
        private static MusicState _serverState;    // the server's last state
        private static float _serverStateAt;       // when it arrived
        private static GamePhase _ownPhase;
        private static float _goalAt = -100f;      // when a goal was scored, until its song is started
        private static float _serverDropAt = -100f, _serverDropNotedAt = -100f;

        private static bool OwnSongsHere(AudioManager am)
        {
            return _mySongsOnServers && _enabled && am != null && PoncePuck_Keybinds_ClientMod.IsModEnabled
                && am.IsServerDriven && !am.IsMusicServer && am.Library != null && am.Library.HasSongs;
        }

        /// <summary>MUSIC > OPTIONS > MY SONGS ON SERVERS. Changes over at once, in a match too.</summary>
        public static void SetMySongsOnServers(bool on)
        {
            if (on == _mySongsOnServers) return;
            _mySongsOnServers = on;
            if (!on) StopOwnSongs();
        }

        // Back to the server's music, at the place it has got to by now.
        private static void StopOwnSongs()
        {
            if (!_ownActive) return;
            _ownActive = false;
            var am = Audio;
            if (am == null || am.Music == null || !am.IsServerDriven || am.IsMusicServer) return;
            var state = am.MusicState.Value;
            // Joining mid-song, the server sends the same state once more with the place it is at by then.
            if (_serverState.Sequence == state.Sequence && _serverState.SongId == state.SongId) state = _serverState;
            if (state.IsPlaying) state.Position += Mathf.Max(0f, Time.realtimeSinceStartup - _serverStateAt);
            _applyingHere = true;
            try
            {
                am.Music.ResetAppliedState();
                am.Music.Client_ApplyForcedMusicState(state);
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Music toast: " + e.Message); }
            finally { _applyingHere = false; }
        }

        // The server's state while own songs play: not applied, only looked at for its drop.
        private static void NoteServerState(AudioManager am, MusicState state, bool hasNewPosition)
        {
            _serverState = state;
            _serverStateAt = Time.realtimeSinceStartup;
            if (!hasNewPosition || !state.IsPlaying || state.SongId.IsEmpty) return;
            var song = am.Library.Find(state.SongId.ToString());
            if (song == null || !(song.DropPosition > state.Position)) return;
            _serverDropNotedAt = _serverStateAt;
            _serverDropAt = _serverStateAt + song.DropPosition.Value - state.Position;
        }

        // Every frame: play and pause own songs the way the server would its music.
        private static void TickOwnSongs(MusicPlaybackState state)
        {
            var am = Audio;
            bool own = OwnSongsHere(am);
            if (own != _ownActive)
            {
                _ownActive = own;
                _ownPlayThrough = false;
                _goalAt = -100f;
                _ownPhase = Phase;
            }
            if (!own) return;

            float time = Time.realtimeSinceStartup;
            var phase = Phase;
            if (phase != _ownPhase)
            {
                _ownPhase = phase;
                _ownPlayThrough = false;
                if (phase == GamePhase.BlueScore || phase == GamePhase.RedScore) _goalAt = time;
            }
            // The goal and the server's song for it arrive together, in either order.
            if (time - _goalAt < 1f && Mathf.Abs(_serverDropNotedAt - _goalAt) < 1f)
            {
                _goalAt = -100f;
                if (_source == Source.Game && !_userPausedLocal && PlayGoalSong(am, state.Song, _serverDropAt - time)) return;
            }

            if (LoadSongCoroutineField.GetValue(am.Music) != null) return;
            bool want = !_userPausedLocal && (phase != GamePhase.Play || !_pauseGameDuringPlay || _ownPlayThrough);
            if (state.Song != null && want == state.IsPlaying) return;
            if (!want)
            {
                if (state.IsPlaying) PauseMethod.Invoke(am.Music, null);
                return;
            }
            if (state.Song != null && am.Music.TryContinue()) return;
            if (time < _ownRetryAt) return;      // no song could be loaded: don't try every frame
            _ownRetryAt = time + 5f;
            IsPausedField.SetValue(am.Music, false);
            am.Music.SelectNextSong();
        }

        // This song if its drop is still ahead, else the next one with a drop; as the server picks.
        private static bool PlayGoalSong(AudioManager am, Song current, float secondsUntilDrop)
        {
            var song = current != null && current.DropPosition > am.Music.Position
                ? current : am.Library.FindNextSongWithDrop(current);
            if (song == null) return false;
            if (song != current) am.Library.MarkPlayed(song);
            PlayAt(am, song, song.DropPosition.Value - secondsUntilDrop, true);
            return true;
        }

        /// <summary>Play or cue a song here, from any place in it. The game does the same for the
        /// server's songs, loading from that place when it isn't decoded.</summary>
        private static void PlayAt(AudioManager am, Song song, float position, bool playing)
        {
            var state = new MusicState
            {
                SongId = new FixedString64Bytes(song.Id),
                Position = Mathf.Max(0f, position),
                IsPlaying = playing,
                // The server's numbers stay as they are, so its next state still counts as new.
                Sequence = (uint)AppliedSequenceField.GetValue(am.Music),
                PositionSequence = (uint)AppliedPositionField.GetValue(am.Music)
            };
            _applyingHere = true;
            try { ApplyStateMethod.Invoke(am.Music, new object[] { state, true }); }
            finally { _applyingHere = false; }
        }

        // ------------------------------------------------------------------ clear sound

        private static bool _arenaSound = true;

        /// <summary>MUSIC > OPTIONS > MUSIC FROM THE ARENA SPEAKERS. Off: straight to your ears, as in
        /// the menus.</summary>
        public static void SetArenaSound(bool on)
        {
            if (on == _arenaSound) return;
            _arenaSound = on;
            if (_enabled) ReattachSpeakers();
        }

        // The game attaches the arena's speakers when it loads; with none it plays plain stereo.
        private static void AttachSpeakers_Prefix(ref IReadOnlyList<AudioSource> levelSpeakers)
        {
            if (!_arenaSound && _enabled && PoncePuck_Keybinds_ClientMod.IsModEnabled) levelSpeakers = Array.Empty<AudioSource>();
        }

        // The mod or MUSIC CONTROLS goes off: the music goes back to the arena's speakers.
        private static void GiveBackSpeakers()
        {
            if (_arenaSound) return;
            _arenaSound = true;
            ReattachSpeakers();
            _arenaSound = false;
        }

        private static void ReattachSpeakers()
        {
            try
            {
                var am = Audio;
                if (am == null || am.Music == null) return;
                var level = UnityEngine.Object.FindAnyObjectByType<Level>();
                am.Music.AttachSpeakers(level != null ? level.MusicSpeakers : Array.Empty<AudioSource>());
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Music toast: " + e.Message); }
        }

        // ------------------------------------------------------------------ progress bar

        private static UITK.VisualElement _progress, _progressFill;
        private static UITK.Label _progressAt, _progressLength;
        private static float _progressTotal, _progressShown = -1f;
        private static bool _canSeek;
        private static float _dragging = -1f;        // where the bar is being dragged to (0-1), or -1
        private static float _seekShown, _seekShownUntil;   // after a seek, until the player reports it

        private static void BuildProgress(UITK.VisualElement player)
        {
            _progress = new UITK.VisualElement { name = "PQMusicProgress" };
            _progress.style.flexDirection = FlexDirection.Row;
            _progress.style.alignItems = Align.Center;
            // Lines up with the toast's content, like the row below it.
            _progress.style.paddingLeft = 8;
            _progress.style.paddingRight = 16;
            _progress.style.paddingBottom = 8;

            _progressAt = ProgressLabel(TextAnchor.MiddleLeft);
            _progressLength = ProgressLabel(TextAnchor.MiddleRight);

            // Taller than the line it shows, to be easy to hit.
            var bar = new UITK.VisualElement();
            bar.style.flexGrow = 1;
            bar.style.height = 16;
            bar.style.justifyContent = Justify.Center;
            var line = new UITK.VisualElement { pickingMode = PickingMode.Ignore };
            line.style.height = 4;
            line.style.backgroundColor = new Color(1f, 1f, 1f, 0.2f);
            line.style.overflow = Overflow.Hidden;
            _progressFill = new UITK.VisualElement { pickingMode = PickingMode.Ignore };
            _progressFill.style.height = 4;
            _progressFill.style.backgroundColor = Color.white;
            line.Add(_progressFill);
            bar.Add(line);

            bar.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button != 0 || !_canSeek) return;
                _dragging = BarPlace(bar, e.localPosition.x);
                bar.CapturePointer(e.pointerId);
                e.StopPropagation();
            });
            bar.RegisterCallback<PointerMoveEvent>(e => { if (_dragging >= 0f) _dragging = BarPlace(bar, e.localPosition.x); });
            bar.RegisterCallback<PointerUpEvent>(e =>
            {
                if (_dragging < 0f) return;
                float place = _dragging;
                _dragging = -1f;
                bar.ReleasePointer(e.pointerId);
                Safe(() => SeekTo(place * _progressTotal));
            });
            bar.RegisterCallback<PointerCaptureOutEvent>(_ => _dragging = -1f);

            _progress.Add(_progressAt);
            _progress.Add(bar);
            _progress.Add(_progressLength);
            _progress.style.display = DisplayStyle.None;
            player.Add(_progress);
            _added.Add(_progress);
        }

        private static UITK.Label ProgressLabel(TextAnchor align)
        {
            var label = new UITK.Label { pickingMode = PickingMode.Ignore };
            label.style.fontSize = 14;
            label.style.width = 48;
            label.style.opacity = 0.7f;
            label.style.unityTextAlign = align;
            return label;
        }

        private static float BarPlace(UITK.VisualElement bar, float x)
        {
            float width = bar.layout.width;
            return width > 0f ? Mathf.Clamp01(x / width) : 0f;
        }

        private static void ClearProgress()
        {
            _progress = _progressFill = null;
            _progressAt = _progressLength = null;
            _dragging = _progressShown = -1f;
        }

        private static void UpdateProgress(NowPlaying now, AudioManager am, Mode mode, Song song)
        {
            if (_progress == null) return;
            float at = 0f, total = 0f;
            _canSeek = false;
            if (_source == Source.Yours)
            {
                total = (float)now.Duration;
                at = (float)now.PositionNow;
                _canSeek = now.CanSeek;
            }
            else if (_source == Source.Game && song != null && am != null && am.Music != null)
            {
                total = LengthOf(am.Music);
                at = am.Music.Position;
                _canSeek = total > 0f && (mode == Mode.Local || mode == Mode.Host);
            }
            // The game's row stays while its next song loads, so the toast doesn't change height.
            SetShown(_progress, total > 0f || (_source == Source.Game && song != null));
            if (Time.unscaledTime < _seekShownUntil) at = _seekShown;
            if (_dragging >= 0f) at = _dragging * total;
            _progressTotal = total;

            float fraction = total > 0f ? Mathf.Clamp01(at / total) : 0f;
            // Moves once it is worth about a pixel, not every frame.
            if (Mathf.Abs(fraction - _progressShown) > 0.002f)
            {
                _progressShown = fraction;
                _progressFill.style.width = UITK.Length.Percent(fraction * 100f);
            }
            SetTime(_progressAt, total > 0f ? at : -1f);
            SetTime(_progressLength, total > 0f ? total : -1f);
        }

        private static void SetTime(UITK.Label label, float seconds)
        {
            string text = seconds < 0f ? string.Empty : TimeText(seconds);
            if (label.text != text) label.text = text;
        }

        internal static string TimeText(float seconds)
        {
            int s = Mathf.FloorToInt(Mathf.Max(0f, seconds));
            return s >= 3600 ? s / 3600 + ":" + (s / 60 % 60).ToString("00") + ":" + (s % 60).ToString("00")
                             : s / 60 + ":" + (s % 60).ToString("00");
        }

        private static void SeekTo(float seconds)
        {
            // Not quite the end: that would be a skip.
            seconds = Mathf.Clamp(seconds, 0f, Mathf.Max(0f, _progressTotal - 0.5f));
            _seekShown = seconds;
            _seekShownUntil = Time.unscaledTime + (_source == Source.Yours ? 1f : 0.3f);
            if (_source == Source.Yours) { WindowsMedia.Seek(seconds); return; }
            var am = Audio;
            var state = GlobalStateManager.MusicPlaybackState;
            if (_source != Source.Game || state.Song == null) return;
            switch (ModeOf(am))
            {
                case Mode.Local: PlayAt(am, state.Song, seconds, state.IsPlaying); break;
                case Mode.Host: am.Session.Server_Seek(seconds); break;
            }
        }

        // ------------------------------------------------------------------ keys

        internal enum MusicKey { PlayPause, Next, Back }

        /// <summary>One of the music keys (MUSIC > OPTIONS). The toast comes up to show what it did.</summary>
        public static void Press(MusicKey key)
        {
            if (!_enabled) return;
            switch (key)
            {
                case MusicKey.PlayPause: Safe(OnPlayPause); break;
                case MusicKey.Next: Safe(OnNext); break;
                default: Safe(OnBack); break;
            }
            Redraw(true);
        }

        // ------------------------------------------------------------------ for the MUSIC tab

        public static string MusicFolder
        {
            get { var am = Audio; return am != null && am.Library != null ? am.Library.DirectoryPath : null; }
        }

        public static List<Song> LibrarySongs()
        {
            var am = Audio;
            return am != null && am.Library != null ? new List<Song>(am.Library.Songs) : new List<Song>();
        }

        /// <summary>The game song that is on, if the toast is on game music.</summary>
        public static Song SongOn
        {
            get { return _source == Source.Game ? GlobalStateManager.MusicPlaybackState.Song : null; }
        }

        public static float SongOnPosition
        {
            get { var am = Audio; return am != null && am.Music != null ? am.Music.Position : 0f; }
        }

        /// <summary>Whether a song can be picked here; the server decides unless own songs are on.</summary>
        public static bool CanPickSongs
        {
            get { var mode = ModeOf(Audio); return _enabled && (mode == Mode.Local || mode == Mode.Host); }
        }

        public static void PlayFromLibrary(Song song)
        {
            Safe(() =>
            {
                var am = Audio;
                if (song == null || !CanPickSongs) return;
                if (_source != Source.Game) PickGameMusic();
                PlaySong(am, song, ModeOf(am) == Mode.Host);
            });
        }

        /// <summary>Set or clear where a song drops: the moment a goal it plays for is lined up with.
        /// Saved in its song.json and used from now on.</summary>
        public static bool SetGoalMoment(Song song, float? seconds)
        {
            try
            {
                string file = SongImport.SaveDrop(Path.GetDirectoryName(song.AudioFilePath), seconds);
                // A song.json that wasn't there before makes the game load its songs again. Knowing the
                // file, it keeps this one; otherwise it would swap it and skip to another song.
                if (ConfigPathField != null) ConfigPathField.SetValue(song, file);
                if (DropField != null) DropField.SetValue(song, seconds);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[PPKB] Could not save the goal moment: " + e.Message);
                return false;
            }
        }

        /// <summary>Read a song's length on another thread (its Duration is 0 until then).</summary>
        public static void MeasureSong(Song song)
        {
            if (song == null || song.Duration > 0f) return;
            Task.Run(() => { try { song.MeasureDuration(); } catch { } });
        }
    }
}
