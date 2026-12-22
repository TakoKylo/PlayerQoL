// COMMANDS tab: the player's own quick chats (QuickChats.cs). The switch for the list that opens
// while typing in chat is in SETTINGS, under CHAT.
using System;
using System.Collections.Generic;
using UITK = UnityEngine.UIElements;
using PUI = global::UI;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        private sealed class QuickChatRow
        {
            public bool Team;
            public UITK.TextField Text;
            public UITK.VisualElement Row;
            public UITK.Label Number, Page;
            public UITK.Button To, Up;
        }

        private const int MaxChatLength = 128;     // the game cuts longer ones off
        private readonly List<QuickChatRow> _quickRows = new List<QuickChatRow>();
        private PUI.Table _quickTable;

        private UITK.VisualElement MakeQuickChats()
        {
            var wrap = new UITK.VisualElement();
            _quickTable = GameUI.Table(false, GameUI.Column("Text", "MY QUICK CHATS", grow: 1f), GameUI.Column("Actions", "", fit: true));
            wrap.Add(_quickTable);

            var add = GameUI.Button("ADD QUICK CHAT", () => { AddQuickChatRow(false, ""); PaintQuickChats(); });
            add.style.alignSelf = UITK.Align.FlexStart;
            add.style.marginTop = 8;
            wrap.Add(add);

            var keys = GameUI.Table(false,
                GameUI.Column("Action", "", grow: 1f), GameUI.Column("Keys", "KEYS", grow: 1f), GameUI.Column("Actions", "", fit: true));
            keys.style.marginTop = 8;
            AddKeyRow(keys, "OPEN IN GAME", _cmd.quickChatKeys, OnChatBindsChanged);
            wrap.Add(keys);
            var note = GameUI.Note("Your quick chats get their own page in the game's quick chat box. Bind an OPEN IN GAME key first (none is set at the start). In game, press it, then 1 to 5. With more than five, press the key again for the next page. ALL sends to everyone, TEAM only to your team. Commands work too.");
            note.style.marginBottom = 22;
            wrap.Add(note);
            return wrap;
        }

        private void RefreshQuickChats()
        {
            _quickRows.Clear();
            _quickTable?.RowContainer.Clear();
            foreach (var entry in QuickChats.Parse(_cmd.quickChats)) AddQuickChatRow(entry.Team, entry.Text);
            PaintQuickChats();
        }

        private void AddQuickChatRow(bool team, string text)
        {
            if (_quickTable == null) return;
            var row = new QuickChatRow { Team = team };

            var left = GameUI.Row();
            left.style.flexGrow = 1;
            left.style.flexShrink = 1;
            left.style.minWidth = 0;
            // The key that sends it, and the page if it isn't on the first.
            var place = new UITK.VisualElement();
            place.style.width = 48;
            place.style.flexShrink = 0;
            row.Number = new UITK.Label();
            row.Page = new UITK.Label();
            row.Page.style.fontSize = 12;
            row.Page.style.opacity = 0.7f;
            place.Add(row.Number);
            place.Add(row.Page);
            left.Add(place);
            left.Add(MakeChatBindField(text, null, out row.Text));
            row.Text.maxLength = MaxChatLength;

            var actions = GameUI.Row();
            row.To = GameUI.RowButton("ALL", () => { row.Team = !row.Team; PaintQuickChats(); });
            row.To.style.width = 72;
            row.Up = GameUI.RowButton("UP", () => MoveQuickChatUp(row));
            row.Up.style.marginLeft = 8;
            var remove = GameUI.RowButton("REMOVE", () =>
            {
                GameUI.RemoveRow(_quickTable, row.Row);
                _quickRows.Remove(row);
                PaintQuickChats();
            });
            remove.style.marginLeft = 8;
            actions.Add(row.To);
            actions.Add(row.Up);
            actions.Add(remove);

            row.Row = GameUI.AddRow(_quickTable, left, actions);
            _quickRows.Add(row);
        }

        // The two rows swap what is in them.
        private void MoveQuickChatUp(QuickChatRow row)
        {
            int index = _quickRows.IndexOf(row);
            if (index <= 0) return;
            var above = _quickRows[index - 1];
            string text = row.Text.value;
            bool team = row.Team;
            row.Text.SetValueWithoutNotify(above.Text.value);
            row.Team = above.Team;
            above.Text.SetValueWithoutNotify(text);
            above.Team = team;
            PaintQuickChats();
        }

        private void PaintQuickChats()
        {
            for (int i = 0; i < _quickRows.Count; i++)
            {
                var row = _quickRows[i];
                int page = i / QuickChats.PerPage;
                row.Number.text = (i % QuickChats.PerPage + 1) + ".";
                row.Page.text = "PAGE " + (page + 1);
                row.Page.style.display = page > 0 ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
                row.Up.SetEnabled(i > 0);
                var to = row.To as PUI.UniversalButton;
                if (to != null) to.LabelText = row.Team ? "TEAM" : "ALL";
                else row.To.text = row.Team ? "TEAM" : "ALL";
            }
        }

        private List<string> QuickChatsFromRows()
        {
            var saved = new List<string>();
            foreach (var row in _quickRows)
            {
                string text = (row.Text.value ?? "").Trim();
                if (text.Length > 0) saved.Add(QuickChats.Format(row.Team, text));
            }
            return saved;
        }
    }
}
