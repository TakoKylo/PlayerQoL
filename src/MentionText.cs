// The text side of @mentions: who a message mentions, and which names fit what is being typed.
// Mentions are plain text ("@Name"), so people without the mod can read and write them too.
// No Unity or game types here, so it can be tested outside the game.
using System;
using System.Collections.Generic;

namespace PoncePuck.Keybinds
{
    internal enum MentionGroup { None, Everyone, Red, Blue, Spectators, Admins }

    /// <summary>A player who can be mentioned.</summary>
    internal sealed class MentionPerson
    {
        public string Id;
        public string Name;          // as put into the chat box
        public string[] Keys;        // every way the name can turn up in a message
        public int Number;
    }

    /// <summary>One line of the list that opens in chat, on @ or for a command.</summary>
    internal struct ChatChoice
    {
        public MentionPerson Person;               // a player, or
        public MentionGroup Group;                 // a group, or
        public KnownCommand Command;               // a command
        public string Text;                        // goes into the message (behind the @)
        public bool IsComplete;                    // a command is ready to send with this in it
    }

    internal static class MentionText
    {
        /// <summary>One "@..." in a message.</summary>
        internal struct Hit
        {
            public int At, Length;                 // includes the @
            public List<MentionPerson> People;     // more than one when they share a name
            public MentionGroup Group;
        }

        private const int MaxQuery = 32;           // names are shorter than this
        private const int MinPartial = 3;

        private static readonly KeyValuePair<string, MentionGroup>[] GroupNames =
        {
            // The first name of each is the one the list puts in.
            new KeyValuePair<string, MentionGroup>("everyone", MentionGroup.Everyone),
            new KeyValuePair<string, MentionGroup>("red", MentionGroup.Red),
            new KeyValuePair<string, MentionGroup>("blue", MentionGroup.Blue),
            new KeyValuePair<string, MentionGroup>("spectators", MentionGroup.Spectators),
            new KeyValuePair<string, MentionGroup>("admins", MentionGroup.Admins),
            new KeyValuePair<string, MentionGroup>("here", MentionGroup.Everyone),
            new KeyValuePair<string, MentionGroup>("all", MentionGroup.Everyone),
            new KeyValuePair<string, MentionGroup>("spec", MentionGroup.Spectators),
            new KeyValuePair<string, MentionGroup>("specs", MentionGroup.Spectators),
            new KeyValuePair<string, MentionGroup>("spectator", MentionGroup.Spectators),
            new KeyValuePair<string, MentionGroup>("admin", MentionGroup.Admins),
        };

        /// <summary>
        /// Every mention in a message, from a position on. A full name wins (the longest, so "@Ponce
        /// Player" isn't "@Ponce"), then a group, then, unless exact, the start of one player's name,
        /// for "@pon" typed by hand.
        /// </summary>
        public static List<Hit> Find(string text, int from, List<MentionPerson> people, bool exact)
        {
            var hits = new List<Hit>();
            if (string.IsNullOrEmpty(text) || from >= text.Length) return hits;
            for (int at = text.IndexOf('@', Math.Max(0, from)); at >= 0; at = at + 1 < text.Length ? text.IndexOf('@', at + 1) : -1)
            {
                if (!StartsMention(text, at)) continue;

                int longest = 0;
                List<MentionPerson> named = null;
                foreach (var person in people)
                {
                    int length = NameLength(text, at + 1, person.Keys);
                    if (length == 0 || length < longest) continue;
                    if (length > longest) { longest = length; named = new List<MentionPerson>(); }
                    named.Add(person);
                }

                var group = MentionGroup.None;
                if (named == null)
                {
                    longest = WordLength(text, at + 1);
                    if (longest == 0) continue;
                    string word = text.Substring(at + 1, longest);
                    group = GroupCalled(word);
                    if (group == MentionGroup.None)
                    {
                        var only = exact || longest < MinPartial ? null : OnlyOneStarting(word, people);
                        if (only == null) continue;
                        named = new List<MentionPerson> { only };
                    }
                }
                hits.Add(new Hit { At = at, Length = longest + 1, People = named, Group = group });
                at += longest;
            }
            return hits;
        }

        /// <summary>The "@..." being typed at the caret, if there is one.</summary>
        public static bool Typing(string text, int caret, out int at, out string query)
        {
            at = -1;
            query = null;
            if (string.IsNullOrEmpty(text) || caret <= 0 || caret > text.Length || text[0] == '/') return false;   // not in commands
            at = text.LastIndexOf('@', caret - 1);
            if (at < 0 || caret - at - 1 > MaxQuery || !StartsMention(text, at)) return false;
            query = text.Substring(at + 1, caret - at - 1);
            return query.Length == 0 || query[0] != ' ';
        }

        /// <summary>
        /// What fits a query, best first; people keep their order otherwise. A query with a space in it
        /// has to be the start of a full name, so the list goes away as the message goes on.
        /// </summary>
        public static List<ChatChoice> Choices(string query, List<MentionPerson> people, List<MentionGroup> groups)
        {
            var ranked = new List<KeyValuePair<int, ChatChoice>>();
            foreach (var person in people)
            {
                int rank = Rank(query, person);
                if (rank >= 0) ranked.Add(new KeyValuePair<int, ChatChoice>(rank, new ChatChoice { Person = person, Text = person.Name }));
            }
            var added = new HashSet<MentionGroup>();
            foreach (var pair in GroupNames)
            {
                if (!groups.Contains(pair.Value) || added.Contains(pair.Value) || !Starts(pair.Key, query)) continue;
                added.Add(pair.Value);
                int rank = query.Length == 0 ? 9 : pair.Key.Length == query.Length ? 0 : 2;
                ranked.Add(new KeyValuePair<int, ChatChoice>(rank, new ChatChoice { Group = pair.Value, Text = GroupName(pair.Value) }));
            }

            var choices = new List<ChatChoice>(ranked.Count);
            for (int rank = 0; rank <= 9; rank++)
                foreach (var pair in ranked)
                    if (pair.Key == rank) choices.Add(pair.Value);
            return choices;
        }

        // 0 exactly it, 1 starts with it, 2 is its number, 3 a later word does, 4 the number does, 5 it is
        // in there; -1 no.
        private static int Rank(string query, MentionPerson person)
        {
            if (query.Length == 0) return 1;
            if (Starts(person.Name, query)) return person.Name.Length == query.Length ? 0 : 1;
            if (query.IndexOf(' ') >= 0) return -1;
            string digits = query[0] == '#' ? query.Substring(1) : query;
            if (digits == person.Number.ToString()) return 2;
            if (WordStarts(person.Name, query)) return 3;
            if (digits.Length > 0 && person.Number.ToString().StartsWith(digits, StringComparison.Ordinal)) return 4;
            return query.Length >= 2 && person.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ? 5 : -1;
        }

        /// <summary>The text with "@name " in place of what was typed for it, and where the caret goes.</summary>
        public static string Insert(string text, int at, int caret, string name, out int newCaret)
        {
            // With the caret inside a word, the rest of that word was meant as well.
            int end = caret + WordLength(text, caret);
            string after = text.Substring(end);
            string put = "@" + name;
            newCaret = at + put.Length + 1;
            return text.Substring(0, at) + put + (after.StartsWith(" ", StringComparison.Ordinal) ? after : " " + after);
        }

        public static string GroupName(MentionGroup group)
        {
            foreach (var pair in GroupNames)
                if (pair.Value == group) return pair.Key;
            return string.Empty;
        }

        private static MentionGroup GroupCalled(string word)
        {
            foreach (var pair in GroupNames)
                if (string.Equals(pair.Key, word, StringComparison.OrdinalIgnoreCase)) return pair.Value;
            return MentionGroup.None;
        }

        // Not the @ of an e-mail address.
        private static bool StartsMention(string text, int at)
        {
            return at == 0 || !IsWordCharacter(text[at - 1]);
        }

        private static int NameLength(string text, int start, string[] keys)
        {
            int longest = 0;
            foreach (string key in keys)
            {
                int end = start + key.Length;
                if (key.Length <= longest || end > text.Length) continue;
                if (string.Compare(text, start, key, 0, key.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                // "@Pon" isn't in "@Ponce".
                if (end < text.Length && IsWordCharacter(text[end]) && IsWordCharacter(key[key.Length - 1])) continue;
                longest = key.Length;
            }
            return longest;
        }

        private static MentionPerson OnlyOneStarting(string word, List<MentionPerson> people)
        {
            MentionPerson only = null;
            foreach (var person in people)
            {
                if (!Starts(person.Name, word) && !WordStarts(person.Name, word)) continue;
                if (only != null) return null;
                only = person;
            }
            return only;
        }

        private static bool Starts(string name, string with)
        {
            return name.StartsWith(with, StringComparison.OrdinalIgnoreCase);
        }

        private static bool WordStarts(string name, string with)
        {
            for (int i = name.IndexOf(with, StringComparison.OrdinalIgnoreCase); i >= 0;
                 i = i + 1 < name.Length ? name.IndexOf(with, i + 1, StringComparison.OrdinalIgnoreCase) : -1)
                if (i > 0 && !IsWordCharacter(name[i - 1])) return true;
            return false;
        }

        private static int WordLength(string text, int start)
        {
            int end = start;
            while (end < text.Length && IsWordCharacter(text[end])) end++;
            return end - start;
        }

        private static bool IsWordCharacter(char c)
        {
            return char.IsLetterOrDigit(c) || c == '_';
        }
    }
}
