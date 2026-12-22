// @mentions in the game's chat: names light up, and a message that mentions you gets a highlight,
// stays bright longer and has its own sound. ChatPicker is the list that opens on @ (and
// for commands), MentionText the matching.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.UIElements;
using Game = PoncePuck.Compat.Game;

namespace PoncePuck.Keybinds
{
    internal static class Mentions
    {
        private const string MyColor = "#FFD54A";
        private static readonly Color HighlightFill = new Color(1f, 0.835f, 0.29f, 0.2f);
        private static readonly Color HighlightEdge = new Color(1f, 0.835f, 0.29f, 1f);
        private const float ExtraSeconds = 7f;     // on top of the game's 5 before a message dims
        private const float NameGap = 3f;          // seconds between sounds from one player
        private const float GroupGap = 30f;        // the same for @everyone and teams

        private static bool _enabled = true;
        private static bool _groups = true;
        public static bool SoundOn = true;
        public static float Volume = 0.6f;

        /// <summary>The last player who mentioned you by name, for the top of the list.</summary>
        public static string LastMentionedBy { get; private set; }

        private static readonly Dictionary<string, float> _spoke = new Dictionary<string, float>();
        private static readonly Dictionary<string, float> _pinged = new Dictionary<string, float>();
        private static readonly Dictionary<string, string[]> _keys = new Dictionary<string, string[]>();

        public static bool Enabled
        {
            get { return _enabled; }
            set
            {
                if (_enabled == value) return;
                _enabled = value;
                if (!value) ChatPicker.Close();
                RedrawChat();
            }
        }

        /// <summary>@everyone and @red / @blue / ... count as mentioning you.</summary>
        public static bool Groups
        {
            get { return _groups; }
            set { if (_groups != value) { _groups = value; RedrawChat(); } }
        }

        // ------------------------------------------------------------------ hooks

        private static readonly MethodInfo _markDirty = AccessTools.Method(typeof(UIView), "MarkDirty");
        private static readonly FieldInfo _expiresAt = AccessTools.Field(typeof(UIChatMessage), "expiresAt");
        private static readonly MethodInfo _startExpiry = AccessTools.Method(typeof(UIChatMessage), "StartExpiryTween");

        public static void Patch(Harmony h)
        {
            TryPatch(h, AccessTools.Method(typeof(UIChat), "OnChatMessageAdded"), nameof(MessageAdded_Prefix), null);
            TryPatch(h, AccessTools.Method(typeof(UIChat), "UpdateChatMessageRow"), null, nameof(Row_Postfix));
            TryPatch(h, AccessTools.Method(typeof(UIChat), "StartInput"), null, nameof(StartInput_Postfix));
            TryPatch(h, AccessTools.Method(typeof(UIChat), "StopInput"), null, nameof(StopInput_Postfix));
            TryPatch(h, AccessTools.Method(typeof(UIChat), "HandleCancel"), nameof(HandleCancel_Prefix), null);
        }

        private static void TryPatch(Harmony h, MethodBase target, string prefix, string postfix)
        {
            try
            {
                if (target == null) throw new MissingMethodException(prefix ?? postfix);
                h.Patch(target,
                    prefix: prefix != null ? new HarmonyMethod(typeof(Mentions), prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(typeof(Mentions), postfix) : null);
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Mentions patch failed: " + e.Message); }
        }

        private static void RedrawChat()
        {
            try
            {
                var chat = Game.Chat;
                if (chat != null) _markDirty.Invoke(chat, null);
            }
            catch { }
        }

        // The game plays its chat sound here; for a message that mentions you ours plays instead.
        private static bool MessageAdded_Prefix(UIChat __instance, ChatMessageAdded message)
        {
            try
            {
                if (!_enabled || !Arrived(message.ChatMessage)) return true;
                _markDirty.Invoke(__instance, null);
                return false;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[PPKB] Mention check failed: " + e.Message);
                return true;
            }
        }

        private static void Row_Postfix(ChatMessage chatMessage, UIChatMessage uiChatMessage)
        {
            long t = Perf.Start();
            try { ShowRow(chatMessage, uiChatMessage); }
            catch (Exception e) { Debug.LogWarning("[PPKB] Mention highlight failed: " + e.Message); }
            Perf.Stop("chat mentions", t);
        }

        private static void StartInput_Postfix(UIChat __instance)
        {
            try { ChatPicker.Begin(__instance); }
            catch (Exception e) { Debug.LogWarning("[PPKB] Chat list failed: " + e.Message); }
        }

        private static void StopInput_Postfix()
        {
            try { ChatPicker.End(); } catch { }
        }

        private static bool HandleCancel_Prefix(ref bool __result)
        {
            if (!ChatPicker.TakeCancel()) return true;
            __result = true;
            return false;
        }

        // ------------------------------------------------------------------ who is who

        /// <summary>Everyone on the server but bots, the way MentionText wants them.</summary>
        public static List<MentionPerson> People()
        {
            var people = new List<MentionPerson>();
            foreach (var player in Game.Players)
            {
                if (!player || player.IsBot) continue;
                var keys = KeysFor(Game.Username(player), player.Number);
                people.Add(new MentionPerson { Id = player.SteamId, Name = keys[0], Keys = keys, Number = player.Number });
            }
            return people;
        }

        /// <summary>The name that goes behind the @ for a player.</summary>
        public static string NameFor(Player player)
        {
            return KeysFor(Game.Username(player), player.Number)[0];
        }

        // A name the way chat can show it: without the characters chat takes out, with a "<" escaped,
        // with bad words taken out. One of nothing but such characters goes by its number, "@#10".
        // The first is the one the list puts in.
        private static string[] KeysFor(string username, int number)
        {
            string id = username + "\n" + number;
            string[] known;
            if (_keys.TryGetValue(id, out known)) return known;

            var keys = new List<string>();
            string plain = (StringUtils.FlattenToSingleLine(ScoreboardUtil.StripAdminTags(username)) ?? string.Empty).Trim();
            string shown = (StringUtils.FilterStringSpecialCharacters(plain, ChatConstants.CHAT_WHITELIST) ?? string.Empty).Trim();
            Add(keys, shown.Length > 0 ? shown : "#" + number);
            Add(keys, StringUtils.EscapeRichText(shown));
            Add(keys, StringUtils.EscapeRichText(ProfanityUtils.CensorProfanity(shown)));
            Add(keys, plain);
            Add(keys, username.Trim());
            if (_keys.Count > 500) _keys.Clear();
            return _keys[id] = keys.ToArray();
        }

        private static void Add(List<string> keys, string key)
        {
            if (!string.IsNullOrEmpty(key) && !keys.Contains(key)) keys.Add(key);
        }

        /// <summary>When a player last wrote something, in seconds since the start; 0 for not yet.</summary>
        public static float SpokeAt(string steamId)
        {
            float at;
            return _spoke.TryGetValue(steamId, out at) ? at : 0f;
        }

        // Server mods that send chat on as system messages leave the sender out: it's who the line
        // starts with.
        private static string SenderOf(ChatMessage message, string text, List<MentionPerson> people)
        {
            if (message.SteamID.HasValue) return message.SteamID.Value.ToString();
            int colon = text.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0) return null;
            MentionPerson sender = null;
            foreach (var person in people)
                if ((sender == null || person.Name.Length > sender.Name.Length)
                    && text.IndexOf(person.Name, 0, colon, StringComparison.OrdinalIgnoreCase) >= 0) sender = person;
            return sender != null ? sender.Id : null;
        }

        private static bool IsMe(MentionText.Hit hit, string me)
        {
            if (hit.People == null || me == null) return false;
            foreach (var person in hit.People) if (person.Id == me) return true;
            return false;
        }

        private static bool IsMyGroup(MentionGroup group)
        {
            var me = Game.LocalPlayer;
            if (!me) return false;
            switch (group)
            {
                case MentionGroup.Everyone: return true;
                case MentionGroup.Red: return me.Team == PlayerTeam.Red;
                case MentionGroup.Blue: return me.Team == PlayerTeam.Blue;
                case MentionGroup.Spectators: return me.Team == PlayerTeam.Spectator;
                case MentionGroup.Admins: return me.AdminLevel > 0;
                default: return false;
            }
        }

        // ------------------------------------------------------------------ a message comes in

        // True when our sound plays for it.
        private static bool Arrived(ChatMessage message)
        {
            if (message == null || message.IsQuickChat) return false;
            var player = Game.LocalPlayer;
            string me = player ? player.SteamId : null;
            if (message.SteamID.HasValue) _spoke[message.SteamID.Value.ToString()] = Time.realtimeSinceStartup;

            string text = message.Content.ToString();
            if (me == null || text.IndexOf('@') < 0) return false;
            var people = People();
            string sender = SenderOf(message, text, people);
            bool mine = sender == me;

            bool byName = false, byGroup = false;
            foreach (var hit in MentionText.Find(text, 0, people, message.IsSystem))
            {
                if (IsMe(hit, me)) byName = true;
                else if (IsMyGroup(hit.Group)) byGroup = true;
            }
            if (byName && sender != null && !mine) LastMentionedBy = sender;
            if (!byName && !(byGroup && _groups)) return false;
            // Your own message rings as well, every time: it's how you try the sound out on your own.
            if (mine) return PlaySound();

            // One player can't keep it ringing: after that it's the normal chat sound.
            float now = Time.realtimeSinceStartup, last;
            string from = sender ?? string.Empty;
            if (_pinged.TryGetValue(from, out last) && now - last < (byName ? NameGap : GroupGap)) return false;
            _pinged[from] = now;
            if (!Application.isFocused) FlashTaskbar();
            return PlaySound();
        }

        // ------------------------------------------------------------------ a message is drawn

        private sealed class Found
        {
            public string Text;                     // the row's text it was found in
            public List<MentionText.Hit> Hits;
            public bool ByName, ByGroup;
        }

        // Kept with the message, because the players in it may have left by the next time it's drawn.
        private static readonly ConditionalWeakTable<ChatMessage, Found> _found = new ConditionalWeakTable<ChatMessage, Found>();
        private static readonly ConditionalWeakTable<UIChatMessage, object> _highlighted = new ConditionalWeakTable<UIChatMessage, object>();

        // The game has just written the row's text: colour the mentions in it.
        private static void ShowRow(ChatMessage message, UIChatMessage row)
        {
            var label = row != null && row.VisualElement != null ? row.VisualElement.Q<Label>() : null;
            if (label == null || message == null) return;
            string text = label.text ?? string.Empty;

            Found found = null;
            if (_enabled && !message.IsQuickChat && text.IndexOf('@') >= 0) found = FindIn(message, row, text);
            if (found != null && found.Hits.Count > 0) label.text = Coloured(found);
            Highlight(row, label, found != null && (found.ByName || (found.ByGroup && _groups)));
        }

        private static Found FindIn(ChatMessage message, UIChatMessage row, string text)
        {
            Found found;
            if (_found.TryGetValue(message, out found))
            {
                if (found.Text == text) return found;
                _found.Remove(message);
            }

            // Not in the sender's own name, in front of the message.
            int from = 0;
            if (!string.IsNullOrEmpty(row.Content) && text.EndsWith(row.Content, StringComparison.Ordinal)) from = text.Length - row.Content.Length;
            var people = People();
            found = new Found { Text = text, Hits = MentionText.Find(text, from, people, message.IsSystem) };

            var player = Game.LocalPlayer;
            string me = player ? player.SteamId : null;
            if (me != null && found.Hits.Count > 0 && SenderOf(message, message.Content.ToString(), people) != me)
                foreach (var hit in found.Hits)
                {
                    if (IsMe(hit, me)) found.ByName = true;
                    else if (IsMyGroup(hit.Group)) found.ByGroup = true;
                }
            _found.Add(message, found);
            return found;
        }

        private static string Coloured(Found found)
        {
            var player = Game.LocalPlayer;
            string me = player ? player.SteamId : null;
            var text = new StringBuilder(found.Text.Length + found.Hits.Count * 40);
            int done = 0;
            foreach (var hit in found.Hits)
            {
                text.Append(found.Text, done, hit.At - done);
                string name = found.Text.Substring(hit.At, hit.Length);
                var team = PlayerTeam.None;
                if (hit.People != null)
                {
                    var person = hit.People[0];
                    var mentioned = PlayerRegistry.GetPlayerBySteamId(person.Id);
                    if (mentioned) team = mentioned.Team;
                    // With names hidden in the game's settings, a mention shouldn't give one away.
                    if (PlayerUtils.IsIdentityHidden(person.Id))
                        name = "@" + StringUtils.EscapeRichText(PlayerUtils.GetDisplayName(person.Id, person.Number, person.Name));
                }
                else if (hit.Group == MentionGroup.Red) team = PlayerTeam.Red;
                else if (hit.Group == MentionGroup.Blue) team = PlayerTeam.Blue;
                string color = IsMe(hit, me) ? MyColor : "#" + ColorUtility.ToHtmlStringRGB(ColorOf(team));
                text.Append("<b><color=").Append(color).Append('>').Append(name).Append("</color></b>");
                done = hit.At + hit.Length;
            }
            return text.Append(found.Text, done, found.Text.Length - done).ToString();
        }

        /// <summary>A team's colour as chat has it; white for no team (the game's is too dark to read).</summary>
        public static Color ColorOf(PlayerTeam team)
        {
            return team == PlayerTeam.Red || team == PlayerTeam.Blue ? PlayerUtils.GetTeamColor(team) : Color.white;
        }

        private static void Highlight(UIChatMessage row, Label label, bool on)
        {
            object known;
            if (on == _highlighted.TryGetValue(row, out known)) return;
            if (!on)
            {
                _highlighted.Remove(row);
                label.style.backgroundColor = StyleKeyword.Null;
                label.style.borderLeftWidth = StyleKeyword.Null;
                label.style.borderLeftColor = StyleKeyword.Null;
                label.style.paddingLeft = StyleKeyword.Null;
                return;
            }
            _highlighted.Add(row, new object());
            label.style.backgroundColor = HighlightFill;
            label.style.borderLeftWidth = 3f;
            label.style.borderLeftColor = HighlightEdge;
            label.style.paddingLeft = 5f;           // and the edge: 8, as the others have

            if (_expiresAt == null || _startExpiry == null) return;
            _expiresAt.SetValue(row, (double)_expiresAt.GetValue(row) + ExtraSeconds);
            _startExpiry.Invoke(row, null);
        }

        // ------------------------------------------------------------------ sound

        // The slider's end, against the game's chat sound with UI volume at 100%. The slider is squared,
        // so it's about as loud as that sound a little over halfway.
        private const float Loudest = 3f;

        private static MentionSpeaker _first, _second;

        /// <summary>The mention sound: the game's chat sound, as two quick notes going up.</summary>
        public static bool PlaySound()
        {
            if (!SoundOn || Volume <= 0f) return false;
            try
            {
                if (_first == null && !MakeSound()) return false;
                // What the game's global volume does to a sound (MixerVolumes.SetVolume), so that it can be
                // made as loud as fits, and no louder: over 1 at the very end it would crackle.
                float global = Mathf.Pow(10f, Mathf.Log(SettingsManager.GlobalVolume + 0.001f));
                float loudness = Loudest * Volume * Volume, ceiling = 1f / Mathf.Max(global, 0.01f);
                _first.Set(loudness, ceiling);
                _second.Set(loudness, ceiling);
                _first.Source.Play();
                _second.Source.PlayDelayed(0.11f);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[PPKB] Mention sound failed: " + e.Message);
                return false;
            }
        }

        private static bool MakeSound()
        {
            var host = KeybindRunner.Instance;
            var sounds = UnityEngine.Object.FindAnyObjectByType<UISoundPlayer>();
            if (host == null || sounds == null) return false;
            var clip = AccessTools.Field(typeof(UISoundPlayer), "notificationAudioClip")?.GetValue(sounds) as AudioClip;
            var like = sounds.GetComponent<AudioSource>();
            if (clip == null || like == null) return false;
            var output = MasterOf(like.outputAudioMixerGroup);
            _first = MakeSpeaker(host.transform, like, output, clip, 1.25f);
            _second = MakeSpeaker(host.transform, like, output, clip, 1.67f);
            return true;
        }

        // The game's global volume counts, but not its UI volume: at 50% that takes 14 dB off, and the
        // mention sound has a volume of its own.
        private static AudioMixerGroup MasterOf(AudioMixerGroup group)
        {
            if (group == null || group.audioMixer == null) return group;
            foreach (var other in group.audioMixer.FindMatchingGroups("Master"))
                if (other != null && other.name == "Master") return other;
            return group;
        }

        private static MentionSpeaker MakeSpeaker(Transform host, AudioSource like, AudioMixerGroup output, AudioClip clip, float pitch)
        {
            // An object each, because a filter works on everything its object plays.
            var speaker = new GameObject("[PPKB Mention sound]");
            speaker.transform.SetParent(host, false);
            var source = speaker.AddComponent<AudioSource>();
            source.outputAudioMixerGroup = output;
            source.priority = like.priority;
            source.spatialBlend = 0f;
            source.bypassEffects = like.bypassEffects;
            source.bypassListenerEffects = like.bypassListenerEffects;
            source.bypassReverbZones = like.bypassReverbZones;
            source.ignoreListenerPause = like.ignoreListenerPause;
            source.playOnAwake = false;
            source.clip = clip;
            source.pitch = pitch;
            var made = speaker.AddComponent<MentionSpeaker>();
            made.Source = source;
            return made;
        }

        // ------------------------------------------------------------------ while tabbed out

        [StructLayout(LayoutKind.Sequential)]
        private struct FlashInfo
        {
            public uint Size;
            public IntPtr Window;
            public uint How, Count, Speed;
        }

        [DllImport("user32.dll", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string kind, string title);
        [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FlashInfo info);

        private static void FlashTaskbar()
        {
            try
            {
                var window = FindWindow("UnityWndClass", Application.productName);
                if (window == IntPtr.Zero) return;
                var info = new FlashInfo { Size = (uint)Marshal.SizeOf(typeof(FlashInfo)), Window = window, How = 2, Count = 3 };   // the taskbar button only
                FlashWindowEx(ref info);
            }
            catch { }
        }
    }

    /// <summary>Plays one note of the mention sound, louder than an AudioSource goes by itself if need be.</summary>
    internal sealed class MentionSpeaker : MonoBehaviour
    {
        public AudioSource Source;
        private volatile float _boost = 1f, _ceiling = 1f;

        /// <summary>How loud, 1 being as recorded, and the level its peaks stay under.</summary>
        public void Set(float loudness, float ceiling)
        {
            Source.volume = Mathf.Min(1f, loudness);
            _ceiling = ceiling;
            _boost = Mathf.Max(1f, loudness);
        }

        // On the audio thread.
        private void OnAudioFilterRead(float[] data, int channels)
        {
            float boost = _boost, ceiling = _ceiling;
            if (boost <= 1f || data == null) return;
            for (int i = 0; i < data.Length; i++) data[i] = PoncePuck.LocalMute.SoftLimit.Apply(data[i] * boost, ceiling);
        }
    }
}
