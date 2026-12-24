// What Windows says is playing: the media session that Spotify, YouTube Music in a browser and
// most other players publish (the one the volume flyout shows). Read with the Windows Runtime
// API Windows.Media.Control (GlobalSystemMediaTransportControlsSessionManager).
//
// Unity's Mono can't use Windows Runtime types, so the API is called through its COM vtables
// directly. Every slot number below is the method's position in the interface, read from
// C:\Windows\System32\WinMetadata (Windows.Media / Windows.Storage / Windows.Foundation .winmd):
// slots 0-2 are IUnknown, 3-5 IInspectable, and an interface's own methods start at 6.
//
// The media session has no volume, so the app's volume is its audio session's: the per-app level
// in the Windows volume mixer (Core Audio, also through vtables; slots from mmdeviceapi.h and
// audiopolicy.h). Like the mixer, Windows keeps that level for the app.
//
// Everything runs on one background thread: the game never waits for Windows or the music app.
// No Unity types here, so the file can be tested outside the game.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace PoncePuck.Keybinds
{
    internal enum MediaStatus { Closed = 0, Opened = 1, Changing = 2, Stopped = 3, Playing = 4, Paused = 5 }

    internal enum MediaCommand { Previous, TogglePlayPause, Next, Play, Pause }

    /// <summary>One reading of the current media session. Immutable.</summary>
    internal sealed class NowPlaying
    {
        public static readonly NowPlaying None = new NowPlaying(null, null, null, MediaStatus.Closed, null, 0, -1f, 0, 0, DateTime.MinValue, false, false, false, false);

        public readonly string App;       // the app's id, e.g. "Spotify.exe", "Chrome", "MSEdge"
        public readonly string Title;
        public readonly string Artist;
        public readonly MediaStatus Status;
        public readonly byte[] Cover;     // PNG / JPEG bytes, or null
        public readonly int CoverVersion; // changes whenever Cover does
        public readonly float Volume;     // the app's volume 0-1, or -1 when no audio of it was found
        public readonly double Duration;  // the song's length in seconds, or 0 when the app doesn't say
        public readonly bool CanSeek;
        public readonly bool CanShuffle, Shuffled;
        public readonly bool ShuffleOnPage; // YouTube Music: a button to press (YouTubeShuffle), its state isn't known
        private readonly double _position; // seconds, as of _positionAt
        private readonly DateTime _positionAt;

        public NowPlaying(string app, string title, string artist, MediaStatus status, byte[] cover, int coverVersion, float volume,
                          double position, double duration, DateTime positionAt, bool canSeek,
                          bool canShuffle, bool shuffled, bool shuffleOnPage)
        {
            App = app; Title = title; Artist = artist; Status = status; Cover = cover; CoverVersion = coverVersion;
            Volume = volume;
            _position = position; Duration = duration; _positionAt = positionAt; CanSeek = canSeek;
            CanShuffle = canShuffle; Shuffled = shuffled; ShuffleOnPage = shuffleOnPage;
        }

        /// <summary>Where the song is now, in seconds. Apps report it now and then; while playing it
        /// moves on from there.</summary>
        public double PositionNow
        {
            get
            {
                double position = _position;
                if (IsPlaying) position += Math.Max(0, (DateTime.UtcNow - _positionAt).TotalSeconds);
                return Math.Max(0, Math.Min(Duration, position));
            }
        }

        public bool HasVolume { get { return Volume >= 0f; } }

        public bool HasSession { get { return !string.IsNullOrEmpty(App); } }
        public bool IsPlaying { get { return Status == MediaStatus.Playing; } }
        public bool IsSpotify { get { return App != null && App.IndexOf("spotify", StringComparison.OrdinalIgnoreCase) >= 0; } }
    }

    internal static class WindowsMedia
    {
        private const int PollMilliseconds = 500;

        private static readonly object _lock = new object();
        private static readonly Queue<MediaCommand> _commands = new Queue<MediaCommand>();
        private static readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private static NowPlaying _current = NowPlaying.None;
        private static float _pendingVolume = -1f;   // a SetVolume not applied yet, or -1
        private static double _pendingSeek = -1;     // a Seek not sent yet, or -1
        private static bool? _pendingShuffle;        // a SetShuffle not sent yet
        private static Thread _thread;
        private static volatile bool _running;
        private static volatile bool _unavailable;

        /// <summary>The latest reading (NowPlaying.None when nothing is playing or the API is missing).</summary>
        public static NowPlaying Current { get { lock (_lock) return _current; } }

        /// <summary>False once the API turned out to be missing (not Windows 10 1809+, or blocked).</summary>
        public static bool Available { get { return !_unavailable; } }

        private static volatile bool _hasRead;

        /// <summary>True once Windows has been asked what plays (or can't be): before that, every
        /// app looks closed.</summary>
        public static bool HasRead { get { return _hasRead || _unavailable; } }

        public static void Start()
        {
            if (_running || _unavailable) return;
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) { _unavailable = true; return; }
            // A worker that was just told to stop finishes first: the two must never overlap.
            if (_thread != null && _thread.IsAlive) _thread.Join(3000);
            if (_thread != null && _thread.IsAlive) return;
            _running = true;
            _thread = new Thread(Run) { IsBackground = true, Name = "PlayerQoL media session" };
            _thread.Start();
        }

        public static void Stop()
        {
            _running = false;
            _wake.Set();
        }

        /// <summary>
        /// The game is closing: stop, and wait (up to waitMs) for the worker to end. When Unity shuts
        /// Mono down it waits, with no time limit, for every thread it can't stop, and a worker in the
        /// middle of a call into Windows is one of those. Between polls the worker ends at once.
        /// </summary>
        public static void Shutdown(int waitMs)
        {
            Stop();
            var thread = _thread;
            if (thread == null || !thread.IsAlive) return;
            try
            {
                if (!thread.Join(waitMs)) Log("still busy while the game closes");
            }
            catch { }
        }

        public static void Send(MediaCommand command)
        {
            lock (_lock) _commands.Enqueue(command);
            _wake.Set();
        }

        /// <summary>Set the playing app's volume (0-1). Changes made while one is applied are merged.</summary>
        public static void SetVolume(float volume)
        {
            lock (_lock) _pendingVolume = Math.Max(0f, Math.Min(1f, volume));
            _wake.Set();
        }

        /// <summary>Move the playing app's song to this many seconds in.</summary>
        public static void Seek(double seconds)
        {
            lock (_lock) _pendingSeek = Math.Max(0, seconds);
            _wake.Set();
        }

        /// <summary>Turn the playing app's shuffle on or off.</summary>
        public static void SetShuffle(bool on)
        {
            lock (_lock) _pendingShuffle = on;
            _wake.Set();
        }

        // ------------------------------------------------------------------ worker

        private static string _coverKey;      // the track the cover belongs to
        private static byte[] _cover;
        private static int _coverVersion;
        private static int _coverTries;
        private static byte[] _previousTrackCover;

        private static void Run()
        {
            IntPtr manager = IntPtr.Zero;
            bool initialized = false;
            try
            {
                initialized = RoInitialize(1) >= 0; // multithreaded apartment
                manager = RequestManager();
                if (manager == IntPtr.Zero)
                {
                    // Stopped while still asking for it: that says nothing about the API.
                    if (_running) _unavailable = true;
                    return;
                }
                while (_running)
                {
                    try { Poll(manager); }
                    catch (Exception e) { Log("poll failed: " + e.Message); }
                    _hasRead = true;
                    _wake.WaitOne(PollMilliseconds);
                }
            }
            catch (Exception e)
            {
                _unavailable = true;
                Log("unavailable: " + e.Message);
            }
            finally
            {
                Release(manager);
                lock (_lock) _current = NowPlaying.None;
                if (initialized) RoUninitialize();
            }
        }

        private static void Poll(IntPtr manager)
        {
            IntPtr session;
            if (Call(manager, 6, out session) < 0 || session == IntPtr.Zero) // GetCurrentSession
            {
                lock (_lock) { _current = NowPlaying.None; _commands.Clear(); _pendingVolume = -1f; _pendingSeek = -1; _pendingShuffle = null; }
                return;
            }
            try
            {
                RunCommands(session);
                RunSeek(session);
                RunShuffle(session);

                string app = ReadString(session, 6); // get_SourceAppUserModelId
                float setVolume;
                lock (_lock) { setVolume = _pendingVolume; _pendingVolume = -1f; }
                float volume = -1f;
                try { volume = AppVolume(app, setVolume); }
                catch (Exception e) { Log("volume failed: " + e.Message); }
                var status = MediaStatus.Closed;
                bool canShuffle = false, shuffled = false;
                IntPtr info;
                if (Call(session, 9, out info) >= 0 && info != IntPtr.Zero) // GetPlaybackInfo
                {
                    int value;
                    if (CallInt(info, 7, out value) >= 0) status = (MediaStatus)value; // get_PlaybackStatus
                    canShuffle = ReadBool(info, 6, 17);  // get_Controls, its get_IsShuffleEnabled
                    shuffled = ReadBool(info, 11, 6);    // get_IsShuffleActive, a boxed bool's get_Value
                    Release(info);
                }
                double position, duration;
                DateTime positionAt;
                bool canSeek;
                ReadTimeline(session, out position, out duration, out positionAt, out canSeek);

                string title = null, artist = null;
                IntPtr props = IntPtr.Zero;
                IntPtr op;
                if (Call(session, 7, out op) >= 0 && op != IntPtr.Zero) // TryGetMediaPropertiesAsync
                {
                    props = Await(op, 2000);
                    Release(op);
                }
                try
                {
                    if (props != IntPtr.Zero)
                    {
                        title = ReadString(props, 6);   // get_Title
                        artist = ReadString(props, 9);  // get_Artist
                        if (string.IsNullOrEmpty(artist)) artist = ReadString(props, 8); // get_AlbumArtist
                    }
                    UpdateCover(app + "\n" + title + "\n" + artist, props);
                }
                finally { Release(props); }

                // Browsers don't offer shuffle; YouTube Music's own page may be open in one.
                bool onPage = !canShuffle && app != null && app.IndexOf("spotify", StringComparison.OrdinalIgnoreCase) < 0
                              && YouTubeShuffle.FindWindow() != IntPtr.Zero;

                lock (_lock)
                {
                    // A volume set while this poll ran wins over the level read before it.
                    if (_pendingVolume >= 0f && volume >= 0f) volume = _pendingVolume;
                    _current = new NowPlaying(app, title, artist, status, _cover, _coverVersion, volume,
                                              position, duration, positionAt, canSeek, canShuffle, shuffled, onPage);
                }
            }
            finally { Release(session); }
        }

        private static void RunSeek(IntPtr session)
        {
            double seconds;
            lock (_lock) { seconds = _pendingSeek; _pendingSeek = -1; }
            if (seconds < 0) return;
            IntPtr timeline, op;
            long start = 0;
            if (Call(session, 8, out timeline) >= 0 && timeline != IntPtr.Zero)
            {
                CallLong(timeline, 6, out start);
                Release(timeline);
            }
            // TryChangePlaybackPositionAsync, in 100 ns ticks
            if (Fn<InLongOutPtrFn>(session, 24)(session, start + (long)(seconds * 1e7), out op) < 0 || op == IntPtr.Zero) return;
            WaitDone(op, 1500);
            Release(op);
        }

        private static void RunShuffle(IntPtr session)
        {
            bool? on;
            lock (_lock) { on = _pendingShuffle; _pendingShuffle = null; }
            IntPtr op;
            if (on == null || Fn<InByteOutPtrFn>(session, 23)(session, on.Value ? (byte)1 : (byte)0, out op) < 0 || op == IntPtr.Zero) return; // TryChangeShuffleActiveAsync
            WaitDone(op, 1500);
            Release(op);
        }

        // A bool one object further on: the slot that gives the object, then the bool's slot in it.
        private static bool ReadBool(IntPtr obj, int objectSlot, int slot)
        {
            IntPtr inner;
            if (Call(obj, objectSlot, out inner) < 0 || inner == IntPtr.Zero) return false;
            byte value;
            bool on = Fn<OutByteFn>(inner, slot)(inner, out value) >= 0 && value != 0;
            Release(inner);
            return on;
        }

        // IGlobalSystemMediaTransportControlsSessionTimelineProperties; times are in 100 ns ticks.
        private static void ReadTimeline(IntPtr session, out double position, out double duration, out DateTime at, out bool canSeek)
        {
            position = duration = 0; at = DateTime.UtcNow; canSeek = false;
            IntPtr timeline;
            if (Call(session, 8, out timeline) < 0 || timeline == IntPtr.Zero) return; // GetTimelineProperties
            try
            {
                long start, end, min, max, now, updated;
                if (CallLong(timeline, 6, out start) < 0 || CallLong(timeline, 7, out end) < 0      // StartTime, EndTime
                    || CallLong(timeline, 8, out min) < 0 || CallLong(timeline, 9, out max) < 0     // MinSeekTime, MaxSeekTime
                    || CallLong(timeline, 10, out now) < 0 || CallLong(timeline, 11, out updated) < 0) return; // Position, LastUpdatedTime
                if (end <= start) return;
                duration = (end - start) / 1e7;
                position = (now - start) / 1e7;
                canSeek = max > min;
                if (updated > 0) at = DateTime.FromFileTimeUtc(updated);
            }
            finally { Release(timeline); }
        }

        private static void RunCommands(IntPtr session)
        {
            while (true)
            {
                MediaCommand command;
                lock (_lock)
                {
                    if (_commands.Count == 0) return;
                    command = _commands.Dequeue();
                }
                int slot;
                switch (command)
                {
                    case MediaCommand.Previous: slot = 17; break;        // TrySkipPreviousAsync
                    case MediaCommand.Next: slot = 16; break;            // TrySkipNextAsync
                    case MediaCommand.Play: slot = 10; break;            // TryPlayAsync
                    case MediaCommand.Pause: slot = 11; break;           // TryPauseAsync
                    default: slot = 20; break;                           // TryTogglePlayPauseAsync
                }
                IntPtr op;
                if (Call(session, slot, out op) >= 0 && op != IntPtr.Zero)
                {
                    WaitDone(op, 1500);
                    Release(op);
                }
            }
        }

        // Apps publish the artwork a moment after the title, so a new track's cover is read a few
        // times until it differs from the last track's.
        private static void UpdateCover(string key, IntPtr props)
        {
            if (key != _coverKey)
            {
                _coverKey = key;
                _previousTrackCover = _cover;
                _coverTries = 0;
            }
            if (_coverTries >= 6 || props == IntPtr.Zero) return;
            _coverTries++;
            byte[] bytes = ReadThumbnail(props);
            if (bytes == null)
            {
                // Still none at the last look: this track has no artwork, so the last one's goes.
                if (_coverTries >= 6 && _cover != null) { _cover = null; _coverVersion++; }
                return;
            }
            if (_previousTrackCover != null && SameBytes(bytes, _previousTrackCover)) return;
            if (_cover != null && SameBytes(bytes, _cover)) { _coverTries = 6; return; }
            _cover = bytes;
            _coverVersion++;
            _coverTries = 6;
        }

        private static byte[] ReadThumbnail(IntPtr props)
        {
            IntPtr reference;
            if (Call(props, 15, out reference) < 0 || reference == IntPtr.Zero) return null; // get_Thumbnail
            IntPtr stream = IntPtr.Zero, istream = IntPtr.Zero;
            try
            {
                IntPtr op;
                if (Call(reference, 6, out op) < 0 || op == IntPtr.Zero) return null; // OpenReadAsync
                stream = Await(op, 2000);
                Release(op);
                if (stream == IntPtr.Zero) return null;
                var iidStream = IID_IStream;
                if (CreateStreamOverRandomAccessStream(stream, ref iidStream, out istream) < 0 || istream == IntPtr.Zero) return null;

                var read = Fn<ReadFn>(istream, 3); // ISequentialStream::Read
                var buffer = Marshal.AllocHGlobal(65536);
                try
                {
                    var result = new List<byte>(65536);
                    var chunk = new byte[65536];
                    while (result.Count < 8 * 1024 * 1024)
                    {
                        uint got;
                        int hr = read(istream, buffer, 65536, out got);
                        if (hr < 0 || got == 0) break;
                        Marshal.Copy(buffer, chunk, 0, (int)got);
                        for (int i = 0; i < got; i++) result.Add(chunk[i]);
                        if (got < 65536) break;
                    }
                    return result.Count > 0 ? result.ToArray() : null;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally
            {
                Release(istream);
                Release(stream);
                Release(reference);
            }
        }

        private static IntPtr RequestManager()
        {
            IntPtr name;
            const string className = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";
            if (WindowsCreateString(className, className.Length, out name) < 0) return IntPtr.Zero;
            IntPtr statics;
            try
            {
                var iid = IID_ManagerStatics;
                if (RoGetActivationFactory(name, ref iid, out statics) < 0 || statics == IntPtr.Zero) return IntPtr.Zero;
            }
            finally { WindowsDeleteString(name); }
            try
            {
                IntPtr op;
                if (Call(statics, 6, out op) < 0 || op == IntPtr.Zero) return IntPtr.Zero; // RequestAsync
                var manager = Await(op, 5000);
                Release(op);
                return manager;
            }
            finally { Release(statics); }
        }

        // ------------------------------------------------------------------ app volume (Core Audio)

        private static readonly Guid CLSID_MMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IID_IMMDeviceEnumerator = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
        private static readonly Guid IID_IAudioSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
        private static readonly Guid IID_IAudioSessionControl2 = new Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
        private static readonly Guid IID_ISimpleAudioVolume = new Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8");
        private const int CLSCTX_ALL = 0x17;

        /// <summary>Set (when set >= 0) and read the volume of the app's audio, on every output device.
        /// -1 when none of its audio was found.</summary>
        internal static float AppVolume(string app, float set)
        {
            if (string.IsNullOrEmpty(app)) return -1f;
            var names = ProcessNamesFor(app);
            var processNames = new Dictionary<int, string>();
            float found = -1f;
            ForEachAudioSession((pid, simpleVolume) =>
            {
                string process;
                if (!processNames.TryGetValue(pid, out process)) processNames[pid] = process = ProcessName(pid);
                if (!IsApp(process, names)) return;
                if (set >= 0f) Fn<SetVolumeFn>(simpleVolume, 3)(simpleVolume, set, IntPtr.Zero); // SetMasterVolume
                float level;
                if (found < 0f && Fn<OutFloatFn>(simpleVolume, 4)(simpleVolume, out level) >= 0) found = level; // GetMasterVolume
            });
            return found;
        }

        // The names the app's process can have, from its media session id: "Spotify.exe", "Chrome",
        // a Chrome web app "Chrome._crx_…", a Store app "SpotifyAB.SpotifyMusic_…!Spotify", or Firefox's
        // hash id. Compared without case or punctuation.
        internal static List<string> ProcessNamesFor(string app)
        {
            var names = new List<string>();
            string id = app.Trim();
            int slash = id.LastIndexOfAny(new[] { '\\', '/' });
            if (slash >= 0) id = id.Substring(slash + 1);
            int bang = id.IndexOf('!');
            if (bang >= 0) { names.Add(id.Substring(bang + 1)); id = id.Substring(0, bang); }
            if (id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) id = id.Substring(0, id.Length - 4);
            names.Add(id);
            int dot = id.IndexOf('.');
            if (dot > 0) names.Add(id.Substring(0, dot));
            if (id.Length == 16 && IsHex(id)) names.Add("firefox");
            for (int i = 0; i < names.Count; i++) names[i] = Squash(names[i]);
            return names;
        }

        internal static bool IsApp(string process, List<string> names)
        {
            string p = Squash(process);
            if (p.Length == 0) return false;
            foreach (var name in names)
            {
                if (name == p) return true;
                // "spotifyabspotifymusic" is Spotify's; short names only match whole.
                if (p.Length >= 4 && name.IndexOf(p, StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        private static string Squash(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        private static bool IsHex(string s)
        {
            foreach (char c in s) if (!Uri.IsHexDigit(c)) return false;
            return true;
        }

        /// <summary>A process's name without ".exe", or empty when it can't be read.</summary>
        private static string ProcessName(int pid)
        {
            // System.Diagnostics, not QueryFullProcessImageName: Mono marshals a StringBuilder
            // parameter differently than .NET does, and a failed read here made every app's audio
            // sessions look like they belonged to no known process.
            try { using (var process = System.Diagnostics.Process.GetProcessById(pid)) return process.ProcessName; }
            catch { return string.Empty; }
        }

        /// <summary>Every audio session on every active output device, with its process id and
        /// ISimpleAudioVolume (released after the visit).</summary>
        private static void ForEachAudioSession(Action<int, IntPtr> visit)
        {
            IntPtr enumerator = IntPtr.Zero, devices = IntPtr.Zero;
            try
            {
                var clsid = CLSID_MMDeviceEnumerator;
                var iidEnumerator = IID_IMMDeviceEnumerator;
                if (CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_ALL, ref iidEnumerator, out enumerator) < 0 || enumerator == IntPtr.Zero) return;
                // EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE)
                if (Fn<EnumEndpointsFn>(enumerator, 3)(enumerator, 0, 1, out devices) < 0 || devices == IntPtr.Zero) return;
                int deviceCount;
                if (CallInt(devices, 3, out deviceCount) < 0) return; // IMMDeviceCollection.GetCount
                for (int d = 0; d < deviceCount; d++)
                {
                    IntPtr device = IntPtr.Zero, manager = IntPtr.Zero, sessions = IntPtr.Zero;
                    try
                    {
                        if (Fn<IndexPtrFn>(devices, 4)(devices, d, out device) < 0 || device == IntPtr.Zero) continue; // Item
                        var iidManager = IID_IAudioSessionManager2;
                        if (Fn<ActivateFn>(device, 3)(device, ref iidManager, CLSCTX_ALL, IntPtr.Zero, out manager) < 0 || manager == IntPtr.Zero) continue; // IMMDevice.Activate
                        if (Call(manager, 5, out sessions) < 0 || sessions == IntPtr.Zero) continue; // GetSessionEnumerator
                        int count;
                        if (CallInt(sessions, 3, out count) < 0) continue; // IAudioSessionEnumerator.GetCount
                        for (int i = 0; i < count; i++)
                        {
                            IntPtr control = IntPtr.Zero, control2 = IntPtr.Zero, simpleVolume = IntPtr.Zero;
                            try
                            {
                                if (Fn<IndexPtrFn>(sessions, 4)(sessions, i, out control) < 0 || control == IntPtr.Zero) continue; // GetSession
                                if (QueryInterface(control, IID_IAudioSessionControl2, out control2) < 0 || control2 == IntPtr.Zero) continue;
                                int pid;
                                if (CallInt(control2, 14, out pid) < 0 || pid == 0) continue; // GetProcessId
                                if (QueryInterface(control, IID_ISimpleAudioVolume, out simpleVolume) < 0 || simpleVolume == IntPtr.Zero) continue;
                                visit(pid, simpleVolume);
                            }
                            finally
                            {
                                Release(simpleVolume);
                                Release(control2);
                                Release(control);
                            }
                        }
                    }
                    finally
                    {
                        Release(sessions);
                        Release(manager);
                        Release(device);
                    }
                }
            }
            finally
            {
                Release(devices);
                Release(enumerator);
            }
        }

        private static int QueryInterface(IntPtr obj, Guid iid, out IntPtr result)
        {
            return Fn<QueryInterfaceFn>(obj, 0)(obj, ref iid, out result);
        }

        // ------------------------------------------------------------------ WinRT plumbing

        private static readonly Guid IID_IAsyncInfo = new Guid("00000036-0000-0000-C000-000000000046");
        private static readonly Guid IID_IStream = new Guid("0000000C-0000-0000-C000-000000000046");
        private static readonly Guid IID_ManagerStatics = new Guid("2050c4ee-11a0-57de-aed7-c97c70338245");

        /// <summary>Wait for an IAsyncOperation&lt;interface&gt; and return its result (AddRef'd), or zero.</summary>
        private static IntPtr Await(IntPtr operation, int timeoutMs)
        {
            if (!WaitDone(operation, timeoutMs)) return IntPtr.Zero;
            IntPtr result;
            return Call(operation, 8, out result) >= 0 ? result : IntPtr.Zero; // IAsyncOperation.GetResults
        }

        /// <summary>Poll IAsyncInfo.Status until the operation completes. False on error / timeout.</summary>
        private static bool WaitDone(IntPtr operation, int timeoutMs)
        {
            IntPtr info;
            var iid = IID_IAsyncInfo;
            if (Fn<QueryInterfaceFn>(operation, 0)(operation, ref iid, out info) < 0 || info == IntPtr.Zero) return false;
            try
            {
                var clock = Stopwatch.StartNew();
                while (true)
                {
                    int status;
                    if (CallInt(info, 7, out status) < 0) return false; // get_Status
                    if (status == 1) return true;                        // Completed
                    if (status != 0) return false;                       // Canceled / Error
                    if (clock.ElapsedMilliseconds > timeoutMs || !_running)
                    {
                        Fn<NoArgFn>(info, 9)(info); // Cancel
                        return false;
                    }
                    Thread.Sleep(5);
                }
            }
            finally { Release(info); }
        }

        private static string ReadString(IntPtr obj, int slot)
        {
            IntPtr hstring;
            if (Call(obj, slot, out hstring) < 0) return null;
            if (hstring == IntPtr.Zero) return string.Empty;
            try
            {
                uint length;
                IntPtr chars = WindowsGetStringRawBuffer(hstring, out length);
                return chars == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(chars, (int)length);
            }
            finally { WindowsDeleteString(hstring); }
        }

        private static int Call(IntPtr obj, int slot, out IntPtr result)
        {
            return Fn<OutPtrFn>(obj, slot)(obj, out result);
        }

        private static int CallInt(IntPtr obj, int slot, out int result)
        {
            return Fn<OutIntFn>(obj, slot)(obj, out result);
        }

        private static int CallLong(IntPtr obj, int slot, out long result)
        {
            return Fn<OutLongFn>(obj, slot)(obj, out result);
        }

        private static void Release(IntPtr obj)
        {
            if (obj != IntPtr.Zero) Fn<ReleaseFn>(obj, 2)(obj);
        }

        // Delegates are cached per function address (one per implementing class and slot).
        private static readonly Dictionary<IntPtr, Delegate> _fns = new Dictionary<IntPtr, Delegate>();

        private static T Fn<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(obj);
            IntPtr fn = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
            Delegate d;
            if (!_fns.TryGetValue(fn, out d) || !(d is T))
            {
                d = Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
                _fns[fn] = d;
            }
            return d as T;
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>Where warnings go (the mod points this at Unity's log).</summary>
        public static Action<string> Logger = Console.WriteLine;

        private static void Log(string message)
        {
            try { Logger?.Invoke("[PPKB] Media session " + message); } catch { }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryInterfaceFn(IntPtr self, ref Guid iid, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint ReleaseFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutPtrFn(IntPtr self, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutIntFn(IntPtr self, out int result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutByteFn(IntPtr self, out byte result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int InByteOutPtrFn(IntPtr self, byte value, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutLongFn(IntPtr self, out long result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int InLongOutPtrFn(IntPtr self, long value, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int NoArgFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReadFn(IntPtr self, IntPtr buffer, uint count, out uint read);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumEndpointsFn(IntPtr self, int dataFlow, int stateMask, out IntPtr devices);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int IndexPtrFn(IntPtr self, int index, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ActivateFn(IntPtr self, ref Guid iid, int clsCtx, IntPtr activationParams, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetVolumeFn(IntPtr self, float level, IntPtr eventContext);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutFloatFn(IntPtr self, out float result);

        [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int clsContext, ref Guid iid, out IntPtr result);

        [DllImport("combase.dll")] private static extern int RoInitialize(int initType);
        [DllImport("combase.dll")] private static extern void RoUninitialize();
        [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);
        [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr hstring);
        [DllImport("combase.dll")] private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
        [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);
        [DllImport("shcore.dll")] private static extern int CreateStreamOverRandomAccessStream(IntPtr randomAccessStream, ref Guid riid, out IntPtr stream);
    }
}
