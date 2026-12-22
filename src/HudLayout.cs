using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;
using Game = PoncePuck.Compat.Game;

namespace PoncePuck.Keybinds
{
    /// <summary>A corner of the screen, for the F5 stats box and the music player.</summary>
    public enum ScreenCorner
    {
        BottomRight = 0,   // the game's own place
        BottomLeft = 1,
        TopRight = 2,
        TopLeft = 3
    }

    /// <summary>
    /// Layout options for the game's own UI, set in SETTINGS:
    ///
    /// The F5 stats (UIDebug): the corner, the opacity, the background, and a one-line FPS and ping
    /// readout in place of the simple box. The game's theme places "#DebugView #Simple" and
    /// "#Networking" at the bottom right (absolute, bottom 0, right 0, rgba(0,0,0,0.6), padding 8px),
    /// and "#Info" (the "[F5] PUCK B…" line) at the top right with rgba(0,0,0,0.4). UIDebug sets the
    /// boxes' display on every render, so the simple box is hidden with visibility, which it never
    /// touches.
    ///
    /// UI bounds, for ultrawide screens: the game's views are full-screen (".view": absolute, 100%),
    /// and their HUD sits on their edges. Giving each view a left and right inset keeps all of it
    /// inside the middle of the screen. Views that draw at screen positions (names over players,
    /// position select, the pointer, context menus at the click, tooltips) or dim the whole screen
    /// keep the full width. The main menu's footer bar and friends window keep their full width
    /// too, and their contents move in (see FindMenuCorners).
    ///
    /// The music player's corner: the theme puts "#MusicPlayerView #MusicPlayer" at the bottom right
    /// (absolute, right 0, bottom 0, 512px wide), and the game slides it in from the right
    /// (UIMusicPlayer.GetHiddenOffset: the view's width minus the toast's x). From a left corner it
    /// slides in from the left, and always from the screen's edge, also when the view is inset.
    /// </summary>
    internal static class HudLayout
    {
        // ---- settings; the defaults are the game's own look
        public const float GameBackground = 0.6f;      // #DebugView #Simple, #Networking
        private const float GameInfoBackground = 0.4f;  // #DebugView #Info
        public const float MinUiWidth = 50f;

        public static ScreenCorner Corner = ScreenCorner.BottomRight;
        public static float Opacity = 1f;
        public static float Background = GameBackground;
        public static bool FpsPingOnly;
        public static float UiWidth = 100f;             // % of the screen's width the game's UI uses
        public static ScreenCorner MusicCorner = ScreenCorner.BottomRight;

        // Views that keep the whole screen: they place things at screen positions, or dim all of it
        // (UIPopups puts a backdrop behind PASSWORD REQUIRED, MODS REQUIRED and the like).
        private static readonly HashSet<string> FullScreenViews = new HashSet<string>
        {
            "UIUsernames", "UIPositionSelect", "UIPointer", "UIContextMenu", "UITooltip",
            "UIPropWheel", "UIOverlays", "UIPopups", "UIFriends", "UIMmrResult", "UIItemReveal"
        };

        private static readonly MethodInfo _updateDebug = AccessTools.Method(typeof(SettingsManager), "UpdateDebug");

        /// <summary>Settings changed: apply them on the next frame.</summary>
        public static void Changed()
        {
            _statsLaidOut = false;
            _boundsDirty = true;
            _musicPlaced = false;
        }

        public static void Patch(Harmony h)
        {
            try
            {
                var target = AccessTools.Method(typeof(UIMusicPlayer), "GetHiddenOffset");
                if (target == null) throw new MissingMethodException("UIMusicPlayer.GetHiddenOffset");
                h.Patch(target, postfix: new HarmonyMethod(typeof(HudLayout), nameof(GetHiddenOffset_Postfix)));
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Music player slide patch failed: " + e.Message); }
        }

        public static void Tick()
        {
            try { TickStats(); }
            catch (Exception e) { Warn("stats", e); }
            try { TickBounds(); }
            catch (Exception e) { Warn("bounds", e); }
            try { TickMusic(); }
            catch (Exception e) { Warn("music", e); }
        }

        /// <summary>The mod is turned off: give the game its own layout back.</summary>
        public static void Reset()
        {
            try { ClearStats(); } catch { }
            try { ClearBounds(true); } catch { }
            try { ClearMenuCorners(); } catch { }
            _footer = _friends = null;
            _menuCornersPx = -1f;
            try { ClearMusic(); } catch { }
            _layers.Clear();
            _holdLayers = false;
        }

        // ------------------------------------------------------------------ F5 stats

        public static bool CanShowStats { get { return _updateDebug != null; } }

        public static DebugMode StatsMode { get { return SettingsManager.Debug; } }

        /// <summary>Show the F5 stats as off, simple or advanced, as the F5 key does (it is saved the same way).</summary>
        public static void SetStatsMode(DebugMode mode)
        {
            if (_updateDebug == null) return;
            try { _updateDebug.Invoke(null, new object[] { mode }); }
            catch (Exception e) { Debug.LogWarning("[PPKB] Could not switch the F5 stats: " + e.Message); }
        }

        /// <summary>The key that switches the stats, as the game writes it ("F5").</summary>
        public static string StatsKey
        {
            get
            {
                try
                {
                    var key = InputManager.GetKeyBindDisplayString(InputManager.Debug1Action);
                    if (!string.IsNullOrEmpty(key)) return key;
                }
                catch { }
                return "F5";
            }
        }

        private static VisualElement _statsView, _simple, _networking, _info;
        private static VisualElement _compact;
        private static Label _fpsValue, _pingKey, _pingValue;
        private static int _shownFps = int.MinValue;
        private static long _shownPing = long.MinValue;

        // What the stats were last laid out for; false means lay them out again.
        private static bool _statsLaidOut;
        private static DebugMode _laidMode;
        private static ScreenCorner _laidCorner;
        private static float _laidOpacity, _laidBackground, _laidUnder;
        private static bool _laidCompact;

        private static void TickStats()
        {
            var debug = Game.View<UIDebug>();
            var view = debug != null ? debug.View : null;
            if (view == null) return;
            if (view != _statsView)
            {
                _statsView = view;
                _simple = view.Q("Simple");
                _networking = view.Q("Networking");
                _info = view.Q("Info");
                if (_compact != null) _compact.RemoveFromHierarchy();
                _compact = null;
                _statsLaidOut = false;
            }

            var mode = SettingsManager.Debug;
            if (mode == DebugMode.Off) return;
            bool compact = FpsPingOnly && mode == DebugMode.Simple;

            // At the top right the box goes under the "[F5] PUCK B…" line instead of over it.
            float under = 0f;
            if (Corner == ScreenCorner.TopRight && !compact && _info != null)
            {
                float h = _info.layout.height;
                if (!float.IsNaN(h) && h > 0f) under = Mathf.Round(h);
            }

            if (!_statsLaidOut || mode != _laidMode || Corner != _laidCorner || Opacity != _laidOpacity
                || Background != _laidBackground || compact != _laidCompact || under != _laidUnder)
            {
                _statsLaidOut = true;
                _laidMode = mode;
                _laidCorner = Corner;
                _laidOpacity = Opacity;
                _laidBackground = Background;
                _laidCompact = compact;
                _laidUnder = under;
                ApplyStats(compact, under);
            }
            if (compact) RefreshCompact();
        }

        private static void ApplyStats(bool compact, float under)
        {
            bool defaultBackground = Mathf.Abs(Background - GameBackground) < 0.001f;
            foreach (var box in new[] { _simple, _networking })
            {
                if (box == null) continue;
                Place(box, Corner, under, true);
                SetOpacity(box, Opacity);
                box.style.backgroundColor = defaultBackground ? (StyleColor)StyleKeyword.Null : new StyleColor(new Color(0f, 0f, 0f, Background));
            }
            if (_simple != null)
                _simple.style.visibility = compact ? (StyleEnum<Visibility>)Visibility.Hidden : StyleKeyword.Null;
            if (_info != null)
            {
                _info.style.visibility = compact ? (StyleEnum<Visibility>)Visibility.Hidden : StyleKeyword.Null;
                SetOpacity(_info, Opacity);
                _info.style.backgroundColor = defaultBackground
                    ? (StyleColor)StyleKeyword.Null
                    : new StyleColor(new Color(0f, 0f, 0f, Background * GameInfoBackground / GameBackground));
            }

            if (compact && _compact == null) BuildCompact();
            if (_compact != null)
            {
                _compact.style.display = compact ? DisplayStyle.Flex : DisplayStyle.None;
                Place(_compact, Corner, 0f, false);
                SetOpacity(_compact, Opacity);
                _compact.style.backgroundColor = new Color(0f, 0f, 0f, Background);
            }
        }

        /// <summary>
        /// Pin a box to a corner. The game's own boxes get their theme values back (bottom right)
        /// when the corner is the game's.
        /// </summary>
        private static void Place(VisualElement box, ScreenCorner corner, float top, bool gameBox)
        {
            if (gameBox && corner == ScreenCorner.BottomRight)
            {
                box.style.left = StyleKeyword.Null;
                box.style.right = StyleKeyword.Null;
                box.style.top = StyleKeyword.Null;
                box.style.bottom = StyleKeyword.Null;
                return;
            }
            bool atTop = corner == ScreenCorner.TopLeft || corner == ScreenCorner.TopRight;
            bool atLeft = corner == ScreenCorner.TopLeft || corner == ScreenCorner.BottomLeft;
            box.style.top = atTop ? new StyleLength(top) : StyleKeyword.Auto;
            box.style.bottom = atTop ? StyleKeyword.Auto : new StyleLength(0f);
            box.style.left = atLeft ? new StyleLength(0f) : StyleKeyword.Auto;
            box.style.right = atLeft ? StyleKeyword.Auto : new StyleLength(0f);
        }

        private static void SetOpacity(VisualElement element, float opacity)
        {
            element.style.opacity = opacity >= 0.999f ? (StyleFloat)StyleKeyword.Null : new StyleFloat(Mathf.Clamp01(opacity));
        }

        // One line, "FPS 144  PING 32 ms", in the game's debug text: 12px, keys at 45% white.
        private static void BuildCompact()
        {
            _compact = new VisualElement { name = "PPKB_FpsPing", pickingMode = PickingMode.Ignore };
            _compact.style.position = Position.Absolute;
            _compact.style.flexDirection = FlexDirection.Row;
            _compact.style.alignItems = Align.Center;
            _compact.style.paddingTop = 4;
            _compact.style.paddingBottom = 4;
            _compact.style.paddingLeft = 6;
            _compact.style.paddingRight = 6;

            _compact.Add(KeyLabel("FPS"));
            _fpsValue = ValueLabel(20f);
            _compact.Add(_fpsValue);
            _pingKey = KeyLabel("PING");
            _pingKey.style.marginLeft = 8;
            _compact.Add(_pingKey);
            _pingValue = ValueLabel(0f);
            _compact.Add(_pingValue);

            _shownFps = int.MinValue;
            _shownPing = long.MinValue;
            _statsView.Add(_compact);
        }

        private static Label KeyLabel(string text)
        {
            var label = new Label(text) { pickingMode = PickingMode.Ignore };
            label.style.fontSize = 12;
            label.style.color = new Color(1f, 1f, 1f, 0.45f);
            label.style.marginRight = 4;
            return label;
        }

        private static Label ValueLabel(float minWidth)
        {
            var label = new Label("-") { pickingMode = PickingMode.Ignore };
            label.style.fontSize = 12;
            label.style.unityTextAlign = TextAnchor.MiddleRight;
            if (minWidth > 0f) label.style.minWidth = minWidth;
            return label;
        }

        private static void RefreshCompact()
        {
            if (_compact == null) return;
            // The game measures the frame rate once a second; the text only changes with it.
            var app = ApplicationManager.LatestApplicationDiagnostics;
            int fps = app.HasValue ? Mathf.RoundToInt(app.Value.FramesPerSecond) : -1;
            if (fps != _shownFps)
            {
                _shownFps = fps;
                _fpsValue.text = fps >= 0 ? fps.ToString() : "-";
            }

            // Ping only means something on a server: shown, like the game's own box, once there are
            // network stats (never as the host, in practice or on an own server).
            var local = PlayerRegistry.LocalPlayer;
            bool online = local && NetworkStatistics.LatestNetworkDiagnostics.HasValue;
            var display = online ? DisplayStyle.Flex : DisplayStyle.None;
            if (_pingKey.style.display != display)
            {
                _pingKey.style.display = display;
                _pingValue.style.display = display;
            }
            if (!online) return;
            long ping = (long)local.Ping;
            if (ping != _shownPing)
            {
                _shownPing = ping;
                _pingValue.text = UIUtils.FormatPing(ping);
            }
        }

        private static void ClearStats()
        {
            foreach (var box in new[] { _simple, _networking, _info })
            {
                if (box == null) continue;
                box.style.left = StyleKeyword.Null;
                box.style.right = StyleKeyword.Null;
                box.style.top = StyleKeyword.Null;
                box.style.bottom = StyleKeyword.Null;
                box.style.opacity = StyleKeyword.Null;
                box.style.backgroundColor = StyleKeyword.Null;
                box.style.visibility = StyleKeyword.Null;
            }
            if (_compact != null) _compact.RemoveFromHierarchy();
            _compact = null;
            _statsView = _simple = _networking = _info = null;
            _statsLaidOut = false;
        }

        // ------------------------------------------------------------------ UI bounds

        // Our own full-screen layers (the PLAYER QOL panel), kept in the same bounds as the game's views.
        private static readonly Dictionary<string, VisualElement> _layers = new Dictionary<string, VisualElement>();
        // Game views given an inset, to give their own layout back later.
        private static readonly List<VisualElement> _bounded = new List<VisualElement>();
        private static VisualElement _boundsRoot;
        private static bool _boundsDirty = true;
        private static float _nextBoundsScan;
        private static bool _holdLayers;

        /// <summary>
        /// UI WIDTH is being dragged in our own panel: the panel stays where it is until the mouse
        /// button is let go. Moving it while dragging moves the slider under the pointer, and the
        /// slider runs away to one end.
        /// </summary>
        public static void HoldLayersWhileDragging()
        {
            _holdLayers = true;
        }

        private static bool LayersHeld()
        {
            if (!_holdLayers) return false;
            // Dragged with the mouse, or with a pen or a finger (the last pointer used).
            var mouse = UnityEngine.InputSystem.Mouse.current;
            var pointer = UnityEngine.InputSystem.Pointer.current;
            if ((mouse != null && mouse.leftButton.isPressed) || (pointer != null && pointer.press.isPressed)) return true;
            _holdLayers = false;
            return false;
        }

        /// <summary>One of our full-screen layers (left 0, right 0) that should follow the UI bounds.</summary>
        public static void SetLayer(string name, VisualElement layer)
        {
            if (layer == null) _layers.Remove(name);
            else _layers[name] = layer;
            _boundsDirty = true;
        }

        /// <summary>The UI WIDTH that fits a 16:9 screen's width in the middle of this one.</summary>
        public static float Fit16By9()
        {
            float aspect = Screen.height > 0 ? (float)Screen.width / Screen.height : 16f / 9f;
            return Mathf.Clamp(Mathf.Round(100f * (16f / 9f) / aspect), MinUiWidth, 100f);
        }

        private static void TickBounds()
        {
            var root = Game.Root;
            if (root == null) return;
            bool held = LayersHeld();
            float side = (100f - Mathf.Clamp(UiWidth, MinUiWidth, 100f)) / 2f;
            if (side < 0.01f) side = 0f;

            // Views come and go with UI reloads, so look again now and then.
            if (root != _boundsRoot || _boundsDirty || Time.unscaledTime >= _nextBoundsScan)
            {
                _boundsRoot = root;
                // While our layers are held, look again every frame, so they follow once the button is up.
                _boundsDirty = held;
                _nextBoundsScan = Time.unscaledTime + 1f;
                FindMenuCorners();
                ScanBounds(side, held);
            }
            // These are moved in pixels of the screen's width, so they follow a resized window at once.
            TickMenuCorners(root, side);
        }

        private static void ScanBounds(float side, bool held)
        {
            if (side <= 0f)
            {
                ClearBounds(!held);
                return;
            }

            var ui = Game.UI;
            if (ui != null)
            {
                var gameAssembly = typeof(UIView).Assembly;
                foreach (var view in ui.GetComponents<UIView>())
                {
                    if (view == null || view.View == null) continue;
                    var type = view.GetType();
                    if (type.Assembly != gameAssembly || FullScreenViews.Contains(type.Name)) continue;
                    var element = view.View;
                    if (!element.ClassListContains("view")) continue;
                    element.style.left = Length.Percent(side);
                    element.style.right = Length.Percent(side);
                    element.style.width = StyleKeyword.Auto;
                    if (!_bounded.Contains(element)) _bounded.Add(element);
                }
            }
            if (held) return;
            foreach (var layer in _layers.Values)
            {
                if (layer == null) continue;
                layer.style.left = Length.Percent(side);
                layer.style.right = Length.Percent(side);
            }
        }

        // Two pieces of the main menu that an inset view can't hold in:
        // - The footer bar (UIFooter: your name, rank and picture on the left, the party on the
        //   right). Its view has no ".view" class: it is a bar along the bottom of the screen. The bar
        //   keeps the full width and its contents move in, through its padding.
        // - The friends window (UIFriends), in the bottom right corner of a view that dims the whole
        //   screen. The dim keeps the full width and the window moves in.
        private const float FooterPadding = 16f;   // #FooterView #Footer padding-left / -right in the theme
        private static VisualElement _footer, _friends;
        private static float _menuCornersPx = -1f;  // how far they were moved in; -1: not placed yet

        private static void FindMenuCorners()
        {
            var footerView = Game.View<UIFooter>();
            var friendsView = Game.View<UIFriends>();
            var footer = footerView != null && footerView.View != null ? footerView.View.Q("Footer") : null;
            var friends = friendsView != null && friendsView.View != null ? friendsView.View.Q("Friends") : null;
            if (footer == _footer && friends == _friends) return;
            ClearMenuCorners();      // the old ones, in case they are still shown
            _footer = footer;
            _friends = friends;
            _menuCornersPx = -1f;
        }

        private static void TickMenuCorners(VisualElement root, float side)
        {
            if (_footer == null && _friends == null) return;
            float width = root.layout.width;
            if (float.IsNaN(width) || width <= 0f) return;
            // The same distance an inset view's edge has from the screen's edge.
            float px = side > 0f ? Mathf.Round(width * side / 100f) : 0f;
            if (px == _menuCornersPx) return;
            _menuCornersPx = px;
            if (px <= 0f)
            {
                ClearMenuCorners();
                return;
            }
            if (_footer != null)
            {
                _footer.style.paddingLeft = FooterPadding + px;
                _footer.style.paddingRight = FooterPadding + px;
            }
            if (_friends != null) _friends.style.right = px;
        }

        private static void ClearMenuCorners()
        {
            if (_footer != null)
            {
                _footer.style.paddingLeft = StyleKeyword.Null;
                _footer.style.paddingRight = StyleKeyword.Null;
            }
            if (_friends != null) _friends.style.right = StyleKeyword.Null;
        }

        private static void ClearBounds(bool layers)
        {
            foreach (var element in _bounded)
            {
                if (element == null) continue;
                element.style.left = StyleKeyword.Null;
                element.style.right = StyleKeyword.Null;
                element.style.width = StyleKeyword.Null;
            }
            _bounded.Clear();
            if (!layers) return;
            foreach (var layer in _layers.Values)
            {
                if (layer == null) continue;
                layer.style.left = 0;
                layer.style.right = 0;
            }
        }

        // ------------------------------------------------------------------ music player corner

        public static bool MusicOnLeft { get { return MusicCorner == ScreenCorner.BottomLeft || MusicCorner == ScreenCorner.TopLeft; } }
        public static bool MusicAtTop { get { return MusicCorner == ScreenCorner.TopLeft || MusicCorner == ScreenCorner.TopRight; } }

        private static VisualElement _musicView, _musicToast;
        private static bool _musicPlaced;

        private static void TickMusic()
        {
            var ui = Game.View<UIMusicPlayer>();
            var view = ui != null ? ui.View : null;
            if (view == null) return;
            if (view != _musicView)
            {
                _musicView = view;
                _musicToast = view.Q("MusicPlayer");
                _musicPlaced = false;
            }
            if (_musicPlaced || _musicToast == null) return;
            _musicPlaced = true;
            Place(_musicToast, MusicCorner, 0f, true);
        }

        private static void ClearMusic()
        {
            if (_musicToast != null)
            {
                _musicToast.style.left = StyleKeyword.Null;
                _musicToast.style.right = StyleKeyword.Null;
                _musicToast.style.top = StyleKeyword.Null;
                _musicToast.style.bottom = StyleKeyword.Null;
            }
            _musicView = _musicToast = null;
            _musicPlaced = false;
        }

        /// <summary>
        /// How far the music player's view has to move sideways for the toast to be off the screen:
        /// right (positive) from the right corners, left (negative) from the left ones. 0 while the
        /// toast isn't laid out. Measured against the whole screen, not the view, which UI WIDTH insets.
        /// </summary>
        public static float MusicHiddenX(VisualElement view, VisualElement toast)
        {
            var root = view != null ? view.hierarchy.parent : null;
            if (root == null || toast == null) return 0f;
            var box = InParent(toast, root);
            float width = root.layout.width;
            if (float.IsNaN(box.x) || float.IsNaN(width) || !(box.width > 0f)) return 0f;
            return MusicOnLeft ? -box.xMax : width - box.xMin;
        }

        /// <summary>The element's box in an ancestor's coordinates, from the layout (slides not included).</summary>
        public static Rect InParent(VisualElement element, VisualElement ancestor)
        {
            float x = 0f, y = 0f;
            var e = element;
            while (e != null && e != ancestor)
            {
                var r = e.layout;
                x += r.x;
                y += r.y;
                e = e.hierarchy.parent;
            }
            if (e == null) return new Rect(float.NaN, float.NaN, 0f, 0f);
            return new Rect(x, y, element.layout.width, element.layout.height);
        }

        // The game's own slide (in a match, and wherever the music toast's drawer isn't used) comes
        // from the side of the toast's corner.
        private static void GetHiddenOffset_Postfix(UIMusicPlayer __instance, ref Vector2 __result)
        {
            try
            {
                var view = __instance.View;
                float x = MusicHiddenX(view, view != null ? view.Q("MusicPlayer") : null);
                if (x != 0f) __result = new Vector2(x, __result.y);
            }
            catch { }
        }

        private static readonly HashSet<string> _warned = new HashSet<string>();

        private static void Warn(string part, Exception e)
        {
            if (_warned.Add(part)) Debug.LogWarning("[PPKB] HUD layout (" + part + "): " + e);
        }
    }
}
