// File: PoncePuck.Keybinds/KeybindRunner.RoleSuppression.cs
// Target: .NET Framework 4.8, C# 7.3

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UIElements;

namespace PoncePuck.Keybinds
{
    internal enum PressPhase { Down, Held, Up }
    public sealed partial class KeybindRunner : MonoBehaviour
    {
        // ---------- SettingsManager reflection cache ----------
        // In B310, SettingsManager is a static class (no instance needed)
        private static Type _cachedSettingsManagerType;

        // Position settings tracking: the position whose settings are live, and the position the
        // game currently reports plus when it started reporting it (see RefreshSuppression).
        private HockeyPosition _lastAppliedPosition = HockeyPosition.None;
        private HockeyPosition _seenPosition = HockeyPosition.None;
        private float _seenSince;
        private const float PositionSettleSeconds = 0.5f;

        // Base settings: the player's own values, re-read from the live settings each time the
        // position changes while nothing is overridden.
        private float _baseFOV = 100f, _baseCameraAngle = 30f, _baseStickSens = 0.2f, _baseLookSens = 0.2f;
        private float _baseChatOpacity = 1f, _baseChatScale = 1f;
        private float _baseMinimapOpacity = 1f, _baseMinimapBgOpacity = 1f;
        // H position default 100 = right edge, V default 0 = top; values are percent of screen, not 0-1.
        private float _baseMinimapHPos = 100f, _baseMinimapVPos = 0f, _baseMinimapScale = 1f;
        private string _baseHandedness = "Right";
        
        // Track which settings are currently overridden
        private bool _appliedFOV, _appliedCameraAngle, _appliedHandedness, _appliedStickSens, _appliedLookSens;
        private bool _appliedChatOpacity, _appliedChatScale;
        private bool _appliedMinimapOpacity, _appliedMinimapBgOpacity, _appliedMinimapHPos, _appliedMinimapVPos, _appliedMinimapScale;

        // ---------- keyboard hook state ----------
        private bool _suppressionHooked;
        private bool _eventHooked;

        // ---------- UI hooks for suppression refresh ----------
        // B1572: typed events. PlayerGameStateChanged carries team / role / phase changes and
        // PlayerPositionChanged fires when a player claims or leaves a position (LW, C, G, ...).
        // Both fire for every player, so filter to the local one. The delegate instances are kept
        // because EventManager.Unsubscribe matches by delegate reference.
        private Action<PlayerGameStateChanged> _onPlayerGameStateChanged;
        private Action<PlayerPositionChanged> _onPlayerPositionChanged;

        private void HookPositionChangeEvents()
        {
            if (_eventHooked) return;
            
            try
            {
                if (_onPlayerGameStateChanged == null) _onPlayerGameStateChanged = OnPlayerRoleChanged;
                if (_onPlayerPositionChanged == null) _onPlayerPositionChanged = OnPlayerPositionChanged;
                EventManager.Subscribe(_onPlayerGameStateChanged);
                EventManager.Subscribe(_onPlayerPositionChanged);
                _eventHooked = true;
                Debug.Log("[PPKB] Hooked position change events");
            }
            catch (Exception ex) 
            { 
                Debug.LogWarning($"[PPKB] Failed to hook position events: {ex.Message}"); 
            }
        }
        
        private void OnPlayerRoleChanged(PlayerGameStateChanged message)
        {
            try
            {
                if (message.Player == null || !message.Player.IsLocalPlayer) return;
                RefreshSuppression();
            }
            catch (Exception ex) { DebugLog($"[PPKB] OnPlayerRoleChanged error: {ex.Message}"); }
        }
        
        private void OnPlayerPositionChanged(PlayerPositionChanged message)
        {
            try
            {
                if (message.Player == null || !message.Player.IsLocalPlayer) return;
                RefreshSuppression();
            }
            catch (Exception ex) { DebugLog($"[PPKB] OnPlayerPositionChanged error: {ex.Message}"); }
        }

        // The events above only make the change show up sooner: Update also calls
        // RefreshSuppression every frame, which is what commits a change once it has settled.

        private void UnhookPositionChangeEvents()
        {
            if (!_eventHooked) return;
            
            try
            {
                if (_onPlayerGameStateChanged != null) EventManager.Unsubscribe(_onPlayerGameStateChanged);
                if (_onPlayerPositionChanged != null) EventManager.Unsubscribe(_onPlayerPositionChanged);
                _eventHooked = false;
            }
            catch { }
        }


        // ---------- local player's position ----------

        /// <summary>
        /// The local player's position, read straight from the game every time (no cache): the
        /// game sets Player.PlayerPosition itself when a position is claimed or released. The old
        /// reflection probe kept a stale "last known" position whenever a read missed, and fell back
        /// to the player's role, which still says Goalie after leaving the net, so it reported
        /// positions the player had already left.
        /// </summary>
        private HockeyPosition GetCurrentPosition()
        {
            try
            {
                var player = PoncePuck.Compat.Game.LocalPlayer;
                if (player == null) return HockeyPosition.None;
                if (player.Team == PlayerTeam.Spectator) return HockeyPosition.Spectator;
                var claimed = player.PlayerPosition;
                if (claimed == null) return HockeyPosition.None;
                if (IsPulledGoalie(player, claimed)) return CommandKeybindConfig.ParsePosition(_cmd?.pulledGoaliePosition ?? "");
                return PositionFromName(claimed.Name);
            }
            catch (Exception ex)
            {
                DebugLog($"[PPKB] GetCurrentPosition error: {ex.Message}");
                return HockeyPosition.None;
            }
        }

        /// <summary>
        /// Skating after /gpull toggle. The server's goalie pull mod leaves the player in the goalie
        /// position and only makes them an attacker, and a goalie again when they toggle back or play
        /// stops. Following the role catches all of those; the command itself wouldn't.
        /// </summary>
        private static bool IsPulledGoalie(Player player, PlayerPosition claimed)
        {
            return player.Phase == PlayerPhase.Play && player.Role == PlayerRole.Attacker && claimed.Role == PlayerRole.Goalie;
        }

        /// <summary>The game's position names: "LW", "C", "RW", "LD", "RD", "G" (long forms accepted too).</summary>
        private static HockeyPosition PositionFromName(string name)
        {
            name = (name ?? "").Replace(" ", "");
            if (name.Length == 0) return HockeyPosition.None;
            if (name.Equals("G", StringComparison.OrdinalIgnoreCase) || name.IndexOf("Goalie", StringComparison.OrdinalIgnoreCase) >= 0) return HockeyPosition.Goalie;
            if (name.Equals("LW", StringComparison.OrdinalIgnoreCase) || name.IndexOf("LeftWing", StringComparison.OrdinalIgnoreCase) >= 0) return HockeyPosition.LeftWing;
            if (name.Equals("RW", StringComparison.OrdinalIgnoreCase) || name.IndexOf("RightWing", StringComparison.OrdinalIgnoreCase) >= 0) return HockeyPosition.RightWing;
            if (name.Equals("C", StringComparison.OrdinalIgnoreCase) || name.IndexOf("Center", StringComparison.OrdinalIgnoreCase) >= 0) return HockeyPosition.Center;
            if (name.Equals("LD", StringComparison.OrdinalIgnoreCase) || name.IndexOf("LeftDefense", StringComparison.OrdinalIgnoreCase) >= 0) return HockeyPosition.LeftDefense;
            if (name.Equals("RD", StringComparison.OrdinalIgnoreCase) || name.IndexOf("RightDefense", StringComparison.OrdinalIgnoreCase) >= 0) return HockeyPosition.RightDefense;
            return HockeyPosition.None;
        }

        private bool HasPositionOverrides(HockeyPosition position)
        {
            return position != HockeyPosition.None && _cmd != null && _cmd.positionSettings != null &&
                   _cmd.positionSettings.Exists(e => e.position == position);
        }

        private bool AnyOverrideApplied
        {
            get
            {
                return _appliedFOV || _appliedCameraAngle || _appliedHandedness || _appliedStickSens || _appliedLookSens ||
                       _appliedChatOpacity || _appliedChatScale ||
                       _appliedMinimapOpacity || _appliedMinimapBgOpacity || _appliedMinimapHPos || _appliedMinimapVPos || _appliedMinimapScale;
            }
        }

        // Re-apply the live position's settings (called after the panel saves, in case they changed).
        public void ReapplyCurrentPositionSettings()
        {
            try
            {
                var position = _lastAppliedPosition;
                if (position == HockeyPosition.None) return;

                // Start from the player's own values so a setting taken out of this position's
                // list doesn't stay overridden, then put the position's current list on top.
                if (AnyOverrideApplied) RestoreOverriddenSettings();
                if (HasPositionOverrides(position)) ApplyPositionSettings(position);
                PositionKeys.Apply(position, _cmd.positionKeys);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to reapply position settings: {ex.Message}");
            }
        }

        // ---------- position changes ----------
        //
        // Called every frame from Update (and right away from the game's position / game-state
        // events). A new position only takes effect once the game has reported it for
        // PositionSettleSeconds: when the game re-claims a position (respawns, phase changes) it
        // passes through "no position" for a moment, and switching on those blips restored the
        // player's settings and re-applied the override each time. The wait also gives the game
        // time to finish spawning before the position's settings go on.
        //
        // Switching is one step, done in order: put back whatever is overridden (whichever
        // position set it), re-read the player's own values, then apply the new position's list.
        // The previous version applied on a 0.5s timer that was never cancelled, so a quick
        // goalie -> skater change could restore first and then apply the goalie settings late.
        private void RefreshSuppression()
        {
            HookKeyboardEvent(true);

            var position = GetCurrentPosition();
            float now = Time.unscaledTime;
            if (position != _seenPosition)
            {
                _seenPosition = position;
                _seenSince = now;
            }

            if (position == _lastAppliedPosition) return;
            if (now - _seenSince < PositionSettleSeconds) return;

            CommitPosition(position);
        }

        private void CommitPosition(HockeyPosition position)
        {
            Debug.Log($"[PPKB] Position changed: {_lastAppliedPosition} -> {position}");

            if (AnyOverrideApplied)
            {
                Debug.Log($"[PPKB] Restoring base settings (leaving {_lastAppliedPosition})");
                RestoreOverriddenSettings();
            }

            // Nothing is overridden now, so the live settings are the player's own.
            LoadBaseSettingsFromConfig();

            _lastAppliedPosition = position;
            if (HasPositionOverrides(position)) ApplyPositionSettings(position);
            PositionKeys.Apply(position, _cmd.positionKeys);
        }

        // ---------- low-level Q/E dive suppression + ESC blocking ----------
        private void HookKeyboardEvent(bool on)
        {
            if (on == _suppressionHooked) return;
            try
            {
                if (on) InputSystem.onEvent += OnAnyInputEvent;
                else InputSystem.onEvent -= OnAnyInputEvent;
                _suppressionHooked = on;
            }
            catch { }
        }

        private void OnAnyInputEvent(InputEventPtr eventPtr, InputDevice device)
        {
            // Only react to keyboard state events for THIS keyboard.
            var kb = device as Keyboard;
            if (kb == null) return;
            if (!eventPtr.valid) return;
            if (!(eventPtr.IsA<StateEvent>() || eventPtr.IsA<DeltaStateEvent>())) return;
            if (eventPtr.deviceId != kb.deviceId) return;

            // Block ESC key when panel is open (unless capturing keybinds)
            var escKey = kb.escapeKey;
            if (escKey != null)
            {
                float escValue = 0f;
                bool gotEsc = false;
                try { gotEsc = escKey.ReadValueFromEvent(eventPtr, out escValue); } catch { gotEsc = false; }
                
                if (gotEsc && escValue > 0.5f) // ESC key pressed
                {
                    // Don't block ESC - let Update() handle closing the panel
                    // This allows the panel's ESC handler to work properly
                    // Also block ESC if standalone info dialog is open
                    try
                    {
                        var uiRoot = PoncePuck.Compat.Game.Root;
                        if (uiRoot != null)
                        {
                            var overlay = uiRoot.Q("StandalonePlayerInfoOverlay");
                            // Check if overlay exists and is in the hierarchy (parent != null means it's attached)
                            if (overlay != null && overlay.parent != null)
                            {
                                eventPtr.handled = true;
                                return;
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        // ---------- net: hello (stub, actions removed) ----------
        private void SendHelloRoleAware()
        {
            // Action bindings removed - this is now a no-op stub
        }

        private Type GetSettingsManagerType()
        {
            if (_cachedSettingsManagerType != null) return _cachedSettingsManagerType;
            
            // The game's static SettingsManager (Puck.dll in B1572). Referenced directly: a by-name
            // scan of every loaded assembly could pick up another mod's type with the same name.
            _cachedSettingsManagerType = typeof(global::SettingsManager);
            return _cachedSettingsManagerType;
        }
        
        // B310: SettingsManager is now a static class, no instance needed.
        // This helper returns a non-null sentinel so existing null-checks pass,
        // but all reflection lookups use BindingFlags.Static and pass null for instance.
        private object GetSettingsManagerInstance(Type tSettingsManager)
        {
            if (tSettingsManager == null) return null;
            return tSettingsManager; // return the type itself as a non-null sentinel
        }
        
        // ---------- Position-specific settings application ----------
        // Capture the player's own settings as the values to restore later. Only while nothing is
        // overridden (then the live settings ARE the player's own), so a change made in the game's
        // SETTINGS since the last position switch is kept instead of being undone on the next restore.
        private void LoadBaseSettingsFromConfig()
        {
            if (AnyOverrideApplied) return;

            try
            {
                // Capture current game settings as base values
                _baseFOV = GetCurrentFOV();
                _baseCameraAngle = GetCurrentCameraAngle();
                _baseHandedness = GetCurrentHandedness();
                _baseStickSens = GetCurrentStickSensitivity();
                _baseLookSens = GetCurrentLookSensitivity();
                
                // Load base values for chat/minimap settings from game
                _baseChatOpacity = GetCurrentChatOpacity();
                _baseChatScale = GetCurrentChatScale();
                _baseMinimapOpacity = GetCurrentMinimapOpacity();
                _baseMinimapBgOpacity = GetCurrentMinimapBackgroundOpacity();
                _baseMinimapHPos = GetCurrentMinimapHorizontalPosition();
                _baseMinimapVPos = GetCurrentMinimapVerticalPosition();
                _baseMinimapScale = GetCurrentMinimapScale();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to load base settings: {ex.Message}");
            }
        }
        
        // Apply settings configured for this position
        private void ApplyPositionSettings(HockeyPosition position)
        {
            try
            {
                if (_cmd == null || _cmd.positionSettings == null || _cmd.positionSettings.Count == 0)
                {
                    return;
                }
                
                // Reset applied flags
                _appliedFOV = _appliedCameraAngle = _appliedHandedness = _appliedStickSens = _appliedLookSens = false;
                _appliedChatOpacity = _appliedChatScale = false;
                _appliedMinimapOpacity = _appliedMinimapBgOpacity = _appliedMinimapHPos = _appliedMinimapVPos = _appliedMinimapScale = false;
                
                // Apply FOV only if set for this position
                var fov = _cmd.GetFOVForPosition(position);
                if (fov.HasValue)
                {
                    ApplyFOV(fov.Value, position);
                    _appliedFOV = true;
                }
                
                // Apply Camera Angle only if set for this position
                var angle = _cmd.GetCameraAngleForPosition(position);
                if (angle.HasValue)
                {
                    ApplyCameraAngle(angle.Value, position);
                    _appliedCameraAngle = true;
                }
                
                // Apply Handedness only if set for this position
                var hand = _cmd.GetHandednessForPosition(position);
                if (!string.IsNullOrEmpty(hand))
                {
                    ApplyHandedness(hand, position);
                    _appliedHandedness = true;
                }

                // Apply Stick Sensitivity only if set for this position
                var stickSens = _cmd.GetStickSensitivityForPosition(position);
                if (stickSens.HasValue)
                {
                    ApplyStickSensitivity(stickSens.Value, position);
                    _appliedStickSens = true;
                }

                // Apply Look Sensitivity only if set for this position
                var lookSens = _cmd.GetLookSensitivityForPosition(position);
                if (lookSens.HasValue)
                {
                    ApplyLookSensitivity(lookSens.Value, position);
                    _appliedLookSens = true;
                }
                
                // Apply Chat Opacity only if set for this position
                var chatOpacity = _cmd.GetChatOpacityForPosition(position);
                if (chatOpacity.HasValue)
                {
                    ApplyChatOpacity(chatOpacity.Value, position);
                    _appliedChatOpacity = true;
                }

                // Apply Chat Scale only if set for this position
                var chatScale = _cmd.GetChatScaleForPosition(position);
                if (chatScale.HasValue)
                {
                    ApplyChatScale(chatScale.Value, position);
                    _appliedChatScale = true;
                }

                // Apply Minimap Opacity only if set for this position
                var minimapOpacity = _cmd.GetMinimapOpacityForPosition(position);
                if (minimapOpacity.HasValue)
                {
                    ApplyMinimapOpacity(minimapOpacity.Value, position);
                    _appliedMinimapOpacity = true;
                }

                // Apply Minimap Background Opacity only if set for this position
                var minimapBgOpacity = _cmd.GetMinimapBackgroundOpacityForPosition(position);
                if (minimapBgOpacity.HasValue)
                {
                    ApplyMinimapBackgroundOpacity(minimapBgOpacity.Value, position);
                    _appliedMinimapBgOpacity = true;
                }

                // Apply Minimap Horizontal Position only if set for this position
                var minimapHPos = _cmd.GetMinimapHorizontalPositionForPosition(position);
                if (minimapHPos.HasValue)
                {
                    ApplyMinimapHorizontalPosition(minimapHPos.Value, position);
                    _appliedMinimapHPos = true;
                }

                // Apply Minimap Vertical Position only if set for this position
                var minimapVPos = _cmd.GetMinimapVerticalPositionForPosition(position);
                if (minimapVPos.HasValue)
                {
                    ApplyMinimapVerticalPosition(minimapVPos.Value, position);
                    _appliedMinimapVPos = true;
                }

                // Apply Minimap Scale only if set for this position
                var minimapScale = _cmd.GetMinimapScaleForPosition(position);
                if (minimapScale.HasValue)
                {
                    ApplyMinimapScale(minimapScale.Value, position);
                    _appliedMinimapScale = true;
                }
                
                // A position override is meant to be RUNTIME-ONLY, but every SettingsManager.Update*
                // setter persists as a side effect - e.g. UpdateMinimapHorizontalPosition does
                // "MinimapHorizontalPosition = value; SaveManager.SetFloat("minimapHorizontalPosition", ...)".
                // So applying an override silently rewrote the player's own saved preference, and
                // anything that stopped us restoring (quitting the game while in an overridden
                // position, a crash, a missed role event) made the override permanent - the next
                // launch then read it back as the new "base".
                // Put the player's real values back on disk straight away: the live value stays
                // overridden, but what is SAVED is always what the player chose.
                PreserveSavedBaselines();

                Debug.Log($"[PPKB] Applied settings for {position}: FOV={_appliedFOV}, Angle={_appliedCameraAngle}, Hand={_appliedHandedness}, Stick={_appliedStickSens}, Look={_appliedLookSens}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply position settings: {ex.Message}");
            }
        }
        
        // Restore any settings that were overridden back to base (your preferred game settings)
        /// <summary>Re-write the player's own values into the save file for every setting we are
        /// currently overriding. The game's setters persist on each call, so without this an
        /// override leaks into the player's saved preferences permanently. Only the on-disk value
        /// is touched - the live (overridden) value is left alone.</summary>
        private void PreserveSavedBaselines()
        {
            try
            {
                if (_appliedFOV)               SaveManager.SetFloat("fov", _baseFOV);
                if (_appliedCameraAngle)       SaveManager.SetFloat("cameraAngle", _baseCameraAngle);
                if (_appliedStickSens)         SaveManager.SetFloat("globalStickSensitivity", _baseStickSens);
                if (_appliedLookSens)          SaveManager.SetFloat("lookSensitivity", _baseLookSens);
                if (_appliedChatOpacity)       SaveManager.SetFloat("chatOpacity", _baseChatOpacity);
                if (_appliedChatScale)         SaveManager.SetFloat("chatScale", _baseChatScale);
                if (_appliedMinimapOpacity)    SaveManager.SetFloat("minimapOpacity", _baseMinimapOpacity);
                if (_appliedMinimapBgOpacity)  SaveManager.SetFloat("minimapBackgroundOpacity", _baseMinimapBgOpacity);
                if (_appliedMinimapHPos)       SaveManager.SetFloat("minimapHorizontalPosition", _baseMinimapHPos);
                if (_appliedMinimapVPos)       SaveManager.SetFloat("minimapVerticalPosition", _baseMinimapVPos);
                if (_appliedMinimapScale)      SaveManager.SetFloat("minimapScale", _baseMinimapScale);

                // Handedness persists via SaveManager.SetEnum("handedness", ...). Its base is a
                // string here, so re-save it through the game's own setter path only if we can map
                // it back cleanly; otherwise leave it - restoring on position change still covers it.
                if (_appliedHandedness && !string.IsNullOrEmpty(_baseHandedness))
                    PreserveSavedHandedness(_baseHandedness);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to preserve saved baselines: {ex.Message}");
            }
        }

        // Typed on purpose: the enum is PlayerHandedness, and a reflection lookup by the wrong name
        // would just silently no-op instead of failing the build.
        private void PreserveSavedHandedness(string baseHandedness)
        {
            try
            {
                if (Enum.TryParse(baseHandedness, true, out PlayerHandedness val))
                    SaveManager.SetEnum("handedness", val);
                else
                    DebugLog($"[PPKB] PreserveSavedHandedness: unrecognised value '{baseHandedness}'");
            }
            catch (Exception ex) { DebugLog($"[PPKB] PreserveSavedHandedness error: {ex.Message}"); }
        }

        private void RestoreOverriddenSettings()
        {
            PositionKeys.Clear();
            try
            {
                if (_appliedFOV)
                {
                    ApplyFOV(_baseFOV, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored FOV to base: {_baseFOV}");
                }
                if (_appliedCameraAngle)
                {
                    ApplyCameraAngle(_baseCameraAngle, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored Camera Angle to base: {_baseCameraAngle}");
                }
                if (_appliedHandedness && !string.IsNullOrEmpty(_baseHandedness))
                {
                    ApplyHandedness(_baseHandedness, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored Handedness to base: {_baseHandedness}");
                }
                if (_appliedStickSens)
                {
                    ApplyStickSensitivity(_baseStickSens, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored Stick Sensitivity to base: {_baseStickSens}");
                }
                if (_appliedLookSens)
                {
                    ApplyLookSensitivity(_baseLookSens, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored Look Sensitivity to base: {_baseLookSens}");
                }
                if (_appliedChatOpacity)
                {
                    ApplyChatOpacity(_baseChatOpacity, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored Chat Opacity to base: {_baseChatOpacity}");
                }
                if (_appliedChatScale)
                {
                    ApplyChatScale(_baseChatScale, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored Chat Scale to base: {_baseChatScale}");
                }
                if (_appliedMinimapOpacity)
                {
                    ApplyMinimapOpacity(_baseMinimapOpacity, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored Minimap Opacity to base: {_baseMinimapOpacity}");
                }
                if (_appliedMinimapBgOpacity)
                {
                    ApplyMinimapBackgroundOpacity(_baseMinimapBgOpacity, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored Minimap BG Opacity to base: {_baseMinimapBgOpacity}");
                }
                if (_appliedMinimapHPos)
                {
                    ApplyMinimapHorizontalPosition(_baseMinimapHPos, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored Minimap Horizontal to base: {_baseMinimapHPos}");
                }
                if (_appliedMinimapVPos)
                {
                    ApplyMinimapVerticalPosition(_baseMinimapVPos, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored Minimap Vertical to base: {_baseMinimapVPos}");
                }
                if (_appliedMinimapScale)
                {
                    ApplyMinimapScale(_baseMinimapScale, HockeyPosition.None);
                    Debug.Log($"[PPKB] Restored Minimap Scale to base: {_baseMinimapScale}");
                }
                
                // Reset flags
                _appliedFOV = _appliedCameraAngle = _appliedHandedness = _appliedStickSens = _appliedLookSens = false;
                _appliedChatOpacity = _appliedChatScale = false;
                _appliedMinimapOpacity = _appliedMinimapBgOpacity = _appliedMinimapHPos = _appliedMinimapVPos = _appliedMinimapScale = false;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to restore settings: {ex.Message}");
            }
        }
        
        // Restore a specific setting to base value when deleted from UI while playing that position
        public void RestoreSettingToBase(HockeyPosition position, PositionSettingType settingType)
        {
            try
            {
                // Only restore if this position's settings are the live ones
                var currentPos = _lastAppliedPosition;
                if (currentPos != position)
                {
                    Debug.Log($"[PPKB] Not restoring {settingType} - not currently playing {position} (current: {currentPos})");
                    return;
                }
                
                Debug.Log($"[PPKB] Restoring {settingType} to base for {position}");
                
                switch (settingType)
                {
                    case PositionSettingType.FOV:
                        if (_appliedFOV) { ApplyFOV(_baseFOV, HockeyPosition.None); _appliedFOV = false; }
                        break;
                    case PositionSettingType.CameraAngle:
                        if (_appliedCameraAngle) { ApplyCameraAngle(_baseCameraAngle, HockeyPosition.None); _appliedCameraAngle = false; }
                        break;
                    case PositionSettingType.Handedness:
                        if (_appliedHandedness) { ApplyHandedness(_baseHandedness, HockeyPosition.None); _appliedHandedness = false; }
                        break;
                    case PositionSettingType.StickSensitivity:
                        if (_appliedStickSens) { ApplyStickSensitivity(_baseStickSens, HockeyPosition.None); _appliedStickSens = false; }
                        break;
                    case PositionSettingType.LookSensitivity:
                        if (_appliedLookSens) { ApplyLookSensitivity(_baseLookSens, HockeyPosition.None); _appliedLookSens = false; }
                        break;
                    case PositionSettingType.ChatOpacity:
                        if (_appliedChatOpacity) { ApplyChatOpacity(_baseChatOpacity, HockeyPosition.None); _appliedChatOpacity = false; }
                        break;
                    case PositionSettingType.ChatScale:
                        if (_appliedChatScale) { ApplyChatScale(_baseChatScale, HockeyPosition.None); _appliedChatScale = false; }
                        break;
                    case PositionSettingType.MinimapOpacity:
                        if (_appliedMinimapOpacity) { ApplyMinimapOpacity(_baseMinimapOpacity, HockeyPosition.None); _appliedMinimapOpacity = false; }
                        break;
                    case PositionSettingType.MinimapBackgroundOpacity:
                        if (_appliedMinimapBgOpacity) { ApplyMinimapBackgroundOpacity(_baseMinimapBgOpacity, HockeyPosition.None); _appliedMinimapBgOpacity = false; }
                        break;
                    case PositionSettingType.MinimapHorizontalPosition:
                        if (_appliedMinimapHPos) { ApplyMinimapHorizontalPosition(_baseMinimapHPos, HockeyPosition.None); _appliedMinimapHPos = false; }
                        break;
                    case PositionSettingType.MinimapVerticalPosition:
                        if (_appliedMinimapVPos) { ApplyMinimapVerticalPosition(_baseMinimapVPos, HockeyPosition.None); _appliedMinimapVPos = false; }
                        break;
                    case PositionSettingType.MinimapScale:
                        if (_appliedMinimapScale) { ApplyMinimapScale(_baseMinimapScale, HockeyPosition.None); _appliedMinimapScale = false; }
                        break;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to restore {settingType} to base: {ex.Message}");
            }
        }
        
        // Getters for current game settings - try PlayerPrefs first, then SettingsManager
        private float GetCurrentFOV()
        {
            try
            {
                // Try PlayerPrefs first (this has the user's saved preference)
                if (PlayerPrefs.HasKey("fov"))
                {
                    float prefsFov = PlayerPrefs.GetFloat("fov");
                    DebugLog($"[PPKB] Read FOV from PlayerPrefs: {prefsFov}");
                    if (prefsFov > 0) return prefsFov;
                }
                
                // Try SettingsManager
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                if (instance != null && tSettingsManager != null)
                {
                    var prop = tSettingsManager.GetProperty("Fov", BindingFlags.Static | BindingFlags.Public);
                    if (prop != null)
                    {
                        var val = prop.GetValue(null);
                        if (val != null) 
                        {
                            float fov = Convert.ToSingle(val);
                            DebugLog($"[PPKB] Read FOV from SettingsManager: {fov}");
                            return fov;
                        }
                    }
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[PPKB] GetCurrentFOV error: {ex.Message}"); }
            return 100f;
        }
        
        private float GetCurrentCameraAngle()
        {
            try
            {
                // Try PlayerPrefs first
                if (PlayerPrefs.HasKey("cameraAngle"))
                {
                    float prefsAngle = PlayerPrefs.GetFloat("cameraAngle");
                    DebugLog($"[PPKB] Read CameraAngle from PlayerPrefs: {prefsAngle}");
                    if (prefsAngle >= 0) return prefsAngle;
                }
                
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                if (instance != null && tSettingsManager != null)
                {
                    var prop = tSettingsManager.GetProperty("CameraAngle", BindingFlags.Static | BindingFlags.Public);
                    if (prop != null)
                    {
                        var val = prop.GetValue(null);
                        if (val != null) 
                        {
                            float angle = Convert.ToSingle(val);
                            DebugLog($"[PPKB] Read CameraAngle from SettingsManager: {angle}");
                            return angle;
                        }
                    }
                }
            }
            catch (Exception ex) { DebugLog($"[PPKB] GetCurrentCameraAngle error: {ex.Message}"); }
            return 30f;
        }
        
        private string GetCurrentHandedness()
        {
            try
            {
                // SettingsManager.Handedness is a PlayerHandedness enum (None/Left/Right). The game
                // persists it via SaveManager.SetEnum -> PlayerPrefs.SetInt, so reading
                // PlayerPrefs.GetString would always return "". (It became a property in B1572.)
                var current = SettingsManager.Handedness;
                if (current != PlayerHandedness.None)
                {
                    string hand = current.ToString();
                    DebugLog($"[PPKB] Read Handedness from SettingsManager: {hand}");
                    return hand;
                }
            }
            catch (Exception ex) { DebugLog($"[PPKB] GetCurrentHandedness error: {ex.Message}"); }
            return "Right";
        }
        
        private float GetCurrentStickSensitivity()
        {
            try
            {
                // Try PlayerPrefs first
                if (PlayerPrefs.HasKey("globalStickSensitivity"))
                {
                    float prefsSens = PlayerPrefs.GetFloat("globalStickSensitivity");
                    DebugLog($"[PPKB] Read StickSensitivity from PlayerPrefs: {prefsSens}");
                    if (prefsSens >= 0) return prefsSens;
                }
                
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                if (instance != null && tSettingsManager != null)
                {
                    var prop = tSettingsManager.GetProperty("GlobalStickSensitivity", BindingFlags.Static | BindingFlags.Public);
                    if (prop != null)
                    {
                        var val = prop.GetValue(null);
                        if (val != null) 
                        {
                            float sens = Convert.ToSingle(val);
                            DebugLog($"[PPKB] Read StickSensitivity from SettingsManager: {sens}");
                            return sens;
                        }
                    }
                }
            }
            catch (Exception ex) { DebugLog($"[PPKB] GetCurrentStickSensitivity error: {ex.Message}"); }
            return 0.2f;
        }
        
        private float GetCurrentLookSensitivity()
        {
            try
            {
                // Try PlayerPrefs first
                if (PlayerPrefs.HasKey("lookSensitivity"))
                {
                    float prefsSens = PlayerPrefs.GetFloat("lookSensitivity");
                    DebugLog($"[PPKB] Read LookSensitivity from PlayerPrefs: {prefsSens}");
                    if (prefsSens >= 0) return prefsSens;
                }
                
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                if (instance != null && tSettingsManager != null)
                {
                    var prop = tSettingsManager.GetProperty("LookSensitivity", BindingFlags.Static | BindingFlags.Public);
                    if (prop != null)
                    {
                        var val = prop.GetValue(null);
                        if (val != null) 
                        {
                            float sens = Convert.ToSingle(val);
                            DebugLog($"[PPKB] Read LookSensitivity from SettingsManager: {sens}");
                            return sens;
                        }
                    }
                }
            }
            catch (Exception ex) { DebugLog($"[PPKB] GetCurrentLookSensitivity error: {ex.Message}"); }
            return 0.2f;
        }
        
        private float GetCurrentChatOpacity()
        {
            try
            {
                if (PlayerPrefs.HasKey("chatOpacity"))
                    return PlayerPrefs.GetFloat("chatOpacity");
                    
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                if (instance != null && tSettingsManager != null)
                {
                    var prop = tSettingsManager.GetProperty("ChatOpacity", BindingFlags.Static | BindingFlags.Public);
                    if (prop != null)
                    {
                        var val = prop.GetValue(null);
                        if (val != null) return Convert.ToSingle(val);
                    }
                }
            }
            catch (Exception ex) { DebugLog($"[PPKB] GetCurrentChatOpacity error: {ex.Message}"); }
            return 1f;
        }
        
        private float GetCurrentChatScale()
        {
            try
            {
                if (PlayerPrefs.HasKey("chatScale"))
                    return PlayerPrefs.GetFloat("chatScale");
                    
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                if (instance != null && tSettingsManager != null)
                {
                    var prop = tSettingsManager.GetProperty("ChatScale", BindingFlags.Static | BindingFlags.Public);
                    if (prop != null)
                    {
                        var val = prop.GetValue(null);
                        if (val != null) return Convert.ToSingle(val);
                    }
                }
            }
            catch (Exception ex) { DebugLog($"[PPKB] GetCurrentChatScale error: {ex.Message}"); }
            return 1f;
        }
        
        private float GetCurrentMinimapOpacity()
        {
            try
            {
                if (PlayerPrefs.HasKey("minimapOpacity"))
                    return PlayerPrefs.GetFloat("minimapOpacity");
                    
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                if (instance != null && tSettingsManager != null)
                {
                    var prop = tSettingsManager.GetProperty("MinimapOpacity", BindingFlags.Static | BindingFlags.Public);
                    if (prop != null)
                    {
                        var val = prop.GetValue(null);
                        if (val != null) return Convert.ToSingle(val);
                    }
                }
            }
            catch (Exception ex) { DebugLog($"[PPKB] GetCurrentMinimapOpacity error: {ex.Message}"); }
            return 1f;
        }
        
        private float GetCurrentMinimapBackgroundOpacity()
        {
            try
            {
                if (PlayerPrefs.HasKey("minimapBackgroundOpacity"))
                    return PlayerPrefs.GetFloat("minimapBackgroundOpacity");
                    
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                if (instance != null && tSettingsManager != null)
                {
                    var prop = tSettingsManager.GetProperty("MinimapBackgroundOpacity", BindingFlags.Static | BindingFlags.Public);
                    if (prop != null)
                    {
                        var val = prop.GetValue(null);
                        if (val != null) return Convert.ToSingle(val);
                    }
                }
            }
            catch (Exception ex) { DebugLog($"[PPKB] GetCurrentMinimapBackgroundOpacity error: {ex.Message}"); }
            return 1f;
        }
        
        private float GetCurrentMinimapHorizontalPosition()
        {
            try
            {
                if (PlayerPrefs.HasKey("minimapHorizontalPosition"))
                    return PlayerPrefs.GetFloat("minimapHorizontalPosition");
                    
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                if (instance != null && tSettingsManager != null)
                {
                    var prop = tSettingsManager.GetProperty("MinimapHorizontalPosition", BindingFlags.Static | BindingFlags.Public);
                    if (prop != null)
                    {
                        var val = prop.GetValue(null);
                        if (val != null) return Convert.ToSingle(val);
                    }
                }
            }
            catch (Exception ex) { DebugLog($"[PPKB] GetCurrentMinimapHorizontalPosition error: {ex.Message}"); }
            return 100f;
        }

        private float GetCurrentMinimapVerticalPosition()
        {
            try
            {
                if (PlayerPrefs.HasKey("minimapVerticalPosition"))
                    return PlayerPrefs.GetFloat("minimapVerticalPosition");
                    
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                if (instance != null && tSettingsManager != null)
                {
                    var prop = tSettingsManager.GetProperty("MinimapVerticalPosition", BindingFlags.Static | BindingFlags.Public);
                    if (prop != null)
                    {
                        var val = prop.GetValue(null);
                        if (val != null) return Convert.ToSingle(val);
                    }
                }
            }
            catch (Exception ex) { DebugLog($"[PPKB] GetCurrentMinimapVerticalPosition error: {ex.Message}"); }
            return 0f;
        }
        
        private float GetCurrentMinimapScale()
        {
            try
            {
                if (PlayerPrefs.HasKey("minimapScale"))
                    return PlayerPrefs.GetFloat("minimapScale");
                    
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                if (instance != null && tSettingsManager != null)
                {
                    var prop = tSettingsManager.GetProperty("MinimapScale", BindingFlags.Static | BindingFlags.Public);
                    if (prop != null)
                    {
                        var val = prop.GetValue(null);
                        if (val != null) return Convert.ToSingle(val);
                    }
                }
            }
            catch (Exception ex) { DebugLog($"[PPKB] GetCurrentMinimapScale error: {ex.Message}"); }
            return 1f;
        }
        
        private void ApplyFOV(float targetFOV, HockeyPosition position)
        {
            try
            {
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                
                if (instance != null && tSettingsManager != null)
                {
                    // B1572: SettingsManager.UpdateFov is private; raise the same change-request
                    // event the settings screen does (applies, saves and re-broadcasts the value).
                    PoncePuck.Compat.Game.SetFov(targetFOV);
                    Debug.Log($"[PPKB] Applied FOV {targetFOV} for {position}");
                    return;
                }

                // Fallback: directly set camera FOV
                var mainCam = Camera.main;
                if (mainCam == null)
                {
                    var camGO = GameObject.FindGameObjectWithTag("MainCamera");
                    if (camGO != null) mainCam = camGO.GetComponent<Camera>();
                }
                
                if (mainCam != null && mainCam.fieldOfView != targetFOV)
                {
                    mainCam.fieldOfView = targetFOV;
                    Debug.Log($"[PPKB] Applied FOV {targetFOV} for {position} (direct camera)");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply FOV: {ex.Message}");
            }
        }
        
        private void ApplyCameraAngle(float angle, HockeyPosition position)
        {
            try
            {
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                
                if (instance != null && tSettingsManager != null)
                {
                    // B1572: SettingsManager.UpdateCameraAngle is private; raise the same change-request
                    // event the settings screen does (applies, saves and re-broadcasts the value).
                    PoncePuck.Compat.Game.SetCameraAngle(angle);
                    Debug.Log($"[PPKB] Applied camera angle {angle} for {position}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply camera angle: {ex.Message}");
            }
        }
        
        private void ApplyHandedness(string handedness, HockeyPosition position)
        {
            try
            {
                string normalized = handedness?.Trim() ?? "";
                bool wantLeft = normalized.StartsWith("L", StringComparison.OrdinalIgnoreCase);
                var value = wantLeft ? PlayerHandedness.Left : PlayerHandedness.Right;

                // B1572: SettingsManager.UpdateHandedness is private; raise the change-request event.
                PoncePuck.Compat.Game.SetHandedness(value);
                Debug.Log($"[PPKB] Applied handedness {value} for {position}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply handedness: {ex.Message}");
            }
        }

        private void ApplyStickSensitivity(float sensitivity, HockeyPosition position)
        {
            try
            {
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                
                if (instance != null && tSettingsManager != null)
                {
                    // B1572: SettingsManager.UpdateGlobalStickSensitivity is private; raise the same change-request
                    // event the settings screen does (applies, saves and re-broadcasts the value).
                    PoncePuck.Compat.Game.SetGlobalStickSensitivity(sensitivity);
                    Debug.Log($"[PPKB] Applied stick sensitivity {sensitivity} for {position}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply stick sensitivity: {ex.Message}");
            }
        }

        private void ApplyLookSensitivity(float sensitivity, HockeyPosition position)
        {
            try
            {
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                
                if (instance != null && tSettingsManager != null)
                {
                    // B1572: SettingsManager.UpdateLookSensitivity is private; raise the same change-request
                    // event the settings screen does (applies, saves and re-broadcasts the value).
                    PoncePuck.Compat.Game.SetLookSensitivity(sensitivity);
                    Debug.Log($"[PPKB] Applied look sensitivity {sensitivity} for {position}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply look sensitivity: {ex.Message}");
            }
        }

        private void ApplyChatOpacity(float opacity, HockeyPosition position)
        {
            try
            {
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                
                if (instance != null && tSettingsManager != null)
                {
                    // B1572: SettingsManager.UpdateChatOpacity is private; raise the same change-request
                    // event the settings screen does (applies, saves and re-broadcasts the value).
                    PoncePuck.Compat.Game.SetChatOpacity(opacity);
                    Debug.Log($"[PPKB] Applied chat opacity {opacity} for {position}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply chat opacity: {ex.Message}");
            }
        }

        private void ApplyChatScale(float scale, HockeyPosition position)
        {
            try
            {
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                
                if (instance != null && tSettingsManager != null)
                {
                    // B1572: SettingsManager.UpdateChatScale is private; raise the same change-request
                    // event the settings screen does (applies, saves and re-broadcasts the value).
                    PoncePuck.Compat.Game.SetChatScale(scale);
                    Debug.Log($"[PPKB] Applied chat scale {scale} for {position}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply chat scale: {ex.Message}");
            }
        }

        private void ApplyMinimapOpacity(float opacity, HockeyPosition position)
        {
            try
            {
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                
                if (instance != null && tSettingsManager != null)
                {
                    // B1572: SettingsManager.UpdateMinimapOpacity is private; raise the same change-request
                    // event the settings screen does (applies, saves and re-broadcasts the value).
                    PoncePuck.Compat.Game.SetMinimapOpacity(opacity);
                    Debug.Log($"[PPKB] Applied minimap opacity {opacity} for {position}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply minimap opacity: {ex.Message}");
            }
        }

        private void ApplyMinimapBackgroundOpacity(float opacity, HockeyPosition position)
        {
            try
            {
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                
                if (instance != null && tSettingsManager != null)
                {
                    // B1572: SettingsManager.UpdateMinimapBackgroundOpacity is private; raise the same change-request
                    // event the settings screen does (applies, saves and re-broadcasts the value).
                    PoncePuck.Compat.Game.SetMinimapBackgroundOpacity(opacity);
                    Debug.Log($"[PPKB] Applied minimap background opacity {opacity} for {position}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply minimap background opacity: {ex.Message}");
            }
        }

        private void ApplyMinimapHorizontalPosition(float position, HockeyPosition hockeyPosition)
        {
            try
            {
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                
                if (instance != null && tSettingsManager != null)
                {
                    // B1572: SettingsManager.UpdateMinimapHorizontalPosition is private; raise the same change-request
                    // event the settings screen does (applies, saves and re-broadcasts the value).
                    PoncePuck.Compat.Game.SetMinimapHorizontalPosition(position);
                    Debug.Log($"[PPKB] Applied minimap horizontal position {position} for {hockeyPosition}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply minimap horizontal position: {ex.Message}");
            }
        }

        private void ApplyMinimapVerticalPosition(float position, HockeyPosition hockeyPosition)
        {
            try
            {
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                
                if (instance != null && tSettingsManager != null)
                {
                    // B1572: SettingsManager.UpdateMinimapVerticalPosition is private; raise the same change-request
                    // event the settings screen does (applies, saves and re-broadcasts the value).
                    PoncePuck.Compat.Game.SetMinimapVerticalPosition(position);
                    Debug.Log($"[PPKB] Applied minimap vertical position {position} for {hockeyPosition}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply minimap vertical position: {ex.Message}");
            }
        }

        private void ApplyMinimapScale(float scale, HockeyPosition position)
        {
            try
            {
                var tSettingsManager = GetSettingsManagerType();
                var instance = GetSettingsManagerInstance(tSettingsManager);
                
                if (instance != null && tSettingsManager != null)
                {
                    // B1572: SettingsManager.UpdateMinimapScale is private; raise the same change-request
                    // event the settings screen does (applies, saves and re-broadcasts the value).
                    PoncePuck.Compat.Game.SetMinimapScale(scale);
                    Debug.Log($"[PPKB] Applied minimap scale {scale} for {position}");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[PPKB] Failed to apply minimap scale: {ex.Message}");
            }
        }
    }
}
