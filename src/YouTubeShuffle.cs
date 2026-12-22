// Shuffle for YouTube Music in a browser. Browsers don't offer shuffle to Windows (WindowsMedia has
// it for Spotify), so this presses the page's own Shuffle button, the way a screen reader would:
// through Windows UI Automation. The browser stays where it is and the game keeps the focus.
//
// It works while YouTube Music is the open tab of a window that isn't minimized (behind the game is
// fine, also covered completely); browsers take a page's buttons away otherwise. In a narrow window
// the page keeps Shuffle behind a "more" button, which only opens while some of it can be seen. The
// button is found by the page's own name for it, which is the same in every language.
//
// COM through vtables again, like WindowsMedia; slots from UIAutomationClient.h. Only when the
// button is pressed, on its own thread. No Unity types here, so it can be tested outside the game.
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace PoncePuck.Keybinds
{
    internal static class YouTubeShuffle
    {
        internal enum Outcome { None, Pressed, NoButton, Minimized, Narrow }

        private static int _busy;
        private static volatile int _outcome;

        /// <summary>How the last press went; None until it is known. Reading it clears it.</summary>
        public static Outcome TakeOutcome()
        {
            int outcome = _outcome;
            if (outcome != 0) _outcome = 0;
            return (Outcome)outcome;
        }

        /// <summary>Press Shuffle in the window YouTube Music is open in.</summary>
        public static void Press()
        {
            if (Interlocked.Exchange(ref _busy, 1) != 0) return;
            new Thread(() =>
            {
                bool com = CoInitializeEx(IntPtr.Zero, 0) >= 0;
                // And a second lock on it: while the game has the focus, it can stop others taking it.
                LockSetForegroundWindow(1);
                try { _outcome = (int)PressIn(FindWindow()); }
                catch { _outcome = (int)Outcome.NoButton; }
                finally
                {
                    LockSetForegroundWindow(2);
                    if (com) CoUninitialize();
                    Volatile.Write(ref _busy, 0);
                }
            }) { IsBackground = true, Name = "PlayerQoL YouTube shuffle" }.Start();
        }

        /// <summary>The browser window with YouTube Music as its open tab, or zero.</summary>
        /// <remarks>
        /// Never reads the title of one of the game's own windows. For a window of this process,
        /// GetWindowText asks the thread that owns it (the game's main thread) and waits for the
        /// answer, with no time limit. While the game closes that thread doesn't answer: it waits for
        /// this one to end, so the game hung on quit. Other processes' titles are read directly.
        /// </remarks>
        public static IntPtr FindWindow()
        {
            const int maxChars = 512;
            IntPtr found = IntPtr.Zero;
            IntPtr buffer = Marshal.AllocHGlobal(maxChars * 2);
            uint self = GetCurrentProcessId();
            try
            {
                int looked = 0;
                for (var window = GetTopWindow(IntPtr.Zero); window != IntPtr.Zero && looked++ < 5000; window = GetWindow(window, 2))   // the next one down
                {
                    if (!IsWindowVisible(window)) continue;
                    // A browser's (or its installed app's) window, not say a folder of that name.
                    // The class first: reading it never waits on the window's owner.
                    int length = GetClassName(window, buffer, maxChars);
                    string kind = length > 0 ? Marshal.PtrToStringUni(buffer, length) : string.Empty;
                    if (kind != "Chrome_WidgetWin_1" && kind != "MozillaWindowClass") continue;
                    uint owner;
                    GetWindowThreadProcessId(window, out owner);
                    if (owner == self) continue;   // a browser view inside the game (a mod's), see above
                    length = GetWindowText(window, buffer, maxChars);
                    if (length <= 0 || Marshal.PtrToStringUni(buffer, length).IndexOf("YouTube Music", StringComparison.Ordinal) < 0) continue;
                    if (!IsIconic(window)) return window;
                    found = window;     // minimized: only if there is no better one
                }
                return found;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        internal static Outcome PressIn(IntPtr window)
        {
            if (window == IntPtr.Zero) return Outcome.NoButton;
            if (IsIconic(window)) return Outcome.Minimized;
            IntPtr automation = IntPtr.Zero, root = IntPtr.Zero, isButton = IntPtr.Zero, walker = IntPtr.Zero;
            try
            {
                var clsid = new Guid("e22ad333-b25f-460c-83d0-0581107395c9");   // CUIAutomation8
                var iid = new Guid("34723aff-0c9d-49d0-9896-7ab52df8cd8a");     // IUIAutomation2, which goes on from IUIAutomation
                if (CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out automation) < 0) return Outcome.NoButton;
                // By default a press also gives its window the focus, which takes the player out of
                // the game. No press without this being off.
                if (Fn<SetIntFn>(automation, 59)(automation, 0) < 0) return Outcome.NoButton;   // AutoSetFocus
                if (Fn<FromHandleFn>(automation, 6)(automation, window, out root) < 0 || root == IntPtr.Zero) return Outcome.NoButton;
                isButton = Condition(automation, 30003, 50000);                                            // ControlType: button
                if (isButton == IntPtr.Zero || Fn<OutPtrFn>(automation, 16)(automation, out walker) < 0) return Outcome.NoButton;   // RawViewWalker

                // The first look makes the browser prepare the page for this, which takes it a moment.
                // In a narrow window Shuffle is behind a "more" button: open that, and close it after.
                bool opened = false;
                for (int tries = 0, after = 0; tries < 12; tries++)
                {
                    if (opened && ++after > 4) return Outcome.Narrow;
                    if (tries > 0) Thread.Sleep(300);
                    IntPtr buttons, more = IntPtr.Zero;
                    if (Fn<FindFn>(root, 6)(root, 4, isButton, out buttons) < 0 || buttons == IntPtr.Zero) continue;   // FindAll, descendants
                    try
                    {
                        int count;
                        Fn<OutIntFn>(buttons, 3)(buttons, out count);
                        for (int i = 0; i < count; i++)
                        {
                            IntPtr button;
                            if (Fn<ItemFn>(buttons, 4)(buttons, i, out button) < 0 || button == IntPtr.Zero) continue;
                            try
                            {
                                string around = PlayerBarPart(walker, button);
                                if (around == null) continue;
                                if (around.Contains(" shuffle ") && Invoke(button))
                                {
                                    if (more != IntPtr.Zero && opened) Invoke(more);
                                    return Outcome.Pressed;
                                }
                                if (more != IntPtr.Zero || !around.Contains(" expand-button ")) continue;
                                more = button;
                                button = IntPtr.Zero;   // kept, released below
                            }
                            finally { Release(button); }
                        }
                        if (more != IntPtr.Zero && !opened) opened = Invoke(more);
                    }
                    finally { Release(more); Release(buttons); }
                }
                return Outcome.NoButton;
            }
            finally { Release(walker); Release(isButton); Release(root); Release(automation); }
        }

        // A button of the player bar sits in an element with the page's own name for it ("shuffle").
        // Those names, or null for any other button.
        private static string PlayerBarPart(IntPtr walker, IntPtr button)
        {
            IntPtr around;
            if (Fn<ParentFn>(walker, 3)(walker, button, out around) < 0 || around == IntPtr.Zero) return null;
            try
            {
                IntPtr text;
                if (Fn<OutPtrFn>(around, 30)(around, out text) < 0 || text == IntPtr.Zero) return null;   // CurrentClassName
                string classes = " " + Marshal.PtrToStringBSTR(text) + " ";
                Marshal.FreeBSTR(text);
                return classes.Contains(" ytmusic-player-bar ") ? classes : null;
            }
            finally { Release(around); }
        }

        private static bool Invoke(IntPtr button)
        {
            IntPtr pattern;
            if (Fn<ItemFn>(button, 16)(button, 10000, out pattern) < 0 || pattern == IntPtr.Zero) return false;   // GetCurrentPattern: Invoke
            try
            {
                var iid = new Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059");   // IUIAutomationInvokePattern
                IntPtr invoke;
                if (Fn<QueryInterfaceFn>(pattern, 0)(pattern, ref iid, out invoke) < 0 || invoke == IntPtr.Zero) return false;
                bool pressed = Fn<NoArgFn>(invoke, 3)(invoke) >= 0;
                Release(invoke);
                return pressed;
            }
            finally { Release(pattern); }
        }

        // CreatePropertyCondition takes its value as a VARIANT by value, which 64-bit Windows passes as
        // a pointer to one.
        private static IntPtr Condition(IntPtr automation, int property, int number)
        {
            IntPtr variant = Marshal.AllocHGlobal(24), condition;
            try
            {
                for (int i = 0; i < 24; i += 8) Marshal.WriteInt64(variant, i, 0);
                Marshal.WriteInt16(variant, 0, 3);           // VT_I4
                Marshal.WriteInt32(variant, 8, number);
                return Fn<ConditionFn>(automation, 23)(automation, property, variant, out condition) >= 0 ? condition : IntPtr.Zero;
            }
            finally { Marshal.FreeHGlobal(variant); }
        }

        // ------------------------------------------------------------------ plumbing

        private static T Fn<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fn, typeof(T)) as T;
        }

        private static void Release(IntPtr obj)
        {
            if (obj != IntPtr.Zero) Fn<NoArgFn>(obj, 2)(obj);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int NoArgFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryInterfaceFn(IntPtr self, ref Guid iid, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FromHandleFn(IntPtr self, IntPtr window, out IntPtr element);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ConditionFn(IntPtr self, int property, IntPtr variant, out IntPtr condition);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FindFn(IntPtr self, int scope, IntPtr condition, out IntPtr elements);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ItemFn(IntPtr self, int which, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ParentFn(IntPtr self, IntPtr element, out IntPtr parent);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutPtrFn(IntPtr self, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetIntFn(IntPtr self, int value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutIntFn(IntPtr self, out int result);

        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, int coInit);
        [DllImport("ole32.dll")] private static extern void CoUninitialize();
        [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int context, ref Guid iid, out IntPtr result);
        [DllImport("user32.dll")] private static extern bool LockSetForegroundWindow(int how);   // 1 lock, 2 unlock
        [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr parent);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, int which);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll", EntryPoint = "GetWindowTextW")] private static extern int GetWindowText(IntPtr window, IntPtr buffer, int max);
        [DllImport("user32.dll", EntryPoint = "GetClassNameW")] private static extern int GetClassName(IntPtr window, IntPtr buffer, int max);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
    }
}
