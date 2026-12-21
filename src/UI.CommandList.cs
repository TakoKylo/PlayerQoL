// COMMANDS tab, COMMAND LIST: the chat commands the game and MuteMod know, and the others the server
// you are on lists, in a window that slides out beside the panel. ADD puts one in the tables on the
// left and asks for its key. The same commands are suggested while typing in chat (CommandsForChat).
using System;
using System.Collections.Generic;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;
using PUI = global::UI;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        // The game's own (B1692: RegisterChatCommands in BaseGameMode, StandardGameMode and
        // PublicGameMode), with its descriptions. /bots is left out: only the game's developers can use it.
        private static readonly KnownCommand[] GameCommands =
        {
            new KnownCommand("/vs", "", "Start a vote to start the game, or vote for it", "/votestart"),
            new KnownCommand("/vw", "", "Start a vote to return to warmup, or vote for it", "/votewarmup"),
            new KnownCommand("/ff", "", "Start a vote to forfeit the game, or vote for it", "/forfeit"),
            new KnownCommand("/vk", "<player>", "Start a vote to kick a player", "/votekick"),
            new KnownCommand("/help", "", "List the commands you can use on this server")
        };

        private static readonly KnownCommand[] GameAdminCommands =
        {
            new KnownCommand("/start", "", "Start the game"),
            new KnownCommand("/warmup", "", "Return to warmup"),
            new KnownCommand("/pause", "", "Pause the game"),
            new KnownCommand("/resume", "", "Resume the game", "/unpause"),
            new KnownCommand("/skip", "", "Skip to the next phase"),
            new KnownCommand("/time", "<seconds or m:ss>", "Set the time left in the current phase"),
            new KnownCommand("/kick", "<player>", "Kick a player"),
            new KnownCommand("/ban", "<player or Steam ID>", "Ban a player"),
            new KnownCommand("/unban", "<Steam ID>", "Unban a Steam ID"),
            new KnownCommand("/music next", "", "Play the next song for everyone"),
            new KnownCommand("/music pause", "", "Pause the music for everyone"),
            new KnownCommand("/music resume", "", "Resume the music for everyone"),
            new KnownCommand("/music play", "<song>", "Play a song for everyone"),
            new KnownCommand("/music list", "", "List the server's songs")
        };

        // Handled by this mod (LocalMute), so they work on every server.
        private static readonly KnownCommand[] LocalCommands =
        {
            new KnownCommand("/lmute", "<player>", "Mute a player's chat and voice for you only", "/lm"),
            new KnownCommand("/lunmute", "<player>", "Unmute a player you muted with /lmute", "/lum"),
            new KnownCommand("/lmuted", "", "List who you have muted")
        };

        // MuteMod's (AdminCommands.cs and VoteCommands.cs there).
        private static readonly KnownCommand[] MuteModCommands =
        {
            new KnownCommand("/y", "", "Vote yes on the current vote"),
            new KnownCommand("/votemute", "<player>", "Start a vote to mute a player for 10 minutes", "/vm"),
            new KnownCommand("/votepause", "", "Start a vote to pause the game", "/vp"),
            new KnownCommand("/voteresume", "", "Start a vote to resume the game", "/vr"),
            new KnownCommand("/votefaceoff", "", "Start a vote to call a faceoff", "/vf"),
            new KnownCommand("/votesettime", "<seconds>", "Start a vote to set the time left", "/vst"),
            new KnownCommand("/votesetgoals", "<blue or red> <goals>", "Start a vote to set a team's score", "/vsg"),
            new KnownCommand("/votesetstate", "<period>", "Start a vote to set the period", "/vss"),
            new KnownCommand("/w", "<player> <message>", "Whisper to a player", "/whisper"),
            new KnownCommand("/muted", "", "List who is muted"),
            new KnownCommand("/whoami", "", "Show your Steam ID, role and mute status")
        };

        private static readonly KnownCommand[] MuteModAdminCommands =
        {
            new KnownCommand("/mute", "<player> [time]", "Mute a player, for good or for a time like 15m", "/m"),
            new KnownCommand("/unmute", "<player>", "Unmute a player", "/um"),
            new KnownCommand("/ct", "<player> <team>", "Move a player to a team", "/changeteam"),
            new KnownCommand("/swap", "<player> <player>", "Swap two players"),
            new KnownCommand("/freeze", "<player or puck>", "Freeze a player or the puck", "/fp"),
            new KnownCommand("/unfreeze", "<player or puck>", "Unfreeze a player or the puck", "/ufp"),
            new KnownCommand("/freezeall", "", "Freeze everyone", "/fa"),
            new KnownCommand("/unfreezeall", "", "Unfreeze everyone", "/ufa"),
            new KnownCommand("/pauseall", "", "Freeze the players, the puck and the clock"),
            new KnownCommand("/resumeall", "", "Undo /pauseall"),
            new KnownCommand("/faceoff", "", "Call a faceoff", "/fo"),
            new KnownCommand("/settime", "<seconds>", "Set the time left", "/st"),
            new KnownCommand("/setgoals", "<blue or red> <goals>", "Set a team's score", "/sg"),
            new KnownCommand("/setstate", "<period>", "Set the period (4 is overtime)", "/ss"),
            new KnownCommand("/slap", "<player>", "Slap a player"),
            new KnownCommand("/jump", "<player>", "Launch a player into the air", "/j"),
            new KnownCommand("/admin", "", "List the commands your role can use")
        };

        private const string CommandListKey = "commands";
        private SlideOutWindow _commandPane;
        private UITK.Button _commandListButton;
        private readonly List<KeyValuePair<KnownCommand, UITK.Button>> _commandAdds = new List<KeyValuePair<KnownCommand, UITK.Button>>();

        private UITK.VisualElement MakeCommandPaneSlot()
        {
            _commandPane = new SlideOutWindow("CommandList", () => _ppkbWindow, CloseCommandList);
            _commandPane.Window.Title = "COMMAND LIST";
            return _commandPane.Slot;
        }

        // ------------------------------------------------------------------ which there are here

        /// <summary>
        /// The commands to suggest in chat. Once the server has listed its own, those of the game's it
        /// left out don't count. MuteMod's only with ENABLE MUTEMOD COMMANDS: nothing tells whether a
        /// server has it.
        /// </summary>
        internal static List<KnownCommand> CommandsForChat()
        {
            bool listed = ServerCommands.HasAnswered;
            var commands = new List<KnownCommand>();
            foreach (var command in GameCommands)
                if (!listed || ServerCommands.Has(FirstWord(command))) commands.Add(command);
            commands.AddRange(LocalCommands);
            int serversOwn = commands.Count;

            var me = PoncePuck.Compat.Game.LocalPlayer;
            bool admin = AdminModeEnabled || (!listed && me && PlayerUtils.HasPermission(me, PlayerPermission.Moderator));
            foreach (var command in GameAdminCommands)
                if (admin || (listed && ServerCommands.Has(FirstWord(command)))) commands.Add(command);
            if (AdminModeEnabled)
            {
                commands.AddRange(MuteModCommands);
                commands.AddRange(MuteModAdminCommands);
            }
            commands.InsertRange(serversOwn, OnlyHere(commands));
            return commands;
        }

        /// <summary>What the server listed that isn't among these.</summary>
        private static List<KnownCommand> OnlyHere(List<KnownCommand> known)
        {
            var others = new List<KnownCommand>();
            foreach (var command in ServerCommands.All)
                if (!known.Exists(k => k.IsCalled(command.Text) || FirstWord(k) == command.Text)) others.Add(command);
            return others;
        }

        // "/music next" is /music to the server.
        private static string FirstWord(KnownCommand command)
        {
            int space = command.Text.IndexOf(' ');
            return space < 0 ? command.Text : command.Text.Substring(0, space);
        }

        // ------------------------------------------------------------------ the window

        private void ToggleCommandList()
        {
            if (_commandPane.Shown != null) { CloseCommandList(); return; }
            _askedServer = false;
            BuildCommandList();
            _commandPane.Show(CommandListKey);
            PaintCommandList();
        }

        private void CloseCommandList()
        {
            _commandPane.Hide();
            PaintCommandList();
        }

        private void HideCommandListAtOnce()
        {
            if (_commandPane == null || _commandPane.Shown == null) return;
            _commandPane.HideAtOnce();
            PaintCommandList();
        }

        private void BuildCommandList()
        {
            var root = _commandPane.Content;
            root.Clear();
            _commandAdds.Clear();
            root.Add(GameUI.Note("ADD asks for a key right away. A command that needs a player or a number becomes a prefill: its key opens chat with the command typed in, and you add the rest."));
            root.Add(MakeServerGroup());
            root.Add(MakeCommandGroup("EVERYONE", GameCommands));
            root.Add(MakeCommandGroup("ONLY FOR YOU", LocalCommands));
            root.Add(MakeCommandGroup("SERVER ADMINS", GameAdminCommands));
            root.Add(MakeCommandGroup("SERVERS WITH MUTEMOD", MuteModCommands));
            if (_cmd.enableAdminSettings) root.Add(MakeCommandGroup("MUTEMOD ADMINS", MuteModAdminCommands));
        }

        private bool _askedServer;

        // The server's own, once it has listed them.
        private UITK.VisualElement MakeServerGroup()
        {
            var known = new List<KnownCommand>();
            foreach (var group in new[] { GameCommands, LocalCommands, GameAdminCommands, MuteModCommands }) known.AddRange(group);
            if (_cmd.enableAdminSettings) known.AddRange(MuteModAdminCommands);
            var others = OnlyHere(known);

            var box = new UITK.VisualElement();
            if (others.Count > 0) box.Add(MakeCommandGroup("ONLY ON THIS SERVER", others));
            else if (!ServerCommands.HasAnswered)
            {
                var ask = GameUI.Button("ASK THIS SERVER", AskServer);
                ask.SetEnabled(PoncePuck.Compat.Game.IsPlaying && !_askedServer);
                ask.style.alignSelf = UITK.Align.FlexStart;
                box.Add(ask);
            }
            string note = others.Count > 0 ? null
                : ServerCommands.HasAnswered ? "This server lists no commands besides the ones below."
                : _askedServer ? "Sent /help. This server's own commands show up here once it replies with a list."
                : PoncePuck.Compat.Game.IsPlaying ? "Sends /help in chat and adds the commands only this server has."
                : "Join a server to ask it for the commands only it has.";
            if (note != null)
            {
                var text = GameUI.Note(note);
                text.style.marginBottom = 22;
                box.Add(text);
            }
            return box;
        }

        private void AskServer()
        {
            if (!ServerCommands.Ask()) return;
            _askedServer = true;
            OnServerCommandsChanged();
        }

        // Redrawn, not shown again: it stays where it is.
        private void OnServerCommandsChanged()
        {
            if (_commandPane == null || _commandPane.Shown == null) return;
            BuildCommandList();
            PaintCommandList();
        }

        private UITK.VisualElement MakeCommandGroup(string title, IEnumerable<KnownCommand> commands)
        {
            var table = GameUI.Table(false, GameUI.Column("Command", title, grow: 1f), GameUI.Column("Actions", "", fit: true));
            table.style.marginBottom = 22;
            foreach (var command in commands)
            {
                var known = command;
                var name = StationLabel("", known.Description);
                name.Q<UITK.Label>().text = known.Usage;
                var add = GameUI.RowButton("ADD", () => AddKnownCommand(known));
                _commandAdds.Add(new KeyValuePair<KnownCommand, UITK.Button>(known, add));
                GameUI.AddRow(table, name, add);
            }
            return table;
        }

        private void AddKnownCommand(KnownCommand command)
        {
            var row = AddChatBindRow(command.IsPrefill, command.IsPrefill ? command.Text + " " : command.Text, null);
            if (row == null) return;
            OnChatBindsChanged();
            BindChatRow(row);
        }

        // Commands already in the tables can't be added twice; another key goes on with BIND there.
        private void PaintCommandList()
        {
            bool shown = _commandPane != null && _commandPane.Shown != null;
            GameUI.SetPrimary(_commandListButton, shown);
            if (!shown) return;
            foreach (var add in _commandAdds)
            {
                var rows = add.Key.IsPrefill ? _prefRows : _cmdRows;
                bool there = rows.Exists(r => string.Equals((r.Text.value ?? "").Trim(), add.Key.Text, StringComparison.OrdinalIgnoreCase));
                if (add.Value.enabledSelf != there) continue;   // painted that way already
                add.Value.SetEnabled(!there);
                var button = add.Value as PUI.UniversalButton;
                if (button != null) button.LabelText = there ? "ADDED" : "ADD";
                else add.Value.text = there ? "ADDED" : "ADD";
            }
        }
    }
}
