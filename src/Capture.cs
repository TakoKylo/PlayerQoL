// Chord capture: the game's key-rebind popup, driven by our chord routine
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;
using PUI = global::UI;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        private Action<string> _onChordCaptured;
        private bool _isCapturing;
        private bool _panelHiddenForCapture;

        // ---------------- the game's key-rebind popup ----------------
        //
        // The game asks for a key in a popup (UIPopups with its "keyBindRebind" template: prompt,
        // keycaps, confirm bar and "Press ESC to cancel"). UIPopups.ShowPopup / HidePopup are
        // private, so they are reached by reflection; the content is our own BasePopupContent over
        // the game's template, fed by the chord routine below instead of the game's rebinder.

        private const string CapturePopupName = "ppkbChordCapture";
        private const BindingFlags PopupFlags = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly MethodInfo ShowPopupMethod = typeof(UIPopups).GetMethod("ShowPopup", PopupFlags);
        private static readonly MethodInfo HidePopupMethod = typeof(UIPopups).GetMethod("HidePopup", PopupFlags);
        private static readonly FieldInfo RebindAssetField = typeof(UIPopups).GetField("keyBindRebindContentAsset", PopupFlags);

        private ChordCapturePopup _capturePopup;

        private sealed class ChordCapturePopup : BasePopupContent
        {
            private UITK.Label _prompt;
            private PUI.ControlText _keys;

            public ChordCapturePopup(UITK.VisualTreeAsset asset) : base(asset) { }

            public override void Initialize()
            {
                base.Initialize();
                _prompt = VisualElement.Q<UITK.Label>("PromptLabel");
                _keys = VisualElement.Q<PUI.ControlText>("KeysText");
                // The game's bar counts down a timed confirm; ours confirms on release.
                var bar = VisualElement.Q("ConfirmBar");
                if (bar != null) bar.style.display = DisplayStyle.None;
                Show("Press a key or a key combination", null);
            }

            /// <summary>Prompt line, and the keys held so far as ControlText markup (null hides them).</summary>
            public void Show(string prompt, string keys)
            {
                if (_prompt != null) _prompt.text = prompt;
                if (_keys != null)
                {
                    _keys.Text = keys ?? "";
                    _keys.style.display = string.IsNullOrEmpty(keys) ? DisplayStyle.None : DisplayStyle.Flex;
                }
            }
        }

        private bool ShowCapturePopup(string title)
        {
            try
            {
                var popups = PoncePuck.Compat.Game.View<UIPopups>();
                var asset = popups != null && RebindAssetField != null
                    ? RebindAssetField.GetValue(popups) as UITK.VisualTreeAsset : null;
                if (asset == null || ShowPopupMethod == null) return false;

                HideCapturePopup();
                _capturePopup = new ChordCapturePopup(asset);
                // ShowPopup(name, title, content, showOkButton, showCloseButton, data, showBackdrop, showSpinner, showDontShowAgain)
                ShowPopupMethod.Invoke(popups, new object[] { CapturePopupName, title, _capturePopup, false, false, null, false, false, false });
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[PPKB] Could not open the game's rebind popup: " + (e.InnerException ?? e).Message);
                _capturePopup = null;
                return false;
            }
        }

        private void HideCapturePopup()
        {
            _capturePopup = null;
            try
            {
                var popups = PoncePuck.Compat.Game.View<UIPopups>();
                if (popups != null && HidePopupMethod != null)
                    HidePopupMethod.Invoke(popups, new object[] { CapturePopupName });
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Could not close the rebind popup: " + (e.InnerException ?? e).Message); }
        }

        /// <summary>A chord spec ("Ctrl+K") as ControlText markup, so the game draws it as keycaps / mouse glyphs.</summary>
        private static string ChordGlyphText(string spec)
        {
            KeyChord kc;
            return TryParseChord(spec, out kc) ? ChordGlyphText(kc) : (spec ?? "");
        }

        private static string ChordGlyphText(KeyChord kc)
        {
            var paths = new List<string>();
            if (kc.Ctrl) paths.Add("<Keyboard>/ctrl");
            if (kc.Shift) paths.Add("<Keyboard>/shift");
            if (kc.Alt) paths.Add("<Keyboard>/alt");
            if (kc.Keys != null)
            {
                foreach (var k in kc.Keys)
                {
                    string path;
                    if (TryGetInputPath(k, out path)) paths.Add(path);
                }
            }
            return PUI.ControlText.FormatControls(paths);
        }

        // ---------------- capture ----------------

        private void StartChordCapture(string title, Action<string> onCaptured)
        {
            if (!ShowCapturePopup(title))
            {
                Debug.LogWarning("[PPKB] Rebind popup is not available; aborting bind capture.");
                return;
            }

            _onChordCaptured = onCaptured;
            _isCapturing = true;
            HidePanelDuringCapture(true);
            ForceCleanupUI();
            // Note: menu buttons are already hidden while the panel is open
            StartCoroutine(CaptureChordRoutine());
        }

        private void CancelChordCapture()
        {
            _isCapturing = false;
            HideCapturePopup();
            HidePanelDuringCapture(false); // Restore panel visibility
            _onChordCaptured = null;

            // Keep the panel state active - don't call ForceCleanupUI()
            // Ensure cursor stays visible and mouse active (the panel is coming back)
            PoncePuck.Compat.MouseCapture.Hold(PanelCaptureToken);
        }

        private static bool IsModifier(KeyCode k) =>
            k == KeyCode.LeftShift || k == KeyCode.RightShift ||
            k == KeyCode.LeftControl || k == KeyCode.RightControl ||
            k == KeyCode.LeftAlt || k == KeyCode.RightAlt;

        private static IEnumerable<KeyCode> AllBindableKeys()
        {
            foreach (KeyCode k in Enum.GetValues(typeof(KeyCode)))
                if (IsAllowedKey(k)) yield return k;
        }

        private KeyChord SnapshotChord()
        {
            bool ctrl = (UnityEngine.InputSystem.Keyboard.current?.leftCtrlKey?.isPressed ?? false) || (UnityEngine.InputSystem.Keyboard.current?.rightCtrlKey?.isPressed ?? false);
            bool shift = (UnityEngine.InputSystem.Keyboard.current?.leftShiftKey?.isPressed ?? false) || (UnityEngine.InputSystem.Keyboard.current?.rightShiftKey?.isPressed ?? false);
            bool alt = (UnityEngine.InputSystem.Keyboard.current?.leftAltKey?.isPressed ?? false) || (UnityEngine.InputSystem.Keyboard.current?.rightAltKey?.isPressed ?? false);

            var keys = new List<KeyCode>();
            foreach (var k in AllBindableKeys())
            {
                if (IsModifier(k)) continue;
                if (IsKeyDown(k)) keys.Add(k);
            }
            keys.Sort((a, b) => a.CompareTo(b));
            return new KeyChord { Keys = keys.ToArray(), Ctrl = ctrl, Shift = shift, Alt = alt };
        }

        private IEnumerator CaptureChordRoutine()
        {
            // Keep the mouse free while capturing (released by Update once neither the panel nor
            // a capture is showing).
            PoncePuck.Compat.MouseCapture.Hold(PanelCaptureToken);

            var kb = UnityEngine.InputSystem.Keyboard.current;
            var mouse = UnityEngine.InputSystem.Mouse.current;

            float startTimeout = Time.unscaledTime + 5f;
            bool started = false;
            float windowEnd = 2f;

            KeyChord best = default;
            int bestWeight = -1;
            float lastBestAt = 0f;

            bool HasAnyInputDown() =>
                (kb != null && kb.anyKey.isPressed) ||
                (mouse != null && (
                    mouse.leftButton.isPressed || mouse.rightButton.isPressed || mouse.middleButton.isPressed ||
                    (mouse.forwardButton?.isPressed ?? false) || (mouse.backButton?.isPressed ?? false)));

            int Weight(KeyChord kc)
            {
                int w = (kc.Keys?.Length ?? 0);
                if (kc.Ctrl) w++;
                if (kc.Shift) w++;
                if (kc.Alt) w++;
                return w;
            }

            while (_isCapturing && Time.unscaledTime < startTimeout)
            {
                if (kb?.escapeKey?.wasPressedThisFrame ?? false) { CancelChordCapture(); yield break; }

                if (!started)
                {
                    if ((kb?.anyKey.wasPressedThisFrame ?? false) ||
                        (mouse?.leftButton.wasPressedThisFrame ?? false) ||
                        (mouse?.rightButton.wasPressedThisFrame ?? false) ||
                        (mouse?.middleButton.wasPressedThisFrame ?? false) ||
                        (mouse?.forwardButton?.wasPressedThisFrame ?? false) == true ||
                        (mouse?.backButton?.wasPressedThisFrame ?? false) == true)
                    {
                        started = true;
                        windowEnd = Time.unscaledTime + 1.0f;
                    }
                }
                else
                {
                    var kc = SnapshotChord();
                    bool any = (kc.Keys?.Length ?? 0) > 0 || kc.Ctrl || kc.Shift || kc.Alt;
                    if (any)
                    {
                        int w = Weight(kc);
                        if (w > bestWeight)
                        {
                            best = kc; bestWeight = w; lastBestAt = Time.unscaledTime;
                            _capturePopup?.Show("Release to confirm, or add another key", ChordGlyphText(kc));
                        }
                    }

                    bool allReleased = !HasAnyInputDown();

                    if (bestWeight >= 0 && (allReleased || Time.unscaledTime >= windowEnd || Time.unscaledTime - lastBestAt > 0.15f))
                    {
                        _onChordCaptured?.Invoke(best.ToString());
                        _isCapturing = false;
                        HideCapturePopup();
                        HidePanelDuringCapture(false);
                        yield break;
                    }
                }

                yield return null;
            }

            CancelChordCapture();
        }

        private void HidePanelDuringCapture(bool hide)
        {
            if (_ppkbPanel == null) return;

            if (hide)
            {
                _panelHiddenForCapture = (_ppkbPanel.style.display == UITK.DisplayStyle.Flex);
                _ppkbPanel.style.display = UITK.DisplayStyle.None;

                if (_ppkbBackdrop != null) _ppkbBackdrop.style.display = UITK.DisplayStyle.Flex;
            }
            else
            {
                if (_panelHiddenForCapture)
                {
                    _ppkbPanel.style.display = UITK.DisplayStyle.Flex;
                    _panelHiddenForCapture = false;
                }
            }
        }

        private void ForceCleanupUI()
        {
            var root = _blockScope ?? GetAttachRoot(DocRoot ?? _lastRoot);
            if (root == null) return;

            if (_ppkbBackdrop != null) _ppkbBackdrop.style.display = UITK.DisplayStyle.None;

            // ensure pickability is restored
            MaskSiblingsForClicks(root, false);
            // Note: menu buttons are restored by ClosePPKBPanel / FullClosePPKBPanel
        }
    }
}
