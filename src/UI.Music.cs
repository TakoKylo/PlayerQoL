// MUSIC tab, laid out like PLAYERS: a list on the left (the songs in the game's Music folder, or
// radio stations) and a window that slides out beside it, for a picked song or for the OPTIONS.
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;
using PUI = global::UI;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        private const string OptionsKey = "options";   // what the slide-out shows; else "song:" + id

        private UITK.VisualElement _musicView, _songsPage, _radioPage;
        private UITK.Button _songsButton, _radioButton, _optionsButton;
        private bool _radioPageShown;
        private SlideOutWindow _musicPane;

        private PUI.Table _songTable;
        private TableRows<string> _songRows;
        private readonly Dictionary<string, Song> _songs = new Dictionary<string, Song>();
        private Song _detailsSong;      // the one the details were built for
        private string _songSearch = "";
        private string _songListKey;            // the songs the list was built from
        private string _songPlaying;            // the id marked as playing
        private UITK.Label _songStatus, _songsEmpty;
        private UITK.Button _songShuffle;

        // the picked song's details
        private Texture2D _songCover;
        private PUI.StatBlock _songLength, _songGoal;
        private UITK.Button _songPlay, _songGoalSet, _songGoalClear;
        private UITK.Label _songNote;

        // ------------------------------------------------------------------ the tab

        private UITK.VisualElement MakeMusicView()
        {
            var view = new UITK.VisualElement { name = "PPKB_Music" };
            view.style.flexDirection = FlexDirection.Column;
            view.style.flexGrow = 1;
            view.style.minHeight = 0;

            var pages = GameUI.Row();
            pages.style.flexShrink = 0;
            pages.style.marginBottom = 8;
            _songsButton = AddPageButton(pages, "SONGS", () => ShowMusicPage(false));
            _radioButton = AddPageButton(pages, "RADIO", () => ShowMusicPage(true));
            _optionsButton = AddPageButton(pages, "OPTIONS", ToggleMusicOptions);
            view.Add(pages);

            _songsPage = MakeSongsPage();
            _radioPage = MakeRadioPage();
            view.Add(_songsPage);
            view.Add(_radioPage);

            _musicView = view;
            ShowMusicPage(false);
            // Songs come and go in the folder, and the music moves on by itself.
            view.schedule.Execute(UpdateMusicView).Every(250);
            return view;
        }

        private static UITK.Button AddPageButton(UITK.VisualElement row, string text, Action onClick)
        {
            var button = GameUI.Button(text, onClick);
            if (row.childCount > 0) button.style.marginLeft = 8;
            button.style.flexGrow = 1;
            button.style.flexBasis = 0;
            row.Add(button);
            return button;
        }

        private void ShowMusicPage(bool radio)
        {
            _radioPageShown = radio;
            _songsPage.style.display = radio ? DisplayStyle.None : DisplayStyle.Flex;
            _radioPage.style.display = radio ? DisplayStyle.Flex : DisplayStyle.None;
            // A song's details go with the song list; the options can stay out.
            if (radio && _musicPane != null && _musicPane.Shown != null && _musicPane.Shown != OptionsKey) CloseMusicPane();
            PaintMusicButtons();
        }

        private void PaintMusicButtons()
        {
            GameUI.SetPrimary(_songsButton, !_radioPageShown);
            GameUI.SetPrimary(_radioButton, _radioPageShown);
            GameUI.SetPrimary(_optionsButton, _musicPane != null && _musicPane.Shown == OptionsKey);
        }

        private bool IsPanelOpen { get { return _ppkbPanel != null && _ppkbPanel.style.display == DisplayStyle.Flex; } }

        private void UpdateMusicView()
        {
            if (_musicView == null || _activeTab != PpkbTab.Music || !IsPanelOpen) return;
            UpdateSongList();
            UpdateSongDetails();
        }

        /// <summary>The settings changed as a whole (panel opened, reset): show them as they are.</summary>
        private void RefreshMusicTab()
        {
            if (_musicView == null) return;
            _songListKey = null;
            UpdateSongList();
            GameUI.SetPrimary(_songShuffle, MusicToast.ShuffleSongs);
            ShowRadioSection();
            ShowKeptStations();
            if (_musicPane != null && _musicPane.Shown == OptionsKey) BuildMusicOptions();
        }

        // ------------------------------------------------------------------ slide-out

        private UITK.VisualElement MakeMusicPaneSlot()
        {
            _musicPane = new SlideOutWindow("MusicDetails", () => _ppkbWindow, CloseMusicPane);
            return _musicPane.Slot;
        }

        private void CloseMusicPane()
        {
            if (_musicPane == null) return;
            _musicPane.Hide();
            if (_songRows != null) _songRows.UpdateAll();
            PaintMusicButtons();
        }

        private void HideMusicPaneAtOnce()
        {
            if (_musicPane == null || _musicPane.Shown == null) return;
            _musicPane.HideAtOnce();
            if (_songRows != null) _songRows.UpdateAll();
            PaintMusicButtons();
            DropSongCover();
        }

        private void ToggleMusicOptions()
        {
            if (_musicPane.Shown == OptionsKey) { CloseMusicPane(); return; }
            BuildMusicOptions();
            _musicPane.Window.Title = "MUSIC OPTIONS";
            _musicPane.Show(OptionsKey);
            if (_songRows != null) _songRows.UpdateAll();
            PaintMusicButtons();
        }

        /// <summary>Open PLAYER QOL on the MUSIC tab with its options out (the toast's settings button).</summary>
        public void OpenMusicOptions()
        {
            OpenPPKBPanel();
            if (_ppkbPanel == null || _ppkbPanel.style.display != DisplayStyle.Flex) return;
            GoToMusicOptions();
        }

        /// <summary>In the open panel: over to the MUSIC tab, with its options out (also SETTINGS' MUSIC
        /// OPTIONS button, which must not open the panel again).</summary>
        private void GoToMusicOptions()
        {
            ShowTab(PpkbTab.Music);
            // Once the windows have a layout, so it slides out from under the list.
            _ppkbPanel.schedule.Execute(() =>
            {
                if (_activeTab == PpkbTab.Music && _musicPane.Shown != OptionsKey) ToggleMusicOptions();
            });
        }

        // ------------------------------------------------------------------ songs

        private UITK.VisualElement MakeSongsPage()
        {
            _songListKey = null;
            var page = new UITK.VisualElement();
            page.style.flexGrow = 1;
            page.style.minHeight = 0;

            UITK.TextField field;
            var search = GameUI.TextFieldInput(null, _songSearch, text =>
            {
                _songSearch = text ?? "";
                _songRows.Filter();
                PaintSongsEmpty();
            }, out field, "SEARCH SONGS", false, "full");
            search.style.flexShrink = 0;
            search.style.marginBottom = 8;
            page.Add(search);

            _songTable = GameUI.Table(true,
                GameUI.Column("Song", "SONG", grow: 1f, sortable: true),
                GameUI.Column("Now", "", fit: true));
            _songTable.name = "Songs";
            _songTable.style.flexGrow = 1;
            _songTable.style.minHeight = 0;
            _songTable.SortColumn = "Song";
            page.Add(_songTable);

            _songRows = new TableRows<string>(_songTable, (id, row) => row.EnableInClassList("selected", IsSongShown(id)));
            _songRows.BindCell("Song", cell =>
            {
                var box = StationLabel("", " ");
                cell.Add(box);
            }, (id, cell) =>
            {
                Song song;
                if (!_songs.TryGetValue(id, out song)) return;
                var labels = cell.Query<UITK.Label>().ToList();
                labels[0].text = song.Name.ToUpperInvariant();
                labels[1].text = song.Artist;
            });
            _songRows.BindCell("Now", cell => cell.Add(GameUI.Badge("PLAYING")), (id, cell) =>
                cell.Q<PUI.Badge>().style.display = id == _songPlaying ? DisplayStyle.Flex : DisplayStyle.None);
            _songRows.BindSort("Song", (a, b) => CompareSongs(a, b));
            _songRows.SetFilter(id => _songSearch.Length == 0 || SongSortName(id).IndexOf(_songSearch, StringComparison.OrdinalIgnoreCase) >= 0);
            _songRows.BindClick(OnSongClicked);

            _songsEmpty = new UITK.Label();
            _songsEmpty.style.unityTextAlign = TextAnchor.MiddleCenter;
            _songsEmpty.style.opacity = 0.7f;
            _songsEmpty.style.marginTop = 24;
            _songsEmpty.style.flexGrow = 1;
            page.Add(_songsEmpty);

            _songStatus = GameUI.Note("");
            _songStatus.style.flexShrink = 0;
            page.Add(_songStatus);

            var add = GameUI.Row();
            add.style.flexShrink = 0;
            add.Add(GameUI.Button("ADD SONGS", () => SongImport.PickAndAdd(SongImport.GameWindow(), MusicToast.MusicFolder), primary: true));
            var open = GameUI.Button("OPEN FOLDER", () => OpenFolder(MusicToast.MusicFolder));
            open.style.marginLeft = 8;
            add.Add(open);
            var gap = new UITK.VisualElement { pickingMode = PickingMode.Ignore };
            gap.style.flexGrow = 1;
            add.Add(gap);
            _songShuffle = GameUI.Button("SHUFFLE", () => SetShuffle(!MusicToast.ShuffleSongs), primary: MusicToast.ShuffleSongs);
            add.Add(_songShuffle);
            page.Add(add);
            return page;
        }

        private bool IsSongShown(string id) { return _musicPane != null && _musicPane.Shown == "song:" + id; }

        private int CompareSongs(string a, string b)
        {
            Song x, y;
            return _songs.TryGetValue(a, out x) && _songs.TryGetValue(b, out y) ? MusicToast.CompareSongs(x, y) : string.CompareOrdinal(a, b);
        }

        /// <summary>Shuffle for the game's songs, from here or from the music player.</summary>
        public void SetShuffle(bool on)
        {
            _cmd.shuffleSongs = on;
            MusicToast.SetShuffleSongs(on);
            GameUI.SetPrimary(_songShuffle, on);
            SaveConfigsAndRefresh();
        }

        private string SongSortName(string id)
        {
            Song song;
            return _songs.TryGetValue(id, out song) ? song.Name + " " + song.Artist : "";
        }

        private void UpdateSongList()
        {
            if (_songRows == null) return;
            var library = MusicToast.LibrarySongs();
            library.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));   // the game keeps them shuffled
            var key = new System.Text.StringBuilder();
            foreach (var song in library) key.Append(song.Id).Append('|').Append(song.GetHashCode()).Append('\n');
            var on = MusicToast.SongOn;
            string playing = on != null ? on.Id : null;
            bool changed = _songListKey == null || _songListKey != key.ToString();
            if (changed)
            {
                _songListKey = key.ToString();
                _songs.Clear();
                var ids = new List<string>();
                foreach (var song in library) { _songs[song.Id] = song; ids.Add(song.Id); }
                _songPlaying = playing;
                _songRows.Reconcile(ids);
                _songRows.UpdateAll();
                _songRows.Sort();
                _songRows.Filter();
                PaintSongsEmpty();
            }
            else if (playing != _songPlaying)
            {
                string before = _songPlaying;
                _songPlaying = playing;
                if (before != null && _songs.ContainsKey(before)) _songRows.Update(before);
                if (playing != null && _songs.ContainsKey(playing)) _songRows.Update(playing);
            }

            string status = SongImport.Status.Length > 0 ? SongImport.Status
                : _songs.Count + (_songs.Count == 1 ? " song" : " songs") + " in the game's Music folder. ADD SONGS takes MP3 and OGG files.";
            if (_songStatus.text != status) _songStatus.text = status;
        }

        private void PaintSongsEmpty()
        {
            bool any = _songRows.CountVisible() > 0;
            _songTable.style.display = any ? DisplayStyle.Flex : DisplayStyle.None;
            _songsEmpty.style.display = any ? DisplayStyle.None : DisplayStyle.Flex;
            _songsEmpty.text = _songs.Count == 0 ? "NO SONGS YET" : "NO SONGS MATCH";
        }

        private static void OpenFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return;
            try { Directory.CreateDirectory(folder); Application.OpenURL(new Uri(folder + Path.DirectorySeparatorChar).AbsoluteUri); }
            catch (Exception e) { Debug.LogWarning("[PPKB] Could not open the folder: " + e.Message); }
        }

        // ------------------------------------------------------------------ a song's details

        private void OnSongClicked(string id)
        {
            Song song;
            if (IsSongShown(id) || !_songs.TryGetValue(id, out song)) { CloseMusicPane(); return; }   // click it again to close
            BuildSongDetails(song);
            _musicPane.Window.Title = song.Name.ToUpperInvariant();
            _musicPane.Show("song:" + id);
            _songRows.UpdateAll();
            PaintMusicButtons();
        }

        private void BuildSongDetails(Song song)
        {
            _detailsSong = song;
            var root = _musicPane.Content;
            root.Clear();
            DropSongCover();
            MusicToast.MeasureSong(song);

            var top = GameUI.Row();
            top.style.alignItems = Align.FlexStart;
            var cover = new UITK.VisualElement();
            cover.style.width = 192;
            cover.style.height = 192;
            cover.style.flexShrink = 0;
            cover.style.marginRight = 24;
            cover.style.backgroundColor = new Color(1f, 1f, 1f, 0.06f);
            _songCover = LoadCover(song.CoverFilePath);
            if (_songCover != null) cover.style.backgroundImage = new StyleBackground(_songCover);
            top.Add(cover);

            var about = new UITK.VisualElement();
            about.style.flexGrow = 1;
            about.style.flexShrink = 1;
            if (song.Artist.Length > 0)
            {
                var artist = new UITK.Label(song.Artist.ToUpperInvariant()) { enableRichText = false };
                artist.style.whiteSpace = WhiteSpace.Normal;
                artist.style.marginBottom = 12;
                about.Add(artist);
            }
            var stats = GameUI.Row(0f, wrap: true);
            _songLength = GameUI.Stat("LENGTH", "-");
            _songGoal = GameUI.Stat("GOAL MOMENT", "-");
            _songLength.style.marginRight = 24;
            stats.Add(_songLength);
            stats.Add(_songGoal);
            about.Add(stats);
            top.Add(about);
            root.Add(top);

            var actions = GameUI.Row(16f, wrap: true);
            _songPlay = DetailsButton("PLAY", () => MusicToast.PlayFromLibrary(song), primary: true);
            actions.Add(_songPlay);
            if (!string.IsNullOrEmpty(song.Link)) actions.Add(DetailsButton("OPEN LINK", () => EventManager.Trigger(new ExternalLinkOpenRequested(song.Link))));
            actions.Add(DetailsButton("OPEN FOLDER", () => OpenFolder(Path.GetDirectoryName(song.AudioFilePath))));
            root.Add(actions);
            _songNote = GameUI.Note("");
            root.Add(_songNote);

            root.Add(SectionTitle("GOAL MOMENT"));
            root.Add(GameUI.Note("The goal moment is the best part of the song. When the song plays for a goal, the replay lines this part up with the goal. Songs without one don't play for goals. To set it, play the song and press SET TO NOW when that part comes."));
            var goal = GameUI.Row(8f);
            _songGoalSet = DetailsButton("SET TO NOW", () => MusicToast.SetGoalMoment(song, MusicToast.SongOnPosition));
            _songGoalClear = DetailsButton("CLEAR", () => MusicToast.SetGoalMoment(song, null));
            goal.Add(_songGoalSet);
            goal.Add(_songGoalClear);
            root.Add(goal);
            UpdateSongDetails();
        }

        private void UpdateSongDetails()
        {
            string shown = _musicPane != null ? _musicPane.Shown : null;
            if (shown == null || !shown.StartsWith("song:", StringComparison.Ordinal)) return;
            Song song;
            if (!_songs.TryGetValue(shown.Substring(5), out song)) { CloseMusicPane(); return; }   // taken out of the folder
            if (_detailsSong != null && _detailsSong.Id == song.Id && _detailsSong != song)
            {
                // Its files changed and the game loaded it anew: the buttons still hold the old one.
                _musicPane.Window.Title = song.Name.ToUpperInvariant();
                BuildSongDetails(song);
                return;
            }

            string length = song.Duration > 0f ? MusicToast.TimeText(song.Duration) : "-";
            string goal = song.DropPosition.HasValue ? MusicToast.TimeText(song.DropPosition.Value) : "-";
            if (_songLength.Value != length) _songLength.Value = length;
            if (_songGoal.Value != goal) _songGoal.Value = goal;
            _songPlay.SetEnabled(MusicToast.CanPickSongs);
            _songGoalSet.SetEnabled(_songPlaying == song.Id);
            _songGoalClear.SetEnabled(song.DropPosition.HasValue);
            string note = MusicToast.CanPickSongs ? ""
                : !_cmd.enableMusicControls ? "Turn on MUSIC CONTROLS in the options to play it."
                : "This server picks the music. Turn on MY SONGS ON SERVERS in the options to play your own.";
            if (_songNote.text != note) _songNote.text = note;
            _songNote.style.display = note.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
        }

        // A picture of our own: the game throws its copy away when the song is over.
        private static Texture2D LoadCover(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                if (texture.LoadImage(File.ReadAllBytes(path), true)) return texture;
                Destroy(texture);
            }
            catch { }
            return null;
        }

        private void DropSongCover()
        {
            if (_songCover != null) Destroy(_songCover);
            _songCover = null;
        }

        // ------------------------------------------------------------------ options

        private void BuildMusicOptions()
        {
            var root = _musicPane.Content;
            root.Clear();
            DropSongCover();

            var rest = new UITK.VisualElement();   // everything that only does something with MUSIC CONTROLS on
            rest.SetEnabled(_cmd.enableMusicControls);
            root.Add(GameUI.Section("MUSIC PLAYER", MusicToggle("MUSIC CONTROLS", _cmd.enableMusicControls, on =>
            {
                _cmd.enableMusicControls = on;
                MusicToast.SetEnabled(on);
                rest.SetEnabled(on);
                ShowRadioSection();
            }), MakeMusicCornerRow()));
            root.Add(GameUI.Note("MUSIC CONTROLS adds buttons, a progress bar and your other music (Spotify, YouTube, radio) to the game's music player. With it off, the game's player is left as it is. CORNER works with MUSIC CONTROLS on or off, and the player slides in from that side of the screen."));

            int startup = Mathf.Clamp((int)_cmd.startupMusic, 0, StartupChoices.Count - 1);
            rest.Add(GameUI.Section("WHEN THE GAME STARTS", GameUI.DropdownInput("START WITH", StartupChoices, StartupChoices[startup], v =>
            {
                int i = StartupChoices.IndexOf(v);
                if (i < 0) return;
                MusicToast.Startup = _cmd.startupMusic = (StartupMusic)i;
                SaveConfigsAndRefresh();
            }, out _)));
            rest.Add(GameUI.Note("RADIO plays the station you listened to last and needs INTERNET RADIO turned on. SPOTIFY and YOUTUBE open the app if it isn't running, the same as their buttons on the player. If you join a server right away, you get that server's music instead."));

            rest.Add(GameUI.Section("SHOW ON THE PLAYER",
                MusicToggle("SPOTIFY", _cmd.showSpotify, on => { _cmd.showSpotify = on; MusicToast.SetSpotify(on); }),
                MusicToggle("YOUTUBE", _cmd.showYouTube, on => { _cmd.showYouTube = on; MusicToast.SetYouTube(on); }),
                MusicToggle("INTERNET RADIO", _cmd.enableRadio, SetRadioOn),
                MusicToggle("SONG POPUPS IN MATCHES", _cmd.songPopupsInMatches, on => { _cmd.songPopupsInMatches = on; MusicToast.SongPopupsInMatches = on; })));
            rest.Add(GameUI.Note("Turning off SPOTIFY or YOUTUBE removes that app's button, and the player stops following that app. YOUTUBE covers browsers and any other player that isn't Spotify. Without song popups, the player only shows in the pause menu during a match."));

            rest.Add(GameUI.Section("GAME SONGS",
                MusicToggle("MY SONGS ON SERVERS", _cmd.mySongsOnServers, on => { _cmd.mySongsOnServers = on; MusicToast.SetMySongsOnServers(on); }),
                MusicToggle("MUSIC FROM THE ARENA SPEAKERS", _cmd.arenaMusicSpeakers, on => { _cmd.arenaMusicSpeakers = on; MusicToast.SetArenaSound(on); }),
                MusicToggle("PAUSE GAME MUSIC DURING PLAY", _cmd.pauseGameMusicDuringPlay, on => { _cmd.pauseGameMusicDuringPlay = on; MusicToast.SetPauseGameMusicDuringPlay(on); })));
            rest.Add(GameUI.Note("MY SONGS ON SERVERS plays your own songs instead of the server's, on every server, and only you hear them. With the arena speakers off, music in matches sounds as clear as it does in the menus."));

            rest.Add(GameUI.Section("SPOTIFY, YOUTUBE AND RADIO",
                MusicToggle("SWITCH TO MY MUSIC WHEN IT PLAYS", _cmd.switchToMyMusic, on => { _cmd.switchToMyMusic = on; MusicToast.SwitchToMyMusic = on; }),
                MusicToggle("PAUSE MY MUSIC DURING PLAY", _cmd.pauseMyMusicDuringPlay, on => { _cmd.pauseMyMusicDuringPlay = on; MusicToast.SetPauseMyMusicDuringPlay(on); }),
                MusicToggle("GAME MUSIC WHILE MINE IS PAUSED", _cmd.gameMusicWhenMinePaused, on => { _cmd.gameMusicWhenMinePaused = on; MusicToast.GameMusicWhenMinePaused = on; })));
            rest.Add(GameUI.Note("If switching is off, the player follows your music only after you pick it. DURING PLAY means while the puck is live, from the puck drop to the next whistle."));

            var keys = GameUI.Table(false,
                GameUI.Column("Action", "KEYS", grow: 1f), GameUI.Column("Keys", "", grow: 1f), GameUI.Column("Actions", "", fit: true));
            AddKeyRow(keys, "PLAY / PAUSE", _cmd.musicPlayPauseKeys);
            AddKeyRow(keys, "NEXT", _cmd.musicNextKeys);
            AddKeyRow(keys, "BACK", _cmd.musicBackKeys);
            rest.Add(keys);
            rest.Add(GameUI.Note("These keys work in matches too, on whichever music is playing."));
            root.Add(rest);
        }

        // In StartupMusic's order.
        private static readonly List<string> StartupChoices = new List<string> { "GAME MUSIC", "RADIO", "SPOTIFY", "YOUTUBE", "NOTHING" };

        private UITK.VisualElement MusicToggle(string label, bool value, Action<bool> set)
        {
            return GameUI.ToggleInput(label, value, on => { set(on); SaveConfigsAndRefresh(); });
        }

        private void SetRadioOn(bool on)
        {
            _cmd.enableRadio = on;
            MusicToast.SetRadioEnabled(on);
            ShowRadioSection();
        }

        private void AddKeyRow(PUI.Table table, string name, List<string> keys)
        {
            // The COMMANDS and POSITIONS warnings name these keys too.
            Action save = () => { SaveConfigsAndRefresh(); OnChatBindsChanged(); };
            var chips = MakeChipsRoot();
            RefreshChordChips(keys, chips);
            var actions = GameUI.Row();
            actions.Add(GameUI.RowButton("BIND", () => StartChordCapture(name, spec =>
            {
                AddChord(keys, spec, chips);
                save();
            })));
            var clear = GameUI.RowButton("CLEAR", () =>
            {
                if (keys.Count == 0) return;
                keys.Clear();
                RefreshChordChips(keys, chips);
                save();
            });
            clear.style.marginLeft = 8;
            actions.Add(clear);
            GameUI.AddRow(table, new UITK.Label(name), chips, actions);
        }
    }
}
