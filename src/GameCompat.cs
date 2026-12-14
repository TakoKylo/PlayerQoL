using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;

// -----------------------------------------------------------------------------
// Puck B1572 compatibility layer.
//
// B1572 removed the public singleton accessors (MonoBehaviourSingleton<T>.Instance),
// replaced the string-keyed EventManager with typed events, made GlobalStateManager.UIState
// a read-only value that UIManager recomputes every frame from its registered views, and
// moved player/chat/scoreboard state behind registries. Everything the mod needs from the
// game goes through this file so the next game update has one place to fix.
// -----------------------------------------------------------------------------
namespace PoncePuck.Compat
{
    internal static class Game
    {
        private static UIManager _ui;
        private static ChatManager _chatManager;
        private static readonly Dictionary<Type, UIView> _views = new Dictionary<Type, UIView>();

        /// <summary>The game's UIManager (null until the UI scene is up).</summary>
        public static UIManager UI
        {
            get
            {
                if (_ui == null)
                    _ui = UnityEngine.Object.FindFirstObjectByType<UIManager>(FindObjectsInactive.Include);
                return _ui;
            }
        }

        /// <summary>Root of the game's single UI panel (replaces UIManager.UIDocument.rootVisualElement).</summary>
        public static UITK.VisualElement Root
        {
            get
            {
                var ui = UI;
                return ui != null ? ui.RootVisualElement : null;
            }
        }

        public static UITK.PanelSettings PanelSettings
        {
            get
            {
                try
                {
                    var ui = UI;
                    return ui != null && ui.PanelRenderer != null ? ui.PanelSettings : null;
                }
                catch { return null; }
            }
        }

        /// <summary>Find one of the game's UI views (they are components on the UIManager object).</summary>
        public static T View<T>() where T : UIView
        {
            UIView cached;
            if (_views.TryGetValue(typeof(T), out cached) && cached != null)
                return (T)cached;

            T found = null;
            var ui = UI;
            if (ui != null) found = ui.GetComponent<T>();
            if (found == null) found = UnityEngine.Object.FindFirstObjectByType<T>(FindObjectsInactive.Include);
            if (found != null) _views[typeof(T)] = found;
            return found;
        }

        public static UIChat Chat { get { return View<UIChat>(); } }
        public static UIScoreboard Scoreboard { get { return View<UIScoreboard>(); } }
        public static UIMainMenu MainMenu { get { return View<UIMainMenu>(); } }
        public static UIPauseMenu PauseMenu { get { return View<UIPauseMenu>(); } }
        public static UISettings Settings { get { return View<UISettings>(); } }

        public static ChatManager ChatManager
        {
            get
            {
                if (_chatManager == null)
                    _chatManager = UnityEngine.Object.FindFirstObjectByType<ChatManager>(FindObjectsInactive.Include);
                return _chatManager;
            }
        }

        // ------------------------------------------------------------------ players

        /// <summary>All real (non-replay) players currently in the session.</summary>
        public static IReadOnlyList<Player> Players
        {
            get { return PlayerRegistry.GetPlayers(false); }
        }

        public static Player LocalPlayer
        {
            get { return PlayerRegistry.LocalPlayer; }
        }

        public static string Username(Player p)
        {
            return p != null ? (p.Username ?? string.Empty) : string.Empty;
        }

        public static string SteamIdString(Player p)
        {
            return p != null ? (p.SteamId ?? string.Empty) : string.Empty;
        }

        // ------------------------------------------------------------------ server

        public static string ServerName
        {
            get
            {
                try { return GlobalStateManager.Server.Name.ToString(); }
                catch { return string.Empty; }
            }
        }

        public static bool IsPlaying
        {
            get { return GlobalStateManager.UIPhase == UIPhase.Playing; }
        }

        // ------------------------------------------------------------------ chat

        /// <summary>
        /// Send a chat line as the local player. Goes through the same event the chat box uses, so
        /// ChatManager.Client_SendChatMessage (and the mod's local-command prefix on it) still runs.
        /// </summary>
        public static bool SendChat(string text, bool teamChat = false)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (ChatManager == null) return false;
            EventManager.Trigger(new ChatMessageSendRequested(text, teamChat));
            return true;
        }

        /// <summary>Add a local-only system line to the chat (never leaves this client).</summary>
        public static bool AddLocalSystemMessage(string richText)
        {
            var cm = ChatManager;
            if (cm == null || string.IsNullOrEmpty(richText)) return false;
            cm.AddChatMessage(ChatMessage.CreateSystem(richText));
            return true;
        }

        private static readonly FieldInfo _fiChatTextField =
            typeof(UIChat).GetField("textField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        public static UITK.TextField ChatTextField
        {
            get
            {
                try
                {
                    var chat = Chat;
                    return chat != null && _fiChatTextField != null ? _fiChatTextField.GetValue(chat) as UITK.TextField : null;
                }
                catch { return null; }
            }
        }

        public static bool IsChatFocused
        {
            get
            {
                var chat = Chat;
                return chat != null && chat.IsFocused;
            }
        }

        /// <summary>Open the chat input box (same path as pressing the chat key).</summary>
        public static bool OpenChatInput(bool teamChat = false)
        {
            var chat = Chat;
            if (chat == null) return false;
            if (!chat.IsFocused)
                EventManager.Trigger(new ChatInputRequested(teamChat, null));
            return chat.IsFocused;
        }

        // ------------------------------------------------------------------ scoreboard

        private static readonly FieldInfo _fiScoreboardRows =
            typeof(UIScoreboard).GetField("playerRows", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        /// <summary>The scoreboard table row for a player, or null if it has not been built yet.</summary>
        public static UITK.VisualElement ScoreboardRow(UIScoreboard ui, Player player)
        {
            if (ui == null || !player || _fiScoreboardRows == null) return null;
            try
            {
                var rows = _fiScoreboardRows.GetValue(ui) as TableRows<Player>;
                if (rows == null) return null;
                UITK.VisualElement row;
                return rows.TryGetRow(player, out row) ? row : null;
            }
            catch { return null; }
        }

        // ------------------------------------------------------------------ settings

        // SettingsManager.Update* became private in B1572. The settings screen now raises
        // Settings*ChangeRequested events, which SettingsManager applies, saves and re-broadcasts.
        public static void SetFov(float v) { EventManager.Trigger(new SettingsFovChangeRequested(v)); }
        public static void SetCameraAngle(float v) { EventManager.Trigger(new SettingsCameraAngleChangeRequested(v)); }
        public static void SetHandedness(PlayerHandedness v) { EventManager.Trigger(new SettingsHandednessChangeRequested(v)); }
        public static void SetGlobalStickSensitivity(float v) { EventManager.Trigger(new SettingsGlobalStickSensitivityChangeRequested(v)); }
        public static void SetLookSensitivity(float v) { EventManager.Trigger(new SettingsLookSensitivityChangeRequested(v)); }
        public static void SetChatOpacity(float v) { EventManager.Trigger(new SettingsChatOpacityChangeRequested(v)); }
        public static void SetChatScale(float v) { EventManager.Trigger(new SettingsChatScaleChangeRequested(v)); }
        public static void SetMinimapOpacity(float v) { EventManager.Trigger(new SettingsMinimapOpacityChangeRequested(v)); }
        public static void SetMinimapBackgroundOpacity(float v) { EventManager.Trigger(new SettingsMinimapBackgroundOpacityChangeRequested(v)); }
        public static void SetMinimapHorizontalPosition(float v) { EventManager.Trigger(new SettingsMinimapHorizontalPositionChangeRequested(v)); }
        public static void SetMinimapVerticalPosition(float v) { EventManager.Trigger(new SettingsMinimapVerticalPositionChangeRequested(v)); }
        public static void SetMinimapScale(float v) { EventManager.Trigger(new SettingsMinimapScaleChangeRequested(v)); }

        // ------------------------------------------------------------------ navigation

        /// <summary>If the pause menu is the current screen, close it (same as RETURN TO GAME).</summary>
        public static void ClosePauseMenuIfOpen()
        {
            try
            {
                if (GlobalStateManager.UIPhase == UIPhase.Playing &&
                    GlobalStateManager.UINavigation.Screen == UIScreen.PauseMenu)
                {
                    EventManager.Trigger<PauseMenuClickReturnToGame>();
                }
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] ClosePauseMenuIfOpen failed: " + e.Message); }
        }
    }

    /// <summary>
    /// Mouse / input capture for mod UI.
    ///
    /// Before B1572 the mod forced GlobalStateManager.UIState.IsMouseRequired = true while one of
    /// its panels was open. That value is now derived every frame from the views registered with
    /// UIManager, so the mod registers a view of its own and switches it "visible" while any mod
    /// UI holds a capture token. While held: the cursor is free, gameplay input is blocked, and the
    /// pause key is swallowed so Esc closes the mod UI instead of toggling the pause menu.
    /// </summary>
    internal static class MouseCapture
    {
        private static readonly HashSet<string> _tokens = new HashSet<string>();

        public static bool IsHeld { get { return _tokens.Count > 0; } }

        public static bool Holds(string token) { return _tokens.Contains(token); }

        public static void Hold(string token)
        {
            if (!string.IsNullOrEmpty(token)) _tokens.Add(token);
        }

        public static void Release(string token)
        {
            if (!string.IsNullOrEmpty(token)) _tokens.Remove(token);
        }

        public static void Set(string token, bool held)
        {
            if (held) Hold(token); else Release(token);
        }

        public static void ReleaseAll() { _tokens.Clear(); }
    }

    /// <summary>The registered view behind <see cref="MouseCapture"/>. Lives on the mod host object.</summary>
    internal sealed class ModCaptureView : UIView
    {
        private const string ElementName = "PonceModCaptureView";
        private float _nextRegisterCheck;

        protected override bool ShouldBeVisible { get { return MouseCapture.IsHeld; } }

        // Block gameplay input (and the chat / scoreboard keys) while mod UI is open.
        public override bool BlocksGameInput { get { return IsVisible; } }

        protected override string ViewName { get { return ElementName; } }

        protected override UITK.VisualElement ResolveView(UITK.VisualElement root)
        {
            if (root == null) return null;
            var existing = root.Q<UITK.VisualElement>(ElementName);
            if (existing != null) existing.RemoveFromHierarchy();

            // Zero-size, non-picking placeholder: the view only exists to feed UIManager's state.
            var ve = new UITK.VisualElement { name = ElementName, pickingMode = UITK.PickingMode.Ignore };
            ve.style.position = UITK.Position.Absolute;
            ve.style.width = 0;
            ve.style.height = 0;
            root.Add(ve);
            return ve;
        }

        // No visuals to show or hide; skip the transition player entirely.
        protected override void ShowView() { }
        protected override void HideView() { }

        // Offered the pause/back key before the game's navigator acts on it.
        protected override bool HandleCancel()
        {
            return MouseCapture.IsHeld;
        }

        public override void Awake()
        {
            base.Awake();
            InputCapture = UIInputCapture.WhileVisible;
            AlwaysVisible = false;
            UIManager.RegisterView(this);
        }

        private void Update()
        {
            // RegisterView is idempotent; re-assert it in case the UI was rebuilt underneath us.
            if (IsInitialized || Time.unscaledTime < _nextRegisterCheck) return;
            _nextRegisterCheck = Time.unscaledTime + 1f;
            UIManager.RegisterView(this);
        }

        public override void OnDestroy()
        {
            try { UIManager.UnregisterView(this); } catch { }
            MouseCapture.ReleaseAll();
            base.OnDestroy();
        }
    }
}
