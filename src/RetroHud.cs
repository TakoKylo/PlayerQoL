using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UIElements;
using FontAsset = UnityEngine.TextCore.Text.FontAsset;
using GlyphRenderMode = UnityEngine.TextCore.LowLevel.GlyphRenderMode;
using Game = PoncePuck.Compat.Game;
using PUI = UI;

namespace PoncePuck.Keybinds
{
    /// <summary>How much of the game's HUD goes back to its look from before B323.</summary>
    public enum RetroLook
    {
        Off = 0,        // the game's own look
        Scorebug = 1,   // the score, the clock and the period
        Full = 2        // the chat, speed, stamina, goal messages and the Tab scoreboard too
    }

    /// <summary>
    /// The game's HUD the way it looked before the B323 update (May 2026), set in SETTINGS.
    ///
    /// All of the old HUD was one font, Poppins Regular, with the text engine's own bold and a hard
    /// drop shadow; the period line was Poppins Italic. Both fonts are in the mod (SIL Open Font
    /// License, cut down to Latin letters; the game's font fills in for the rest). The sizes, places
    /// and colors were measured on screenshots of the old builds at 1920x1080.
    ///
    /// It is all inline styles on the game's own elements, so nothing of the game is replaced, and
    /// turning it off takes them off again. The Reskin Loader sets text shadows and team colors the
    /// same way: the old shadow wins while this is on and theirs comes back after, and their team
    /// colors always win.
    /// </summary>
    internal static class RetroHud
    {
        public static RetroLook Look = RetroLook.Off;

        // ---- the old look, in the pixels of a 1080p screen
        private static readonly Color OldBlue = new Color32(0x14, 0x5C, 0xEB, 0xFF);
        private static readonly Color OldRed = new Color32(0xEB, 0x14, 0x14, 0xFF);
        private static readonly TextShadow BigShadow = Drop(4f);      // 48px text and up
        private static readonly TextShadow SmallShadow = Drop(2f);    // 24px text
        private static readonly TextShadow NoShadow = new TextShadow { offset = Vector2.zero, blurRadius = 0f, color = Color.clear };

        private static TextShadow Drop(float distance)
        {
            return new TextShadow { offset = new Vector2(distance, distance), blurRadius = 0f, color = new Color(0f, 0f, 0f, 0.5f) };
        }

        // ------------------------------------------------------------------ parts

        /// <summary>One of the game's views, and how it gets its old look.</summary>
        private sealed class Part
        {
            public string Name;
            public RetroLook From;                       // the first setting that includes it
            public Func<UIView> Find;
            public Action<VisualElement, bool> Style;    // puts the old look on, or takes it off
            public Action Keep;                          // every frame while it is on
            public VisualElement View;                   // the view that has it on
        }

        private static readonly Part[] Parts =
        {
            new Part { Name = "scorebug", From = RetroLook.Scorebug, Find = () => Game.View<UIGameState>(), Style = StyleScorebug, Keep = KeepScorebug },
            new Part { Name = "chat", From = RetroLook.Full, Find = () => Game.Chat, Style = StyleChat, Keep = KeepChat },
            new Part { Name = "speed and stamina", From = RetroLook.Full, Find = () => Game.View<UIHUD>(), Style = StyleHud },
            new Part { Name = "goal messages", From = RetroLook.Full, Find = () => Game.View<UIAnnouncements>(), Style = StyleGoals, Keep = KeepGoals },
            new Part { Name = "scoreboard", From = RetroLook.Full, Find = () => _statsSkinStays ? null : Game.Scoreboard, Style = StyleBoard, Keep = KeepBoard }
        };

        private static bool _on;      // some part may have the old look on

        public static void Patch(Harmony h)
        {
            TryPatch(h, typeof(UIChat), "GetChatMessagePrefix", null, nameof(ChatPrefix_Postfix));
            TryPatch(h, typeof(UIChat), "UpdateChatMessageRow", nameof(ChatRow_Prefix), nameof(ChatRow_Postfix));
            TryPatch(h, typeof(UIScoreboard), "Render", null, nameof(BoardRender_Postfix));
            _harmony = h;
            _statsSkinStays = false;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) MeetStatsMod(assembly);
        }

        private static void TryPatch(Harmony h, Type type, string method, string prefix, string postfix)
        {
            try
            {
                var target = AccessTools.Method(type, method);
                if (target == null) throw new MissingMethodException(type.Name + "." + method);
                h.Patch(target,
                    prefix: prefix != null ? new HarmonyMethod(typeof(RetroHud), prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(typeof(RetroHud), postfix) : null);
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Old HUD look patch failed: " + e.Message); }
        }

        /// <summary>Once a frame. A new setting, or a view the game has built again, is picked up here.</summary>
        public static void Tick()
        {
            if (Look == RetroLook.Off && !_on) return;
            var look = Look != RetroLook.Off && Game.Root != null && LoadFonts() ? Look : RetroLook.Off;
            foreach (var part in Parts)
            {
                try { TickPart(part, look >= part.From && look != RetroLook.Off); }
                catch (Exception e) { Warn(part.Name, e); }
            }
            KeepShades();
            _on = look != RetroLook.Off;
        }

        private static void TickPart(Part part, bool on)
        {
            var owner = on ? part.Find() : null;
            var view = owner != null ? owner.View : null;
            if (view != part.View)
            {
                var before = part.View;
                part.View = null;
                if (before != null) part.Style(before, false);
                part.View = view;
                if (view != null) part.Style(view, true);
            }
            if (part.View != null && part.Keep != null) part.Keep();
        }

        /// <summary>The mod is turned off: give the game its own look back.</summary>
        public static void Reset()
        {
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
            foreach (var part in Parts)
            {
                try { TickPart(part, false); } catch { }
            }
            _on = false;
        }

        private static readonly HashSet<string> _warned = new HashSet<string>();

        private static void Warn(string what, Exception e)
        {
            if (_warned.Add(what + e.Message)) Debug.LogWarning("[PPKB] Old HUD look, " + what + ": " + e);
        }

        // ------------------------------------------------------------------ fonts

        private static FontAsset _regular, _italic;
        private static bool _fontsFailed;

        private static bool LoadFonts()
        {
            if (_regular != null && _italic != null) return true;
            if (_fontsFailed) return false;
            try
            {
                string folder = Path.Combine(KeybindRunner.PlayerQoLDir, "fonts");
                Directory.CreateDirectory(folder);
                Unpack(folder, "OFL.txt");
                var regular = LoadFont(folder, "Poppins-Regular.ttf");
                _italic = LoadFont(folder, "Poppins-Italic.ttf");
                _regular = regular;
                return true;
            }
            catch (Exception e)
            {
                _fontsFailed = true;
                Debug.LogWarning("[PPKB] The old HUD look is off, its fonts can't be loaded: " + e);
                return false;
            }
        }

        // The text engine reads letters from the font file as they come up, so the file has to stay.
        private static FontAsset LoadFont(string folder, string file)
        {
            string path = Unpack(folder, file);
            var font = FontAsset.CreateFontAsset(path, 0, 90, 9, GlyphRenderMode.SDFAA, 1024, 1024);
            if (font == null) throw new InvalidDataException("not a font: " + path);
            font.name = Path.GetFileNameWithoutExtension(file);
            font.hideFlags = HideFlags.HideAndDontSave;
            // Other alphabets and emoji look as they do in the game.
            var own = Game.Root.resolvedStyle.unityFontDefinition.fontAsset;
            if (own != null) font.fallbackFontAssetTable = new List<FontAsset> { own };
            return font;
        }

        private static string Unpack(string folder, string file)
        {
            string path = Path.Combine(folder, file);
            using (var packed = Assembly.GetExecutingAssembly().GetManifestResourceStream("PoncePuck.Fonts." + file))
            {
                if (packed == null) throw new FileNotFoundException("not in the mod: " + file);
                if (File.Exists(path) && new FileInfo(path).Length == packed.Length) return path;
                using (var target = File.Create(path)) packed.CopyTo(target);
            }
            return path;
        }

        // ------------------------------------------------------------------ styles: a value while on, the theme's own while off

        private static StyleLength Px(bool on, float value) { return on ? new StyleLength(value) : new StyleLength(StyleKeyword.Null); }
        private static StyleFloat Num(bool on, float value) { return on ? new StyleFloat(value) : new StyleFloat(StyleKeyword.Null); }
        private static StyleColor Fill(bool on, Color value) { return on ? new StyleColor(value) : new StyleColor(StyleKeyword.Null); }

        private static StyleEnum<T> Pick<T>(bool on, T value) where T : struct, IConvertible
        {
            return on ? new StyleEnum<T>(value) : new StyleEnum<T>(StyleKeyword.Null);
        }

        // The font for an element and all that is in it.
        private static void Font(bool on, VisualElement element, FontAsset font)
        {
            element.style.unityFontDefinition = on ? new StyleFontDefinition(FontDefinition.FromSDFFont(font)) : new StyleFontDefinition(StyleKeyword.Null);
        }

        private static void Letters(bool on, VisualElement element, FontAsset font, float size, FontStyle weight)
        {
            Font(on, element, font);
            element.style.fontSize = Px(on, size);
            element.style.unityFontStyleAndWeight = Pick(on, weight);
        }

        // A team color, unless another mod has put its own there.
        private static void TeamColor(bool on, VisualElement element, Color color)
        {
            var now = element.style.color;
            bool mine = now.keyword == StyleKeyword.Undefined && (now.value == OldBlue || now.value == OldRed);
            if (now.keyword != StyleKeyword.Null && !mine) return;
            if (on ? mine && now.value == color : !mine) return;
            element.style.color = Fill(on, color);
        }

        // ------------------------------------------------------------------ shadows

        private sealed class Shade
        {
            public TextShadow Ours;
            public StyleTextShadow Theirs;      // what was there: nothing, or another mod's
        }

        private static readonly Dictionary<VisualElement, Shade> _shades = new Dictionary<VisualElement, Shade>();
        private static readonly List<VisualElement> _shadesGone = new List<VisualElement>();

        private static void Shadow(bool on, VisualElement element, TextShadow shadow)
        {
            Shade shade;
            bool known = _shades.TryGetValue(element, out shade);
            if (on)
            {
                if (!known) _shades[element] = shade = new Shade { Ours = shadow };
                KeepShade(element, shade);
            }
            else if (known)
            {
                element.style.textShadow = shade.Theirs;
                _shades.Remove(element);
            }
        }

        // The Reskin Loader puts its own shadow on all the HUD's text when a view shows or a message comes in.
        private static void KeepShades()
        {
            foreach (var pair in _shades)
            {
                if (pair.Key.panel == null) _shadesGone.Add(pair.Key);
                else KeepShade(pair.Key, pair.Value);
            }
            if (_shadesGone.Count == 0) return;
            foreach (var element in _shadesGone) _shades.Remove(element);
            _shadesGone.Clear();
        }

        private static void KeepShade(VisualElement element, Shade shade)
        {
            var now = element.style.textShadow;
            if (now.keyword == StyleKeyword.Undefined && now.value == shade.Ours) return;
            shade.Theirs = now;
            element.style.textShadow = shade.Ours;
        }

        // ------------------------------------------------------------------ scorebug

        private static Label _blueScore, _redScore;

        private static void StyleScorebug(VisualElement view, bool on)
        {
            var score = view.Q("Score");
            score.style.marginTop = Px(on, -12f);
            _blueScore = score.Q<Label>("BlueScoreLabel");
            _redScore = score.Q<Label>("RedScoreLabel");
            var clock = score.Q<Label>("TimeLabel");
            foreach (var label in new[] { _blueScore, clock, _redScore })
            {
                Letters(on, label, _regular, 48f, FontStyle.Bold);
                Shadow(on, label, BigShadow);
                label.style.marginRight = Px(on, 0f);
            }
            TeamColor(on, _blueScore, OldBlue);
            TeamColor(on, _redScore, OldRed);

            // The clock's box was 256px wide, which is what kept the scores apart. A longer clock (a mod
            // that shows milliseconds) makes it wider.
            clock.style.minWidth = Px(on, 256f);
            clock.style.paddingLeft = clock.style.paddingRight = Px(on, 24f);
            clock.style.unityTextAlign = Pick(on, TextAnchor.MiddleCenter);

            var period = view.Q<Label>("PhaseLabel");
            Letters(on, period, _italic, 36f, FontStyle.Bold);
            Shadow(on, period, NoShadow);
        }

        private static void KeepScorebug()
        {
            TeamColor(true, _blueScore, OldBlue);
            TeamColor(true, _redScore, OldRed);
        }

        // ------------------------------------------------------------------ chat

        private const float ChatWidth = 660f, ChatLine = 34f;
        private const int ChatLines = 7;
        private const string ChatLineClass = "ppkb-retro-line";

        private static bool _chatOn;
        private static ScrollView _messages;
        private static readonly MethodInfo _markDirty = AccessTools.Method(typeof(UIView), "MarkDirty");
        private static readonly FieldInfo _chatRows = AccessTools.Field(typeof(UIChat), "chatMessageRows");

        private static void StyleChat(VisualElement view, bool on)
        {
            _chatOn = on;
            var chat = view.Q("Chat");
            var quickChat = view.Q("QuickChat");
            _messages = chat.Q<ScrollView>();
            chat.style.width = Px(on, ChatWidth);
            _messages.style.height = Px(on, ChatLines * ChatLine);
            // Not on the whole chat: the mod's own lists open inside it, and they are the game's menus of today.
            foreach (var part in new[] { _messages, chat.Q("Input"), quickChat }) Font(on, part, _regular);
            Shadow(on, quickChat, SmallShadow);                 // its lines, which come and go, take this over
            Shadow(on, quickChat.Q<Label>(), SmallShadow);      // its title stays, and gets the Reskin Loader's

            foreach (var line in view.Query<Label>(null, "chatMessage").ToList())
                if (on || line.ClassListContains(ChatLineClass)) StyleChatLine(line, on);

            // The lines' text comes back with the next redraw; the system lines' words are kept by the row.
            var ui = Game.Chat;
            if (!on && ui != null)
            {
                var rows = _chatRows != null ? _chatRows.GetValue(ui) as KeyedElementList<ChatMessage, UIChatMessage> : null;
                if (rows != null) foreach (var row in rows) SwapSystemLine(row.Value, false);
            }
            if (ui != null && _markDirty != null) _markDirty.Invoke(ui, null);
        }

        // The Reskin Loader has a setting for the least height of the chat. That goes up to the next whole
        // line here, or the one at the top would be cut in half.
        private static void KeepChat()
        {
            float height = Mathf.Max(ChatLines, Mathf.Ceil(_messages.resolvedStyle.minHeight.value / ChatLine)) * ChatLine;
            if (_messages.style.height.value.value != height) _messages.style.height = height;
        }

        private static void StyleChatLine(Label line, bool on)
        {
            line.EnableInClassList(ChatLineClass, on);
            line.style.paddingLeft = Px(on || IsHighlighted(line), IsHighlighted(line) ? 5f : 0f);
            line.style.paddingRight = Px(on, 0f);
            Shadow(on, line, SmallShadow);
            // The game pins the height of a wrapped line (UIChat.PinLabelHeight) and never takes it back:
            // it measures again now, in the other font.
            line.style.height = StyleKeyword.Null;
        }

        // A message that mentions you (Mentions.Highlight) has a yellow edge, and the padding that goes with it.
        private static bool IsHighlighted(Label line)
        {
            return line.style.borderLeftWidth.keyword != StyleKeyword.Null;
        }

        // The name in front of a player's message.
        private static void ChatPrefix_Postfix(ref string __result)
        {
            if (!_chatOn) return;
            try { __result = OldColors(__result); }
            catch (Exception e) { Warn("chat names", e); }
        }

        private static void ChatRow_Prefix(ChatMessage chatMessage, UIChatMessage uiChatMessage)
        {
            if (!_chatOn || chatMessage == null || uiChatMessage == null || !chatMessage.IsSystem) return;
            try { SwapSystemLine(uiChatMessage, true); }
            catch (Exception e) { Warn("system messages", e); }
        }

        [HarmonyPriority(Priority.Last)]       // after Mentions, which gives a highlighted line its padding
        private static void ChatRow_Postfix(UIChatMessage uiChatMessage)
        {
            if (!_chatOn || uiChatMessage == null) return;
            try
            {
                var line = uiChatMessage.VisualElement.Q<Label>();
                if (line == null) return;
                if (!line.ClassListContains(ChatLineClass)) { StyleChatLine(line, true); return; }
                Shadow(true, line, SmallShadow);
                if (!IsHighlighted(line) && line.style.paddingLeft.keyword == StyleKeyword.Null) line.style.paddingLeft = 0f;
            }
            catch (Exception e) { Warn("chat lines", e); }
        }

        // The game puts a system message's words together once and keeps them with the row, so that is
        // where the old colors go in.
        private sealed class SystemLine { public string Game, Old; }

        private static readonly ConditionalWeakTable<UIChatMessage, SystemLine> _systemLines = new ConditionalWeakTable<UIChatMessage, SystemLine>();

        private static void SwapSystemLine(UIChatMessage row, bool on)
        {
            SystemLine line;
            bool swapped = _systemLines.TryGetValue(row, out line);
            if (on == swapped) return;
            if (on)
            {
                line = new SystemLine { Game = row.Content, Old = OldSystemLine(row.Content) };
                row.Content = line.Old;
                _systemLines.Add(row, line);
            }
            else
            {
                if (row.Content == line.Old) row.Content = line.Game;
                _systemLines.Remove(row);
            }
        }

        // ------------------------------------------------------------------ the old chat's colors

        // The game's own team colors (PlayerUtils.GetTeamColorHex) and what they used to be.
        private static readonly string[][] TeamTags =
        {
            new[] { "<color=#3b82f6>", "<color=#145CEB>" },
            new[] { "<color=#d13333>", "<color=#EB1414>" },
            new[] { "<color=#404040>", "<color=#808080>" }
        };

        // System messages were white: ChatConstants.SERVER_COLOR (grey) and GAME_COLOR (yellow) are new.
        private static readonly string[] SystemTags = { "<color=#b8b8b8>", "<color=#ffe97f>" };
        private const string White = "<color=#FFFFFF>", OldGrey = "<color=#808080>";
        private const string ColorTag = "<color=", ColorEnd = "</color>";

        /// <summary>A team's color in chat: the old one while the chat has the old look.</summary>
        public static Color ChatColor(PlayerTeam team)
        {
            var color = PlayerUtils.GetTeamColor(team);
            if (!_chatOn) return color;
            string tag = ColorTag + "#" + ColorUtility.ToHtmlStringRGB(color) + ">";
            if (string.Equals(tag, TeamTags[0][0], StringComparison.OrdinalIgnoreCase)) return OldBlue;
            if (string.Equals(tag, TeamTags[1][0], StringComparison.OrdinalIgnoreCase)) return OldRed;
            return color;
        }

        /// <summary>
        /// A chat text with its team colors as they were: the old shades, and bold. Team colors another
        /// mod has changed stay, and get the bold.
        /// </summary>
        private static string OldColors(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf(ColorTag, StringComparison.OrdinalIgnoreCase) < 0) return text;
            var result = new StringBuilder(text.Length + 32);
            var open = new Stack<bool>();          // for each open <color>: is it a team's (and bold)?
            int at = 0;
            while (at < text.Length)
            {
                int start = text.IndexOf(ColorTag, at, StringComparison.OrdinalIgnoreCase);
                int end = text.IndexOf(ColorEnd, at, StringComparison.OrdinalIgnoreCase);
                if (end >= 0 && (start < 0 || end < start))
                {
                    result.Append(text, at, end - at).Append(ColorEnd);
                    if (open.Count > 0 && open.Pop()) result.Append("</b>");
                    at = end + ColorEnd.Length;
                    continue;
                }
                int close = start >= 0 ? text.IndexOf('>', start) : -1;
                if (close < 0) break;
                string tag = text.Substring(start, close - start + 1), old;
                bool team = IsTeamTag(tag, out old);
                result.Append(text, at, start - at).Append(team ? "<b>" : string.Empty).Append(old);
                open.Push(team);
                at = close + 1;
            }
            result.Append(text, at, text.Length - at);
            // A name with a color tag of its own left open: the bold ends here all the same.
            while (open.Count > 0) if (open.Pop()) result.Append("</b>");
            return result.ToString();
        }

        private static bool IsTeamTag(string tag, out string old)
        {
            foreach (var team in TeamTags)
                if (string.Equals(tag, team[0], StringComparison.OrdinalIgnoreCase)) { old = team[1]; return true; }
            foreach (var system in SystemTags)
                if (string.Equals(tag, system, StringComparison.OrdinalIgnoreCase)) { old = White; return false; }
            old = tag;
            foreach (var team in new[] { PlayerTeam.Blue, PlayerTeam.Red })
                if (string.Equals(PlayerUtils.WrapInTeamColor(string.Empty, team), tag + ColorEnd, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // A system message with the old colors. Names in them were bold, and in the color of the team
        // that was joined, or grey for someone who has only just come in.
        private static string OldSystemLine(string content)
        {
            if (string.IsNullOrEmpty(content)) return content;
            const string nameEnd = "</player>", joinedTeam = nameEnd + " joined team " + ColorTag, joined = nameEnd + " has joined the server";
            string before = "<b>", after = "</b>";
            int at = content.IndexOf(joinedTeam, StringComparison.Ordinal);
            int close = at >= 0 ? content.IndexOf('>', at + joinedTeam.Length) : -1;
            string old;
            if (close >= 0)
            {
                int start = at + joinedTeam.Length - ColorTag.Length;
                IsTeamTag(content.Substring(start, close - start + 1), out old);
                before += old;
                after = ColorEnd + after;
            }
            else if (content.IndexOf(joined, StringComparison.Ordinal) >= 0)
            {
                before += OldGrey;
                after = ColorEnd + after;
            }
            return OldColors(content).Replace("<player=", before + "<player=").Replace(nameEnd, nameEnd + after);
        }

        // ------------------------------------------------------------------ speed and stamina

        private static VisualElement _lowStamina;

        private static void StyleHud(VisualElement view, bool on)
        {
            // The speed was at the bottom left, where the team's name is now.
            var speed = view.Q("Speed");
            speed.style.left = Px(on, 0f);
            speed.style.bottom = Px(on, 0f);
            speed.style.marginLeft = Px(on, 0f);
            speed.style.translate = on ? new StyleTranslate(new Translate(0f, 0f)) : new StyleTranslate(StyleKeyword.Null);
            Label number = speed.Q<Label>("SpeedLabel"), units = speed.Q<Label>("UnitsLabel");
            foreach (var label in new[] { number, units })
            {
                Letters(on, label, _regular, 24f, FontStyle.Bold);
                Shadow(on, label, SmallShadow);
            }
            number.style.minWidth = Px(on, 64f);
            number.style.marginRight = Px(on, 0f);
            view.Q("TeamIndicator").style.display = Pick(on, DisplayStyle.None);

            // A white bar with its first quarter, the part that is too low to sprint, always in orange.
            var bar = view.Q<ProgressBar>("StaminaProgressBar");
            bar.style.width = Px(on, 472f);
            bar.style.backgroundColor = Fill(on, new Color(0f, 0f, 0f, 0.1f));
            bar.Q(null, AbstractProgressBar.progressUssClassName).style.backgroundColor = Fill(on, Color.white);
            if (_lowStamina != null) _lowStamina.RemoveFromHierarchy();
            _lowStamina = null;
            if (!on) return;
            _lowStamina = new VisualElement { name = "PPKB_RetroLowStamina", pickingMode = PickingMode.Ignore };
            _lowStamina.style.position = Position.Absolute;
            _lowStamina.style.left = 0f;
            _lowStamina.style.top = 0f;
            _lowStamina.style.bottom = 0f;
            _lowStamina.style.width = Length.Percent(25f);
            _lowStamina.style.backgroundColor = (Color)new Color32(255, 125, 0, 191);
            bar.hierarchy.Add(_lowStamina);
        }

        // ------------------------------------------------------------------ goal messages

        private static VisualElement _goal;
        private static Label _goalHeader;

        private static void StyleGoals(VisualElement view, bool on)
        {
            _goal = view.Q("Score");
            _goalHeader = _goal.Q<Label>("HeaderLabel");
            foreach (var label in _goal.Query<Label>().ToList())
            {
                bool small = label.name == "AssistLabel";
                Letters(on, label, _regular, label == _goalHeader ? 64f : small ? 24f : 48f, FontStyle.Bold);
                Shadow(on, label, small ? SmallShadow : BigShadow);
            }
            if (!on) TeamColor(false, _goalHeader, OldBlue);
        }

        private static void KeepGoals()
        {
            if (_goal.style.display.value == DisplayStyle.None) return;
            TeamColor(true, _goalHeader, _goal.ClassListContains("teamBlue") ? OldBlue : OldRed);
        }

        // ------------------------------------------------------------------ the Tab scoreboard

        private const string RowClass = "ppkb-retro-row", HoverClass = "ppkb-retro-hover", StarName = "PPKB_RetroStar";
        private static readonly Color RowBlue = new Color32(39, 75, 172, 255);
        private static readonly Color RowRed = new Color32(172, 39, 40, 255);
        private static readonly Color RowGrey = new Color32(99, 99, 99, 255);
        private static readonly Color TitleGrey = new Color32(47, 47, 47, 255);
        private static readonly Color Gold = new Color32(241, 196, 15, 255);

        // The old table was 960 wide and had POS, NAME, G, A, P and PING. It is wider by the two new
        // columns, so that there is as much room for the names as there was.
        private const float NewColumn = 68f, BoardWidth = 960f + 2 * NewColumn;
        private static readonly Dictionary<string, float> ColumnWidths = new Dictionary<string, float>
        {
            { "Position", 94f }, { "Goals", 64f }, { "Assists", 64f }, { "Points", 64f },
            { "ShotsOnGoal", NewColumn }, { "SavePercentage", NewColumn }, { "Ping", 110f }
        };

        private static bool _boardOn, _boardShadow;
        private static PUI.Table _players;
        private static Label _boardTitle;
        private static VisualElement _boardBadge;
        private static readonly Dictionary<PUI.TableColumn, float> _gameWidths = new Dictionary<PUI.TableColumn, float>();

        private static void StyleBoard(VisualElement view, bool on)
        {
            _boardOn = on;
            if (on) TakeOffStatsSkin();
            var window = view.Q<PUI.Window>("Scoreboard");
            var header = window.Q("Header");
            _players = window.Q<PUI.Table>("Players");
            window.style.width = Px(on, BoardWidth);
            if (on) _boardShadow = window.Shadow;
            window.Shadow = !on && _boardShadow;
            // Not on the whole window: Ponce Arena's pages open inside it, and they are not part of the old game.
            foreach (var part in new[] { header, _players }) Letters(on, part, _regular, 24f, FontStyle.Normal);

            // SCOREBOARD on the left; the server's name and the number of players under each other on the right.
            header.style.height = Px(on, 76f);
            header.style.paddingTop = Px(on, 8f);
            header.style.flexDirection = Pick(on, FlexDirection.Column);
            header.style.alignItems = Pick(on, Align.FlexEnd);
            Label server = header.Q<Label>("TitleLabel"), count = header.Q<Label>("DetailLabel");
            foreach (var label in new[] { server, count })
            {
                label.style.fontSize = Px(on, 24f);
                label.style.marginRight = Px(on, 0f);
            }
            server.style.unityFontStyleAndWeight = Pick(on, FontStyle.Bold);
            server.style.flexGrow = Num(on, 0f);
            server.style.maxWidth = Px(on, BoardWidth - 414f);      // up to SCOREBOARD with a badge in front
            server.style.overflow = Pick(on, Overflow.Hidden);
            server.style.textOverflow = Pick(on, TextOverflow.Ellipsis);
            server.style.whiteSpace = Pick(on, WhiteSpace.NoWrap);
            count.style.color = Fill(on, Color.white);
            _boardBadge = header.Q("HeaderIcon");
            _boardBadge.style.position = Pick(on, Position.Absolute);
            _boardBadge.style.left = Px(on, 16f);
            _boardBadge.style.top = Px(on, 22f);
            if (_boardTitle != null) _boardTitle.RemoveFromHierarchy();
            _boardTitle = null;
            if (on)
            {
                _boardTitle = new Label("SCOREBOARD") { name = "PPKB_RetroTitle", pickingMode = PickingMode.Ignore };
                _boardTitle.style.position = Position.Absolute;
                _boardTitle.style.left = 16f;
                _boardTitle.style.top = 8f;
                Letters(true, _boardTitle, _regular, 48f, FontStyle.Normal);
                window.Add(_boardTitle);
            }

            var content = window.Q("Content");
            content.style.paddingTop = content.style.paddingBottom = content.style.paddingLeft = content.style.paddingRight = Px(on, 8f);

            var titles = _players.Q("TableHeader");
            titles.style.paddingTop = titles.style.paddingBottom = Px(on, 16f);
            titles.style.paddingLeft = Px(on, 0f);
            titles.style.marginBottom = Px(on, 0f);
            var fill = titles.style.backgroundColor;       // Ponce Arena has one of its own for it, which stays
            if (on ? fill.keyword == StyleKeyword.Null : fill.value == TitleGrey) titles.style.backgroundColor = Fill(on, TitleGrey);
            titles.style.unityFontStyleAndWeight = Pick(on, FontStyle.Bold);
            foreach (var column in _players.GetColumns())
            {
                float width;
                if (on && ColumnWidths.TryGetValue(column.name, out width))
                {
                    _gameWidths[column] = column.Width;
                    column.Width = width;
                }
                else if (!on && _gameWidths.TryGetValue(column, out width)) column.Width = width;
                StyleCell(column, on);
            }
            if (!on) _gameWidths.Clear();
            foreach (var row in _players.RowContainer.Children())
                if (on || row.ClassListContains(RowClass)) StyleRow(row, on);

            var ui = Game.Scoreboard;
            if (ui != null && _markDirty != null) _markDirty.Invoke(ui, null);
        }

        private static void StyleCell(VisualElement cell, bool on)
        {
            if (cell.name == "Username") cell.style.paddingLeft = Px(on, 16f);
            else if (cell.name != "Ping" && ColumnWidths.ContainsKey(cell.name)) cell.style.justifyContent = Pick(on, Justify.Center);
        }

        private static void StyleRow(VisualElement row, bool on)
        {
            row.style.minHeight = Px(on, 0f);
            row.style.paddingTop = row.style.paddingBottom = row.style.paddingLeft = Px(on, 0f);
            row.style.marginBottom = Px(on, 0f);
            row.style.borderLeftWidth = Num(on, 0f);
            // The game gives new rows their columns' widths; these are the ones that were there before.
            var columns = _players.GetColumns();
            for (int i = 0; i < columns.Count && i < row.childCount; i++)
            {
                columns[i].ApplyLayout(row[i]);
                StyleCell(row[i], on);
            }
            if (on && !row.ClassListContains(RowClass))
            {
                row.AddToClassList(RowClass);
                row.RegisterCallback<PointerEnterEvent>(OnRowEnter);
                row.RegisterCallback<PointerLeaveEvent>(OnRowLeave);
            }
            else if (!on)
            {
                row.RemoveFromClassList(RowClass);
                row.RemoveFromClassList(HoverClass);
                row.UnregisterCallback<PointerEnterEvent>(OnRowEnter);
                row.UnregisterCallback<PointerLeaveEvent>(OnRowLeave);
            }
            PaintRow(row, on);
        }

        private static void OnRowEnter(PointerEnterEvent e) { Hover((VisualElement)e.currentTarget, true); }
        private static void OnRowLeave(PointerLeaveEvent e) { Hover((VisualElement)e.currentTarget, false); }

        private static void Hover(VisualElement row, bool over)
        {
            row.EnableInClassList(HoverClass, over);
            try { PaintRow(row, _boardOn); }
            catch (Exception e) { Warn("scoreboard row", e); }
        }

        // The whole row in the team's color. Under the mouse or with its menu open it is the game's own
        // white with black text, and a color another mod has given the row stays.
        // It is a picture that lies over the row's own color. The Reskin Loader sets that color again
        // each time a ping changes, right before the frame is drawn: with ours there, the rows flickered.
        private static void PaintRow(VisualElement row, bool on)
        {
            bool old = on && !row.ClassListContains(HoverClass) && !row.ClassListContains("contextMenuTarget") && !row.ClassListContains("selected");
            bool paint = old && row.style.backgroundColor.keyword == StyleKeyword.Null;
            // The row's edge has the team colors you have picked in the Reskin Loader, if any. The old rows
            // were the team's color, half see-through over the table's grey.
            var edge = row.style.borderLeftColor;
            var color = edge.keyword != StyleKeyword.Null ? Color.Lerp(TitleGrey.linear, edge.value.linear, 0.48f).gamma
                : row.ClassListContains("teamBlue") ? RowBlue : row.ClassListContains("teamRed") ? RowRed : RowGrey;
            var now = row.style.unityBackgroundImageTintColor;
            bool painted = now.keyword != StyleKeyword.Null;
            if (paint ? !painted || now.value != color : painted)
            {
                row.style.backgroundImage = paint ? new StyleBackground(Texture2D.whiteTexture) : new StyleBackground(StyleKeyword.Null);
                row.style.unityBackgroundImageTintColor = Fill(paint, color);
            }

            // An admin's whole name is in a dark color now, which can't be read on these rows. It used to
            // be a star in that color in front of the name.
            var name = row.Q<Label>("UsernameLabel");
            if (name == null) return;
            bool admin = row.ClassListContains("moderator") || row.ClassListContains("admin") || row.ClassListContains("developer");
            var star = row.Q<Label>(StarName);
            if (on && admin && star == null)
            {
                star = new Label("*") { name = StarName, pickingMode = PickingMode.Ignore };
                star.style.unityFontStyleAndWeight = FontStyle.Bold;
                star.style.marginRight = 0f;
                name.parent.Insert(name.parent.IndexOf(name), star);
            }
            else if (star != null && !(on && admin)) { star.RemoveFromHierarchy(); star = null; }
            if (star != null)
                star.style.color = (Color)(row.ClassListContains("developer") ? new Color32(0x71, 0x36, 0x8A, 255)
                    : row.ClassListContains("admin") ? new Color32(0x99, 0x2D, 0x22, 255) : new Color32(0x20, 0x66, 0x94, 255));
            Ink(name, old && admin, row.ClassListContains("supporter") ? Gold : Color.white);
            // A rating (on competitive servers) is in its tier's color, and some of those are blue or red.
            var rating = row.Q<Label>("ValueLabel");
            if (rating != null) Ink(rating, old, Color.white);
        }

        // Another color for a text whose own can't be read on a team's color.
        private static void Ink(Label text, bool on, Color color)
        {
            var now = text.style.color;
            bool ours = now.keyword == StyleKeyword.Undefined && (now.value == Gold || now.value == Color.white);
            if (on ? now.keyword == StyleKeyword.Null : ours) text.style.color = Fill(on, color);
        }

        [HarmonyPriority(Priority.Last)]
        private static void BoardRender_Postfix()
        {
            if (!_boardOn || _players == null) return;
            try
            {
                foreach (var row in _players.RowContainer.Children())
                {
                    if (!row.ClassListContains(RowClass)) StyleRow(row, true);
                    else PaintRow(row, true);
                    var position = row.Q("Position");
                    var text = position != null ? position.Q<Label>() : null;
                    if (text != null && string.IsNullOrEmpty(text.text)) text.text = "N/A";
                }
            }
            catch (Exception e) { Warn("scoreboard rows", e); }
        }

        // Teams change and menus open without the table being drawn again.
        private static void KeepBoard()
        {
            var ui = Game.Scoreboard;
            if (ui == null || !ui.IsVisible) return;
            foreach (var row in _players.RowContainer.Children())
                if (row.ClassListContains(RowClass)) PaintRow(row, true);
            // Stats Tooltip UI puts a badge in the header on PHL's servers.
            float left = _boardBadge.resolvedStyle.display == DisplayStyle.None ? 16f : 60f;
            if (_boardTitle.style.left.value.value != left) _boardTitle.style.left = left;
        }

        // ------------------------------------------------------------------ Stats Tooltip UI

        // That mod has a look of its own for the scoreboard. It sets the same styles on the same rows, and
        // each look puts back what it found, so they can't be on together: while the old scoreboard is on,
        // that mod gets no look to work with. Its stat cards and all else it does stay.
        private const string StatsMod = "StatsTooltip", StatsSkin = "StatsTooltip.Stats+ScoreboardSkin";

        private static Harmony _harmony;
        private static FieldInfo _statsSkin;         // the look it has on now
        private static MethodInfo _statsSkinOff;
        private static bool _statsSkinStays;         // it has changed, and its look can't be kept off

        // A server can bring it in at any time.
        private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs e) { MeetStatsMod(e.LoadedAssembly); }

        private static void MeetStatsMod(Assembly assembly)
        {
            try
            {
                if (assembly.GetName().Name != StatsMod) return;
                var type = assembly.GetType(StatsSkin, true);
                var put = AccessTools.Method(type, "For");
                var skin = AccessTools.Field(type, "active");
                var off = AccessTools.Method(type, "Dispose");
                if (put == null || skin == null || off == null) throw new MissingMemberException(StatsSkin);
                _harmony.Patch(put, prefix: new HarmonyMethod(typeof(RetroHud), nameof(StatsSkin_Prefix)));
                _statsSkin = skin;
                _statsSkinOff = off;
            }
            catch (Exception e)
            {
                _statsSkinStays = true;
                Debug.LogWarning("[PPKB] The old HUD look leaves the scoreboard to Stats Tooltip UI: " + e.Message);
            }
        }

        private static bool StatsSkin_Prefix() { return !_boardOn; }

        private static void TakeOffStatsSkin()
        {
            var skin = _statsSkin != null ? _statsSkin.GetValue(null) : null;
            if (skin != null) _statsSkinOff.Invoke(skin, null);
        }
    }
}
