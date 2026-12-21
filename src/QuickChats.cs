// Your own quick chats: one more page in the game's quick chat box, with the messages from the
// COMMANDS tab. Its key opens it, 1 to 5 send, as on the game's pages; with more than five messages
// the key goes on to the next five.
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;
using Game = PoncePuck.Compat.Game;

namespace PoncePuck.Keybinds
{
    internal static class QuickChats
    {
        internal struct Entry
        {
            public bool Team;
            public string Text;
        }

        public const int PerPage = 5;              // the game has five quick chat keys
        // The box shows one of the game's categories; this one is none of them.
        private const QuickChatCategory Mine = (QuickChatCategory)1000;

        private static readonly FieldInfo _timeout = AccessTools.Field(typeof(ChatManager), "quickChatTimeout");
        private static readonly FieldInfo _title = AccessTools.Field(typeof(UIChat), "quickChatCategoryLabel");

        private static List<Entry> _entries = new List<Entry>();
        private static int _page;
        private static bool _ready;

        // ------------------------------------------------------------------ saved as "TEAM|man on!"

        public static void Set(List<string> saved)
        {
            Close();
            _entries = Parse(saved);
        }

        public static List<Entry> Parse(List<string> saved)
        {
            var entries = new List<Entry>();
            foreach (string line in saved)
            {
                if (string.IsNullOrEmpty(line)) continue;
                int bar = line.IndexOf('|');
                string text = line.Substring(bar + 1).Trim();
                bool team = bar > 0 && string.Equals(line.Substring(0, bar), "TEAM", StringComparison.OrdinalIgnoreCase);
                if (text.Length > 0) entries.Add(new Entry { Team = team, Text = text });
            }
            return entries;
        }

        public static string Format(bool team, string text)
        {
            return (team ? "TEAM|" : "ALL|") + text;
        }

        // ------------------------------------------------------------------ in the game

        public static void Patch(Harmony h)
        {
            try
            {
                var choose = AccessTools.Method(typeof(ChatManager), "Client_QuickChatAction", new[] { typeof(int) });
                var render = AccessTools.Method(typeof(UIChat), "RenderQuickChat");
                if (choose == null || render == null || _timeout == null || _title == null) throw new MissingMemberException("quick chat");
                h.Patch(choose, prefix: new HarmonyMethod(typeof(QuickChats), nameof(Choose_Prefix)));
                h.Patch(render, postfix: new HarmonyMethod(typeof(QuickChats), nameof(Render_Postfix)));
                _ready = true;
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Quick chats patch failed: " + e.Message); }
        }

        private static bool IsOpen
        {
            get { return ChatRegistry.OpenQuickChatCategory == Mine; }
        }

        private static int Pages
        {
            get { return (_entries.Count + PerPage - 1) / PerPage; }
        }

        /// <summary>Its key: open it, then the next page, then close it.</summary>
        public static void Press()
        {
            var manager = Game.ChatManager;
            if (!_ready || manager == null || !InputUtils.IsGameplayInputAllowed()) return;
            if (_entries.Count == 0)
            {
                KeybindRunner.Instance?.SafeEcho("You have no quick chats yet. Add some in the COMMANDS tab of PLAYER QOL.");
                return;
            }
            _page = IsOpen ? _page + 1 : 0;
            if (_page >= Pages) { Close(); return; }

            var shown = new List<QuickChat>();
            for (int i = _page * PerPage; i < _entries.Count && shown.Count < PerPage; i++)
                shown.Add(new QuickChat
                {
                    IsTeamChat = _entries[i].Team,
                    Content = (_entries[i].Team ? "[TEAM] " : string.Empty) + StringUtils.EscapeRichText(_entries[i].Text)
                });
            var page = shown.ToArray();
            ChatRegistry.OpenQuickChat(Mine, page);
            EventManager.Trigger(new QuickChatEnabled(Mine, page));
            // The game's own timer, so that one still running for another page doesn't close this one.
            (_timeout.GetValue(manager) as Debouncer)?.Run(Close);
        }

        public static void Close()
        {
            if (IsOpen) EventManager.Trigger<QuickChatCancelRequested>();
        }

        // 1 to 5. The game would look for its own category.
        private static bool Choose_Prefix(int index)
        {
            if (!IsOpen) return true;
            try
            {
                int at = _page * PerPage + index;
                if (!InputUtils.IsGameplayInputAllowed() || index < 0 || index >= PerPage || at >= _entries.Count) return false;
                var entry = _entries[at];
                Close();
                // As if typed, so a command works as well.
                Game.SendChat(entry.Text, entry.Team);
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Quick chat failed: " + e.Message); }
            return false;
        }

        private static void Render_Postfix(UIChat __instance)
        {
            if (!IsOpen) return;
            var title = _title.GetValue(__instance) as Label;
            if (title != null) title.text = Pages > 1 ? "MY QUICK CHATS " + (_page + 1) + "/" + Pages : "MY QUICK CHATS";
        }
    }
}
