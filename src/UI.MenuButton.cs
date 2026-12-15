// "PLAYER QOL" button in the game's main menu and pause menu. Clicking it opens the panel.
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.UIElements; // Q<T>() extension
using UITK = UnityEngine.UIElements;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        private const string MenuButtonName = "PLAYER_QOL_PPKB";
        private const string MenuButtonText = "PLAYER QOL";
        private const float MenuButtonCheckInterval = 0.5f;

        // Both menus keep their button stack as the parent of a private "settingsButton".
        private static readonly FieldInfo _fiMainSettingsButton =
            typeof(UIMainMenu).GetField("settingsButton", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo _fiPauseSettingsButton =
            typeof(UIPauseMenu).GetField("settingsButton", BindingFlags.Instance | BindingFlags.NonPublic);

        private UITK.Button _mainMenuQolButton;
        private UITK.Button _pauseMenuQolButton;
        private float _nextMenuButtonCheck;

        // Called from Update. UIManager builds the menus on its own schedule (and rebuilds them
        // with the root), so keep checking that our button is still in each stack.
        private void EnsureMenuButtons()
        {
            if (Time.unscaledTime < _nextMenuButtonCheck) return;
            _nextMenuButtonCheck = Time.unscaledTime + MenuButtonCheckInterval;

            try
            {
                var root = DocRoot;
                if (root != null && root != _lastRoot) TryHookNavMenus();

                EnsureMenuButton(PoncePuck.Compat.Game.MainMenu, _fiMainSettingsButton, ref _mainMenuQolButton);
                EnsureMenuButton(PoncePuck.Compat.Game.PauseMenu, _fiPauseSettingsButton, ref _pauseMenuQolButton);
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        // Keep our button directly above the menu's SETTINGS button.
        private void EnsureMenuButton(object menu, FieldInfo settingsButtonField, ref UITK.Button button)
        {
            if (menu == null || settingsButtonField == null) return;
            var settingsButton = settingsButtonField.GetValue(menu) as UITK.Button;
            var stack = settingsButton?.parent;
            if (stack == null) return;

            if (button != null && button.parent == stack)
            {
                // Already there: just make sure nothing has moved in between.
                if (stack.IndexOf(button) != stack.IndexOf(settingsButton) - 1)
                    button.PlaceBehind(settingsButton);
                return;
            }

            button?.RemoveFromHierarchy();
            // A button left behind by an earlier load of the mod would call into a destroyed runner.
            stack.Q<UITK.Button>(MenuButtonName)?.RemoveFromHierarchy();

            button = CreateMenuButton(settingsButton);
            stack.Insert(stack.IndexOf(settingsButton), button);
            Debug.Log("[PPKB] Added PLAYER QOL button to " + menu.GetType().Name);
        }

        // A plain Button with the menu buttons' classes ("button"): the game's theme gives it their
        // look, hover and spacing, the same as SETTINGS next to it.
        private UITK.Button CreateMenuButton(UITK.Button reference)
        {
            var b = new UITK.Button(OpenPPKBPanel) { text = MenuButtonText, name = MenuButtonName };
            CopyClasses(reference, b);
            return b;
        }

        // While the panel is open, hide the whole main / pause menu (ours included) so its buttons
        // don't show around the panel. The game re-shows menu buttons on every repaint by setting
        // style.display (SERVER BROWSER, the SELECT TEAM / POSITION group, ...), so hide the menu
        // with style.visibility instead, which the game never sets, and clear it again on close.
        private void HideMenuButtons(bool hide)
        {
            if (!hide)
            {
                foreach (var m in _hiddenMenuButtons)
                    if (m != null) m.style.visibility = UITK.StyleKeyword.Null;
                _hiddenMenuButtons.Clear();
                return;
            }

            HideMenu(PoncePuck.Compat.Game.MainMenu, _fiMainSettingsButton, "MainMenu", _hiddenMenuButtons);
            HideMenu(PoncePuck.Compat.Game.PauseMenu, _fiPauseSettingsButton, "PauseMenu", _hiddenMenuButtons);
        }

        // The menu's container is the ancestor of its SETTINGS button named "MainMenu" / "PauseMenu";
        // fall back to the button's own stack if the layout ever changes.
        private static void HideMenu(object menu, FieldInfo settingsButtonField, string containerName, List<UITK.VisualElement> hidden)
        {
            if (menu == null || settingsButtonField == null) return;
            var button = settingsButtonField.GetValue(menu) as UITK.VisualElement;
            if (button == null) return;

            UITK.VisualElement container = null;
            for (var p = button.parent; p != null; p = p.parent)
                if (p.name == containerName) { container = p; break; }
            if (container == null) container = button.parent;
            if (container == null || hidden.Contains(container)) return;

            container.style.visibility = UITK.Visibility.Hidden;
            hidden.Add(container);
        }

        private void RemoveMenuButtons()
        {
            HideMenuButtons(false);
            _mainMenuQolButton?.RemoveFromHierarchy();
            _pauseMenuQolButton?.RemoveFromHierarchy();
            _mainMenuQolButton = null;
            _pauseMenuQolButton = null;
        }
    }
}
