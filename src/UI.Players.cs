// PLAYERS tab, laid out like the game's MATCH HISTORY window: one table of players, and a
// details window that slides out beside it when a row is clicked (click the row again, or the
// details window's X, to close it).
//
// Who you have played with comes from the game's own match history: we send the same request
// the MATCH HISTORY screen sends (ended matches) and read the players of every match. That list
// is merged with our saved / blocked players and the players the mod saw on servers itself.
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;
using PUI = global::UI;
using Store = PoncePuck.LocalMute.LocalMuteStore;
using PlayerInfo = PoncePuck.LocalMute.PlayerInfo;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        private enum PlayerFilter { All, Saved, Blocked, Recent }

        private sealed class PlayerEntry
        {
            public string SteamId;
            public string Username = "";
            public int Number = -1;              // jersey number, -1 if unknown
            public PlayerInfo Local;             // saved / blocked / recent record, if any
            public bool Saved, Blocked, LocalRecent;
            public readonly List<MatchDetails> Matches = new List<MatchDetails>();
            public int WithWins, WithLosses, VsWins, VsLosses;
            public int With, Against;
            public double LastPlayedMs;          // newest shared match (unix ms), 0 = none
            public double LastSeenMs;            // newest of LastPlayedMs and the local "last seen"
        }

        // Same filter the game's MATCH HISTORY screen asks for, so the backend can answer both
        // from one cached reply.
        private static readonly MatchFilter EndedMatchesFilter = new MatchFilter(null, null, null, "ended");
        private const float MatchHistoryRefreshSeconds = 60f;
        private const long MatchHistoryTimeoutMs = 15000;

        // match history state
        private MatchDetails[] _matchHistory;
        private PUI.LoadPhase _matchHistoryPhase = PUI.LoadPhase.Loaded;
        private float _matchHistoryRequestedAt = -1000f;
        private bool _matchHistoryHooked;
        private Action<MatchHistoryReceived> _onMatchHistoryReceived;
        private Action<MatchHistoryRequestFailed> _onMatchHistoryFailed;

        // player list state
        private readonly Dictionary<string, PlayerEntry> _playerEntries = new Dictionary<string, PlayerEntry>();
        private readonly List<string> _playerIds = new List<string>();
        private PlayerFilter _playerFilter = PlayerFilter.All;
        private string _playerSearch = "";
        private string _selectedPlayerId;
        private string _paintedPlayerId;
        private PlayerEntry _pinnedEntry;       // opened from the scoreboard but not in any list yet

        // player list UI
        private UITK.VisualElement _playersView;
        private PUI.LoadingBody _playersBody;
        private PUI.Table _playersTable;
        private TableRows<string> _playerRows;
        private UITK.Label _playersEmptyLabel;
        private UITK.Label _playersStatusLabel;
        private UITK.TextField _playerSearchField;
        private readonly Dictionary<PlayerFilter, UITK.Button> _playerFilterButtons = new Dictionary<PlayerFilter, UITK.Button>();
        private UITK.VisualElement _playerDetailsSlot;
        private PUI.Window _playerDetailsWindow;
        private UITK.VisualElement _playerDetails;
        private UITransitionPlayer _playerDetailsFx;
        private SlideFadeTransition _playerDetailsTransition;

        // notes being edited in the details pane (saved when focus leaves the field)
        private UITK.TextField _notesField;
        private string _notesFieldSteamId;

        // ------------------------------------------------------------------ view

        private UITK.VisualElement MakePlayersView()
        {
            var view = new UITK.VisualElement { name = "PPKB_Players" };
            view.style.flexDirection = FlexDirection.Column;
            view.style.flexGrow = 1;
            view.style.minHeight = 0;

            // ---- search, then the filters ----
            var search = GameUI.TextFieldInput(null, _playerSearch, text =>
            {
                _playerSearch = text;
                ApplyPlayerFilter();
            }, out _playerSearchField, "SEARCH PLAYERS", false, "full");
            search.style.flexShrink = 0;
            search.style.marginBottom = 8;
            view.Add(search);

            var filters = GameUI.Row();
            filters.style.flexShrink = 0;
            filters.style.marginBottom = 8;
            view.Add(filters);

            _playerFilterButtons.Clear();
            AddFilterButton(filters, PlayerFilter.All, "ALL");
            AddFilterButton(filters, PlayerFilter.Saved, "SAVED");
            AddFilterButton(filters, PlayerFilter.Blocked, "BLOCKED");
            AddFilterButton(filters, PlayerFilter.Recent, "RECENT");

            _playersStatusLabel = GameUI.Note("");
            _playersStatusLabel.style.flexShrink = 0;
            _playersStatusLabel.style.marginTop = 0;
            view.Add(_playersStatusLabel);

            _playersBody = new PUI.LoadingBody { name = "Body" };
            _playersBody.style.flexGrow = 1;
            _playersBody.style.minHeight = 0;
            view.Add(_playersBody);

            _playersTable = GameUI.Table(true,
                GameUI.Column("Status", "", fit: true),
                GameUI.Column("Player", "PLAYER", grow: 1f, sortable: true),
                GameUI.Column("Matches", "MATCHES", width: 110f, sortable: true, descending: true),
                GameUI.Column("Played", "LAST PLAYED", width: 170f, sortable: true, descending: true));
            _playersTable.name = "Players";
            _playersTable.style.flexGrow = 1;
            _playersTable.style.minHeight = 0;
            _playersTable.SortColumn = "Played";
            _playersTable.SortDirection = PUI.TableSortDirection.Descending;
            _playersBody.Add(_playersTable);

            _playerRows = new TableRows<string>(_playersTable, UpdatePlayerRow);
            _playerRows.BindCell("Status", cell => cell.Add(GameUI.Badge("")), UpdateStatusCell);
            _playerRows.BindText("Player", id => DisplayName(GetEntry(id)));
            _playerRows.BindText("Matches", id =>
            {
                var e = GetEntry(id);
                return (e == null || e.Matches.Count == 0) ? "-" : e.Matches.Count.ToString();
            });
            _playerRows.BindCell("Played", cell =>
            {
                var stat = new PUI.StatBlock { name = "PlayedStat" };
                stat.AddToClassList("right");
                cell.Add(stat);
            }, UpdatePlayedCell);
            _playerRows.BindSort("Player", (a, b) => string.Compare(DisplayName(GetEntry(a)), DisplayName(GetEntry(b)), StringComparison.OrdinalIgnoreCase));
            _playerRows.BindSort("Matches", (a, b) => MatchCount(a).CompareTo(MatchCount(b)));
            _playerRows.BindSort("Played", (a, b) => LastSeen(a).CompareTo(LastSeen(b)));
            _playerRows.SetTieBreaker((a, b) => string.Compare(DisplayName(GetEntry(a)), DisplayName(GetEntry(b)), StringComparison.OrdinalIgnoreCase));
            _playerRows.SetFilter(PassesPlayerFilter);
            _playerRows.BindClick(OnPlayerRowClicked);

            _playersEmptyLabel = new UITK.Label();
            _playersEmptyLabel.style.unityTextAlign = TextAnchor.MiddleCenter;
            _playersEmptyLabel.style.opacity = 0.7f;
            _playersEmptyLabel.style.marginTop = 24;
            _playersBody.Add(_playersEmptyLabel);

            _playersView = view;
            RebuildPlayerEntries();
            RenderPlayers();
            return view;
        }

        /// <summary>
        /// The details window, placed like the game's MATCH DETAILS: the theme gives
        /// "#MatchHistoryView #MatchDetailsSlot" position absolute, left 664px, top 50%,
        /// translate 0 -50%, width 768px, height 896px, and the window fills the slot. The slot
        /// keeps the centring translate; the window gets the slide, like the game's.
        /// </summary>
        private UITK.VisualElement MakePlayerDetailsSlot()
        {
            _playerDetailsSlot = new UITK.VisualElement { name = "PlayerDetailsSlot", pickingMode = PickingMode.Ignore };
            _playerDetailsSlot.style.position = Position.Absolute;
            _playerDetailsSlot.style.left = 664;
            _playerDetailsSlot.style.top = new Length(50, LengthUnit.Percent);
            _playerDetailsSlot.style.translate = new Translate(new Length(0), new Length(-50, LengthUnit.Percent), 0f);
            _playerDetailsSlot.style.width = 768;
            _playerDetailsSlot.style.height = 896;

            _playerDetailsWindow = new PUI.Window { name = "PlayerDetails" };
            _playerDetailsWindow.Closable = true;
            _playerDetailsWindow.CloseClicked += () => OnPlayerRowClicked(_selectedPlayerId);  // same as clicking the open row
            _playerDetailsWindow.style.width = new Length(100, LengthUnit.Percent);
            _playerDetailsWindow.style.height = new Length(100, LengthUnit.Percent);
            _playerDetailsSlot.Add(_playerDetailsWindow);

            var content = new UITK.VisualElement { name = "Content" };
            content.style.minHeight = 0;
            _playerDetailsWindow.Add(content);

            var detailsScroll = new UITK.ScrollView(ScrollViewMode.Vertical)
            {
                horizontalScrollerVisibility = ScrollerVisibility.Hidden,
                verticalScrollerVisibility = ScrollerVisibility.Auto
            };
            detailsScroll.style.flexGrow = 1;
            content.Add(detailsScroll);

            _playerDetails = new UITK.VisualElement { name = "PlayerDetailsList" };
            _playerDetails.style.flexDirection = FlexDirection.Column;
            detailsScroll.Add(_playerDetails);

            _playerDetailsFx = new UITransitionPlayer(_playerDetailsWindow);
            _playerDetailsTransition = new SlideFadeTransition(GetPlayerDetailsHiddenOffset);
            _playerDetailsFx.HideAtOnce();
            _paintedPlayerId = null;
            return _playerDetailsSlot;
        }

        // Same as the game: hidden, the details window sits right-aligned under the list window.
        private Vector2 GetPlayerDetailsHiddenOffset()
        {
            if (_ppkbWindow == null || _playerDetailsSlot == null) return new Vector2(-48f, 0f);
            float dx = _ppkbWindow.worldBound.xMax - _playerDetailsSlot.worldBound.xMax;
            return float.IsNaN(dx) ? new Vector2(-48f, 0f) : new Vector2(dx, 0f);
        }

        /// <summary>Close the details window without animating (tab change, panel closed).</summary>
        private void HidePlayerDetailsAtOnce()
        {
            SavePendingNotes();
            if (_selectedPlayerId != null)
            {
                _selectedPlayerId = null;
                if (_playerRows != null) _playerRows.UpdateAll();
            }
            _playerDetailsFx?.HideAtOnce();
            _paintedPlayerId = null;
        }

        private void AddFilterButton(UITK.VisualElement toolbar, PlayerFilter filter, string text)
        {
            var b = GameUI.Button(text, () =>
            {
                _playerFilter = filter;
                PaintFilterButtons();
                ApplyPlayerFilter();
            });
            if (toolbar.childCount > 0) b.style.marginLeft = 8;
            b.style.flexGrow = 1;
            b.style.flexBasis = 0;
            _playerFilterButtons[filter] = b;
            toolbar.Add(b);
            PaintFilterButtons();
        }

        private void PaintFilterButtons()
        {
            foreach (var kv in _playerFilterButtons) GameUI.SetPrimary(kv.Value, kv.Key == _playerFilter);
        }

        // ------------------------------------------------------------------ cells

        private void UpdatePlayerRow(string id, UITK.VisualElement row)
        {
            row.EnableInClassList("selected", id == _selectedPlayerId);
        }

        private void UpdateStatusCell(string id, UITK.VisualElement cell)
        {
            var badge = cell.Q<PUI.Badge>();
            if (badge == null) return;
            var e = GetEntry(id);
            if (e != null && e.Blocked) { badge.text = "BLOCKED"; badge.style.color = new Color(1f, 0.45f, 0.45f); badge.style.display = DisplayStyle.Flex; }
            else if (e != null && e.Saved) { badge.text = "SAVED"; badge.style.color = new Color(0.45f, 1f, 0.55f); badge.style.display = DisplayStyle.Flex; }
            else { badge.text = ""; badge.style.display = DisplayStyle.None; }
        }

        private void UpdatePlayedCell(string id, UITK.VisualElement cell)
        {
            var stat = cell.Q<PUI.StatBlock>();
            if (stat == null) return;
            var e = GetEntry(id);
            double t = e == null ? 0 : e.LastSeenMs;
            stat.Value = GameUI.TimeAgo(t);
            stat.Caption = GameUI.Date(t);
        }

        private PlayerEntry GetEntry(string id)
        {
            PlayerEntry e;
            return (id != null && _playerEntries.TryGetValue(id, out e)) ? e : null;
        }

        private int MatchCount(string id) { var e = GetEntry(id); return e == null ? 0 : e.Matches.Count; }
        private double LastSeen(string id) { var e = GetEntry(id); return e == null ? 0 : e.LastSeenMs; }

        private static string DisplayName(PlayerEntry e)
        {
            if (e == null) return "";
            string name = string.IsNullOrEmpty(e.Username) ? "PLAYER" : e.Username;
            if (e.Number < 0) return name;
            try { return PlayerUtils.GetDisplayName(e.SteamId, e.Number, name); }  // respects "hide others' identity"
            catch { return "#" + e.Number + " " + name; }
        }

        private bool PassesPlayerFilter(string id)
        {
            var e = GetEntry(id);
            if (e == null) return false;
            switch (_playerFilter)
            {
                case PlayerFilter.Saved: if (!e.Saved) return false; break;
                case PlayerFilter.Blocked: if (!e.Blocked) return false; break;
                case PlayerFilter.Recent: if (e.Saved || e.Blocked) return false; break;
            }
            if (string.IsNullOrEmpty(_playerSearch)) return true;
            return DisplayName(e).IndexOf(_playerSearch, StringComparison.OrdinalIgnoreCase) >= 0
                || (e.Username ?? "").IndexOf(_playerSearch, StringComparison.OrdinalIgnoreCase) >= 0
                || (e.SteamId ?? "").Contains(_playerSearch);
        }

        private void ApplyPlayerFilter()
        {
            if (_playerRows == null) return;
            _playerRows.Filter();
            PaintPlayersEmptyState();
        }

        private void OnPlayerRowClicked(string id)
        {
            SavePendingNotes();
            _selectedPlayerId = (_selectedPlayerId == id) ? null : id;  // click the open row again to close it
            if (_playerRows != null) _playerRows.UpdateAll();
            RenderPlayerDetails();
        }

        // ------------------------------------------------------------------ data

        private void RebuildPlayerEntries()
        {
            _playerEntries.Clear();
            _playerIds.Clear();

            var cfg = Store.Config;
            bool showRecent = _cmd == null || _cmd.enableRecentPlayers;

            foreach (var p in cfg.SavedPlayers) MergeLocal(p, saved: true, blocked: false, recent: false);
            foreach (var p in cfg.BlockedPlayers) MergeLocal(p, saved: false, blocked: true, recent: false);
            if (showRecent) foreach (var p in cfg.RecentPlayers) MergeLocal(p, saved: false, blocked: false, recent: true);

            if (_matchHistory != null)
            {
                var seen = new HashSet<string>();
                foreach (var match in _matchHistory)
                {
                    if (match == null || match.players == null) continue;
                    MatchParticipant me = Array.Find(match.players, p => p != null && IsLocalSteamId(p.steamId));
                    double started = match.startedAt ?? 0;
                    seen.Clear();
                    foreach (var part in match.players)
                    {
                        if (part == null || string.IsNullOrEmpty(part.steamId)) continue;
                        if (IsLocalSteamId(part.steamId)) continue;
                        if (!seen.Add(part.steamId)) continue;   // switched teams mid-match: count the match once

                        PlayerEntry e;
                        if (!_playerEntries.TryGetValue(part.steamId, out e))
                        {
                            if (!showRecent) continue;
                            e = new PlayerEntry { SteamId = part.steamId };
                            _playerEntries[part.steamId] = e;
                        }
                        e.Matches.Add(match);
                        if (started >= e.LastPlayedMs)
                        {
                            e.LastPlayedMs = started;
                            if (!string.IsNullOrEmpty(part.username)) e.Username = part.username;
                            e.Number = part.number;
                        }
                        if (me != null)
                        {
                            bool sameTeam = me.Team == part.Team;
                            var result = ResultFor(match, me);
                            if (sameTeam) { e.With++; if (result == PUI.MatchResult.Win) e.WithWins++; else if (result == PUI.MatchResult.Loss) e.WithLosses++; }
                            else { e.Against++; if (result == PUI.MatchResult.Win) e.VsWins++; else if (result == PUI.MatchResult.Loss) e.VsLosses++; }
                        }
                    }
                }
            }

            if (_pinnedEntry != null && !_playerEntries.ContainsKey(_pinnedEntry.SteamId))
                _playerEntries[_pinnedEntry.SteamId] = _pinnedEntry;

            foreach (var e in _playerEntries.Values)
            {
                double local = e.Local != null ? GameUI.ToUnixMs(e.Local.lastSeen) : 0;
                e.LastSeenMs = Math.Max(e.LastPlayedMs, local);
                e.Matches.Sort((a, b) => Nullable.Compare(b.startedAt, a.startedAt));
                _playerIds.Add(e.SteamId);
            }
        }

        private void MergeLocal(PlayerInfo p, bool saved, bool blocked, bool recent)
        {
            if (p == null || string.IsNullOrEmpty(p.steamId)) return;
            PlayerEntry e;
            if (!_playerEntries.TryGetValue(p.steamId, out e))
            {
                e = new PlayerEntry { SteamId = p.steamId, Username = p.playerName ?? "" };
                int n;
                if (int.TryParse(p.playerNumber, out n)) e.Number = n;
                _playerEntries[p.steamId] = e;
            }
            if (e.Local == null || saved || blocked) e.Local = p;   // saved / blocked record wins (it holds the notes)
            e.Saved |= saved;
            e.Blocked |= blocked;
            e.LocalRecent |= recent;
        }

        private static bool IsLocalSteamId(string steamId)
        {
            try { return PlayerUtils.IsLocalPlayer(steamId); } catch { return false; }
        }

        // Same rules as the game's MATCH HISTORY: result from the local player's side.
        private static PUI.MatchResult ResultFor(MatchDetails match, MatchParticipant me)
        {
            if (me == null) return PUI.MatchResult.None;
            var winner = match.WinningTeam;
            if (!PlayerUtils.IsPlayingTeam(winner)) return PUI.MatchResult.Draw;
            return winner == me.Team ? PUI.MatchResult.Win : PUI.MatchResult.Loss;
        }

        // ------------------------------------------------------------------ match history

        private void HookMatchHistory()
        {
            if (_matchHistoryHooked) return;
            try
            {
                if (_onMatchHistoryReceived == null) _onMatchHistoryReceived = OnMatchHistoryReceived;
                if (_onMatchHistoryFailed == null) _onMatchHistoryFailed = OnMatchHistoryFailed;
                EventManager.Subscribe(_onMatchHistoryReceived);
                EventManager.Subscribe(_onMatchHistoryFailed);
                _matchHistoryHooked = true;
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Could not hook match history: " + e.Message); }
        }

        private void UnhookMatchHistory()
        {
            if (!_matchHistoryHooked) return;
            try
            {
                EventManager.Unsubscribe(_onMatchHistoryReceived);
                EventManager.Unsubscribe(_onMatchHistoryFailed);
            }
            catch { }
            _matchHistoryHooked = false;
        }

        /// <summary>Ask the backend for our ended matches (throttled unless forced).</summary>
        private void RequestMatchHistory(bool force)
        {
            HookMatchHistory();
            if (!_matchHistoryHooked) return;
            if (!force && Time.unscaledTime - _matchHistoryRequestedAt < MatchHistoryRefreshSeconds) return;
            _matchHistoryRequestedAt = Time.unscaledTime;
            _matchHistoryPhase = PUI.LoadPhase.Loading;
            PaintPlayersLoadState();
            try
            {
                EventManager.Trigger(new MatchHistoryRequested(EndedMatchesFilter));
            }
            catch (Exception e)
            {
                Debug.LogWarning("[PPKB] Match history request failed: " + e.Message);
                _matchHistoryPhase = PUI.LoadPhase.Failed;
                PaintPlayersLoadState();
                return;
            }

            // No answer at all (offline, backend down): stop the spinner after a while.
            float requestedAt = _matchHistoryRequestedAt;
            _playersView?.schedule.Execute(() =>
            {
                if (_matchHistoryPhase == PUI.LoadPhase.Loading && Mathf.Approximately(requestedAt, _matchHistoryRequestedAt))
                {
                    _matchHistoryPhase = PUI.LoadPhase.Failed;
                    PaintPlayersLoadState();
                }
            }).StartingIn(MatchHistoryTimeoutMs);
        }

        private void OnMatchHistoryReceived(MatchHistoryReceived message)
        {
            if (!message.Filter.Equals(EndedMatchesFilter)) return;
            _matchHistory = message.Matches ?? new MatchDetails[0];
            _matchHistoryPhase = PUI.LoadPhase.Loaded;
            RebuildPlayerEntries();
            RenderPlayers();
        }

        private void OnMatchHistoryFailed(MatchHistoryRequestFailed message)
        {
            if (!message.Filter.Equals(EndedMatchesFilter)) return;
            _matchHistoryPhase = PUI.LoadPhase.Failed;
            Debug.LogWarning("[PPKB] Match history could not be loaded: " + message.Error);
            PaintPlayersLoadState();
        }

        // ------------------------------------------------------------------ render

        /// <summary>Data changed (store, match history): refresh rows and the open details pane.</summary>
        private void RefreshPlayersData()
        {
            RebuildPlayerEntries();
            RenderPlayers();
        }

        private void RenderPlayers()
        {
            if (_playerRows == null) return;
            _playerRows.Reconcile(_playerIds);
            _playerRows.Sort();
            if (_selectedPlayerId != null && !_playerEntries.ContainsKey(_selectedPlayerId)) _selectedPlayerId = null;
            PaintPlayersLoadState();
            RenderPlayerDetails();
        }

        private void PaintPlayersLoadState()
        {
            if (_playersBody == null) return;
            bool waiting = _matchHistoryPhase == PUI.LoadPhase.Loading && _matchHistory == null;
            _playersBody.Paint(waiting ? PUI.LoadPhase.Loading : PUI.LoadPhase.Loaded);

            if (_playersStatusLabel != null)
            {
                string status;
                if (_matchHistoryPhase == PUI.LoadPhase.Failed)
                    status = "COULD NOT LOAD MATCH HISTORY - SHOWING SAVED, BLOCKED AND LOCALLY SEEN PLAYERS";
                else if (_matchHistory == null)
                    status = "LOADING MATCH HISTORY...";
                else
                    status = "FROM YOUR LAST " + _matchHistory.Length + " MATCHES, PLUS SAVED, BLOCKED AND LOCALLY SEEN PLAYERS";
                _playersStatusLabel.text = status;
            }
            PaintPlayersEmptyState();
        }

        private void PaintPlayersEmptyState()
        {
            if (_playersEmptyLabel == null || _playerRows == null) return;
            bool waiting = _matchHistoryPhase == PUI.LoadPhase.Loading && _matchHistory == null;
            bool any = _playerRows.CountVisible() > 0;
            _playersTable.style.display = any ? DisplayStyle.Flex : DisplayStyle.None;
            _playersEmptyLabel.style.display = (!any && !waiting) ? DisplayStyle.Flex : DisplayStyle.None;
            _playersEmptyLabel.text = _playerEntries.Count == 0 ? "NO PLAYERS YET" : "NO PLAYERS MATCH";
        }

        private void RenderPlayerDetails()
        {
            if (_playerDetails == null) return;
            var e = GetEntry(_selectedPlayerId);
            if (e == null)
            {
                SavePendingNotes();
                if (_paintedPlayerId != null) _playerDetailsFx.Hide(_playerDetailsTransition);
                _paintedPlayerId = null;
                return;
            }

            // Keep notes the user is typing if the same player is re-rendered.
            string typedNotes = (_notesField != null && _notesFieldSteamId == e.SteamId) ? _notesField.value : null;
            if (_playerDetailsWindow != null) _playerDetailsWindow.Title = DisplayName(e);
            BuildPlayerDetails(e, typedNotes);

            if (_paintedPlayerId == null) _playerDetailsFx.Show(_playerDetailsTransition);
            else if (_paintedPlayerId != e.SteamId) _playerDetailsFx.Replay(_playerDetailsTransition);
            _paintedPlayerId = e.SteamId;
        }

        private void BuildPlayerDetails(PlayerEntry e, string typedNotes)
        {
            _playerDetails.Clear();
            _notesField = null;
            _notesFieldSteamId = null;

            // ---- status (the name is the window's title) ----
            if (e.Saved || e.Blocked)
            {
                var head = GameUI.Row();
                head.style.marginBottom = 4;
                if (e.Saved) { var b = GameUI.Badge("SAVED"); b.style.marginRight = 10; b.style.color = new Color(0.45f, 1f, 0.55f); head.Add(b); }
                if (e.Blocked) { var b = GameUI.Badge("BLOCKED"); b.style.marginRight = 10; b.style.color = new Color(1f, 0.45f, 0.45f); head.Add(b); }
                _playerDetails.Add(head);
            }

            // ---- stats, like MATCH DETAILS ----
            var stats = GameUI.Row(12f, wrap: true);
            AddStat(stats, "MATCHES", e.Matches.Count > 0 ? e.Matches.Count.ToString() : "-");
            AddStat(stats, "WITH", e.With > 0 ? (e.WithWins + "W " + e.WithLosses + "L") : "-");
            AddStat(stats, "AGAINST", e.Against > 0 ? (e.VsWins + "W " + e.VsLosses + "L") : "-");
            AddStat(stats, "LAST PLAYED", GameUI.TimeAgo(e.LastSeenMs));
            _playerDetails.Add(stats);

            if (e.Local != null)
            {
                var more = GameUI.Row(8f, wrap: true);
                string server = Store.CleanServerName(e.Local.lastServerSeen);
                AddStat(more, "LAST SERVER", string.IsNullOrEmpty(server) ? "-" : server.ToUpperInvariant());
                if (e.Saved || e.Blocked) AddStat(more, e.Blocked ? "BLOCKED" : "SAVED", GameUI.Date(GameUI.ToUnixMs(e.Local.dateAdded)));
                _playerDetails.Add(more);
            }

            // ---- actions ----
            var actions = GameUI.Row(14f, wrap: true);
            if (!e.Saved) actions.Add(DetailsButton("SAVE", () => SavePlayer(e), primary: true));
            else actions.Add(DetailsButton("UNSAVE", () => UnsavePlayer(e)));
            if (!e.Blocked) actions.Add(DetailsButton("BLOCK", () => BlockPlayer(e)));
            else actions.Add(DetailsButton("UNBLOCK", () => UnblockPlayer(e)));
            actions.Add(DetailsButton("STEAM PROFILE", () => OpenSteamProfile(e.SteamId)));
            if (e.LocalRecent && !e.Saved && !e.Blocked && e.Matches.Count == 0)
                actions.Add(DetailsButton("FORGET", () => { Store.RemoveFromRecent(e.SteamId); _selectedPlayerId = null; RefreshPlayersData(); }));
            _playerDetails.Add(actions);

            // ---- voice volume: a game settings slider row ----
            ulong sid;
            if (ulong.TryParse(e.SteamId, out sid) && sid != 0)
            {
                var volume = GameUI.SliderInput("VOICE VOLUME", 0f, 200f, Store.GetVoiceVolume(sid), 0,
                    v => Store.SetVoiceVolume(sid, Mathf.RoundToInt(v)), out _);
                volume.style.marginTop = 16;
                _playerDetails.Add(volume);
            }

            // ---- notes (any player; saved when the field loses focus) ----
            _playerDetails.Add(SectionTitle("NOTES"));
            UITK.TextField notes;
            var notesRow = GameUI.TextFieldInput(null, typedNotes ?? Store.GetPlayerNotes(e.SteamId), null,
                out notes, "WRITE A NOTE ABOUT THIS PLAYER", true, "full");
            notes.style.minHeight = 120;
            notes.RegisterCallback<FocusOutEvent>(_ => SavePendingNotes());
            _notesField = notes;
            _notesFieldSteamId = e.SteamId;
            _playerDetails.Add(notesRow);

            // ---- shared matches, like the MATCH HISTORY list ----
            if (e.Matches.Count > 0)
            {
                _playerDetails.Add(SectionTitle("MATCHES TOGETHER"));
                var table = GameUI.Table(false,
                    GameUI.Column("Result", "", fit: true),
                    GameUI.Column("Side", "", fit: true),
                    GameUI.Column("Score", "SCORE", width: 90f),
                    GameUI.Column("Mode", "MODE", grow: 1f),
                    GameUI.Column("Played", "PLAYED", width: 170f));
                foreach (var match in e.Matches.Take(30))
                {
                    MatchParticipant me = match.players == null ? null : Array.Find(match.players, p => p != null && IsLocalSteamId(p.steamId));
                    MatchParticipant them = match.players == null ? null : Array.Find(match.players, p => p != null && p.steamId == e.SteamId);
                    var result = new PUI.ResultBadge { Result = ResultFor(match, me) };

                    string side = (me == null || them == null) ? "-" : (me.Team == them.Team ? "WITH" : "VS");
                    var sideBadge = GameUI.Badge(side);

                    PlayerTeam first = me != null ? me.Team : PlayerTeam.Blue;
                    PlayerTeam second = first == PlayerTeam.Red ? PlayerTeam.Blue : PlayerTeam.Red;
                    var score = new UITK.Label(FormatScore(match.GetScore(first)) + " - " + FormatScore(match.GetScore(second)));

                    string modeText = (match.gameMode ?? "-").ToUpperInvariant();
                    if (match.isRanked) modeText += "  RANKED";
                    var mode = new UITK.Label(modeText);

                    double started = match.startedAt ?? 0;
                    var played = GameUI.Stat(GameUI.Date(started), GameUI.TimeAgo(started));
                    played.AddToClassList("right");

                    GameUI.AddRow(table, result, sideBadge, score, mode, played);
                }
                _playerDetails.Add(table);
                if (e.Matches.Count > 30) _playerDetails.Add(GameUI.Note("SHOWING THE LAST 30 OF " + e.Matches.Count + " MATCHES."));
            }
        }

        private static string FormatScore(int? score)
        {
            return score.HasValue ? score.Value.ToString() : "-";
        }

        private static void AddStat(UITK.VisualElement row, string caption, string value)
        {
            var stat = GameUI.Stat(caption, value);
            stat.style.marginRight = 24;
            stat.style.marginBottom = 4;
            row.Add(stat);
        }

        private static UITK.Label SectionTitle(string text)
        {
            var label = new UITK.Label(text);
            label.style.marginTop = 16;
            label.style.marginBottom = 6;
            label.style.opacity = 0.7f;
            return label;
        }

        private static UITK.Button DetailsButton(string text, Action onClick, bool primary = false)
        {
            var b = GameUI.Button(text, onClick, primary);
            b.style.marginRight = 8;
            b.style.marginBottom = 6;
            return b;
        }

        // ------------------------------------------------------------------ actions

        // Store.SetPlayerNotes, not UpdatePlayerNotes: the latter also rebuilds the whole panel, and
        // this runs on focus-out, i.e. in the middle of a click on another button in the pane: the
        // rebuild would swallow that click.
        private void SavePendingNotes()
        {
            if (_notesField == null || string.IsNullOrEmpty(_notesFieldSteamId)) return;
            string steamId = _notesFieldSteamId;
            string typed = _notesField.value ?? "";
            if (typed == (Store.GetPlayerNotes(steamId) ?? "")) return;
            Store.SetPlayerNotes(steamId, typed);
        }

        /// <summary>
        /// Open PLAYER QOL on one player's details (the scoreboard's NOTES &amp; VOLUME item).
        /// </summary>
        public void OpenPlayerDetails(string steamId, string username, int number)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            OpenPPKBPanel();
            if (_ppkbPanel == null || _ppkbPanel.style.display != DisplayStyle.Flex) return;

            // A player from the scoreboard may not be in any list yet: keep them in this one.
            if (!_playerEntries.ContainsKey(steamId))
                _pinnedEntry = new PlayerEntry { SteamId = steamId, Username = username ?? "", Number = number };

            ShowTab(PpkbTab.Social);

            // Show everyone, so a filter or an old search can't hide them.
            _playerFilter = PlayerFilter.All;
            PaintFilterButtons();
            _playerSearch = "";
            if (_playerSearchField != null) _playerSearchField.value = "";
            RefreshPlayersData();

            // Pick them once the windows have a layout, so the details slide out from under the list.
            _ppkbPanel.schedule.Execute(() =>
            {
                if (!_playerEntries.ContainsKey(steamId)) return;
                SavePendingNotes();
                _selectedPlayerId = steamId;
                if (_playerRows != null) _playerRows.UpdateAll();
                RenderPlayerDetails();
            });
        }

        private static string ProfileUrl(string steamId)
        {
            return "https://steamcommunity.com/profiles/" + steamId;
        }

        private void SavePlayer(PlayerEntry e)
        {
            SavePendingNotes();
            ulong sid;
            if (e.Blocked && ulong.TryParse(e.SteamId, out sid)) Store.ToggleFullMute(sid, false);
            Store.AddToSaved(e.SteamId, e.Username, ProfileUrl(e.SteamId), e.Number >= 0 ? e.Number.ToString() : "");
            Store.RemoveFromRecent(e.SteamId);
            AfterPlayerChanged(e.SteamId);
        }

        private void UnsavePlayer(PlayerEntry e)
        {
            SavePendingNotes();
            Store.RemoveFromSaved(e.SteamId);
            AfterPlayerChanged(e.SteamId);
        }

        private void BlockPlayer(PlayerEntry e)
        {
            SavePendingNotes();
            ulong sid;
            if (ulong.TryParse(e.SteamId, out sid)) Store.ToggleFullMute(sid, true);
            Store.AddToBlocked(e.SteamId, e.Username, ProfileUrl(e.SteamId));
            Store.RemoveFromSaved(e.SteamId);
            Store.RemoveFromRecent(e.SteamId);
            AfterPlayerChanged(e.SteamId);
        }

        private void UnblockPlayer(PlayerEntry e)
        {
            SavePendingNotes();
            ulong sid;
            if (ulong.TryParse(e.SteamId, out sid)) Store.ToggleFullMute(sid, false);
            Store.RemoveFromBlocked(e.SteamId);
            AfterPlayerChanged(e.SteamId);
        }

        private void AfterPlayerChanged(string steamId)
        {
            ulong sid;
            if (ulong.TryParse(steamId, out sid)) ScoreboardUtil.RefreshRowForSteamId(sid);
            RefreshPlayersData();
        }

        private static void OpenSteamProfile(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            try
            {
                // The game's own "VIEW STEAM PROFILE" action.
                EventManager.Trigger(new PlayerProfileOpenRequested(steamId));
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[PPKB] Could not open Steam profile: " + ex.Message);
            }
        }
    }
}
