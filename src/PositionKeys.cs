// Game keys per position: The position's keys go on the
// game's input actions only. InputManager.KeyBinds, which its SETTINGS show and which is saved,
// always keeps the player's own keys, and that is also where they are put back from.
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PoncePuck.Keybinds
{
    internal static class PositionKeys
    {
        internal struct Entry
        {
            public HockeyPosition Position;
            public string Action;      // the game's name for it: "Stop", "Dash Left"
            public string Modifier;    // input path, "" for none
            public string Path;        // input path: "<Mouse>/leftButton", "" for the player's usual key
            public string Interactions; // press, double press, toggle... as the game writes it ("" is a press), null for the usual one
        }

        private static readonly MethodInfo _rebind = AccessTools.Method(typeof(InputManager), "RebindAction", new[] { typeof(string), typeof(string), typeof(string) });
        private static readonly MethodInfo _interactions = AccessTools.Method(typeof(InputManager), "SetActionInteractions", new[] { typeof(string), typeof(string) });
        // Every binding change makes the input system work out all of the game's bindings again,
        // straight away, and each key is two changes (key, then type). Held off, they're worked
        // out once at the end. The switch is internal to the input system: without it everything
        // still works, one key at a time.
        private static readonly MethodInfo _defer = AccessTools.Method(typeof(UnityEngine.InputSystem.InputActionRebindingExtensions), "DeferBindingResolution");

        private static IDisposable Batch()
        {
            try { return _defer != null ? _defer.Invoke(null, null) as IDisposable : null; }
            catch { return null; }
        }

        private static List<Entry> _live = new List<Entry>();
        private static int _held;      // the game is changing or saving keys: ours are off
        private static bool _ready;

        // ------------------------------------------------------------------ saved as "G|Stop||<Mouse>/leftButton|Toggle"
        // The last part is left out while the type is the player's usual one.

        public static List<Entry> Parse(List<string> saved)
        {
            var entries = new List<Entry>();
            if (saved == null) return entries;
            foreach (string line in saved)
            {
                var parts = (line ?? "").Split('|');
                if (parts.Length < 4 || parts.Length > 5 || parts[1].Length == 0) continue;
                string interactions = parts.Length == 5 && IsKnown(parts[4]) ? parts[4] : null;
                if (parts[3].Length == 0 && interactions == null) continue;
                var position = CommandKeybindConfig.ParsePosition(parts[0]);
                if (position != HockeyPosition.None)
                    entries.Add(new Entry { Position = position, Action = parts[1], Modifier = parts[2], Path = parts[3], Interactions = interactions });
            }
            return entries;
        }

        public static string Format(Entry entry)
        {
            return CommandKeybindConfig.PositionToShortString(entry.Position) + "|" + entry.Action + "|" + entry.Modifier + "|" + entry.Path
                + (entry.Interactions == null ? "" : "|" + entry.Interactions);
        }

        // The input system throws on a type it doesn't know, so a mistyped one can't go through.
        private static bool IsKnown(string interactions)
        {
            var type = InputUtils.GetKeyBindInteractionFromInteraction(interactions, KeyBindInteractionType.Press);
            return InputUtils.GetInteractionFromKeyBindInteraction(type) == interactions;
        }

        // ------------------------------------------------------------------ in the game

        public static void Patch(Harmony h)
        {
            try
            {
                if (_rebind == null || _interactions == null) throw new MissingMemberException("InputManager");
                // SaveKeyBinds writes down whatever the actions are on, and the others change them first.
                // All of them have to work on the player's own keys, not on the position's.
                var hold = new HarmonyMethod(typeof(PositionKeys), nameof(Hold_Prefix));
                var release = new HarmonyMethod(typeof(PositionKeys), nameof(Release_Finalizer));
                foreach (string name in new[] { "SaveKeyBinds", "LoadKeyBinds", "ResetToDefault", "OnKeyBindRebindConfirmed", "OnKeyBindInteractionChangeRequested" })
                {
                    var method = AccessTools.Method(typeof(InputManager), name);
                    if (method == null) throw new MissingMemberException("InputManager." + name);
                    h.Patch(method, prefix: hold, finalizer: release);
                }
                _held = 0;
                _ready = true;
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Position keys patch failed: " + e.Message); }

            // The game's SETTINGS names each key from the action as it is bound right now, which
            // while a position's keys are on is the position's key (next to the player's own type).
            // It is drawn with the player's own keys on, so SETTINGS always shows those, and a
            // rebind there doesn't look as if it failed. Apart from the rest: without it only that
            // display is off.
            try
            {
                var paint = AccessTools.Method(typeof(UISettings), "PaintKeyBinds");
                if (paint == null) throw new MissingMemberException("UISettings.PaintKeyBinds");
                h.Patch(paint, prefix: new HarmonyMethod(typeof(PositionKeys), nameof(Hold_Prefix)),
                               finalizer: new HarmonyMethod(typeof(PositionKeys), nameof(Paint_Finalizer)));
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Position keys SETTINGS patch failed: " + e.Message); }
        }

        /// <summary>Before the patches come off: without them the position's keys could get saved.</summary>
        public static void Stop()
        {
            Clear();
            _ready = false;
        }

        public static void Clear()
        {
            Apply(HockeyPosition.None, null);
        }

        /// <summary>Put this position's keys on, and the player's own back on everything else.</summary>
        public static void Apply(HockeyPosition position, List<string> saved)
        {
            if (!_ready) return;
            var wanted = position == HockeyPosition.None ? new List<Entry>() : Parse(saved).FindAll(e => e.Position == position);
            // Every save of the panel comes through here while a position is played. Rebinding
            // resets the input actions, which drops a key that is held down at that moment, so
            // nothing is touched unless the keys really changed.
            if (SameEntries(wanted, _live)) return;

            using (Batch())
            {
                TakeOff();
                _live = wanted;
                PutOn();
            }
            RefreshHints();
            Debug.Log("[PPKB] Position keys for " + position + ": " + wanted.Count);
        }

        private static bool SameEntries(List<Entry> a, List<Entry> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (Format(a[i]) != Format(b[i])) return false;
            return true;
        }

        private static void TakeOff()
        {
            foreach (var entry in _live)
            {
                KeyBind own;
                if (InputManager.KeyBinds.TryGetValue(entry.Action, out own))
                    Bind(entry.Action, own.ModifierPath, own.Path, own.Interactions);
            }
        }

        private static void PutOn()
        {
            foreach (var entry in _live)
            {
                KeyBind own;
                if (!InputManager.KeyBinds.TryGetValue(entry.Action, out own)) continue;
                // Whatever the position doesn't set stays as the player has it in the game's settings.
                bool ownKey = string.IsNullOrEmpty(entry.Path);
                Bind(entry.Action, ownKey ? own.ModifierPath : entry.Modifier, ownKey ? own.Path : entry.Path,
                     entry.Interactions ?? own.Interactions);
            }
        }

        // The same two steps as the game's ApplyKeyBind.
        private static void Bind(string action, string modifier, string path, string interactions)
        {
            try
            {
                _rebind.Invoke(null, new object[] { action, modifier, path });
                _interactions.Invoke(null, new object[] { action, interactions });
            }
            catch (Exception e) { Debug.LogWarning("[PPKB] Could not set the key for " + action + ": " + (e.InnerException ?? e).Message); }
        }

        // The keys named in the game's hints. Its SETTINGS repaint too, with the player's own keys.
        private static void RefreshHints()
        {
            try { EventManager.Trigger(new KeyBindsSaved(InputManager.KeyBinds)); }
            catch (Exception e) { Debug.LogWarning("[PPKB] Could not refresh the key hints: " + e.Message); }
        }

        // These run inside each other (a rebind also saves): only the outermost counts.
        private static void Hold_Prefix()
        {
            if (_held++ == 0 && _live.Count > 0)
                using (Batch()) TakeOff();
        }

        private static void Release_Finalizer()
        {
            if (_held > 0 && --_held == 0 && _live.Count > 0)
            {
                using (Batch()) PutOn();
                RefreshHints();
            }
        }

        // After SETTINGS drew its keys. No RefreshHints here: its KeyBindsSaved would mark
        // SETTINGS to be drawn again, and that would come back here every frame. The hints
        // weren't drawn in between, so they still show the position's keys.
        private static void Paint_Finalizer()
        {
            if (_held > 0 && --_held == 0 && _live.Count > 0)
                using (Batch()) PutOn();
        }
    }
}
