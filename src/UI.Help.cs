// KeybindRunner.UI.Settings.cs
using System;
using UnityEngine;
using UITK = UnityEngine.UIElements;
using UnityEngine.UIElements;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        // ---------- helpers ----------

        // Dark-gray pill button with white text and white-on-black hover. Used for dialog
        // buttons elsewhere, and as the fallback when the game's own button template is missing.
        internal static void StyleConfigButton(UITK.Button button)
        {
            if (button == null) return;
            button.style.backgroundColor = new StyleColor(new Color(0.25f, 0.25f, 0.25f));
            button.style.color = Color.white;
            button.style.unityTextAlign = TextAnchor.MiddleCenter;
            button.style.fontSize = 16;
            button.style.paddingTop = 6;
            button.style.paddingBottom = 6;
            button.style.paddingLeft = 14;
            button.style.paddingRight = 14;
            button.style.borderTopWidth = 0;
            button.style.borderBottomWidth = 0;
            button.style.borderLeftWidth = 0;
            button.style.borderRightWidth = 0;
            button.RegisterCallback<UITK.MouseEnterEvent>(_ =>
            {
                button.style.backgroundColor = Color.white;
                button.style.color = Color.black;
            });
            button.RegisterCallback<UITK.MouseLeaveEvent>(_ =>
            {
                button.style.backgroundColor = new StyleColor(new Color(0.25f, 0.25f, 0.25f));
                button.style.color = Color.white;
            });
        }

        // SETTINGS tab, laid out like the game's SETTINGS window: a heading per group and one
        // game checkbox row (ToggleInput) per option.
        private void ShowSettingsTab()
        {
            if (_settingsSectionVE == null) _settingsSectionVE = new UITK.VisualElement();
            _settingsSectionVE.Clear();
                            _settingsSectionVE.Add(GameUI.Section("GENERAL",
                GameUI.ToggleInput("LIVE LOGGING", _cmd.enableLiveLogging, on =>
                {
                    _cmd.enableLiveLogging = on;
                    Debug.Log($"[Settings] Live logging {(on ? "enabled" : "disabled")}");
                })));
            _settingsSectionVE.Add(GameUI.Section("ADMIN",
                GameUI.ToggleInput("ENABLE MUTEMOD COMMANDS", _cmd.enableAdminSettings, enabled =>
                {
                    _cmd.enableAdminSettings = enabled;
                    SetAdminEnabled(enabled);
                })));
            _settingsSectionVE.Add(GameUI.Note("Mutemod commands only work if the mutemod is on the server. Admin commands are available in the scoreboard player right-click menu."));
            _settingsSectionVE.Add(GameUI.Section("DEBUG",
                GameUI.ToggleInput("DEBUG LOGGING", _cmd.enableDebugLogging, on =>
                {
                    _cmd.enableDebugLogging = on;
                    SaveConfigsAndRefresh();
                })));
        }

        private void SetAdminEnabled(bool enabled)
        {
            // Admin panel automatically works when toggle is on - it checks KeybindRunner.AdminModeEnabled
            Debug.Log($"[KeybindRunner] Admin mode {(enabled ? "enabled" : "disabled")} - right-click scoreboard players to use admin menu");
        }
    }
}
