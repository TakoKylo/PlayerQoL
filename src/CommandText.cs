// The text side of commands in chat: which commands and players fit what is being typed after a "/",
// and which commands a server's /help reply lists.
// No Unity or game types here, so it can be tested outside the game.
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace PoncePuck.Keybinds
{
    /// <summary>A chat command, as COMMAND LIST and the list in chat show it.</summary>
    internal sealed class KnownCommand
    {
        public readonly string Text, Arguments, Description;
        public readonly string[] Aliases;

        public KnownCommand(string text, string arguments, string description, params string[] aliases)
        {
            Text = text; Arguments = arguments; Description = description; Aliases = aliases;
        }

        /// <summary>It needs something typed after it, so its key opens chat instead of sending it.</summary>
        public bool IsPrefill { get { return Arguments.Length > 0; } }

        /// <summary>With what goes after it: "/vk &lt;player&gt;".</summary>
        public string Usage { get { return IsPrefill ? Text + " " + Arguments : Text; } }

        public bool IsCalled(string name)
        {
            if (string.Equals(Text, name, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (string alias in Aliases) if (string.Equals(alias, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }

    internal static class CommandText
    {
        /// <summary>What can go in place of the part of a command that is being typed.</summary>
        internal struct Found
        {
            public int At;                      // where that part starts
            public string Query;                // what is there of it
            public bool IsName;                 // the command itself, not a player after it
            public List<ChatChoice> Choices;
        }

        private static readonly List<MentionGroup> NoGroups = new List<MentionGroup>();

        /// <summary>
        /// The command or player being typed at the caret, and what fits it. A player can be typed by
        /// name (spaces too), number or the start of either; the Steam ID is what goes in, because the
        /// game takes only that or an exact name without spaces.
        /// </summary>
        public static bool Find(string text, int caret, List<KnownCommand> commands, List<MentionPerson> people, out Found found)
        {
            found = new Found();
            if (string.IsNullOrEmpty(text) || caret <= 0 || caret > text.Length || text[0] != '/') return false;
            string typed = text.Substring(0, caret);

            var names = Names(typed, commands);
            if (names.Count > 0)
            {
                found = new Found { At = 0, Query = typed, IsName = true, Choices = names };
                return true;
            }

            string name;
            var command = CommandIn(typed, commands, out name);
            if (command == null) return false;
            var arguments = SplitArguments(command.Arguments);
            int at = name.Length + 1;
            for (int i = 0; i < arguments.Count; i++)
            {
                if (IsPlayer(arguments[i]))
                {
                    string query = typed.Substring(at);
                    var players = Players(query.TrimStart('@'), arguments[i], people, i == arguments.Count - 1);
                    if (players.Count > 0)
                    {
                        found = new Found { At = at, Query = query, Choices = players };
                        return true;
                    }
                }
                // The next one is behind the space after this one.
                int space = typed.IndexOf(' ', at);
                if (space < 0) return false;
                at = space + 1;
            }
            return false;
        }

        // Exactly it, then what starts with it, then what does under another name (that one is shown).
        private static List<ChatChoice> Names(string typed, List<KnownCommand> commands)
        {
            var ranked = new[] { new List<ChatChoice>(), new List<ChatChoice>(), new List<ChatChoice>() };
            foreach (var command in commands)
            {
                bool starts = Starts(command.Text, typed);
                string shown = starts ? command.Text : Array.Find(command.Aliases, alias => Starts(alias, typed));
                if (shown == null) continue;
                ranked[command.IsCalled(typed) ? 0 : starts ? 1 : 2].Add(new ChatChoice
                {
                    Command = command,
                    Text = shown,
                    IsComplete = !command.IsPrefill
                });
            }
            ranked[0].AddRange(ranked[1]);
            ranked[0].AddRange(ranked[2]);
            return ranked[0];
        }

        // The command in front of the first space (or a later one: "/music play"), the longest that fits.
        private static KnownCommand CommandIn(string typed, List<KnownCommand> commands, out string name)
        {
            KnownCommand best = null;
            name = string.Empty;
            foreach (var command in commands)
            {
                if (command.Text.Length > name.Length && Starts(typed, command.Text + " ")) { best = command; name = command.Text; }
                foreach (string alias in command.Aliases)
                    if (alias.Length > name.Length && Starts(typed, alias + " ")) { best = command; name = alias; }
            }
            return best;
        }

        private static List<ChatChoice> Players(string query, string argument, List<MentionPerson> people, bool last)
        {
            var choices = MentionText.Choices(query, people, NoGroups);
            for (int i = 0; i < choices.Count; i++)
            {
                var choice = choices[i];
                choice.Text = choice.Person.Id;
                choice.IsComplete = last;
                choices[i] = choice;
            }
            // MuteMod's /freeze takes the puck as well.
            if (argument.IndexOf("puck", StringComparison.OrdinalIgnoreCase) >= 0 && Starts("puck", query) && query != "puck")
                choices.Insert(query.Length > 0 ? 0 : choices.Count, new ChatChoice { Text = "puck", IsComplete = last });
            return query == "puck" ? new List<ChatChoice>() : choices;
        }

        /// <summary>
        /// The text with a choice in place of what was typed for it, and where the caret goes. A space
        /// follows when there is more to type.
        /// </summary>
        public static string Insert(string text, int at, int caret, ChatChoice choice, out int newCaret)
        {
            // With the caret inside a word, the rest of that word was meant as well.
            int end = caret;
            while (end < text.Length && text[end] != ' ') end++;
            string after = text.Substring(end);
            string put = choice.Text;
            if (!choice.IsComplete && !after.StartsWith(" ", StringComparison.Ordinal)) put += " ";
            newCaret = at + choice.Text.Length + (choice.IsComplete ? 0 : 1);
            return text.Substring(0, at) + put + after;
        }

        /// <summary>"&lt;player or Steam ID&gt; [time]" as its two parts.</summary>
        internal static List<string> SplitArguments(string arguments)
        {
            var parts = new List<string>();
            int start = -1, depth = 0;
            for (int i = 0; i <= arguments.Length; i++)
            {
                char c = i < arguments.Length ? arguments[i] : ' ';
                if (c == '<' || c == '[' || c == '(') depth++;
                else if ((c == '>' || c == ']' || c == ')') && depth > 0) depth--;
                if (c == ' ' && (depth == 0 || i == arguments.Length))
                {
                    if (start >= 0) parts.Add(arguments.Substring(start, i - start));
                    start = -1;
                }
                else if (start < 0) start = i;
            }
            return parts;
        }

        // "<player>", "[player]", "<name|#num|steamId>"; not "<steamId>" (someone who isn't here) or "<name>".
        private static bool IsPlayer(string argument)
        {
            if (argument[0] != '<' && argument[0] != '[' && argument[0] != '(') return false;
            string what = argument.ToLowerInvariant();
            return what.Contains("player") || (what.Contains("name") && (what.Contains("#") || what.Contains("steam")));
        }

        private static bool Starts(string text, string with)
        {
            return text.StartsWith(with, StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------ a server's /help reply

        private static readonly Regex Tag =
            new Regex(@"</?(?:color|b|i|u|s|size|alpha|mark|noparse|align|indent|font|sup|sub)(?:=[^<>]*)?>", RegexOptions.IgnoreCase);
        private static readonly Regex CommandLine =
            new Regex(@"^[\s\-*•]*(/[\w-]+)((?:\s*[,|]\s*/[\w-]+)*)(?=\s|:|$)");

        /// <summary>
        /// The commands in a chat message, one to a line, as the game's /help writes them:
        /// "/vk, /votekick &lt;player&gt; - Start a vote to kick a player". Other lines are passed over.
        /// </summary>
        public static List<KnownCommand> ParseHelp(string message)
        {
            var commands = new List<KnownCommand>();
            // Only the tags for looks: "<player>" is part of the text.
            foreach (string line in Tag.Replace(message ?? string.Empty, string.Empty).Split('\n', '\r'))
            {
                var match = CommandLine.Match(line);
                if (!match.Success) continue;
                var aliases = match.Groups[2].Value.Split(new[] { ',', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                string arguments, description;
                SplitUsage(line.Substring(match.Length), out arguments, out description);
                commands.Add(new KnownCommand(match.Groups[1].Value.ToLowerInvariant(), arguments, description, aliases));
            }
            return commands;
        }

        // " <player> - Kick a player": up to the first dash or colon that stands between spaces, but not
        // one inside brackets. Without one it is all arguments if it looks like some.
        private static void SplitUsage(string rest, out string arguments, out string description)
        {
            int depth = 0;
            for (int i = 0; i < rest.Length; i++)
            {
                char c = rest[i];
                if (c == '<' || c == '[' || c == '(') depth++;
                else if ((c == '>' || c == ']' || c == ')') && depth > 0) depth--;
                if (depth > 0) continue;
                bool spaceAfter = i + 1 < rest.Length && rest[i + 1] == ' ';
                bool dash = (c == '-' || c == '–' || c == '—') && i > 0 && rest[i - 1] == ' ';
                if (!spaceAfter || !(dash || c == ':')) continue;
                arguments = rest.Substring(0, i).Trim();
                description = rest.Substring(i + 1).Trim();
                return;
            }
            rest = rest.Trim();
            bool looksLikeArguments = rest.IndexOfAny(new[] { '<', '[', '|' }) >= 0;
            arguments = looksLikeArguments ? rest : string.Empty;
            description = looksLikeArguments ? string.Empty : rest;
        }
    }
}
