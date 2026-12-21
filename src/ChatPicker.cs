// The list that opens while you type in the game's chat:
//   - on @: everyone on the server, and the teams (MentionText).
//   - on /: the commands, and for one that needs a player, the players (CommandText).
// Up / Down and Tab or Enter pick, so does a click; Esc closes just the list.
//
// In a command nothing is chosen until you move in the list or start on a player's name, so that
// Enter sends what you typed: the list doesn't know every server's commands. Enter on a chosen line
// also sends the command if that was all it needed; Tab and a click only fill it in.
//
// It sits inside the chat's own element, because the game closes the chat box and drops the text as
// soon as the focus leaves that. The keys are taken on their way down to the text field, before the
// game (which sends on Enter and closes on Esc) sees them.
//
// Once the game stopped for about 25 s after Down in the command list, with nothing in its log, and
// it could not be found why. So the list times what it does, and a frame that long while the chat is
// open is written to Player.log with what the list last did (CheckStall).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;
using Debug = UnityEngine.Debug;
using Game = PoncePuck.Compat.Game;

namespace PoncePuck.Keybinds
{
    internal static class ChatPicker
    {
        private const int Rows = 8;
        private const float RowHeight = 32f;
        private const float SamePress = 0.15f;     // one key press comes as several events, not all at once
        private const double SlowMs = 200.0;       // a key or a look that takes longer is logged
        private const float StallSeconds = 3f;     // and so is a frame that takes longer, with the chat open

        private static readonly Color RowFill = new Color(0.251f, 0.251f, 0.251f, 1f);

        private static readonly FieldInfo _chatElement = AccessTools.Field(typeof(UIChat), "chat");
        private static readonly FieldInfo _teamChat = AccessTools.Field(typeof(UIChat), "isTeamChat");

        private sealed class Line
        {
            public VisualElement Root;
            public Label Name, Note;
        }

        private static UIChat _chat;
        private static VisualElement _box;         // the game's chat element
        private static TextField _field;
        private static VisualElement _list;
        private static Label _more;
        private static readonly List<Line> _lines = new List<Line>();
        private static IVisualElementScheduledItem _look;

        private static bool _suggestCommands = true;
        private static bool _open;
        private static List<ChatChoice> _choices = new List<ChatChoice>();
        private static bool _command;              // it's for a command, not a mention
        private static int _selected, _top, _at;   // the chosen line, -1 for none
        private static string _query = string.Empty;
        private static string _seenText;
        private static int _seenCaret;
        private static int _doneAt = -1;           // the place the list is through with, as long as
        private static string _doneText;           // this is still there
        private static float _enterUntil, _cancelUntil;
        private static int _movedFrame = -10;      // the frame an arrow key last moved in the list

        private static float _lastFrame;           // for CheckStall
        private static bool _chatWasOpen, _wasFocused;
        private static string _lastDone = string.Empty;
        private static float _lastDoneAt;
        private static double _lastDoneMs;

        /// <summary>The lists for commands; the one for @ goes with Mentions.Enabled.</summary>
        public static bool SuggestCommands
        {
            get { return _suggestCommands; }
            set { _suggestCommands = value; if (!value) Close(); }
        }

        // ------------------------------------------------------------------ chat opens and closes

        public static void Begin(UIChat chat)
        {
            _chat = chat;
            var box = _chatElement != null ? _chatElement.GetValue(chat) as VisualElement : null;
            var field = Game.ChatTextField;
            if (box == null || field == null) return;
            if (box != _box || field != _field) Attach(box, field);
            _seenText = null;
            _doneAt = -1;
            _look.Resume();
        }

        public static void End()
        {
            Close();
            if (_look != null) _look.Pause();
        }

        public static void Close()
        {
            _open = false;
            if (_list != null) _list.style.display = DisplayStyle.None;
        }

        /// <summary>Take everything out of the game's chat again.</summary>
        public static void Detach()
        {
            End();
            if (_box != null)
            {
                _box.UnregisterCallback<KeyDownEvent>(OnKey, TrickleDown.TrickleDown);
                _box.UnregisterCallback<NavigationSubmitEvent>(OnSubmit, TrickleDown.TrickleDown);
                _box.UnregisterCallback<NavigationCancelEvent>(OnCancel, TrickleDown.TrickleDown);
                _box.UnregisterCallback<NavigationMoveEvent>(OnMove, TrickleDown.TrickleDown);
            }
            if (_list != null) _list.RemoveFromHierarchy();
            _lines.Clear();
            _box = _list = null;
            _field = null;
            _look = null;
        }

        private static void Attach(VisualElement box, TextField field)
        {
            Detach();
            _box = box;
            _field = field;
            box.RegisterCallback<KeyDownEvent>(OnKey, TrickleDown.TrickleDown);
            box.RegisterCallback<NavigationSubmitEvent>(OnSubmit, TrickleDown.TrickleDown);
            box.RegisterCallback<NavigationCancelEvent>(OnCancel, TrickleDown.TrickleDown);
            box.RegisterCallback<NavigationMoveEvent>(OnMove, TrickleDown.TrickleDown);
            Build();
            // Looking every frame or so is simpler than following each way text and caret can change,
            // and costs nothing: only while the chat box is open, and mostly only a comparison.
            _look = box.schedule.Execute(Look).Every(15);
            _look.Pause();
        }

        // ------------------------------------------------------------------ what is being typed

        private static void Look()
        {
            if (_chat == null || !_chat.IsFocused || _field == null) { Close(); return; }
            string text = _field.value ?? string.Empty;
            int caret = Mathf.Clamp(_field.cursorIndex, 0, text.Length);
            if (text == _seenText && caret == _seenCaret) return;
            _seenText = text;
            _seenCaret = caret;

            long started = Stopwatch.GetTimestamp();
            if (text.StartsWith("/", StringComparison.Ordinal)) LookForCommand(text, caret);
            else LookForMention(text, caret);
            Took("looking at what is typed", started);
        }

        private static void LookForMention(string text, int caret)
        {
            int at;
            string query;
            if (!Mentions.Enabled || !MentionText.Typing(text, caret, out at, out query)) { _doneAt = -1; Close(); return; }
            if (IsDone(text, at)) { Close(); return; }
            Offer(MentionText.Choices(query, PeopleToMention(), GroupsNow()), false, at, query, 0);
        }

        private static void LookForCommand(string text, int caret)
        {
            CommandText.Found found;
            if (!_suggestCommands || !CommandText.Find(text, caret, KeybindRunner.CommandsForChat(), PeopleForCommands(), out found))
            {
                _doneAt = -1;
                Close();
                return;
            }
            if (IsDone(text, found.At)) { Close(); return; }
            Offer(found.Choices, true, found.At, found.Query, found.IsName || found.Query.Length == 0 ? -1 : 0);
        }

        private static bool IsDone(string text, int at)
        {
            if (at == _doneAt && string.CompareOrdinal(text, at, _doneText, 0, _doneText.Length) == 0) return true;
            _doneAt = -1;
            return false;
        }

        private static void Offer(List<ChatChoice> choices, bool command, int at, string query, int selected)
        {
            _choices = choices;
            _command = command;
            if (_choices.Count == 0) { Close(); return; }
            _at = at;
            _query = query;
            _selected = selected;
            _top = 0;
            Open();
        }

        private static List<MentionPerson> PeopleToMention()
        {
            var me = Game.LocalPlayer;
            bool team = IsTeamChat;
            var people = Mentions.People();
            people.RemoveAll(person =>
            {
                if (IsMe(person)) return true;
                if (!team || !me) return false;
                var player = PlayerRegistry.GetPlayerBySteamId(person.Id);     // only a team reads its chat
                return !player || player.Team != me.Team;
            });
            Sort(people);
            return people;
        }

        // Everyone, whichever chat is open. Yourself too, for the commands that take that, but last.
        private static List<MentionPerson> PeopleForCommands()
        {
            var people = Mentions.People();
            people.RemoveAll(person => string.IsNullOrEmpty(person.Id));
            Sort(people);
            int me = people.FindIndex(IsMe);
            if (me >= 0)
            {
                people.Add(people[me]);
                people.RemoveAt(me);
            }
            return people;
        }

        private static bool IsMe(MentionPerson person)
        {
            var me = Game.LocalPlayer;
            return me && person.Id == me.SteamId;
        }

        // Who mentioned you last comes first, then who talked last, then by name.
        private static void Sort(List<MentionPerson> people)
        {
            people.Sort((a, b) =>
            {
                bool first = a.Id == Mentions.LastMentionedBy, second = b.Id == Mentions.LastMentionedBy;
                if (first != second) return first ? -1 : 1;
                int spoke = Mentions.SpokeAt(b.Id).CompareTo(Mentions.SpokeAt(a.Id));
                return spoke != 0 ? spoke : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
        }

        private static List<MentionGroup> GroupsNow()
        {
            if (IsTeamChat) return new List<MentionGroup> { MentionGroup.Everyone };
            return new List<MentionGroup> { MentionGroup.Everyone, MentionGroup.Red, MentionGroup.Blue, MentionGroup.Spectators, MentionGroup.Admins };
        }

        private static bool IsTeamChat
        {
            get { return _teamChat != null && _chat != null && (bool)_teamChat.GetValue(_chat); }
        }

        // ------------------------------------------------------------------ picking

        private static void Pick(int index)
        {
            if (index < 0 || index >= _choices.Count) return;
            var choice = _choices[index];
            string text = _field.value ?? string.Empty;
            int from = _command ? _at : _at + 1;       // behind the @
            if (from > text.Length) { Close(); return; }
            int caret = Mathf.Clamp(_field.cursorIndex, from, text.Length);
            text = _command ? CommandText.Insert(text, _at, caret, choice, out caret) : MentionText.Insert(text, _at, caret, choice.Text, out caret);
            _doneAt = _at;
            _doneText = _command ? choice.Text : "@" + choice.Text;
            Close();

            _field.value = text;
            var focused = _field.focusController != null ? _field.focusController.focusedElement as VisualElement : null;
            if (focused == null || (focused != _field && !_field.Contains(focused))) _field.Focus();
            PutCaret(caret);
            // Once more when the field has laid out its new text.
            var field = _field;
            field.schedule.Execute(() => { if (field == _field && field.value == text) PutCaret(caret); });
        }

        private static void PutCaret(int caret)
        {
            _field.cursorIndex = caret;
            _field.selectIndex = caret;
        }

        private static void Move(int by)
        {
            _selected = _selected < 0 ? (by > 0 ? 0 : _choices.Count - 1) : (_selected + by + _choices.Count) % _choices.Count;
            _top = Mathf.Clamp(_top, _selected - Rows + 1, _selected);
            Paint();
        }

        private static void Dismiss()
        {
            _doneAt = _at;
            _doneText = !_command ? "@" : _at == 0 ? "/" : string.Empty;
            _cancelUntil = Time.realtimeSinceStartup + SamePress;
            Close();
        }

        // Enter sends if there is nothing to pick: no line chosen, or it is typed out already.
        private static bool IsEnterMine
        {
            get { return _selected >= 0 && !string.Equals(_choices[_selected].Text, _query, StringComparison.OrdinalIgnoreCase); }
        }

        /// <summary>The game's own Esc: true when it was meant for the list.</summary>
        public static bool TakeCancel()
        {
            if (_open) { Dismiss(); return true; }
            return Time.realtimeSinceStartup < _cancelUntil;
        }

        // ------------------------------------------------------------------ keys

        private static void OnKey(KeyDownEvent e)
        {
            long started = Stopwatch.GetTimestamp();
            HandleKey(e);
            Took("key " + (e.keyCode != KeyCode.None ? e.keyCode.ToString() : "'" + e.character + "'"), started);
        }

        private static void HandleKey(KeyDownEvent e)
        {
            bool enter = e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter || e.character == '\n' || e.character == '\r';
            bool escape = e.keyCode == KeyCode.Escape || e.character == '\u001b';
            bool arrow = e.keyCode == KeyCode.UpArrow || e.keyCode == KeyCode.DownArrow;
            // The rest of a press the list has used, also when it is open again by now (a command was
            // picked and its players are next).
            float now = Time.realtimeSinceStartup;
            if ((enter && now < _enterUntil) || (escape && now < _cancelUntil)) { Swallow(e); return; }
            // The arrows move in the list as it is. The other keys first catch up with what was just
            // typed, as that can have changed the list or closed it.
            if (_open && !arrow) Look();
            if (!_open) return;

            if (arrow)
            {
                Move(e.keyCode == KeyCode.UpArrow ? -1 : 1);
                _movedFrame = Time.frameCount;
                Swallow(e);
            }
            else if (e.keyCode == KeyCode.Tab) { Pick(Mathf.Max(0, _selected)); Swallow(e); }
            else if (escape) { Dismiss(); Swallow(e); }
            else if (enter && IsEnterMine) Swallow(e);     // OnSubmit picks
        }

        private static void OnSubmit(NavigationSubmitEvent e)
        {
            long started = Stopwatch.GetTimestamp();
            HandleSubmit(e);
            Took("Enter", started);
        }

        private static void HandleSubmit(NavigationSubmitEvent e)
        {
            if (Time.realtimeSinceStartup < _enterUntil) { Swallow(e); return; }
            if (_open) Look();
            if (!_open) return;
            if (!IsEnterMine) { Close(); return; }
            bool send = _command && _choices[_selected].IsComplete;
            Pick(_selected);
            if (send) return;                              // on to the game, which sends what is in the field
            _enterUntil = Time.realtimeSinceStartup + SamePress;
            Swallow(e);
        }

        private static void OnCancel(NavigationCancelEvent e)
        {
            if (TakeCancel()) Swallow(e);
        }

        // The arrows come once more as a move between controls. Kept from the game while the list is
        // open, and also when the list is gone already but just used that press: Unity would otherwise
        // search the whole screen for a control to move the focus to, away from the chat.
        private static void OnMove(NavigationMoveEvent e)
        {
            long started = Stopwatch.GetTimestamp();
            bool upDown = e.direction == NavigationMoveEvent.Direction.Up || e.direction == NavigationMoveEvent.Direction.Down;
            if (_open || (upDown && Time.frameCount - _movedFrame <= 1)) Swallow(e);
            Took("move " + e.direction, started);
        }

        private static void Swallow(EventBase e)
        {
            e.StopImmediatePropagation();
            if (_box != null && _box.focusController != null) _box.focusController.IgnoreEvent(e);
        }

        // ------------------------------------------------------------------ if the game stops

        private static void Took(string what, long started)
        {
            _lastDoneMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            _lastDone = what;
            _lastDoneAt = Time.realtimeSinceStartup;
            if (_lastDoneMs > SlowMs)
                Debug.LogWarning("[PlayerQoL] Chat list: " + what + " took " + _lastDoneMs.ToString("0") + " ms. " + State());
        }

        /// <summary>Once a frame: says so in the log when a frame took seconds while the chat was open.</summary>
        public static void CheckStall()
        {
            float now = Time.realtimeSinceStartup;
            float gap = now - _lastFrame;
            // Not counted: time in another window, where the game can stand still on purpose.
            bool focused = Application.isFocused;
            if (_lastFrame > 0f && gap > StallSeconds && _chatWasOpen && focused && _wasFocused)
            {
                string last = _lastDone.Length == 0 ? "nothing yet"
                    : _lastDone + " (" + _lastDoneMs.ToString("0") + " ms), " + (now - _lastDoneAt).ToString("0.0") + " s ago";
                Debug.LogWarning("[PlayerQoL] The game stopped for " + gap.ToString("0.0") + " s with the chat open. " + State() + " Last thing the list did: " + last + ".");
            }
            _lastFrame = now;
            _wasFocused = focused;
            _chatWasOpen = _chat != null && _chat.IsFocused;
        }

        private static string State()
        {
            if (!_open) return "The list was closed.";
            return "The list was open for " + (_command ? "a command" : "a mention") + ", " + _choices.Count + " lines, "
                + (_selected < 0 ? "none chosen" : "line " + (_selected + 1) + " chosen") + ".";
        }

        // ------------------------------------------------------------------ looks: the game's dropdown menu

        private static void Build()
        {
            var edge = new Color(1f, 1f, 1f, 0.15f);
            _list = new VisualElement { name = "PlayerQoLChatList", focusable = true, tabIndex = -1 };
            _list.style.position = Position.Absolute;
            _list.style.display = DisplayStyle.None;
            _list.style.minWidth = 300;
            _list.style.backgroundColor = new Color(0.176f, 0.176f, 0.176f, 1f);
            _list.style.borderLeftWidth = _list.style.borderRightWidth = _list.style.borderTopWidth = _list.style.borderBottomWidth = 1f;
            _list.style.borderLeftColor = _list.style.borderRightColor = _list.style.borderTopColor = _list.style.borderBottomColor = edge;

            _list.RegisterCallback<WheelEvent>(e =>
            {
                if (_open && _choices.Count > Rows)
                {
                    _top = Mathf.Clamp(_top + (e.delta.y > 0f ? 1 : -1), 0, _choices.Count - Rows);
                    if (_selected >= 0) _selected = Mathf.Clamp(_selected, _top, _top + Rows - 1);
                    Paint();
                }
                e.StopPropagation();
            });

            for (int i = 0; i < Rows; i++)
            {
                int row = i;
                var line = new Line { Root = new VisualElement(), Name = new Label(), Note = new Label() };
                line.Root.style.flexDirection = FlexDirection.Row;
                line.Root.style.alignItems = Align.Center;
                line.Root.style.justifyContent = Justify.SpaceBetween;
                line.Root.style.height = RowHeight;
                line.Root.style.paddingLeft = line.Root.style.paddingRight = 8;
                line.Root.style.borderBottomWidth = 1f;
                line.Root.style.borderBottomColor = new Color(1f, 1f, 1f, 0.1f);
                line.Name.enableRichText = line.Note.enableRichText = false;      // names and servers' texts, as they are
                line.Name.pickingMode = line.Note.pickingMode = PickingMode.Ignore;
                line.Name.style.whiteSpace = line.Note.style.whiteSpace = WhiteSpace.NoWrap;
                line.Name.style.flexShrink = 0;
                line.Note.style.flexShrink = 1;
                line.Note.style.overflow = Overflow.Hidden;
                line.Note.style.textOverflow = TextOverflow.Ellipsis;
                line.Note.style.fontSize = 14;
                line.Note.style.opacity = 0.6f;
                line.Note.style.marginLeft = 24;
                line.Root.Add(line.Name);
                line.Root.Add(line.Note);
                // Moving, not entering: the list can open under a mouse that isn't being used.
                line.Root.RegisterCallback<PointerMoveEvent>(_ =>
                {
                    if (!_open || _selected == _top + row || _top + row >= _choices.Count) return;
                    _selected = _top + row;
                    Paint();
                });
                line.Root.RegisterCallback<PointerDownEvent>(e => { if (_open && e.button == 0) Pick(_top + row); });
                _list.Add(line.Root);
                _lines.Add(line);
            }

            _more = new Label();
            _more.pickingMode = PickingMode.Ignore;
            _more.style.fontSize = 14;
            _more.style.opacity = 0.6f;
            _more.style.paddingLeft = 8;
            _more.style.paddingTop = _more.style.paddingBottom = 4;
            _list.Add(_more);

            // A click must leave the focus in the text field. (After the rows have had it.)
            _list.RegisterCallback<PointerDownEvent>(Swallow);
            _box.Add(_list);
        }

        private static void Open()
        {
            _open = true;
            _list.style.maxWidth = _command ? 960 : 640;       // descriptions are longer than names
            Paint();
            // Under the text field; above it if there is only room there.
            var field = _field.worldBound;
            var under = _box.WorldToLocal(new Vector2(field.xMin, field.yMax));
            float height = Mathf.Min(_choices.Count, Rows) * RowHeight + (FooterText.Length > 0 ? 28f : 0f);
            float needed = _box.LocalToWorld(new Vector2(0f, under.y + height)).y - field.yMax;
            var panel = _box.panel != null ? _box.panel.visualTree.worldBound : field;
            bool above = field.yMax + needed > panel.yMax && field.yMin - needed >= panel.yMin;
            _list.style.left = under.x;
            _list.style.top = above ? _box.WorldToLocal(new Vector2(field.xMin, field.yMin)).y - height : under.y;
            _list.style.display = DisplayStyle.Flex;
        }

        private static void Paint()
        {
            for (int i = 0; i < _lines.Count; i++)
            {
                var line = _lines[i];
                int index = _top + i;
                bool used = index < _choices.Count;
                line.Root.style.display = used ? DisplayStyle.Flex : DisplayStyle.None;
                if (!used) continue;

                var choice = _choices[index];
                var team = choice.Group == MentionGroup.Red ? PlayerTeam.Red : choice.Group == MentionGroup.Blue ? PlayerTeam.Blue : PlayerTeam.None;
                string name = _command ? choice.Text : "@" + choice.Text, note = NoteFor(choice.Group);
                if (choice.Command != null)
                {
                    if (choice.Command.IsPrefill) name += " " + choice.Command.Arguments;
                    note = choice.Command.Description;
                }
                if (choice.Person != null)
                {
                    var player = PlayerRegistry.GetPlayerBySteamId(choice.Person.Id);
                    if (player) team = player.Team;
                    name = player ? PlayerUtils.GetDisplayName(player) : choice.Person.Name;
                    if (choice.Person.Id == Mentions.LastMentionedBy) note = "MENTIONED YOU";
                    if (IsMe(choice.Person)) note = "YOU";
                }
                bool selected = index == _selected;
                line.Name.text = name;
                line.Note.text = note;
                line.Name.style.color = selected ? Color.black : Mentions.ColorOf(team);
                line.Note.style.color = selected ? Color.black : Color.white;
                line.Root.style.backgroundColor = selected ? Color.white : RowFill;
            }
            string footer = FooterText;
            _more.style.display = footer.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            _more.text = footer;
        }

        private static string FooterText
        {
            get
            {
                int hidden = _choices.Count - Rows;
                string more = hidden > 0 ? hidden + " MORE" : string.Empty;
                if (!_command) return more;
                return more + (more.Length > 0 ? ". " : string.Empty) + "TAB OR ARROWS TO PICK, ENTER TO SEND";
            }
        }

        private static string NoteFor(MentionGroup group)
        {
            switch (group)
            {
                case MentionGroup.Everyone: return IsTeamChat ? "YOUR TEAM" : "WHOLE SERVER";
                case MentionGroup.Red: return "RED TEAM";
                case MentionGroup.Blue: return "BLUE TEAM";
                case MentionGroup.Admins: return "SERVER ADMINS";
                default: return string.Empty;
            }
        }
    }
}
