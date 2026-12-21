// The commands the server you are on lists in its /help reply, for COMMAND LIST and the list in chat.
// Read whenever a /help is sent, typed or not, and forgotten when you leave.
using System;
using System.Collections.Generic;
using UnityEngine;
using Game = PoncePuck.Compat.Game;

namespace PoncePuck.Keybinds
{
    internal static class ServerCommands
    {
        private const float AnswerTime = 5f;
        private const int Most = 200;

        private static readonly List<KnownCommand> _all = new List<KnownCommand>();
        private static float _listenUntil = -1f;
        private static bool _newAnswer;

        /// <summary>What it listed; empty until it has.</summary>
        public static IReadOnlyList<KnownCommand> All { get { return _all; } }
        public static bool HasAnswered { get { return _all.Count > 0; } }
        public static event Action Changed;

        /// <summary>Send /help. The reply shows in chat as well, like any.</summary>
        public static bool Ask()
        {
            return Game.IsPlaying && Game.SendChat("/help");
        }

        public static void OnSent(ChatMessageSendRequested message)
        {
            if (!string.Equals((message.Content ?? string.Empty).Trim(), "/help", StringComparison.OrdinalIgnoreCase)) return;
            _listenUntil = Time.realtimeSinceStartup + AnswerTime;
            _newAnswer = true;
        }

        // A long reply comes as several messages.
        public static void OnReceived(ChatMessageAdded message)
        {
            if (Time.realtimeSinceStartup > _listenUntil || message.ChatMessage == null || !message.ChatMessage.IsSystem) return;
            var commands = CommandText.ParseHelp(message.ChatMessage.Content.ToString());
            if (commands.Count == 0) return;
            if (_newAnswer) _all.Clear();
            _newAnswer = false;
            foreach (var command in commands)
                if (_all.Count < Most && !Has(command.Text)) _all.Add(command);
            Changed?.Invoke();
        }

        public static bool Has(string name)
        {
            return _all.Exists(command => command.IsCalled(name));
        }

        public static void Forget()
        {
            _listenUntil = -1f;
            if (_all.Count == 0) return;
            _all.Clear();
            Changed?.Invoke();
        }
    }
}
