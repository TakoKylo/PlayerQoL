// Panel build + menu buttons + styling + tabs
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.IO;
using UnityEngine;
using UnityEngine.InputSystem.UI;
using UITK = UnityEngine.UIElements;
using UnityEngine.UIElements; // This brings in the 'Q' extension method for VisualElement
using UnityEngine.InputSystem;
using PUI = global::UI;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        public static bool AdminModeEnabled => _instance?._cmd?.enableAdminSettings ?? false;
        public static KeybindRunner Instance => _instance;
        private static KeybindRunner _instance;
        
        public KeybindRunner()
        {
            _instance = this;
        }
        // UI Toolkit bits
        // _ppkbPanel is the full-screen layer (like one of the game's views) holding the PLAYER QOL
        // window and the PLAYERS details window; showing / hiding it shows / hides both.
        private UITK.VisualElement _ppkbPanel;
        private PUI.Window _ppkbWindow;
        private UITK.VisualElement _ppkbBackdrop;
        private UITK.VisualElement _lastRoot;
        private UITK.TabView _tabView;
        private UITK.Tab _tabPositions, _tabCommands, _tabPlayers, _tabMusic, _tabSettings;
        private bool _syncingTab;
        private UITK.VisualElement _actionsSectionVE, _commandsSectionVE, _socialSectionVE, _musicSectionVE, _settingsSectionVE;

        // B1572: the game UI is one PanelRenderer owned by UIManager (no UIDocument any more).
        private static UITK.VisualElement DocRoot => PoncePuck.Compat.Game.Root;
        private const string PanelCaptureToken = "ppkb.panel";
        private UITK.Button _ppkbCloseButton;

        private bool _buttonsWiredForThisRoot;
        private bool _clientEventsHooked;

        // tabs
        private enum PpkbTab { Positions, Commands, Social, Music, Settings }
        private PpkbTab _activeTab = PpkbTab.Positions;

        // Add a field to track button click
        private bool _ppkbCloseButtonClicked = false;

        // rows/controls collections (commands UI declares models)
        private readonly List<UITK.VisualElement> _maskedPickables = new List<UITK.VisualElement>();
        private UITK.VisualElement _blockScope;
        private readonly List<UITK.VisualElement> _hiddenMenuButtons = new List<UITK.VisualElement>(); // main / pause menus hidden while the panel is open

    private void OnDestroy() 
    { 
        // Restore any overridden settings before destroying (in case exiting game with position-specific settings)
        try
        {
            RestoreOverriddenSettings();
        }
        catch { }
        try { FlushConfigSave(); } catch { }

        // Clean up UI elements before destroying
        try { EndGameKeyCapture(); } catch { }
        try
        {
            if (_ppkbPanel != null)
            {
                _ppkbPanel.RemoveFromHierarchy();
                _ppkbPanel = null;
            }
            if (_ppkbBackdrop != null)
            {
                _ppkbBackdrop.RemoveFromHierarchy();
                _ppkbBackdrop = null;
            }
            // Take our PLAYER QOL button back out of the menus (restores anything we hid)
            try { RemoveMenuButtons(); } catch { }

            // Reset flags so it can be re-initialized
            _buttonsWiredForThisRoot = false;
            _ppkbCloseButton = null;
            _ppkbCloseButtonClicked = false;
        }
        catch { }
        
        // Clean up event listeners
        try
        {
            UnhookPositionChangeEvents();
            UnhookClientEvents();
            UnhookMatchHistory();
        }
        catch { }
        
        ClearInputActions();
        HookKeyboardEvent(false);
        PoncePuck.Compat.MouseCapture.Release(PanelCaptureToken);

        // The mod's OnDisable resets them too, but Destroy waits for the end of the frame, and an
        // Update in between would lay the game's UI out again (their Ticks run from here).
        // Not when a new runner has taken over in the meantime (the mod turned off and on in one
        // frame): that would take its panel out of the UI bounds.
        if (_instance == this) { try { HudLayout.Reset(); } catch { } RetroHud.Reset(); }
    }

        private void Update()
        {
            // Each part is timed: a slow one is named in Player.log (Perf).
            Perf.CheckFrame();
            long t = Perf.Start();
            ChatPicker.CheckStall();
            Perf.Stop("chat lists", t);

            // Hook events once EventManager is available
            if (!_clientEventsHooked)
            {
                HookClientEvents();
            }

            // Keep the PLAYER QOL button in the main and pause menus (throttled)
            t = Perf.Start();
            EnsureMenuButtons();
            Perf.Stop("menu buttons", t);

            // Handle ESC key to fully close panel
            // Check visibility using resolved style for more accurate detection
            bool isPanelVisible = _ppkbPanel != null && 
                (_ppkbPanel.style.display == UITK.DisplayStyle.Flex || 
                 _ppkbPanel.resolvedStyle.display == UITK.DisplayStyle.Flex);

            // B1572: UIManager derives the cursor / input-blocking state from its registered views
            // every frame, so hold a capture token for exactly as long as our UI is on screen
            // (the panel itself is hidden while a key capture is running).
            PoncePuck.Compat.MouseCapture.Set(PanelCaptureToken, isPanelVisible || _isCapturing);
            
            if (isPanelVisible && !_isCapturing)
            {
                var kb = Keyboard.current;
                if (kb != null && kb.escapeKey.wasPressedThisFrame)
                {
                    Debug.Log("[PPKB] ESC pressed while panel visible - closing");
                    FullClosePPKBPanel();
                    return;
                }
            }
            // Close panel via our close button flag
            if (_ppkbCloseButtonClicked)
            {
                _ppkbCloseButtonClicked = false;
                if (_isCapturing) 
                { 
                    CancelChordCapture(); 
                }
                else 
                { 
                    ClosePPKBPanel(); 
                }
            }
            
            t = Perf.Start();
            PuckCam.Tick();
            Perf.Stop("puck cam", t);
            t = Perf.Start();
            HudLayout.Tick();
            Perf.Stop("screen layout", t);
            t = Perf.Start();
            RetroHud.Tick();
            Perf.Stop("old HUD look", t);
            t = Perf.Start();
            ArenaHider.Tick(gameObject);
            Perf.Stop("arena", t);

            // Position settings: a cheap read of the local player's position; a change is applied
            // once it has settled (see RefreshSuppression).
            t = Perf.Start();
            RefreshSuppression();
            Perf.Stop("position settings", t);

            TickConfigSave();
        }

        private Action<ClientConnected> _onClientConnected;
        private Action<ClientStopped> _onClientStopped;
        private Action<ChatMessageSendRequested> _onChatSent;
        private Action<ChatMessageAdded> _onChatReceived;

        private void HookClientEvents()
        {
            try
            {
                // B1572: typed events. Keep the delegate instances so Unsubscribe can find them.
                if (_onClientConnected == null) _onClientConnected = OnClientConnected;
                if (_onClientStopped == null) _onClientStopped = OnClientDisconnected;
                EventManager.Subscribe(_onClientConnected);
                EventManager.Subscribe(_onClientStopped);
                if (_onChatSent == null) _onChatSent = ServerCommands.OnSent;
                if (_onChatReceived == null) _onChatReceived = ServerCommands.OnReceived;
                EventManager.Subscribe(_onChatSent);
                EventManager.Subscribe(_onChatReceived);
                ServerCommands.Changed += OnServerCommandsChanged;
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
                if (_onChatSent != null) EventManager.Unsubscribe(_onChatSent);
                if (_onChatReceived != null) EventManager.Unsubscribe(_onChatReceived);
                ServerCommands.Changed -= OnServerCommandsChanged;
                _clientEventsHooked = false;
            }
            catch { }
        }
        
        private void OnClientConnected(ClientConnected message)
        {
            try
            {
                // Initialize on connect
                SendHelloRoleAware();
                RefreshSuppression();
                HookPositionChangeEvents();
                TryHookNavMenus();
                ForceCleanupUI();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] OnClientConnected error: {ex.Message}");
            }
        }
        
        private void OnClientDisconnected(ClientStopped message)
        {
            ServerCommands.Forget();
            try
            {
                // Restore any overridden settings when disconnecting from server
                Debug.Log("[PPKB] Client disconnected - restoring base settings");
                RestoreOverriddenSettings();
                _lastAppliedPosition = HockeyPosition.None;
                _seenPosition = HockeyPosition.None;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] OnClientDisconnected cleanup error: {ex.Message}");
            }
        }

        private void TryHookNavMenus()
        {
            try
            {
                var root = DocRoot;
                if (root == null) return;

                if (_lastRoot != root)
                {
                    _lastRoot = root;
                    _buttonsWiredForThisRoot = false;

                    // rebuild overlay on this root (the panel may be open: bring the menus back)
                    HideMenuButtons(false);
                    _ppkbBackdrop?.RemoveFromHierarchy();
                    _ppkbPanel?.RemoveFromHierarchy();
                    _ppkbBackdrop = null;
                    _ppkbPanel = null;
                }

                if (!_buttonsWiredForThisRoot) TryWireButtonsOnce(root);
                if (_ppkbPanel == null) BuildPPKBPanel(root);
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        private static void CopyClasses(UITK.VisualElement from, UITK.VisualElement to)
        {
            if (from == null || to == null) return;
            foreach (var cls in from.GetClasses()) to.AddToClassList(cls);
        }

        // The PLAYER QOL menu buttons themselves are kept in place by EnsureMenuButtons (UI.MenuButton.cs).
        private void TryWireButtonsOnce(UITK.VisualElement root)
        {
            if (root == null || _buttonsWiredForThisRoot) return;

            if (_ppkbPanel == null)
            {
                BuildPPKBPanel(root);
            }
            else
            {
                // Panel already exists, just ensure it's attached to the correct root
                var attachRoot = GetAttachRoot(root);
                if (_ppkbBackdrop != null && _ppkbBackdrop.parent != attachRoot)
                {
                    _ppkbBackdrop.RemoveFromHierarchy();
                    attachRoot.Add(_ppkbBackdrop);
                }
                if (_ppkbPanel.parent != attachRoot)
                {
                    _ppkbPanel.RemoveFromHierarchy();
                    attachRoot.Add(_ppkbPanel);
                }
            }

            RefreshPanelCommandFields();

            _buttonsWiredForThisRoot = true;
        }



        private UITK.VisualElement GetAttachRoot(UITK.VisualElement fallbackRoot)
        {
            // B1572: every menu is a view that UIManager shows, hides and fades as a whole, and the
            // main / pause menu containers are no longer full-screen. Parenting the panel inside
            // them would tie its size and visibility to that view, so always attach to the panel
            // root (which is what the paused case already did).
            return fallbackRoot ?? DocRoot ?? _lastRoot;
        }

        private UITK.VisualElement ChooseAttachRoot()
        {
            return GetAttachRoot(DocRoot ?? _lastRoot);
        }

        public void OpenPPKBPanel()
        {
            // Prevent opening panel if mod is disabled
            if (!PoncePuck_Keybinds_ClientMod.IsModEnabled)
            {
                Debug.Log("[PPKB] Cannot open panel - mod is disabled");
                return;
            }
            
            if (_ppkbPanel == null) { TryHookNavMenus(); if (_ppkbPanel == null) return; }

            // The game owns the cursor (it follows UIState.IsMouseRequired); ask for it by holding
            // a capture token rather than writing UIState / Cursor directly.
            PoncePuck.Compat.MouseCapture.Hold(PanelCaptureToken);

            var attachRoot = ChooseAttachRoot();
            _blockScope = attachRoot;

            if (_ppkbBackdrop.parent != attachRoot) attachRoot.Add(_ppkbBackdrop);
            if (_ppkbPanel.parent != attachRoot) attachRoot.Add(_ppkbPanel);
            _ppkbBackdrop.RemoveFromHierarchy(); attachRoot.Add(_ppkbBackdrop);
            _ppkbPanel.RemoveFromHierarchy(); attachRoot.Add(_ppkbPanel);

            _ppkbBackdrop.style.display = UITK.DisplayStyle.Flex;
            _ppkbPanel.style.display = UITK.DisplayStyle.Flex;

            MaskSiblingsForClicks(attachRoot, true);
            _ppkbCloseButton.style.display = UITK.DisplayStyle.Flex;

            // Hide the main / pause menu buttons behind the panel (restored on close)
            HideMenuButtons(true);

            // Refresh every tab when opening to show latest data
            RefreshPanelFields();
            if (_activeTab == PpkbTab.Social) RequestMatchHistory(false);
        }

        /// <summary>
        /// Close the panel and go back to the menu it was opened from (CLOSE button / click outside).
        /// </summary>
        public void ClosePPKBPanel()
        {
            if (_ppkbPanel == null) return;
            SavePanelEdits();
            HidePlayerDetailsAtOnce();   // also saves notes being typed
            HideMusicPaneAtOnce();
            HideCommandListAtOnce();

            _ppkbBackdrop.style.display = UITK.DisplayStyle.None;
            _ppkbPanel.style.display = UITK.DisplayStyle.None;

            var root = _blockScope ?? GetAttachRoot(DocRoot ?? _lastRoot);
            MaskSiblingsForClicks(root, false);
            _blockScope = null;

            // Bring the menu buttons back and give the mouse back. The game re-locks the cursor by
            // itself if nothing else (pause menu, another mod panel) still needs it.
            HideMenuButtons(false);
            PoncePuck.Compat.MouseCapture.Release(PanelCaptureToken);
        }

        /// <summary>
        /// Fully close the panel (ESC behavior): in a match this also leaves the pause menu.
        /// </summary>
        public void FullClosePPKBPanel()
        {
            if (_ppkbPanel == null) return;
            
            // If capturing, cancel capture first
            if (_isCapturing)
            {
                CancelChordCapture();
                return;
            }

            SavePanelEdits();
            HidePlayerDetailsAtOnce();   // also saves notes being typed
            HideMusicPaneAtOnce();
            HideCommandListAtOnce();
            _ppkbBackdrop.style.display = UITK.DisplayStyle.None;
            _ppkbPanel.style.display = UITK.DisplayStyle.None;

            var root = _blockScope ?? GetAttachRoot(DocRoot ?? _lastRoot);
            MaskSiblingsForClicks(root, false);
            _blockScope = null;
            
            Debug.Log("[PPKB] Panel fully closed via ESC");

            HideMenuButtons(false);
            PoncePuck.Compat.MouseCapture.Release(PanelCaptureToken);

            // ESC from the panel means "back to the game": in a match, also leave the pause menu
            // it was opened from. The game then locks or frees the cursor from what is on screen.
            try
            {
                var nm = Unity.Netcode.NetworkManager.Singleton;
                if (nm != null && nm.IsConnectedClient)
                    PoncePuck.Compat.Game.ClosePauseMenuIfOpen();
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Could not close pause menu: " + e.Message); }
        }

        private void MaskSiblingsForClicks(UITK.VisualElement root, bool mask)
        {
            if (root == null) return;

            if (mask)
            {
                _maskedPickables.Clear();
                foreach (var ve in root.Children())
                {
                    if (ve == null) continue;
                    if ((_ppkbPanel != null && IsUnder(ve, _ppkbPanel)) ||
                        (_ppkbBackdrop != null && IsUnder(ve, _ppkbBackdrop)))
                        continue;

                    if (ve.pickingMode != UITK.PickingMode.Ignore)
                    {
                        ve.pickingMode = UITK.PickingMode.Ignore;
                        _maskedPickables.Add(ve);
                    }
                }
            }
            else
            {
                for (int i = 0; i < _maskedPickables.Count; i++)
                {
                    var ve = _maskedPickables[i];
                    if (ve != null) ve.pickingMode = UITK.PickingMode.Position;
                }
                _maskedPickables.Clear();
            }
        }

        private static bool IsUnder(UITK.VisualElement child, UITK.VisualElement ancestor)
        {
            for (var p = child; p != null; p = p.parent) if (p == ancestor) return true;
            return false;
        }

        private void BuildPPKBPanel(UITK.VisualElement root)
        {
            try
            {
                // Clean up any existing panel first to avoid duplicate event handlers
                if (_ppkbPanel != null)
                {
                    _ppkbPanel.RemoveFromHierarchy();
                    _ppkbPanel = null;
                }
                if (_ppkbBackdrop != null)
                {
                    _ppkbBackdrop.RemoveFromHierarchy();
                    _ppkbBackdrop = null;
                }
                if (_ppkbCloseButton != null)
                {
                    _ppkbCloseButton = null;
                }
                
                // Create full-screen backdrop for click-to-close
                _ppkbBackdrop = new UITK.VisualElement { name = "PPKB_Backdrop" };
                _ppkbBackdrop.style.position = UITK.Position.Absolute;
                _ppkbBackdrop.style.left = 0;
                _ppkbBackdrop.style.top = 0;
                _ppkbBackdrop.style.right = 0;
                _ppkbBackdrop.style.bottom = 0;
                _ppkbBackdrop.style.backgroundColor = new UITK.StyleColor(new Color(0, 0, 0, 0f)); // Transparent
                _ppkbBackdrop.style.display = UITK.DisplayStyle.None;
                _ppkbBackdrop.pickingMode = UITK.PickingMode.Position;
                _ppkbBackdrop.RegisterCallback<UITK.PointerUpEvent>(_ => ClosePPKBPanel());

                // Full-screen layer for our windows, like one of the game's views (".view":
                // absolute, 100%). It lets clicks through where there is no window, so the
                // backdrop under it still closes the panel.
                _ppkbPanel = new UITK.VisualElement { name = "PPKB_Panel", pickingMode = UITK.PickingMode.Ignore };
                _ppkbPanel.style.position = UITK.Position.Absolute;
                _ppkbPanel.style.left = 0;
                _ppkbPanel.style.top = 0;
                _ppkbPanel.style.right = 0;
                _ppkbPanel.style.bottom = 0;
                _ppkbPanel.style.display = UITK.DisplayStyle.None;
                // UI WIDTH keeps it in the same bounds as the game's views (MATCH HISTORY's place moves in too).
                HudLayout.SetLayer("panel", _ppkbPanel);

                // The panel is a game Window (title bar + close X), the same control as the game's
                // MATCH HISTORY window, and placed exactly like it. The game's theme gives
                // "#MatchHistoryView #MatchHistory": position absolute, left 16px, top 50%,
                // translate 0 -50%, width 640px, height 896px.
                var window = new PUI.Window { name = "PPKB_Window" };
                window.Title = "PLAYER QOL";
                window.Closable = true;
                window.CloseClicked += OnPanelCloseClicked;
                window.style.position = UITK.Position.Absolute;
                window.style.left = 16;
                window.style.top = new UITK.Length(50, UITK.LengthUnit.Percent);
                window.style.translate = new UITK.Translate(new UITK.Length(0), new UITK.Length(-50, UITK.LengthUnit.Percent), 0f);
                window.style.width = 640;
                window.style.height = 896;
                _ppkbWindow = window;
                _ppkbPanel.Add(window);

                // Window body. The theme pads a window's #Content and lays out its #Footer, the
                // same as in the game's own windows.
                var body = new UITK.VisualElement { name = "Content" };
                body.style.flexDirection = UITK.FlexDirection.Column;
                body.style.flexShrink = 1;
                body.style.minHeight = 0;
                window.Add(body);

                // Tabs: the game's SETTINGS window uses Unity's TabView, so ours does too.
                _tabView = new UITK.TabView();
                _tabView.style.flexGrow = 1;
                _tabView.style.flexShrink = 1;
                _tabView.style.minHeight = 0;
                // Leave contentViewport alone: in Unity 6 it is the strip holding the tab headers,
                // and the theme keeps it at its natural height. Only the tab content grows.
                _tabView.contentContainer.style.flexGrow = 1;
                _tabView.contentContainer.style.minHeight = 0;
                body.Add(_tabView);

                _actionsSectionVE = new UITK.VisualElement();
                _commandsSectionVE = new UITK.VisualElement();
                _socialSectionVE = new UITK.VisualElement();
                _musicSectionVE = new UITK.VisualElement();
                _settingsSectionVE = new UITK.VisualElement();
                _tabPositions = AddPanelTab("POSITIONS", _actionsSectionVE, scroll: true);
                _tabCommands = AddPanelTab("COMMANDS", _commandsSectionVE, scroll: true);
                _tabPlayers = AddPanelTab("PLAYERS", _socialSectionVE, scroll: false);
                _tabMusic = AddPanelTab("MUSIC", _musicSectionVE, scroll: false);
                _tabSettings = AddPanelTab("SETTINGS", _settingsSectionVE, scroll: true);
                _tabView.activeTabChanged += OnPanelTabChanged;

                // Five tabs share 608px here: less side padding than the theme's 16px, slightly smaller
                // labels, and each tab as wide as its label needs (they would be equal otherwise).
                foreach (var tab in new[] { _tabPositions, _tabCommands, _tabPlayers, _tabMusic, _tabSettings })
                {
                    var header = tab.tabHeader;
                    if (header == null) continue;
                    header.style.paddingLeft = 4;
                    header.style.paddingRight = 4;
                    header.style.fontSize = 20;
                    header.style.flexBasis = UITK.StyleKeyword.Auto;
                    header.style.flexGrow = 1;
                    header.Query<UITK.Label>().ForEach(label => label.style.fontSize = 20);
                }

                // The PLAYERS tab is built once and refreshed in place, so the picked player and
                // the search stay put when the lists change. Its details open in a second window
                // beside this one, where MATCH HISTORY shows a match's details. Like the game's,
                // it sits under the list window and slides out from behind it.
                _socialSectionVE.Add(MakePlayersView());
                _ppkbPanel.Insert(0, MakePlayerDetailsSlot());
                // MUSIC works the same way, for a song's details and its options.
                _musicSectionVE.Add(MakeMusicView());
                _ppkbPanel.Insert(0, MakeMusicPaneSlot());
                // And COMMANDS, for the list of commands to pick from.
                _ppkbPanel.Insert(0, MakeCommandPaneSlot());

                // The window's footer: COFFEE? on the left, RESET / CLOSE on the right.
                var footer = new PUI.ChildClassifier { name = "Footer" };

                var donate = GameUI.Button("COFFEE?", () => Application.OpenURL("https://buymeacoffee.com/amikiir"));

                var spacer = new UITK.VisualElement { pickingMode = UITK.PickingMode.Ignore };
                spacer.style.flexGrow = 1;

                var reset = GameUI.Button("RESET TO DEFAULT", () =>
                {
                    ResetToDefaultsUI();
                    SaveConfigsAndRefresh();
                    RefreshPanelFields();
                });

                var close = GameUI.Button("CLOSE", OnPanelCloseClicked, primary: true);
                _ppkbCloseButton = close;

                footer.Add(donate);
                footer.Add(spacer);
                footer.Add(reset);
                footer.Add(close);
                window.Add(footer);

                // Prevent clicks on our windows from closing the panel via the backdrop
                _ppkbPanel.RegisterCallback<UITK.PointerUpEvent>(e => e.StopPropagation());

                var attachRoot = GetAttachRoot(root);
                attachRoot.Add(_ppkbBackdrop);
                attachRoot.Add(_ppkbPanel);
                _ppkbBackdrop.BringToFront();
                _ppkbPanel.BringToFront();

                RefreshPanelFields();
                ShowTab(PpkbTab.Settings);
            }
            catch (Exception ex)
            {
                Debug.LogError("[PPKB] BuildPPKBPanel failed: " + ex);
            }
        }

        // One tab of the panel's TabView. Every tab but PLAYERS scrolls as a whole; PLAYERS fills
        // the tab and scrolls inside its own table, like the game's MATCH HISTORY.
        private UITK.Tab AddPanelTab(string label, UITK.VisualElement section, bool scroll)
        {
            var tab = new UITK.Tab(label);
            tab.style.flexGrow = 1;
            tab.style.minHeight = 0;
            tab.contentContainer.style.flexGrow = 1;
            tab.contentContainer.style.minHeight = 0;
            if (scroll)
            {
                var sv = new UITK.ScrollView(UITK.ScrollViewMode.Vertical)
                {
                    verticalScrollerVisibility = UITK.ScrollerVisibility.Auto,
                    horizontalScrollerVisibility = UITK.ScrollerVisibility.Hidden
                };
                sv.style.flexGrow = 1;
                sv.style.minHeight = 0;
                sv.Add(section);
                tab.Add(sv);
            }
            else
            {
                section.style.flexGrow = 1;
                section.style.minHeight = 0;
                tab.Add(section);
            }
            _tabView.Add(tab);
            return tab;
        }

        private UITK.Tab TabFor(PpkbTab t)
        {
            switch (t)
            {
                case PpkbTab.Positions: return _tabPositions;
                case PpkbTab.Commands: return _tabCommands;
                case PpkbTab.Social: return _tabPlayers;
                case PpkbTab.Music: return _tabMusic;
                default: return _tabSettings;
            }
        }

        private void ShowTab(PpkbTab t)
        {
            _activeTab = t;
            if (t == PpkbTab.Settings) ShowSettingsTab();
            if (t == PpkbTab.Social) RequestMatchHistory(false);
            else HidePlayerDetailsAtOnce();   // the details window belongs to the PLAYERS tab
            if (t != PpkbTab.Music) HideMusicPaneAtOnce();
            if (t != PpkbTab.Commands) HideCommandListAtOnce();

            var tab = TabFor(t);
            if (_tabView != null && tab != null && _tabView.activeTab != tab)
            {
                _syncingTab = true;
                try { _tabView.activeTab = tab; }
                finally { _syncingTab = false; }
            }
        }

        private void OnPanelTabChanged(UITK.Tab previous, UITK.Tab next)
        {
            if (_syncingTab) return;
            if (next == _tabPositions) ShowTab(PpkbTab.Positions);
            else if (next == _tabCommands) ShowTab(PpkbTab.Commands);
            else if (next == _tabPlayers) ShowTab(PpkbTab.Social);
            else if (next == _tabMusic) ShowTab(PpkbTab.Music);
            else if (next == _tabSettings) ShowTab(PpkbTab.Settings);
        }

        // CLOSE button and the window's X: apply the edited commands / settings, then go back to
        // the menu the panel was opened from.
        private void OnPanelCloseClicked()
        {
            if (_ppkbCloseButtonClicked || _ppkbPanel == null || _ppkbPanel.style.display == UITK.DisplayStyle.None)
                return;
            _ppkbCloseButtonClicked = true;

            SavePendingNotes();
            if (TryApplyFromPanel()) SaveConfigsAndRefresh();

            // Always close, whatever the apply result
            ClosePPKBPanel();
        }

        // ---------- Position Settings UI (mini-tabs per position) ----------
        private class PosSettingRow 
        { 
            public HockeyPosition position;
            public UITK.DropdownField settingDropdown; 
            public UITK.VisualElement valueContainer;  // Container for dynamic value control
            public UITK.TextField valueField;          // Text field for numeric values
            public UITK.DropdownField valueDropdown;   // Dropdown for enum values like handedness
            public UITK.Slider valueSlider;            // Slider for numeric ranges
            public UITK.VisualElement row; 
        }
        private readonly List<PosSettingRow> _posSettingRows = new List<PosSettingRow>();
        private readonly Dictionary<HockeyPosition, UITK.VisualElement> _positionContents = new Dictionary<HockeyPosition, UITK.VisualElement>();
        private readonly Dictionary<HockeyPosition, UITK.Button> _positionTabs = new Dictionary<HockeyPosition, UITK.Button>();
        private HockeyPosition _activePositionTab = HockeyPosition.LeftWing;
        private UITK.VisualElement _posSettingRowsRoot;

        private static readonly List<string> SettingChoices = new List<string> 
        { 
            "Field of View", "Camera Angle", "Handedness", "Stick Sensitivity", "Look Sensitivity",
            "Chat Opacity", "Chat Scale", "Minimap Opacity", "Minimap Background Opacity",
            "Minimap Horizontal", "Minimap Vertical", "Minimap Scale"
        };
        private static readonly List<string> HandednessChoices = new List<string> { "Left", "Right" };

        private UITK.VisualElement MakePositionSettingsPanel()
        {
            var wrap = new UITK.VisualElement();

            wrap.Add(GameUI.Note("Give each position its own game settings. They apply while you play that position, and your normal settings come back afterwards. KEYBINDS does the same for the game's keys: add one, pick the action, then press BIND for a new key, choose a TYPE (like DOUBLE PRESS or HOLD), or both. Anything you leave alone keeps your usual setting."));

            // Position picker: a row of game buttons, the chosen one highlighted
            var posTabBar = GameUI.Row(wrap: true);
            posTabBar.style.marginBottom = 12;
            wrap.Add(posTabBar);

            _positionTabs.Clear();
            _positionContents.Clear();

            var positionOrder = new[] {
                HockeyPosition.LeftWing, HockeyPosition.Center, HockeyPosition.RightWing,
                HockeyPosition.LeftDefense, HockeyPosition.RightDefense, HockeyPosition.Goalie,
                HockeyPosition.Spectator
            };

            foreach (var pos in positionOrder)
            {
                var tab = MakePositionTab(pos);
                _positionTabs[pos] = tab;
                posTabBar.Add(tab);
            }

            _posSettingRowsRoot = new UITK.VisualElement();
            wrap.Add(_posSettingRowsRoot);

            // Create content containers for each position
            foreach (var pos in positionOrder)
            {
                var content = CreatePositionContent(pos);
                _positionContents[pos] = content;
                _posSettingRowsRoot.Add(content);
            }

            // Load existing entries and show first tab
            RefreshPositionSettingRows();
            RefreshPositionKeyRows();
            ShowPositionTab(HockeyPosition.LeftWing);

            return wrap;
        }

        private UITK.Button MakePositionTab(HockeyPosition pos)
        {
            var tab = GameUI.Button(GetPositionShortName(pos).ToUpperInvariant(), () => ShowPositionTab(pos), small: true);
            tab.style.marginRight = 6;
            tab.style.marginBottom = 6;
            return tab;
        }

        private string GetPositionShortName(HockeyPosition pos)
        {
            switch (pos)
            {
                case HockeyPosition.LeftWing: return "Left Wing";
                case HockeyPosition.Center: return "Center";
                case HockeyPosition.RightWing: return "Right Wing";
                case HockeyPosition.LeftDefense: return "Left Defense";
                case HockeyPosition.RightDefense: return "Right Defense";
                case HockeyPosition.Goalie: return "Goalie";
                case HockeyPosition.Spectator: return "Spectator";
                default: return "?";
            }
        }

        private void ShowPositionTab(HockeyPosition pos)
        {
            _activePositionTab = pos;

            // Update tab visuals
            foreach (var kvp in _positionTabs)
                GameUI.SetPrimary(kvp.Value, kvp.Key == pos);

            // Show/hide content
            foreach (var kvp in _positionContents)
            {
                kvp.Value.style.display = (kvp.Key == pos) ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            }
        }

        private UITK.VisualElement CreatePositionContent(HockeyPosition pos)
        {
            var content = new UITK.VisualElement();
            content.style.display = UITK.DisplayStyle.None;
            if (pos == HockeyPosition.Goalie) content.Add(MakePulledGoalieChoice());

            // The position's settings, one game table row each; the header names the position.
            var table = GameUI.Table(false,
                GameUI.Column("Setting", PositionToString(pos).ToUpperInvariant(), grow: 1f),
                GameUI.Column("Value", "VALUE", grow: 1f),
                GameUI.Column("Actions", "", fit: true));
            table.name = "rows_" + pos.ToString();
            content.Add(table);

            // Add button at bottom
            var addBtn = GameUI.Button("ADD SETTING", () => {
                // Find first available setting type that doesn't already exist for this position
                var availableType = GetFirstAvailableSettingType(pos);
                if (availableType.HasValue)
                {
                    AddPositionSettingRow(pos, availableType.Value, GetDefaultValueForSetting(availableType.Value));
                }
                else
                {
                    Debug.Log($"[PPKB] All setting types already added for {pos}");
                }
            });
            addBtn.style.alignSelf = UITK.Align.FlexStart;
            addBtn.style.marginTop = 10;
            addBtn.style.marginBottom = 10;
            content.Add(addBtn);

            content.Add(MakePositionKeys(pos));
            return content;
        }

        // In the order of PulledGoalieChoices. "" is the player's usual settings, "G" keeps the goalie ones.
        private static readonly string[] PulledGoaliePositions = { "", "LW", "C", "RW", "LD", "RD", "G" };
        private static readonly List<string> PulledGoalieChoices = new List<string>
        {
            "USUAL SETTINGS", "LEFT WING", "CENTER", "RIGHT WING", "LEFT DEFENSE", "RIGHT DEFENSE", "GOALIE"
        };

        private UITK.VisualElement MakePulledGoalieChoice()
        {
            int chosen = Mathf.Max(0, Array.IndexOf(PulledGoaliePositions, _cmd.pulledGoaliePosition ?? ""));
            var section = GameUI.Section("WHEN PULLED", GameUI.DropdownInput("PLAY AS", PulledGoalieChoices, PulledGoalieChoices[chosen], v =>
            {
                int i = PulledGoalieChoices.IndexOf(v);
                if (i < 0) return;
                _cmd.pulledGoaliePosition = PulledGoaliePositions[i];
                SaveConfigsAndRefresh();
            }, out _));
            section.Add(GameUI.Note("For servers with /gpull toggle. While you're pulled and skating, you get this position's settings and keybinds. Your goalie ones come back when you return to goalie."));
            return section;
        }

        // Handedness / Stick Sensitivity / Camera Angle don't meaningfully apply
        // while spectating, so hide them from the Spectator tab.
        private static bool IsSettingAllowedFor(HockeyPosition pos, PositionSettingType st)
        {
            if (pos == HockeyPosition.Spectator)
            {
                return st != PositionSettingType.Handedness
                    && st != PositionSettingType.StickSensitivity
                    && st != PositionSettingType.CameraAngle;
            }
            return true;
        }

        private static List<string> GetSettingChoicesFor(HockeyPosition pos)
        {
            if (pos != HockeyPosition.Spectator) return SettingChoices;
            return SettingChoices
                .Where(name => IsSettingAllowedFor(pos, StringToSettingType(name)))
                .ToList();
        }

        private PositionSettingType? GetFirstAvailableSettingType(HockeyPosition pos)
        {
            // All possible setting types in order
            var allTypes = new[] {
                PositionSettingType.FOV,
                PositionSettingType.CameraAngle,
                PositionSettingType.Handedness,
                PositionSettingType.StickSensitivity,
                PositionSettingType.LookSensitivity,
                PositionSettingType.ChatOpacity,
                PositionSettingType.ChatScale,
                PositionSettingType.MinimapOpacity,
                PositionSettingType.MinimapBackgroundOpacity,
                PositionSettingType.MinimapHorizontalPosition,
                PositionSettingType.MinimapVerticalPosition,
                PositionSettingType.MinimapScale
            };

            foreach (var settingType in allTypes)
            {
                if (!IsSettingAllowedFor(pos, settingType)) continue;
                bool alreadyExists = _posSettingRows.Any(r => r.position == pos &&
                    StringToSettingType(r.settingDropdown?.value ?? "") == settingType);
                if (!alreadyExists)
                    return settingType;
            }

            return null; // All types already used
        }

        /// <summary>
        /// Starting value for a newly added position setting: the player's own value for it now
        /// (their saved game setting, not a live override), so they adjust from where they are.
        /// </summary>
        private string GetDefaultValueForSetting(PositionSettingType st)
        {
            if (st == PositionSettingType.Handedness)
            {
                var hand = GetCurrentHandedness();
                return hand == "Left" ? "Left" : "Right";
            }

            float low, high, fallback;
            int decimals;
            GetSliderRange(st, out low, out high, out fallback, out decimals);

            float current = fallback;
            try
            {
                switch (st)
                {
                    case PositionSettingType.FOV: current = GetCurrentFOV(); break;
                    case PositionSettingType.CameraAngle: current = GetCurrentCameraAngle(); break;
                    case PositionSettingType.StickSensitivity: current = GetCurrentStickSensitivity(); break;
                    case PositionSettingType.LookSensitivity: current = GetCurrentLookSensitivity(); break;
                    case PositionSettingType.ChatOpacity: current = GetCurrentChatOpacity(); break;
                    case PositionSettingType.ChatScale: current = GetCurrentChatScale(); break;
                    case PositionSettingType.MinimapOpacity: current = GetCurrentMinimapOpacity(); break;
                    case PositionSettingType.MinimapBackgroundOpacity: current = GetCurrentMinimapBackgroundOpacity(); break;
                    case PositionSettingType.MinimapHorizontalPosition: current = GetCurrentMinimapHorizontalPosition(); break;
                    case PositionSettingType.MinimapVerticalPosition: current = GetCurrentMinimapVerticalPosition(); break;
                    case PositionSettingType.MinimapScale: current = GetCurrentMinimapScale(); break;
                }
            }
            catch { current = fallback; }

            if (float.IsNaN(current) || float.IsInfinity(current)) current = fallback;
            current = (float)Math.Round(Mathf.Clamp(current, low, high), decimals);
            return current.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private void RefreshPositionSettingRows()
        {
            _posSettingRows.Clear();
            
            // Clear all row containers
            foreach (var kvp in _positionContents)
            {
                var table = kvp.Value.Q<PUI.Table>("rows_" + kvp.Key.ToString());
                table?.RowContainer.Clear();
            }

            // Re-add entries from config
            foreach (var entry in _cmd.positionSettings)
            {
                AddPositionSettingRow(entry.position, entry.settingType, entry.value);
            }
        }

        private void AddPositionSettingRow(HockeyPosition position, PositionSettingType settingType, string value)
        {
            if (!_positionContents.TryGetValue(position, out var content)) return;
            var rowsTable = content.Q<PUI.Table>("rows_" + position.ToString());
            if (rowsTable == null) return;

            // Check if this position already has this setting type
            bool alreadyExists = _posSettingRows.Any(r => r.position == position && 
                StringToSettingType(r.settingDropdown?.value ?? "") == settingType);
            if (alreadyExists)
            {
                Debug.Log($"[PPKB] Position {position} already has a {settingType} setting - skipping duplicate");
                return;
            }

            var model = new PosSettingRow { position = position };
            UITK.VisualElement row = null;   // the table row, made once the cells exist

            // Setting type dropdown
            var settingDropdown = new UITK.DropdownField();
            settingDropdown.choices = GetSettingChoicesFor(position);
            settingDropdown.value = SettingTypeToString(settingType);
            settingDropdown.style.flexGrow = 1;
            settingDropdown.style.marginRight = GAP;
            model.settingDropdown = settingDropdown;   // the game's theme draws its own arrow

            // Value container (will hold either slider+text, dropdown, or just text)
            var valueContainer = new UITK.VisualElement();
            valueContainer.style.flexDirection = UITK.FlexDirection.Row;
            valueContainer.style.alignItems = UITK.Align.Center;
            valueContainer.style.flexGrow = 1;
            valueContainer.style.marginRight = GAP;
            model.valueContainer = valueContainer;

            // Create the appropriate value control based on setting type
            CreateValueControl(model, settingType, value);

            // Update value control when setting type changes
            settingDropdown.RegisterValueChangedCallback(evt => 
            {
                var newType = StringToSettingType(evt.newValue);
                var oldType = StringToSettingType(evt.previousValue);
                
                // Check if another row already has this setting type for this position
                bool duplicateExists = _posSettingRows.Any(r => r != model && 
                    r.position == position && 
                    StringToSettingType(r.settingDropdown?.value ?? "") == newType);
                
                if (duplicateExists)
                {
                    // Revert to previous value
                    settingDropdown.SetValueWithoutNotify(evt.previousValue);
                    Debug.Log($"[PPKB] Cannot change to {newType} - {position} already has that setting");
                    return;
                }
                
                CreateValueControl(model, newType, GetDefaultValueForSetting(newType));
            });

            // Remove button
            var remove = GameUI.RowButton("REMOVE", () =>
            {
                // Get the setting type before removing
                var removedType = StringToSettingType(model.settingDropdown?.value ?? "");
                var removedPosition = model.position;

                GameUI.RemoveRow(rowsTable, row);
                _posSettingRows.Remove(model);

                // If we're currently playing this position, restore that setting to base
                RestoreSettingToBase(removedPosition, removedType);
            });

            row = GameUI.AddRow(rowsTable, settingDropdown, valueContainer, remove);
            model.row = row;
            _posSettingRows.Add(model);
            Debug.Log($"[PPKB] Added position setting row: pos={position}, type={settingType}, value={value}, total rows: {_posSettingRows.Count}");
        }

        private void CreateValueControl(PosSettingRow model, PositionSettingType settingType, string value)
        {
            model.valueContainer.Clear();
            model.valueField = null;
            model.valueDropdown = null;
            model.valueSlider = null;

            if (settingType == PositionSettingType.Handedness)
            {
                var handDropdown = new UITK.DropdownField();
                handDropdown.choices = HandednessChoices;
                handDropdown.value = (value == "Left" || value == "LEFT") ? "Left" : "Right";
                handDropdown.style.flexGrow = 1;
                model.valueContainer.Add(handDropdown);
                model.valueDropdown = handDropdown;
                return;
            }

            // Every other setting is a number: the game's slider with its number field, in the
            // compact look the game uses inside panels.
            float low, high, fallback;
            int decimals;
            GetSliderRange(settingType, out low, out high, out fallback, out decimals);
            float start;
            if (!CommandKeybindConfig.TryParseNumber(value, out start))
                start = fallback;

            UITK.Slider slider;
            var input = GameUI.SliderInput(null, low, high, start, decimals, null, out slider, true, "bare", "full");
            input.style.flexGrow = 1;
            model.valueContainer.Add(input);
            model.valueSlider = slider;
        }

        // Range, default and shown precision of each numeric position setting. Ranges and defaults
        // are the game's own: the low / high values of its SETTINGS sliders (from the settings
        // template in sharedassets0.assets) and SettingsManager's defaults, B1572.
        private static void GetSliderRange(PositionSettingType st, out float low, out float high, out float fallback, out int decimals)
        {
            switch (st)
            {
                case PositionSettingType.FOV:
                    low = 60f; high = 160f; fallback = 100f; decimals = 0; return;
                case PositionSettingType.CameraAngle:
                    low = 0f; high = 45f; fallback = 30f; decimals = 0; return;
                case PositionSettingType.StickSensitivity:
                case PositionSettingType.LookSensitivity:
                    // Players run these low (0.05 and below), so keep a finer step.
                    low = 0f; high = 1f; fallback = 0.2f; decimals = 3; return;
                case PositionSettingType.ChatScale:
                case PositionSettingType.MinimapScale:
                    low = 0.5f; high = 1.5f; fallback = 1f; decimals = 2; return;
                case PositionSettingType.MinimapHorizontalPosition:
                    // Percent of the screen; 100 is the right edge.
                    low = 0f; high = 100f; fallback = 100f; decimals = 0; return;
                case PositionSettingType.MinimapVerticalPosition:
                    // Percent of the screen; 0 is the top.
                    low = 0f; high = 100f; fallback = 0f; decimals = 0; return;
                default:
                    // Chat Opacity / Minimap Opacity / Minimap Background Opacity
                    low = 0f; high = 1f; fallback = 1f; decimals = 2; return;
            }
        }

        private static string PositionToString(HockeyPosition pos)
        {
            switch (pos)
            {
                case HockeyPosition.LeftWing: return "Left Wing";
                case HockeyPosition.Center: return "Center";
                case HockeyPosition.RightWing: return "Right Wing";
                case HockeyPosition.LeftDefense: return "Left Defense";
                case HockeyPosition.RightDefense: return "Right Defense";
                case HockeyPosition.Goalie: return "Goalie";
                case HockeyPosition.Spectator: return "Spectator";
                default: return "Goalie";
            }
        }

        private static string SettingTypeToString(PositionSettingType st)
        {
            switch (st)
            {
                case PositionSettingType.FOV: return "Field of View";
                case PositionSettingType.CameraAngle: return "Camera Angle";
                case PositionSettingType.Handedness: return "Handedness";
                case PositionSettingType.StickSensitivity: return "Stick Sensitivity";
                case PositionSettingType.LookSensitivity: return "Look Sensitivity";
                case PositionSettingType.ChatOpacity: return "Chat Opacity";
                case PositionSettingType.ChatScale: return "Chat Scale";
                case PositionSettingType.MinimapOpacity: return "Minimap Opacity";
                case PositionSettingType.MinimapBackgroundOpacity: return "Minimap Background Opacity";
                case PositionSettingType.MinimapHorizontalPosition: return "Minimap Horizontal";
                case PositionSettingType.MinimapVerticalPosition: return "Minimap Vertical";
                case PositionSettingType.MinimapScale: return "Minimap Scale";
                default: return "Field of View";
            }
        }

        private static PositionSettingType StringToSettingType(string s)
        {
            switch (s)
            {
                case "Field of View": return PositionSettingType.FOV;
                case "Camera Angle": return PositionSettingType.CameraAngle;
                case "Handedness": return PositionSettingType.Handedness;
                case "Stick Sensitivity": return PositionSettingType.StickSensitivity;
                case "Look Sensitivity": return PositionSettingType.LookSensitivity;
                case "Chat Opacity": return PositionSettingType.ChatOpacity;
                case "Chat Scale": return PositionSettingType.ChatScale;
                case "Minimap Opacity": return PositionSettingType.MinimapOpacity;
                case "Minimap Background Opacity": return PositionSettingType.MinimapBackgroundOpacity;
                case "Minimap Horizontal": return PositionSettingType.MinimapHorizontalPosition;
                case "Minimap Vertical": return PositionSettingType.MinimapVerticalPosition;
                case "Minimap Scale": return PositionSettingType.MinimapScale;
                default: return PositionSettingType.FOV;
            }
        }

        const float GAP = 8f;

        /// <summary>
        /// One bound chord: the game's own keycap / mouse glyphs (ControlText, as in its rebind
        /// popup and hints), bare, like the POSITIONS keys. ControlText ignores the pointer, so the
        /// row's CLEAR button takes keys off, not a click on them.
        /// </summary>
        private UITK.VisualElement MakeChip(string spec)
        {
            var chip = new PUI.ControlText { Text = ChordGlyphText(spec) };
            chip.style.marginRight = GAP * 2;       // keeps two chords apart: one chord's keys are joined by " + "
            chip.style.marginTop = 4; chip.style.marginBottom = 4;
            return chip;
        }

        partial void RefreshPanelFields()
        {
            if (_actionsSectionVE != null)
            {
                _actionsSectionVE.Clear();
                // Show position settings panel instead of role tables
                _actionsSectionVE.Add(MakePositionSettingsPanel());
            }
            if (_commandsSectionVE != null)
            {
                _commandsSectionVE.Clear();
                _commandsSectionVE.Add(MakeCommandsTable());
                RefreshPanelCommandFields();
            }
            // PLAYERS is built once; only its data is refreshed (keeps the picked player).
            if (_playersView != null)
            {
                RefreshPlayersData();
            }
            if (_settingsSectionVE != null)
            {
                // Rebuild settings tab to reflect current config values
                ShowSettingsTab();
                RefreshMusicTab();
            }
        }

        /// <summary>The saved, blocked or recent players changed. Only PLAYERS shows them: building the
        /// other tabs again would throw away commands and position settings not applied yet.</summary>
        public void RefreshUI()
        {
            if (_playersView != null) RefreshPlayersData();
        }

        private void RepairUINavigateIfBroken()
        {
            try
            {
                var ui = UnityEngine.Object.FindAnyObjectByType<InputSystemUIInputModule>(UnityEngine.FindObjectsInactive.Include);
                var asset = ui?.actionsAsset;
                if (asset == null) return;

                var nav = asset.FindAction("UI/Navigate", false) ?? asset.FindAction("Navigate", false);
                if (nav == null) return;

                bool hasBareKeyBinding = nav.bindings.Any(b => !b.isComposite && !b.isPartOfComposite);
                if (hasBareKeyBinding)
                {
                    for (int i = 0; i < nav.bindings.Count; i++)
                    {
                        nav.RemoveAllBindingOverrides();
                    }
                    Debug.Log("[PPKB] Repaired UI/Navigate binding overrides.");
                }
            }
            catch (System.Exception e)
            {
                Debug.Log("[PPKB] RepairUINavigateIfBroken failed: " + e.Message);
            }
        }

    }
}




