using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace PoncePuck.Keybinds
{
    /// <summary>
    /// Times this mod's work on the game's main thread, to tell its stutters from the game's.
    ///
    /// A part that takes longer than SlowMs in one go is written to Player.log by name, at most once
    /// every 10 seconds per part; none of them should ever take that long. With DEBUG LOGGING on,
    /// every long frame of the game is written too, with how much of it was this mod's.
    /// </summary>
    internal static class Perf
    {
        private const double SlowMs = 4.0;
        private const float LongFrameSeconds = 0.05f;   // 50 ms: a stutter anyone sees
        private const float QuietSeconds = 10f;

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
        private static readonly Dictionary<string, float> _warnedAt = new Dictionary<string, float>();

        // This mod's time in the current frame and in the one before it (the one a long frame was).
        private static int _frame = -1;
        private static double _ours, _oursBefore;
        private static string _slowest, _slowestBefore;
        private static double _slowestMs, _slowestMsBefore;
        private static float _longFrameWarnedAt = -100f;

        /// <summary>Set from DEBUG LOGGING: also write the game's long frames.</summary>
        public static bool LogLongFrames;

        public static long Start() { return Clock.ElapsedTicks; }

        public static void Stop(string part, long started)
        {
            double ms = (Clock.ElapsedTicks - started) * MsPerTick;
            NextFrame();
            _ours += ms;
            if (ms > _slowestMs) { _slowestMs = ms; _slowest = part; }
            if (ms < SlowMs) return;
            float now = Time.realtimeSinceStartup, last;
            if (_warnedAt.TryGetValue(part, out last) && now - last < QuietSeconds) return;
            _warnedAt[part] = now;
            Debug.LogWarning("[PPKB] Slow: " + part + " took " + ms.ToString("0.0", CultureInfo.InvariantCulture) + " ms");
        }

        /// <summary>Once a frame, at the start of the mod's own Update.</summary>
        public static void CheckFrame()
        {
            NextFrame();
            if (!LogLongFrames) return;
            float frame = Time.unscaledDeltaTime;
            if (frame < LongFrameSeconds) return;
            float now = Time.realtimeSinceStartup;
            if (now - _longFrameWarnedAt < 1f) return;   // a loading screen is one line, not hundreds
            _longFrameWarnedAt = now;
            var inv = CultureInfo.InvariantCulture;   // "4.5 ms" on every system, not "4,5"
            Debug.Log("[PPKB] Long frame: " + (frame * 1000f).ToString("0", inv) + " ms, this mod's part "
                      + _oursBefore.ToString("0.0", inv) + " ms"
                      + (_slowestBefore != null ? " (most: " + _slowestBefore + " " + _slowestMsBefore.ToString("0.0", inv) + " ms)" : ""));
        }

        private static void NextFrame()
        {
            int frame = Time.frameCount;
            if (frame == _frame) return;
            // A long frame is measured at the start of the next one, so keep the frame before.
            _oursBefore = frame == _frame + 1 ? _ours : 0;
            _slowestBefore = frame == _frame + 1 ? _slowest : null;
            _slowestMsBefore = frame == _frame + 1 ? _slowestMs : 0;
            _frame = frame;
            _ours = 0;
            _slowest = null;
            _slowestMs = 0;
        }
    }
}
