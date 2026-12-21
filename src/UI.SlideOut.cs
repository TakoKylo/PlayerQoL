using System;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;
using PUI = global::UI;

namespace PoncePuck.Keybinds
{
    /// <summary>
    /// The window that slides out from under the PLAYER QOL window for the details of a picked row
    /// (PLAYERS and MUSIC), placed like the game's MATCH DETAILS: the theme gives
    /// "#MatchHistoryView #MatchDetailsSlot" position absolute, left 664px, top 50%, translate
    /// 0 -50%, width 768px, height 896px, and the window fills the slot. The slot keeps the
    /// centring translate; the window gets the slide, like the game's.
    /// </summary>
    internal sealed class SlideOutWindow
    {
        /// <summary>Goes into the panel's layer, before the list window so it slides from under it.</summary>
        public readonly UITK.VisualElement Slot;
        public readonly PUI.Window Window;
        /// <summary>The scrolling content.</summary>
        public readonly UITK.VisualElement Content;

        private readonly UITransitionPlayer _fx;
        private readonly SlideFadeTransition _slide;
        private readonly Func<UITK.VisualElement> _listWindow;
        private string _shown;

        public SlideOutWindow(string name, Func<UITK.VisualElement> listWindow, Action onClose)
        {
            _listWindow = listWindow;
            Slot = new UITK.VisualElement { name = name + "Slot", pickingMode = PickingMode.Ignore };
            Slot.style.position = Position.Absolute;
            Slot.style.left = 664;
            Slot.style.top = new Length(50, LengthUnit.Percent);
            Slot.style.translate = new Translate(new Length(0), new Length(-50, LengthUnit.Percent), 0f);
            Slot.style.width = 768;
            Slot.style.height = 896;

            Window = new PUI.Window { name = name };
            Window.Closable = true;
            Window.CloseClicked += onClose;
            Window.style.width = new Length(100, LengthUnit.Percent);
            Window.style.height = new Length(100, LengthUnit.Percent);
            Slot.Add(Window);

            var content = new UITK.VisualElement { name = "Content" };
            content.style.minHeight = 0;
            Window.Add(content);

            var scroll = new UITK.ScrollView(ScrollViewMode.Vertical)
            {
                horizontalScrollerVisibility = ScrollerVisibility.Hidden,
                verticalScrollerVisibility = ScrollerVisibility.Auto
            };
            scroll.style.flexGrow = 1;
            content.Add(scroll);

            Content = new UITK.VisualElement { name = name + "List" };
            Content.style.flexDirection = FlexDirection.Column;
            scroll.Add(Content);

            _fx = new UITransitionPlayer(Window);
            _slide = new SlideFadeTransition(HiddenOffset);
            _fx.HideAtOnce();
        }

        /// <summary>What it shows, as given to Show; null while it is closed.</summary>
        public string Shown { get { return _shown; } }

        /// <summary>Slide out, or slide again when it now shows something else.</summary>
        public void Show(string key)
        {
            if (_shown == null) _fx.Show(_slide);
            else if (_shown != key) _fx.Replay(_slide);
            _shown = key;
        }

        public void Hide()
        {
            if (_shown != null) _fx.Hide(_slide);
            _shown = null;
        }

        /// <summary>Close without the slide (another tab, the panel closed).</summary>
        public void HideAtOnce()
        {
            _fx.HideAtOnce();
            _shown = null;
        }

        // Same as the game: hidden, it sits right-aligned under the list window.
        private Vector2 HiddenOffset()
        {
            var list = _listWindow();
            if (list == null) return new Vector2(-48f, 0f);
            float dx = list.worldBound.xMax - Slot.worldBound.xMax;
            return float.IsNaN(dx) ? new Vector2(-48f, 0f) : new Vector2(dx, 0f);
        }
    }
}
