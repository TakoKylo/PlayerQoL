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

    /// <summary>The F5 stats' text. Game is the game's own (values white, names dimmed); the others
    /// are high contrast: every line at full strength in that colour, with a dark edge.</summary>
    public enum StatsTextColor
    {
        Game = 0,
        White = 1,
        Yellow = 2,
        Green = 3,
        Cyan = 4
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
    /// too, and their contents move in (see FindMenuCorners). Other mods' boxes along the screen's
    /// edges move in by the same distance (see the "other mods' UI" part).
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
        public static StatsTextColor TextColor = StatsTextColor.Game;
        public static bool ServerPanel = true;          // the main menu's join/host box, shown with the stats
        public static float UiWidth = 100f;            // % of the screen's width the game's UI uses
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
            _serverPanelView = null;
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
            try
            {
                var target = AccessTools.Method(typeof(UIMainMenu), "Render");
                if (target == null) throw new MissingMethodException("UIMainMenu.Render");
                h.Patch(target, postfix: new HarmonyMethod(typeof(HudLayout), nameof(MainMenuRender_Postfix)));
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Main menu join/host panel patch failed: " + e.Message); }
        }

        public static void Tick()
        {
            try { TickStats(); }
            catch (Exception e) { Warn("stats", e); }
            try { TickServerPanel(); }
            catch (Exception e) { Warn("join/host panel", e); }
            try { TickBounds(); }
            catch (Exception e) { Warn("bounds", e); }
            try { TickMusic(); }
            catch (Exception e) { Warn("music", e); }
        }

        /// <summary>The mod is turned off: give the game its own layout back.</summary>
        public static void Reset()
        {
            try { ClearStats(); } catch { }
            try { ClearServerPanel(); } catch { }
            try { ClearBounds(true); } catch { }
            try { ClearMenuCorners(); } catch { }
            _footer = _friends = null;
            _menuCornersPx = -1f;
            try { ClearModBoxes(); } catch { }
            _gameRootChildren.Clear();
            _modDocs.Clear();
            _modHostsRoot = null;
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
        private static StatsTextColor _laidColor;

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
                || Background != _laidBackground || compact != _laidCompact || under != _laidUnder
                || TextColor != _laidColor)
            {
                _statsLaidOut = true;
                _laidMode = mode;
                _laidCorner = Corner;
                _laidOpacity = Opacity;
                _laidBackground = Background;
                _laidCompact = compact;
                _laidUnder = under;
                _laidColor = TextColor;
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

            foreach (var box in new[] { _simple, _networking, _info, _compact })
                if (box != null) PaintStatsText(box, TextColor);
        }

        // Our own names in the one-line strip ("FPS", "PING"), dimmed like the game's.
        private const string CompactKeyClass = "ppkb-stats-key";
        private static readonly Color CompactKeyColor = new Color(1f, 1f, 1f, 0.45f);

        private static Color? StatsColorOf(StatsTextColor color)
        {
            switch (color)
            {
                case StatsTextColor.White: return Color.white;
                case StatsTextColor.Yellow: return new Color(1f, 0.89f, 0.1f);
                case StatsTextColor.Green: return new Color(0.2f, 1f, 0.35f);
                case StatsTextColor.Cyan: return new Color(0.2f, 0.9f, 1f);
                default: return null;
            }
        }

        // The game's stats labels are made once (UIDebug only changes their text), so the colour
        // stays on them. GAME takes it off again: the theme's colours come back, and the strip's
        // names get their dimmed white back.
        private static void PaintStatsText(VisualElement box, StatsTextColor color)
        {
            var paint = StatsColorOf(color);
            foreach (var label in box.Query<Label>().ToList())
            {
                if (paint.HasValue)
                {
                    label.style.color = paint.Value;
                    label.style.textShadow = new TextShadow { offset = new Vector2(1f, 1f), blurRadius = 0f, color = Color.black };
                }
                else
                {
                    label.style.color = label.ClassListContains(CompactKeyClass) ? (StyleColor)CompactKeyColor : StyleKeyword.Null;
                    label.style.textShadow = StyleKeyword.Null;
                }
            }
        }

        // ------------------------------------------------------------------ main menu join/host panel

        // While the stats are on, the main menu shows a box to join or host a server by address
        // ("#Debug": IP ADDRESS, PORT, PASSWORD, JOIN SERVER, HOST SERVER). UIMainMenu.Render shows it
        // whenever the stats aren't off, and nothing else touches it. With the option off it is
        // hidden right after each render, so it never shows for a frame; the stats stay.
        private static VisualElement _serverPanelView;   // the menu view the option was last applied to
        private static bool _serverPanelHidden;          // hidden by us: it gets the game's display back

        private static void MainMenuRender_Postfix(UIMainMenu __instance)
        {
            try { ApplyServerPanel(__instance, !ServerPanel); }
            catch (Exception e) { Warn("join/host panel", e); }
        }

        // For the menu that is up when the option changes, or when the mod starts.
        private static void TickServerPanel()
        {
            var menu = Game.View<UIMainMenu>();
            var view = menu != null ? menu.View : null;
            if (view == null || view == _serverPanelView) return;
            _serverPanelView = view;
            ApplyServerPanel(menu, !ServerPanel);
        }

        private static void ApplyServerPanel(UIMainMenu menu, bool hide)
        {
            // With the option on, the game's own display is left alone, unless we hid it.
            if (!hide && !_serverPanelHidden) return;
            var view = menu != null ? menu.View : null;
            var box = view != null ? view.Q("Debug") : null;
            if (box == null) return;
            if (hide)
            {
                box.style.display = DisplayStyle.None;
                _serverPanelHidden = true;
            }
            else
            {
                // What UIMainMenu.Render does.
                box.style.display = SettingsManager.Debug != DebugMode.Off ? DisplayStyle.Flex : DisplayStyle.None;
                _serverPanelHidden = false;
            }
        }

        private static void ClearServerPanel()
        {
            ApplyServerPanel(Game.View<UIMainMenu>(), false);
            _serverPanelView = null;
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
            label.AddToClassList(CompactKeyClass);
            label.style.fontSize = 12;
            label.style.color = CompactKeyColor;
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
                PaintStatsText(box, StatsTextColor.Game);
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

        /// <summary>The inset on each side, in % of the screen's width; 0 at full width.</summary>
        private static float CurrentSide()
        {
            float side = (100f - Mathf.Clamp(UiWidth, MinUiWidth, 100f)) / 2f;
            return side < 0.01f ? 0f : side;
        }

        private static void TickBounds()
        {
            var root = Game.Root;
            if (root == null) return;
            bool held = LayersHeld();
            float side = CurrentSide();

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
            try { TickModBoxes(root, side); }
            catch (Exception e) { Warn("mod UI", e); }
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

        // ------------------------------------------------------------------ other mods' UI

        // Other mods put their HUD straight into the UI root, beside the game's "Viewport" (the one
        // element that holds every game view), or into a UI document of their own. It is in no game
        // view, so the views' insets don't reach it.
        //
        // Their elements stay where the mods put them: PuckPhone adds its overlay again when its
        // parent is not the root, and moving an element fires its detach and attach events. Their
        // full-screen layers keep the full width too, because some place things at screen
        // positions in them (the gun crosshair and hit marker, the forge selection box, Unity's
        // dropdown lists).
        //
        // Instead, a box outside the bounds and near a screen edge moves in by the same distance
        // as the views' edges. The move goes through its horizontal margins: an absolute box moves
        // by its margin whichever side it is pinned to (left margin up, right margin down by the
        // same amount), and mods set left, right and translate on these boxes far more than
        // margins. Full-screen layers with no background are looked into, and their boxes move the
        // same way. A box its mod moves all the time follows something (the pointer, a player, the
        // aim) and is never moved.
        //
        // All of it happens before the frame is drawn, so nothing shows outside the bounds first.
        // A mod element only gets its size and place in the panel's layout pass, after every
        // script's Update. So each mod element listens for its own GeometryChangedEvent, which the
        // layout pass sends, and is moved right there; the layout then runs again in the same
        // frame. New elements are made to listen by a scheduled item on the root, which the panel
        // runs after Update and before the layout. Places read in Update are last frame's: a box
        // its mod has just moved is left for the layout pass to decide.
        //
        // What a full-screen layer lays out in its own flow (the Reskin Manager's window: a row
        // starting at the left, the window 40px in and 45% wide) moves in through the layer's left
        // and right padding, as if the layer were an inset view: centred things stay centred, a
        // percentage width is taken from the bounds, and a dim's background still covers the
        // whole screen, because a background fills the padding too. Nothing in a flow can sit at a
        // screen position. A layer is not padded when it has an absolute child placed in % (the
        // layout takes those from the padded width, so a centred one would move), or something in
        // its flow across all of it (padding would narrow it and move what it holds); such parts
        // that span the whole screen are looked into in turn.
        private const float ModBurst = 2f;          // moves this close together count as one run
        private const int ModBurstMoves = 3;        // a run this long: it follows something
        private const float ModEdgeBand = 128f;     // most a box may start from a screen edge and count as pinned to it
        private const float ModDetachedKeep = 30f;  // seconds a removed box keeps its place, in case it comes back
        private const int ModMaxDepth = 3;          // layers inside layers that are looked into

        /// <summary>A mod element we changed, and when it was last found.</summary>
        private abstract class ModTouch
        {
            public int SeenFrame;
            public float DetachedSince = -1f;
            /// <summary>Give the element its own styles back.</summary>
            public abstract void Undo(VisualElement e);
        }

        /// <summary>An absolute box, moved through its margins.</summary>
        private sealed class ModBox : ModTouch
        {
            public StyleLength Left, Right, Width;              // the mod's own inline placement, as last seen
            public float LastMove;
            public int Moves;
            public bool Follows;                                // moved all the time by its mod: never moved in
            public bool Unsupported;                            // margins in % or auto: left alone
            public float Shift;                                 // px it is moved by now (+ right, - left)
            public StyleLength OwnMarginLeft, OwnMarginRight;   // its inline margins before it was moved
            public float BaseMarginLeft, BaseMarginRight;       // the same in px, that the shift is added to
            public float SetMarginLeft, SetMarginRight;         // what was written

            public override void Undo(VisualElement e) { UnshiftModBox(e, this); }
        }

        /// <summary>A full-screen layer whose own flow is inset through its padding.</summary>
        private sealed class ModPad : ModTouch
        {
            public bool Unsupported;                            // padding in % or auto: left alone
            public float Pad;                                   // px added on each side now
            public StyleLength OwnLeft, OwnRight;               // its inline padding before
            public float BaseLeft, BaseRight;                   // the same in px, that the pad is added to
            public float SetLeft, SetRight;                     // what was written

            public override void Undo(VisualElement e) { UnpadModLayer(e, this); }
        }

        private static readonly Dictionary<VisualElement, ModBox> _modBoxes = new Dictionary<VisualElement, ModBox>();
        private static readonly Dictionary<VisualElement, ModPad> _modPads = new Dictionary<VisualElement, ModPad>();
        private static readonly List<VisualElement> _modSweep = new List<VisualElement>();
        // The root's children that hold game views (the "Viewport").
        private static readonly HashSet<VisualElement> _gameRootChildren = new HashSet<VisualElement>();
        // Mods' own screen-space UI documents. The game draws with a PanelRenderer and has none.
        private static readonly List<UIDocument> _modDocs = new List<UIDocument>();
        private static VisualElement _modHostsRoot;
        private static float _nextModHostsScan;

        // Mod elements that listen for their GeometryChangedEvent, and full-screen layers whose
        // children are made to listen before each layout.
        private static readonly HashSet<VisualElement> _modHooked = new HashSet<VisualElement>();
        private static readonly HashSet<VisualElement> _modLayers = new HashSet<VisualElement>();
        private static readonly List<VisualElement> _modDropped = new List<VisualElement>();
        // The scheduled item on each root (the game's and each mod document's) that runs before the layout.
        private static readonly Dictionary<VisualElement, IVisualElementScheduledItem> _modSchedules =
            new Dictionary<VisualElement, IVisualElementScheduledItem>();
        private static readonly EventCallback<GeometryChangedEvent> _onModGeometry = OnModGeometry;
        private static bool _modActive;   // UI WIDTH is below 100% and mod elements are being moved

        // While the layout pass sends its events, a style written in one callback isn't laid out
        // until the pass runs again: other callbacks in the same pass see the old places. A mod
        // element with such a write in it waits for the next pass before it's looked at again.
        private struct ModUnlaid
        {
            public VisualElement Element, Top;
            public int Frame;
            public bool Padding;        // padding written, else margins
            public float Left, Right;   // what the layout shows once it has taken the write in
        }
        private static readonly List<ModUnlaid> _modUnlaid = new List<ModUnlaid>();
        private static VisualElement _modLayoutTop;   // the mod element being looked at from the layout pass

        /// <summary>Notes a margin or padding write made from the layout pass.</summary>
        private static void NoteModWrite(VisualElement e, bool padding, float left, float right)
        {
            // Hidden elements aren't laid out: there is nothing to wait for.
            if (_modLayoutTop == null || UnderHidden(e)) return;
            _modUnlaid.Add(new ModUnlaid
            {
                Element = e,
                Top = _modLayoutTop,
                Frame = Time.frameCount,
                Padding = padding,
                Left = left,
                Right = right
            });
        }

        /// <summary>Whether a write made from the layout pass under this mod element isn't laid out yet.</summary>
        private static bool ModLayoutPending(VisualElement top, int frame)
        {
            bool pending = false;
            for (int i = _modUnlaid.Count - 1; i >= 0; i--)
            {
                var u = _modUnlaid[i];
                if (u.Frame != frame || u.Element.panel == null || UnderHidden(u.Element) || ModLaidOut(u))
                {
                    _modUnlaid.RemoveAt(i);
                    continue;
                }
                if (u.Top == top) pending = true;
            }
            return pending;
        }

        // Where each mod element was when it was last looked at, this frame. Every changed child
        // of a layer sends an event and the first one looks at the whole layer: the others, still
        // where that look found them, are passed over.
        private struct ModSeen
        {
            public Rect Layout;
            public int Frame;
        }
        private static readonly Dictionary<VisualElement, ModSeen> _modSeen = new Dictionary<VisualElement, ModSeen>();

        private static void NoteModSeen(VisualElement e, int frame)
        {
            _modSeen[e] = new ModSeen { Layout = e.layout, Frame = frame };
        }

        private static bool ModSeenAsIs(VisualElement e, int frame)
        {
            ModSeen seen;
            return _modSeen.TryGetValue(e, out seen) && seen.Frame == frame && seen.Layout == e.layout;
        }

        private static bool ModLaidOut(ModUnlaid u)
        {
            // The resolved margins and padding are the layout's.
            var s = u.Element.resolvedStyle;
            float left = u.Padding ? s.paddingLeft : s.marginLeft;
            float right = u.Padding ? s.paddingRight : s.marginRight;
            return Mathf.Abs(left - u.Left) < 0.5f && Mathf.Abs(right - u.Right) < 0.5f;
        }

        private static void HookModElement(VisualElement e)
        {
            if (e == null || e.ClassListContains(GenericDropdownMenu.ussClassName)) return;
            if (_modHooked.Add(e)) e.RegisterCallback(_onModGeometry);
        }

        /// <summary>
        /// Runs after every script's Update and before the layout: new mod elements (in the root,
        /// or in a full-screen layer) start listening, so their first layout already moves them.
        /// </summary>
        private static void HookBeforeLayout(VisualElement root, bool gameRoot)
        {
            try
            {
                if (!_modActive || CurrentSide() <= 0f || root.panel == null) return;
                var children = root.hierarchy;
                for (int i = 0; i < children.childCount; i++)
                {
                    var child = children[i];
                    if (gameRoot && (IsGameRootChild(child) || IsOwnElement(child))) continue;
                    HookModElement(child);
                }
                foreach (var layer in _modLayers)
                {
                    if (layer.panel != root.panel) continue;
                    var layerChildren = layer.hierarchy;
                    for (int i = 0; i < layerChildren.childCount; i++) HookModElement(layerChildren[i]);
                }
            }
            catch (Exception e) { Warn("mod UI hooks", e); }
        }

        /// <summary>
        /// The layout pass gave a mod element a new size, place or visibility: look at the mod's
        /// element in the root that holds it again, before the frame is drawn.
        /// </summary>
        private static void OnModGeometry(GeometryChangedEvent evt)
        {
            try
            {
                if (!_modActive) return;
                float side = CurrentSide();
                if (side <= 0f) return;
                var e = (evt.currentTarget ?? evt.target) as VisualElement;
                if (e == null) return;
                VisualElement top = null, root = null;
                for (var p = e; p != null; p = p.hierarchy.parent)
                {
                    var parent = p.hierarchy.parent;
                    if (parent != null && IsModScanRoot(parent))
                    {
                        top = p;
                        root = parent;
                        break;
                    }
                }
                if (root == null) return;
                bool gameRoot = root == Game.Root;
                if (gameRoot && (IsGameRootChild(top) || IsOwnElement(top))) return;
                float width = root.layout.width;
                if (float.IsNaN(width) || width <= 0f) return;
                float px = Mathf.Round(width * side / 100f);
                if (px <= 0f) return;
                int frame = Time.frameCount;
                // Something written under it earlier in this pass shows only in the next one,
                // which sends its own events.
                if (ModLayoutPending(top, frame)) return;
                // Already looked at where it is now.
                if (ModSeenAsIs(e, frame)) return;
                _modLayoutTop = top;
                try
                {
                    VisitModElement(top, root, width, px, Mathf.Min(px * 0.5f, ModEdgeBand), 0, frame, Time.unscaledTime);
                }
                finally { _modLayoutTop = null; }
            }
            catch (Exception ex) { Warn("mod UI layout", ex); }
        }

        private static bool IsModScanRoot(VisualElement e)
        {
            if (e == Game.Root) return true;
            for (int i = 0; i < _modDocs.Count; i++)
            {
                var doc = _modDocs[i];
                if (doc != null && doc.rootVisualElement == e) return true;
            }
            return false;
        }

        private static void EnsureModSchedule(VisualElement root, bool gameRoot)
        {
            if (root == null || _modSchedules.ContainsKey(root)) return;
            var scheduledRoot = root;
            _modSchedules[root] = root.schedule.Execute(() => HookBeforeLayout(scheduledRoot, gameRoot)).Every(0);
        }

        /// <summary>Drops what belongs to elements no longer in any UI, and the schedules of roots no longer looked at.</summary>
        private static void PruneModHooks(VisualElement gameRoot)
        {
            _modDropped.Clear();
            foreach (var e in _modHooked)
                if (e.panel == null) _modDropped.Add(e);
            for (int i = 0; i < _modDropped.Count; i++)
            {
                _modDropped[i].UnregisterCallback(_onModGeometry);
                _modHooked.Remove(_modDropped[i]);
            }

            _modDropped.Clear();
            foreach (var layer in _modLayers)
                if (layer.panel == null) _modDropped.Add(layer);
            for (int i = 0; i < _modDropped.Count; i++) _modLayers.Remove(_modDropped[i]);

            _modDropped.Clear();
            foreach (var root in _modSchedules.Keys)
                if (root != gameRoot && !IsModScanRoot(root)) _modDropped.Add(root);
            for (int i = 0; i < _modDropped.Count; i++)
            {
                _modSchedules[_modDropped[i]].Pause();
                _modSchedules.Remove(_modDropped[i]);
            }
            _modDropped.Clear();
        }

        private static void FindModHosts(VisualElement root)
        {
            _gameRootChildren.Clear();
            var ui = Game.UI;
            if (ui != null)
            {
                var gameAssembly = typeof(UIView).Assembly;
                foreach (var view in ui.GetComponents<UIView>())
                {
                    if (view == null || view.View == null || view.GetType().Assembly != gameAssembly) continue;
                    var top = ChildUnder(root, view.View);
                    if (top != null) _gameRootChildren.Add(top);
                }
            }

            _modDocs.Clear();
            try
            {
                foreach (var doc in UnityEngine.Object.FindObjectsByType<UIDocument>())
                {
                    if (doc == null) continue;
                    var settings = doc.panelSettings;
                    // Panels drawn into a texture (screens in the world) or in world space are not on the screen.
                    if (settings == null || settings.targetTexture != null || settings.renderMode != PanelRenderMode.ScreenSpaceOverlay) continue;
                    _modDocs.Add(doc);
                }
            }
            catch (Exception e) { Warn("mod documents", e); }
        }

        /// <summary>The root's child that holds the element, or null when it isn't under the root.</summary>
        private static VisualElement ChildUnder(VisualElement root, VisualElement element)
        {
            var e = element;
            while (e != null && e.hierarchy.parent != root) e = e.hierarchy.parent;
            return e;
        }

        private static void TickModBoxes(VisualElement root, float side)
        {
            if (side <= 0f)
            {
                if (_modActive || _modBoxes.Count > 0 || _modPads.Count > 0 || _modHooked.Count > 0 || _modSchedules.Count > 0)
                    ClearModBoxes();
                _modHostsRoot = null;
                return;
            }
            _modActive = true;
            int frame = Time.frameCount;
            float now = Time.unscaledTime;
            _modSeen.Clear();   // last frame's places
            // Mods add their documents whenever they like, so look again now and then.
            if (root != _modHostsRoot || now >= _nextModHostsScan)
            {
                _modHostsRoot = root;
                _nextModHostsScan = now + 1f;
                FindModHosts(root);
                PruneModHooks(root);
                EnsureModSchedule(root, true);
                for (int i = 0; i < _modDocs.Count; i++)
                {
                    var docRoot = _modDocs[i].rootVisualElement;
                    if (docRoot != null && docRoot != root) EnsureModSchedule(docRoot, false);
                }
            }
            ScanModRoot(root, true, side, frame, now);
            for (int i = 0; i < _modDocs.Count; i++)
            {
                var doc = _modDocs[i];
                if (doc == null || !doc.isActiveAndEnabled) continue;
                var docRoot = doc.rootVisualElement;
                if (docRoot == null || docRoot.panel == null || docRoot == root) continue;
                ScanModRoot(docRoot, false, side, frame, now);
            }
            SweepModTouches(_modBoxes, frame, now);
            SweepModTouches(_modPads, frame, now);
        }

        private static void ScanModRoot(VisualElement root, bool gameRoot, float side, int frame, float now)
        {
            float width = root.layout.width;
            if (float.IsNaN(width) || width <= 0f) return;
            // The same distance an inset view's edge has from the screen's edge.
            float px = Mathf.Round(width * side / 100f);
            if (px <= 0f) return;
            float band = Mathf.Min(px * 0.5f, ModEdgeBand);
            var children = root.hierarchy;
            for (int i = 0; i < children.childCount; i++)
            {
                var child = children[i];
                if (gameRoot && (IsGameRootChild(child) || IsOwnElement(child))) continue;
                VisitModElement(child, root, width, px, band, 0, frame, now);
            }
        }

        private static bool IsGameRootChild(VisualElement child)
        {
            return child.name == "Viewport" || _gameRootChildren.Contains(child);
        }

        // The PLAYER QOL panel follows the bounds as a layer; its backdrop is ours too.
        private static bool IsOwnElement(VisualElement child)
        {
            if (child.name != null && child.name.StartsWith("PPKB_", StringComparison.Ordinal)) return true;
            foreach (var layer in _layers.Values)
                if (layer == child) return true;
            return false;
        }

        private static void VisitModElement(VisualElement e, VisualElement root, float width, float px, float band,
                                            int depth, int frame, float now)
        {
            // Unity's dropdown lists open at their field.
            if (e.ClassListContains(GenericDropdownMenu.ussClassName)) return;
            HookModElement(e);
            NoteModSeen(e, frame);

            ModBox box;
            _modBoxes.TryGetValue(e, out box);
            if (box != null)
            {
                box.SeenFrame = frame;
                box.DetachedSince = -1f;
            }
            ModPad pad;
            _modPads.TryGetValue(e, out pad);
            if (pad != null)
            {
                pad.SeenFrame = frame;
                pad.DetachedSince = -1f;
            }

            var resolved = e.resolvedStyle;
            if (resolved.display == DisplayStyle.None)
            {
                // Hidden: it keeps its place (and a layer its padding, for when it shows again),
                // but a move made meanwhile still counts.
                if (box != null && TrackModBox(e, box, now)) SetModShift(e, box, 0f);
                return;
            }

            var r = InParent(e, root);
            if (float.IsNaN(r.x) || float.IsNaN(r.width)) return;   // not laid out yet
            // A change its mod made to its place, or margins it gave it (which are its own then).
            bool hadShift = box != null && box.Shift != 0f;
            bool moved = box != null && TrackModBox(e, box, now);
            bool relinquished = hadShift && box.Shift == 0f;
            float shift = box != null ? box.Shift : 0f;
            float x0 = r.x - shift, x1 = x0 + r.width;               // where its mod put it
            bool atLeft = x0 < px - 0.5f;
            bool atRight = x1 > width - px + 0.5f;
            bool point = r.width < 1f && r.height < 1f;

            if ((atLeft && atRight) || point)
            {
                // It reaches over the bounds on both sides (a full-screen layer, a dim, a wide
                // panel), or it is a point other elements are placed around: it stays where it is.
                if (box != null) SetModShift(e, box, 0f);
                bool full = !point && x0 <= 1f && x1 >= width - 1f;
                if (full) TickModLayerPad(e, pad, x0, x1, width, px, frame);
                else if (pad != null) SetModPad(e, pad, 0f);
                bool canvas = depth < ModMaxDepth && (point || IsModCanvas(e, x0, x1, width, px));
                if (canvas || full)
                {
                    // Its children all listen for their layout, new ones too (before each
                    // layout): what they do decides its padding and their own places.
                    _modLayers.Add(e);
                    var children = e.hierarchy;
                    for (int i = 0; i < children.childCount; i++)
                    {
                        var child = children[i];
                        HookModElement(child);
                        NoteModSeen(child, frame);
                        if (depth >= ModMaxDepth) continue;
                        // In a layer that isn't looked into box by box, only the parts that
                        // span the whole screen are (layers inside it).
                        if (!canvas && !SpansWholeWidth(child, x0, width)) continue;
                        VisitModElement(child, root, width, px, band, depth + 1, frame, now);
                    }
                }
                return;
            }
            if (pad != null) SetModPad(e, pad, 0f);

            // Laid out in its parent's flow: its parent places it.
            if (resolved.position != Position.Absolute)
            {
                if (box != null) SetModShift(e, box, 0f);
                return;
            }

            if (box == null)
            {
                box = new ModBox
                {
                    Left = e.style.left,
                    Right = e.style.right,
                    Width = e.style.width,
                    LastMove = float.NegativeInfinity,
                    SeenFrame = frame
                };
                _modBoxes[e] = box;
            }

            // Before the layout (from Update), a box its mod has just moved or given margins of
            // its own still shows its old place: it stays as it is until the layout pass sends
            // the new place, and is looked at then. In the layout pass its place is current.
            if ((moved || relinquished) && _modLayoutTop == null && !box.Follows && !box.Unsupported) return;
            float want = 0f;
            if (!box.Follows && !box.Unsupported)
            {
                // Where it shows (with its translate), without our shift.
                var wb = e.worldBound;
                float left = root.worldBound.xMin;
                float v0 = wb.xMin - left - shift, v1 = wb.xMax - left - shift;
                if (float.IsNaN(v0) || float.IsNaN(v1) || v1 < 0f || v0 > width)
                    want = 0f;   // parked off the screen: moving it in would bring it into view
                else if (atLeft && (x0 <= band || x1 <= px))
                    want = px;   // pinned to the left edge, or all of it is left of the bounds
                else if (atRight && (x1 >= width - band || x0 >= width - px))
                    want = -px;
            }
            SetModShift(e, box, want);
        }

        /// <summary>
        /// A full-screen layer whose boxes are looked at one by one: no background (a dim or a
        /// picture stays whole), and nothing laid out in its flow across the bounds (that's a page).
        /// </summary>
        private static bool IsModCanvas(VisualElement e, float x0, float x1, float width, float px)
        {
            if (x0 > 1f || x1 < width - 1f) return false;   // a wide panel, not the whole screen
            var resolved = e.resolvedStyle;
            if (resolved.backgroundColor.a > 0.01f || !resolved.backgroundImage.IsEmpty()) return false;
            var children = e.hierarchy;
            for (int i = 0; i < children.childCount; i++)
            {
                var child = children[i];
                var cs = child.resolvedStyle;
                if (cs.display == DisplayStyle.None || cs.position == Position.Absolute) continue;
                var cr = child.layout;
                if (float.IsNaN(cr.x) || float.IsNaN(cr.width)) continue;
                float c0 = x0 + cr.x, c1 = c0 + cr.width;
                if (c0 < px - 0.5f && c1 > width - px + 0.5f) return false;
            }
            return true;
        }

        /// <summary>Whether a child of a full-screen layer (at x0 on the screen) spans the whole screen.</summary>
        private static bool SpansWholeWidth(VisualElement child, float layerX, float width)
        {
            var cr = child.layout;
            if (float.IsNaN(cr.x) || float.IsNaN(cr.width)) return false;
            float c0 = layerX + cr.x;
            return c0 <= 1f && c0 + cr.width >= width - 1f;
        }

        /// <summary>
        /// Pads a full-screen layer (from x0 to x1 on the screen) when something in its own flow
        /// lies outside the bounds. Once padded it stays padded while that is safe: padding on both
        /// sides never moves what is centred, so a layer whose content changes keeps its inset.
        /// </summary>
        private static void TickModLayerPad(VisualElement e, ModPad pad, float x0, float x1, float width, float px, int frame)
        {
            if (pad != null && pad.Pad != 0f && !OwnsModPad(e, pad))
            {
                // The mod set its padding itself: it is its own again. Looked at afresh next
                // frame, once the layout has its values.
                pad.Pad = 0f;
                return;
            }
            bool padded = pad != null && pad.Pad != 0f;
            bool safe = true, outside = false;
            var children = e.hierarchy;
            for (int i = 0; i < children.childCount; i++)
            {
                var child = children[i];
                var cs = child.resolvedStyle;
                if (cs.display == DisplayStyle.None) continue;
                if (cs.position == Position.Absolute)
                {
                    // The layout takes an absolute child's percentages from the padded width.
                    if (IsPercent(child.style.left) || IsPercent(child.style.right) || IsPercent(child.style.width))
                    {
                        safe = false;
                        break;
                    }
                    continue;
                }
                var cr = child.layout;
                if (float.IsNaN(cr.x) || float.IsNaN(cr.width)) continue;
                float c0 = x0 + cr.x, c1 = c0 + cr.width;
                if (c0 <= x0 + 1f && c1 >= x1 - 1f)
                {
                    // Laid out across all of it: padding would narrow it and move what it holds.
                    safe = false;
                    break;
                }
                if (!padded && (c0 < px - 0.5f || c1 > width - px + 0.5f)) outside = true;
            }
            float want = safe && (padded || outside) ? px : 0f;
            if (pad == null)
            {
                if (want == 0f) return;
                pad = new ModPad { SeenFrame = frame };
                _modPads[e] = pad;
            }
            SetModPad(e, pad, want);
        }

        private static void SetModPad(VisualElement e, ModPad pad, float want)
        {
            if (pad.Unsupported) want = 0f;
            if (want == pad.Pad) return;
            if (want == 0f)
            {
                UnpadModLayer(e, pad);
                return;
            }
            if (pad.Pad == 0f)
            {
                // Read its own padding now: it isn't padded, so its last layout has it.
                var ownLeft = e.style.paddingLeft;
                var ownRight = e.style.paddingRight;
                float baseLeft, baseRight;
                if (!LengthPx(ownLeft, e.resolvedStyle.paddingLeft, out baseLeft)
                    || !LengthPx(ownRight, e.resolvedStyle.paddingRight, out baseRight))
                {
                    pad.Unsupported = true;
                    return;
                }
                pad.OwnLeft = ownLeft;
                pad.OwnRight = ownRight;
                pad.BaseLeft = baseLeft;
                pad.BaseRight = baseRight;
            }
            pad.SetLeft = pad.BaseLeft + want;
            pad.SetRight = pad.BaseRight + want;
            e.style.paddingLeft = pad.SetLeft;
            e.style.paddingRight = pad.SetRight;
            pad.Pad = want;
            NoteModWrite(e, true, pad.SetLeft, pad.SetRight);
        }

        private static void UnpadModLayer(VisualElement e, ModPad pad)
        {
            if (pad.Pad == 0f) return;
            // Padding the mod has set since is its own: it stays.
            if (OwnsModPad(e, pad))
            {
                e.style.paddingLeft = pad.OwnLeft;
                e.style.paddingRight = pad.OwnRight;
                NoteModWrite(e, true, pad.BaseLeft, pad.BaseRight);
            }
            pad.Pad = 0f;
        }

        private static bool OwnsModPad(VisualElement e, ModPad pad)
        {
            return IsPx(e.style.paddingLeft, pad.SetLeft) && IsPx(e.style.paddingRight, pad.SetRight);
        }

        private static bool IsPercent(StyleLength value)
        {
            return value.keyword == StyleKeyword.Undefined && value.value.unit == LengthUnit.Percent;
        }

        /// <summary>
        /// Notes a change the mod made to the box's placement; true when there was one. A change
        /// to its margins by anyone else gives them back to the mod untouched.
        /// </summary>
        private static bool TrackModBox(VisualElement e, ModBox box, float now)
        {
            var l = e.style.left;
            var r = e.style.right;
            var w = e.style.width;
            bool moved = l != box.Left || r != box.Right || w != box.Width;
            if (box.Shift != 0f && !OwnsModMargins(e, box))
            {
                box.Shift = 0f;
                moved = true;
            }
            if (!moved) return false;
            box.Left = l;
            box.Right = r;
            box.Width = w;
            box.Moves = now - box.LastMove <= ModBurst ? box.Moves + 1 : 1;
            box.LastMove = now;
            if (box.Moves >= ModBurstMoves) box.Follows = true;
            return true;
        }

        private static void SetModShift(VisualElement e, ModBox box, float shift)
        {
            if (shift == box.Shift) return;
            if (shift == 0f)
            {
                UnshiftModBox(e, box);
                return;
            }
            if (box.Shift == 0f)
            {
                // Read its own margins now: it isn't moved, so its last layout has them.
                var ownLeft = e.style.marginLeft;
                var ownRight = e.style.marginRight;
                float baseLeft, baseRight;
                if (!LengthPx(ownLeft, e.resolvedStyle.marginLeft, out baseLeft)
                    || !LengthPx(ownRight, e.resolvedStyle.marginRight, out baseRight))
                {
                    box.Unsupported = true;
                    return;
                }
                box.OwnMarginLeft = ownLeft;
                box.OwnMarginRight = ownRight;
                box.BaseMarginLeft = baseLeft;
                box.BaseMarginRight = baseRight;
            }
            box.SetMarginLeft = box.BaseMarginLeft + shift;
            box.SetMarginRight = box.BaseMarginRight - shift;
            e.style.marginLeft = box.SetMarginLeft;
            e.style.marginRight = box.SetMarginRight;
            box.Shift = shift;
            NoteModWrite(e, false, box.SetMarginLeft, box.SetMarginRight);
        }

        private static void UnshiftModBox(VisualElement e, ModBox box)
        {
            if (box.Shift == 0f) return;
            // Margins the mod has set since are its own: they stay.
            if (OwnsModMargins(e, box))
            {
                e.style.marginLeft = box.OwnMarginLeft;
                e.style.marginRight = box.OwnMarginRight;
                NoteModWrite(e, false, box.BaseMarginLeft, box.BaseMarginRight);
            }
            box.Shift = 0f;
        }

        private static bool OwnsModMargins(VisualElement e, ModBox box)
        {
            return IsPx(e.style.marginLeft, box.SetMarginLeft) && IsPx(e.style.marginRight, box.SetMarginRight);
        }

        private static bool IsPx(StyleLength value, float px)
        {
            return value.keyword == StyleKeyword.Undefined && value.value.unit == LengthUnit.Pixel
                && Mathf.Abs(value.value.value - px) < 0.01f;
        }

        /// <summary>A margin or padding in px: the inline one, or the stylesheet's (laid out) when none is set inline.</summary>
        private static bool LengthPx(StyleLength inline, float laidOut, out float px)
        {
            px = 0f;
            switch (inline.keyword)
            {
                case StyleKeyword.Null:
                    px = float.IsNaN(laidOut) ? 0f : laidOut;
                    return true;
                case StyleKeyword.Initial:
                    return true;
                case StyleKeyword.Undefined:
                    if (inline.value.unit != LengthUnit.Pixel || inline.value.IsAuto() || inline.value.IsNone()) return false;
                    px = inline.value.value;
                    return true;
                default:
                    return false;
            }
        }

        private static void SweepModTouches<T>(Dictionary<VisualElement, T> touched, int frame, float now) where T : ModTouch
        {
            _modSweep.Clear();
            foreach (var pair in touched)
            {
                var touch = pair.Value;
                if (touch.SeenFrame == frame) continue;
                var e = pair.Key;
                if (e.panel == null)
                {
                    // Taken out of the UI, maybe for a moment (PuckPhone adds its overlay again).
                    if (touch.DetachedSince < 0f) touch.DetachedSince = now;
                    else if (now - touch.DetachedSince > ModDetachedKeep) _modSweep.Add(e);
                    continue;
                }
                // In a hidden layer it keeps its place for when the layer shows again.
                if (UnderHidden(e)) continue;
                // Shown where nothing is moved (in a game view, or its layer changed): give its styles back.
                _modSweep.Add(e);
            }
            for (int i = 0; i < _modSweep.Count; i++)
            {
                var e = _modSweep[i];
                touched[e].Undo(e);
                touched.Remove(e);
            }
            _modSweep.Clear();
        }

        private static bool UnderHidden(VisualElement e)
        {
            for (var p = e; p != null; p = p.hierarchy.parent)
                if (p.resolvedStyle.display == DisplayStyle.None) return true;
            return false;
        }

        private static void ClearModBoxes()
        {
            foreach (var pair in _modBoxes)
            {
                try { pair.Value.Undo(pair.Key); }
                catch { }
            }
            _modBoxes.Clear();
            foreach (var pair in _modPads)
            {
                try { pair.Value.Undo(pair.Key); }
                catch { }
            }
            _modPads.Clear();
            foreach (var e in _modHooked)
            {
                try { e.UnregisterCallback(_onModGeometry); }
                catch { }
            }
            _modHooked.Clear();
            _modLayers.Clear();
            foreach (var item in _modSchedules.Values)
            {
                try { item.Pause(); }
                catch { }
            }
            _modSchedules.Clear();
            _modUnlaid.Clear();
            _modSeen.Clear();
            _modActive = false;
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
