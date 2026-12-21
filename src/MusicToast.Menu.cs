// The toast in the menus: the pull tab that brings it out and tucks it away on any menu screen,
// and shuffle.
using System;
using System.Collections.Generic;
using System.Reflection;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;
using PUI = global::UI;

namespace PoncePuck.Keybinds
{
    internal static partial class MusicToast
    {
        // ------------------------------------------------------------------ in a menu

        // By itself the toast is out on the main and pause menu and away on the other screens. The
        // pull tab changes that for all of them, until it is used again.
        private enum Pull { ByItself, Out, Away }
        private static Pull _pull = Pull.ByItself;

        // A menu is up, and no PLAYER QOL window over it (the toast would sit on its corner).
        private static bool InMenu
        {
            get
            {
                return GlobalStateManager.UINavigation.Screen != UIScreen.None && !PoncePuck.Compat.MouseCapture.IsHeld;
            }
        }

        /// <summary>The toast is out in a menu, with the row to pick the music.</summary>
        private static bool IsMenuOpen
        {
            get
            {
                if (!InMenu) return false;
                if (_pull != Pull.ByItself) return _pull == Pull.Out;
                var screen = GlobalStateManager.UINavigation.Screen;
                return screen == UIScreen.MainMenu || screen == UIScreen.PauseMenu;
            }
        }

        private const float TabWidth = 32f, TabHeight = 80f;
        private static UITK.VisualElement _tab, _tabArrow, _player;
        private static float _tabRight = -1f;
        private static bool? _tabPointsOut;
        private static bool _tabHovered;
        private static Color _tabColor = new Color(0.1f, 0.1f, 0.1f, 0.9f);

        private static void BuildTab(UITK.VisualElement player)
        {
            _player = player;
            _tab = new UITK.VisualElement { name = "PQMusicTab" };
            _tab.style.position = Position.Absolute;
            _tab.style.bottom = 16;
            _tab.style.width = TabWidth;
            _tab.style.height = TabHeight;
            _tab.style.alignItems = Align.Center;
            _tab.style.justifyContent = Justify.SpaceEvenly;
            _tab.style.borderTopLeftRadius = 8;
            _tab.style.borderBottomLeftRadius = 8;
            _tab.style.display = DisplayStyle.None;

            _tab.Add(TabIcon(NoteIcon, 20f));
            _tabArrow = TabIcon(ArrowIcon, 14f);
            _tab.Add(_tabArrow);
            PaintTab(false);
            _tab.RegisterCallback<PointerEnterEvent>(_ => PaintTab(true));
            _tab.RegisterCallback<PointerLeaveEvent>(_ => PaintTab(false));
            _tab.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.button != 0) return;
                e.StopPropagation();
                Safe(() => _pull = _ui != null && _ui.IsVisible ? Pull.Away : Pull.Out);
                // Popping up for a new song doesn't count as being out: AWAY also ends that.
                if (_pull == Pull.Away && VisibleUntilField != null && _ui != null) VisibleUntilField.SetValue(_ui, 0d);
            });
            _view.parent.Add(_tab);
            _added.Add(_tab);
        }

        private static UITK.VisualElement TabIcon(Texture2D icon, float size)
        {
            var element = new UITK.VisualElement { pickingMode = PickingMode.Ignore };
            element.style.width = size;
            element.style.height = size;
            element.style.backgroundImage = new StyleBackground(icon);
            return element;
        }

        private static void PaintTab(bool hovered)
        {
            if (_tab == null) return;
            // The toast's own panel colour, so the tab looks like a piece of it.
            Color color = _player != null ? _player.resolvedStyle.backgroundColor : Color.clear;
            if (color.a > 0.1f) _tabColor = color;         // nothing to read while the toast isn't laid out
            else color = _tabColor;
            _tabHovered = hovered;
            _tab.style.backgroundColor = hovered ? Color.Lerp(color, new Color(1f, 1f, 1f, color.a), 0.2f) : color;
        }

        private static void UpdateTab()
        {
            if (_tab == null || _ui == null || _view == null) return;
            bool menu = InMenu;
            if (menu && (_tab.style.display.value == DisplayStyle.None || _player.resolvedStyle.backgroundColor != _tabColor)) PaintTab(_tabHovered);
            SetShown(_tab, menu);
            if (!menu) return;

            // Right after the toast among its siblings, also when the toast was lifted over the menu.
            var parent = _view.parent;
            if (parent != null && (_tab.parent != parent || parent.IndexOf(_tab) != parent.IndexOf(_view) + 1)) _tab.PlaceInFront(_view);

            // While the toast slides, its slide moves the tab too (DrawerSlide).
            bool isOut = _ui.IsVisible;
            if (!_sliding) PlaceTab(_view.style.display.value == DisplayStyle.None ? HiddenBy() : 0f);
            if (_tabPointsOut == !isOut) return;
            _tabPointsOut = !isOut;
            _tabArrow.style.scale = new Scale(new Vector3(isOut ? 1f : -1f, 1f, 1f));   // drawn pointing right
        }

        // How far the toast has to go to be off the screen.
        private static float HiddenBy()
        {
            float by = _view != null && _player != null ? _view.layout.width - _player.layout.xMin : 0f;
            return float.IsNaN(by) ? 0f : Mathf.Max(0f, by);
        }

        // On the toast's left edge, wherever the toast is: this far from its place, up to the edge of
        // the screen.
        private static void PlaceTab(float away)
        {
            if (_tab == null) return;
            float right = Mathf.Max(0f, HiddenBy() - away);
            if (Mathf.Abs(right - _tabRight) < 0.1f) return;
            _tabRight = right;
            _tab.style.right = right;
        }

        private static bool _sliding;
        private static readonly DrawerSlide Drawer = new DrawerSlide();

        // In a menu the toast moves like a drawer with the tab as its handle. In a match it keeps the
        // game's own slide.
        private static void ShowTransition_Postfix(UIMusicPlayer __instance, ref UITransition __result)
        {
            if (__instance != _ui || _tab == null || !_enabled || __result == null) return;
            Drawer.Game = __result;
            __result = Drawer;
        }

        /// <summary>Slides the toast in from the edge of the screen and back out, solid all the way
        /// (the game fades it), and the tab in the same step so the two stay together.</summary>
        private sealed class DrawerSlide : UITransition
        {
            private const float Seconds = 0.2f;
            public UITransition Game;     // the game's own, for outside the menus

            public override void PoseHidden(UITK.VisualElement element)
            {
                if (!InMenu) { Game.PoseHidden(element); return; }
                Pose(element, HiddenBy());
            }

            public override void PoseShown(UITK.VisualElement element)
            {
                Game.PoseShown(element);
                PlaceTab(0f);
            }

            public override Tween TweenToShown(UITK.VisualElement element)
            {
                // Coming from hidden the toast may not have a layout yet: its place is only known
                // once the slide is under way, so ask for it at every step.
                float start = element.style.translate.value.x.value;
                bool hidden = start <= 0f && element.style.opacity.value <= 0f;
                if (!InMenu) return Follow(Game.TweenToShown(element));
                bool fromEdge = hidden || Mathf.Abs(start - HiddenBy()) < 1f || start == 0f && _tabRight <= 0f;
                return Follow(TweenUtils.AnimateLinearly(Seconds, step =>
                    Pose(element, (fromEdge ? HiddenBy() : start) * (1f - Ease(step)))));
            }

            public override Tween TweenToHidden(UITK.VisualElement element)
            {
                if (!InMenu) return Follow(Game.TweenToHidden(element));
                float start = element.style.translate.value.x.value;
                return Follow(TweenUtils.AnimateLinearly(Seconds, step =>
                    Pose(element, Mathf.Lerp(start, HiddenBy(), Ease(step)))));
            }

            private static float Ease(float step) { return 1f - (1f - step) * (1f - step); }

            private static void Pose(UITK.VisualElement element, float away)
            {
                // Not laid out yet, so its place isn't known: not to be seen there for a moment.
                element.style.opacity = HiddenBy() > 0f ? 1f : 0f;
                element.style.translate = new Translate(away, 0f);
                PlaceTab(away);
            }

            // UITransitionPlayer uses OnComplete itself; a killed slide is followed by another one.
            private static Tween Follow(Tween tween)
            {
                _sliding = true;
                return tween.OnKill(() => _sliding = false);
            }
        }

        private static void ClearTab()
        {
            _tab = _tabArrow = _player = null;
            _tabRight = -1f;
            _tabPointsOut = null;
            _sliding = false;
        }

        // ------------------------------------------------------------------ shuffle

        private static readonly MethodInfo ShuffleMethod = AccessTools.Method(typeof(SongLibrary), "Shuffle");
        private static PUI.UniversalButton _shuffle;
        private static bool _shuffleSongs = true;
        private static bool _shuffleAsked;            // for Spotify: what was asked, until it reports it
        private static float _shuffleAskedUntil;
        private static Song _orderAfter, _orderNext;
        private static int _orderCount = -1;

        /// <summary>Game songs in random order (as the game always plays them), or down the list.</summary>
        public static bool ShuffleSongs { get { return _shuffleSongs; } }

        public static void SetShuffleSongs(bool on)
        {
            if (on == _shuffleSongs) return;
            _shuffleSongs = on;
            _orderCount = -1;
            if (!on) return;
            // The songs still to come are in list order now: mix them again.
            try
            {
                var am = Audio;
                if (am == null || am.Library == null || am.Library.Songs.Count < 2) return;
                ShuffleMethod.Invoke(am.Library, null);
                LibraryPlayedCountField.SetValue(am.Library, 0);
                var current = GlobalStateManager.MusicPlaybackState.Song;
                if (current != null && am.Library.NextSong == current) am.Library.MarkPlayed(current);
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Shuffle: " + e.Message); }
        }

        /// <summary>The order of the MUSIC tab's list, and of the songs with shuffle off.</summary>
        internal static int CompareSongs(Song a, Song b)
        {
            int order = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            if (order == 0) order = string.Compare(a.Artist, b.Artist, StringComparison.OrdinalIgnoreCase);
            return order != 0 ? order : string.CompareOrdinal(a.Id, b.Id);
        }

        // Shuffle off: whatever moves the music on (the song's end, NEXT, a break on a server of our
        // own) takes the library's next song, so keep the one that follows in the list there.
        private static void KeepOrder(AudioManager am, Song current)
        {
            if (_shuffleSongs || am == null || am.Library == null) return;
            var songs = am.Library.Songs;
            if (songs.Count < 2) return;
            if (current != _orderAfter || songs.Count != _orderCount || _orderNext == null)
            {
                _orderAfter = current;
                _orderCount = songs.Count;
                Song first = null, next = null;
                for (int i = 0; i < songs.Count; i++)
                {
                    var song = songs[i];
                    if (first == null || CompareSongs(song, first) < 0) first = song;
                    if (current != null && CompareSongs(song, current) > 0 && (next == null || CompareSongs(song, next) < 0)) next = song;
                }
                _orderNext = next ?? first;   // after the last one, from the top
            }
            if (am.Library.NextSong != _orderNext && !MakeNextSong(am.Library, _orderNext)) _orderNext = null;   // the list was reloaded
        }

        private static void OnShuffle()
        {
            if (_source == Source.Yours && YourMedia.ShuffleOnPage) { YouTubeShuffle.Press(); return; }
            if (_source == Source.Yours)
            {
                _shuffleAsked = !IsShuffled(YourMedia);
                _shuffleAskedUntil = Time.unscaledTime + 2f;
                WindowsMedia.SetShuffle(_shuffleAsked);
                return;
            }
            var runner = KeybindRunner.Instance;
            if (runner != null) runner.SetShuffle(!_shuffleSongs);
        }

        private static bool IsShuffled(NowPlaying now)
        {
            if (_source != Source.Yours) return _shuffleSongs;
            if (now.ShuffleOnPage) return true;     // not known: just a button
            return Time.unscaledTime < _shuffleAskedUntil ? _shuffleAsked : now.Shuffled;
        }

        // Something to tell, in the song title's place for a few seconds.
        private static string _notice;
        private static float _noticeUntil;

        private static void Notice(string text)
        {
            _notice = text;
            _noticeUntil = Time.unscaledTime + (text.Length > 20 ? 7f : 2f);   // long ones scroll by
            Redraw(true);
        }

        private static void UpdateShuffle(NowPlaying now, bool canControl)
        {
            switch (YouTubeShuffle.TakeOutcome())
            {
                case YouTubeShuffle.Outcome.Pressed: Notice("SHUFFLE SWITCHED"); break;
                case YouTubeShuffle.Outcome.Minimized: Notice("YOUTUBE MUSIC IS MINIMIZED. OPEN IT TO SHUFFLE"); break;
                case YouTubeShuffle.Outcome.Narrow: Notice("MAKE THE YOUTUBE MUSIC WINDOW WIDER TO SHUFFLE"); break;
                case YouTubeShuffle.Outcome.NoButton: Notice("NO SHUFFLE BUTTON FOUND ON YOUTUBE MUSIC"); break;
            }
            if (_notice != null && Time.unscaledTime > _noticeUntil) { _notice = null; Redraw(false); }

            bool can = _source == Source.Yours ? canControl && (now.CanShuffle || now.ShuffleOnPage) : _source == Source.Game && canControl;
            SetShown(_shuffle.parent, can);
            float opacity = IsShuffled(now) ? 1f : 0.35f;
            if (_shuffle.style.opacity.value != opacity) _shuffle.style.opacity = opacity;
        }

        // ------------------------------------------------------------------ their icons

        private static Texture2D _shuffleIcon, _noteIcon, _arrowIcon;

        private static Texture2D ShuffleIcon { get { return _shuffleIcon ?? (_shuffleIcon = DrawIcon("shuffle", InShuffle)); } }
        private static Texture2D NoteIcon { get { return _noteIcon ?? (_noteIcon = DrawIcon("note", InNote)); } }
        private static Texture2D ArrowIcon
        {
            get
            {
                return _arrowIcon ?? (_arrowIcon = DrawIcon("arrow", (x, y) =>
                    NearLine(x, y, 0.3f, 0.12f, 0.7f, 0.5f, 0.09f) || NearLine(x, y, 0.7f, 0.5f, 0.3f, 0.88f, 0.09f)));
            }
        }

        // Two crossing arrows; the one from below passes under the other.
        private static bool InShuffle(float x, float y)
        {
            const float thick = 0.055f;
            bool over = NearLine(x, y, 0.06f, 0.26f, 0.24f, 0.26f, thick) || NearLine(x, y, 0.24f, 0.26f, 0.62f, 0.74f, thick)
                     || NearLine(x, y, 0.62f, 0.74f, 0.80f, 0.74f, thick);
            bool under = NearLine(x, y, 0.06f, 0.74f, 0.24f, 0.74f, thick) || NearLine(x, y, 0.24f, 0.74f, 0.33f, 0.626f, thick)
                      || NearLine(x, y, 0.53f, 0.374f, 0.62f, 0.26f, thick) || NearLine(x, y, 0.62f, 0.26f, 0.80f, 0.26f, thick);
            return over || under || InTriangle(x, y, 0.78f, 0.10f, 0.78f, 0.42f, 0.98f, 0.26f)
                                 || InTriangle(x, y, 0.78f, 0.58f, 0.78f, 0.90f, 0.98f, 0.74f);
        }

        // Two notes joined by a beam.
        private static bool InNote(float x, float y)
        {
            return InOval(x, y, 0.24f, 0.80f) || InOval(x, y, 0.74f, 0.70f)
                || InRect(x, y, 0.33f, 0.18f, 0.41f, 0.80f) || InRect(x, y, 0.83f, 0.08f, 0.91f, 0.70f)
                || (x >= 0.33f && x <= 0.91f && y >= 0.18f - (x - 0.33f) * 0.172f && y <= 0.36f - (x - 0.33f) * 0.172f);
        }

        private static bool InOval(float x, float y, float cx, float cy)
        {
            float dx = (x - cx) / 0.17f, dy = (y - cy) / 0.13f;
            return dx * dx + dy * dy <= 1f;
        }

        private static bool NearLine(float x, float y, float ax, float ay, float bx, float by, float reach)
        {
            float dx = bx - ax, dy = by - ay;
            float t = Mathf.Clamp01(((x - ax) * dx + (y - ay) * dy) / (dx * dx + dy * dy));
            float ox = x - ax - t * dx, oy = y - ay - t * dy;
            return ox * ox + oy * oy <= reach * reach;
        }
    }
}
