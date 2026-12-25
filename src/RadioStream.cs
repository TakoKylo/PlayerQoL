// Internet radio for the toast. Stations stream MP3 the Icecast / Shoutcast way: an endless MP3
// over HTTP, with song titles interleaved between the audio (ICY metadata) if the server was asked
// for them ("Icy-MetaData: 1").
//
// The MP3 is decoded by NLayer, the same managed decoder the game ships for its own songs. A
// background thread owns the whole pipeline: request, ICY stripping, decoding, and a ring buffer
// of decoded samples that the game reads from (RadioFeed in MusicToast.cs). No Unity types
// here, so the file can be tested outside the game.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NLayer;

namespace PoncePuck.Keybinds
{
    internal sealed class RadioStation
    {
        public readonly string Name;
        public readonly string Url;

        public RadioStation(string name, string url) { Name = name; Url = url; }
    }

    internal enum RadioStatus { Stopped, Connecting, Playing, Failed }

    internal static class RadioStream
    {
        /// <summary>What stations and the station directory see as the player.</summary>
        internal const string UserAgent = "InternetRadioPlayer/1.0";

        // The stations to pick from ("Name|Url" strings from the config, split by the caller).
        private static readonly List<RadioStation> _stations = new List<RadioStation>();
        public static IList<RadioStation> Stations { get { lock (_lock) return new List<RadioStation>(_stations); } }

        public static void SetStations(IEnumerable<RadioStation> stations)
        {
            lock (_lock) { _stations.Clear(); if (stations != null) _stations.AddRange(stations); }
        }

        /// <summary>The station being streamed, or null.</summary>
        public static RadioStation Current { get { lock (_lock) return _current; } }
        private static RadioStation _current;

        public static RadioStatus Status { get { lock (_lock) return _status; } }
        private static RadioStatus _status = RadioStatus.Stopped;

        /// <summary>The station's own name for what it is playing (ICY StreamTitle), or null.</summary>
        public static string Title { get { lock (_lock) return _title; } }
        private static string _title;

        /// <summary>The sample rate the stream decodes at, once known (for resampling to Unity's).</summary>
        public static int SampleRate { get { lock (_lock) return _sampleRate; } }
        private static int _sampleRate;

        private static readonly object _lock = new object();
        private static HttpWebRequest _request;
        // Counts Start and Stop. A worker belongs to one run and leaves everything alone once it is
        // not the latest, so stopping never waits for a slow connection (that would freeze the game).
        private static int _run;

        private static bool IsLatest(int run) { lock (_lock) return _run == run; }

        // Every worker thread still going, old runs' too, with the connection it has open. The game
        // can't close while one of them is stuck on a station (Unity waits for the threads with no
        // time limit), so Shutdown ends them first.
        private static readonly Dictionary<Thread, HttpWebRequest> _workers = new Dictionary<Thread, HttpWebRequest>();

        // ---- decoded audio, a ring of stereo sample pairs ----
        // The game reads with Read; the decode thread writes. Both only touch
        // the ring under the lock, in short stretches, so neither blocks the other for long.
        private const int RingSeconds = 10;
        private static float[] _ring;
        private static int _ringRead, _ringWrite;   // positions in pairs
        private static int _ringPairs;

        /// <summary>Where warnings go (the mod points this at Unity's log).</summary>
        public static Action<string> Logger = Console.WriteLine;

        private static void Log(string message)
        {
            try { Logger?.Invoke("[PPKB] Radio " + message); } catch { }
        }

        public static void Start(RadioStation station)
        {
            if (station == null) return;
            Stop();
            int run;
            lock (_lock)
            {
                run = ++_run;
                _current = station;
                _status = RadioStatus.Connecting;
                if (_ring == null)
                {
                    // 10 seconds at the highest rate a stream might use.
                    _ringPairs = RingSeconds * 48000;
                    _ring = new float[_ringPairs * 2];
                }
            }
            var worker = new Thread(() =>
            {
                try { Run(run, station); }
                finally { lock (_lock) _workers.Remove(Thread.CurrentThread); }
            }) { IsBackground = true, Name = "PlayerQoL radio" };
            lock (_lock) _workers[worker] = null;
            worker.Start();
        }

        /// <summary>The game is closing, or the mod is turned off: stop, and wait (a short while) for
        /// the worker threads to be gone. A playing stream ends within a frame by itself. One that is
        /// stuck waiting for the station gets its connection cut.</summary>
        public static void Shutdown(int waitMs)
        {
            Stop();
            if (WaitForWorkers(waitMs / 2)) return;

            List<HttpWebRequest> stuck;
            lock (_lock) stuck = new List<HttpWebRequest>(_workers.Values);
            // Cutting a connection can take a moment, so on its own thread, and the wait stays short.
            new Thread(() =>
            {
                foreach (var request in stuck)
                    if (request != null) { try { request.Abort(); } catch { } }
            }) { IsBackground = true, Name = "PlayerQoL radio close" }.Start();
            if (!WaitForWorkers(waitMs / 2)) Log("threads still open while closing: " + WorkerCount);
        }

        private static int WorkerCount { get { lock (_lock) return _workers.Count; } }

        private static bool WaitForWorkers(int waitMs)
        {
            var clock = Stopwatch.StartNew();
            while (WorkerCount > 0)
            {
                if (clock.ElapsedMilliseconds >= waitMs) return false;
                Thread.Sleep(10);
            }
            return true;
        }

        public static void Stop()
        {
            HttpWebRequest request;
            lock (_lock)
            {
                _run++;
                request = _request;
                _request = null;
                _status = RadioStatus.Stopped;
                _title = null;
                _ringRead = _ringWrite = 0;
            }
            // Closing a connection can take seconds.
            if (request != null) ThreadPool.QueueUserWorkItem(_ => { try { request.Abort(); } catch { } });
        }

        /// <summary>Fill the buffer with stereo samples. False, and nothing taken, when there aren't
        /// that many yet.</summary>
        public static bool Read(float[] buffer)
        {
            int pairs = buffer.Length / 2;
            lock (_lock)
            {
                if (_ring == null || (_ringWrite - _ringRead + _ringPairs) % _ringPairs < pairs) return false;
                int first = Math.Min(pairs, _ringPairs - _ringRead);
                Array.Copy(_ring, _ringRead * 2, buffer, 0, first * 2);
                Array.Copy(_ring, 0, buffer, first * 2, (pairs - first) * 2);
                _ringRead = (_ringRead + pairs) % _ringPairs;
                return true;
            }
        }

        // ------------------------------------------------------------------ worker

        // Keeps the station on: a stream that drops after it played is connected to again, waiting a
        // little longer each time (15 seconds in all). It counts as failed when it never played, or
        // keeps dropping.
        private static void Run(int run, RadioStation station)
        {
            int drops = 0;
            bool everPlayed = false;
            while (true)
            {
                var played = new Stopwatch();
                string error;
                try { Play(run, station, played); error = "the stream ended"; }
                catch (Exception e) { error = e.Message; }

                if (played.IsRunning) everPlayed = true;
                if (played.Elapsed.TotalSeconds > 60) drops = 0;
                bool giveUp = !everPlayed || ++drops > 5;
                lock (_lock)
                {
                    if (_run != run) return;
                    _request = null;
                    _status = giveUp ? RadioStatus.Failed : RadioStatus.Connecting;
                }
                Log(station.Name + (giveUp ? " failed: " : " dropped, connecting again: ") + error);
                if (giveUp) return;
                // A wait that ends as soon as the run is over, so stopping isn't held up by it.
                for (int waited = 0; waited < 1000 * drops && IsLatest(run); waited += 50) Thread.Sleep(50);
            }
        }

        /// <summary>One connection, until it ends or the run is over. played starts with the first frame.</summary>
        private static void Play(int run, RadioStation station, Stopwatch played)
        {
            var request = (HttpWebRequest)WebRequest.Create(station.Url);
            request.UserAgent = UserAgent;
            request.Headers["Icy-MetaData"] = "1";      // ask for song titles
            request.Timeout = 10000;                     // connecting and starting
            request.ReadWriteTimeout = 20000;            // a silent stream counts as gone
            lock (_lock)
            {
                if (_run != run) return;
                _request = request;
                _workers[Thread.CurrentThread] = request;
            }

            WebResponse response = null;
            try
            {
                response = request.GetResponse();
                var ice = new IcyStream(response.GetResponseStream(), ParseMetaInt(response.Headers), title =>
                {
                    lock (_lock) if (_run == run) _title = title;
                });
                // MpegFile can't decode an endless stream: it takes the stream's length from a VBR /
                // LAME header frame when there is one (too short for live radio), or overflows when
                // there isn't. So the frames are read here and handed to NLayer's frame decoder
                // directly (the same one MpegFile uses inside).
                var decoder = new MpegFrameDecoder { StereoMode = StereoMode.Both };
                var frame = new RadioFrame();
                var samples = new float[2304];
                while (IsLatest(run))
                {
                    int got = frame.Read(ice);
                    if (got < 0) return;            // the stream ended
                    if (got == 0) continue;         // a header frame, skipped
                    int count;
                    try { count = decoder.DecodeFrame(frame, samples, 0); }
                    catch (Exception) { decoder.Reset(); continue; }   // a bad frame
                    if (count <= 0) continue;
                    WaitForRoom(run, count / frame.Channels);
                    lock (_lock)
                    {
                        if (_run != run) return;
                        _sampleRate = frame.SampleRate;
                        _status = RadioStatus.Playing;
                        WriteRing(samples, count, frame.Channels);
                    }
                    if (played.IsRunning) continue;
                    played.Start();
                    Log("playing " + station.Name + " " + frame.SampleRate + " Hz");
                }
            }
            finally
            {
                // A radio stream never ends, and closing the response would try to read it to its
                // end. Cut the connection first so closing returns at once.
                try { request.Abort(); } catch { }
                try { if (response != null) response.Close(); } catch { }
            }
        }

        // A station sends many seconds at once when a listener connects, more than the ring holds.
        // Wait for the game to play some of it, or the music would skip ahead. Not forever: if
        // nothing is playing it, the ring just stays full.
        private static void WaitForRoom(int run, int pairs)
        {
            for (int waited = 0; waited < 2000; waited += 10)
            {
                lock (_lock)
                {
                    if (_run != run) return;
                    int used = (_ringWrite - _ringRead + _ringPairs) % _ringPairs;
                    if (_ringPairs - 1 - used >= pairs) return;
                }
                Thread.Sleep(10);
            }
        }

        // Pairs are dropped while the ring is still full (see WaitForRoom).
        // Mono streams are given to both ears.
        private static void WriteRing(float[] chunk, int count, int channels)
        {
            for (int i = 0; i < count; )
            {
                float l = chunk[i++];
                float r = channels >= 2 ? chunk[i++] : l;
                int next = (_ringWrite + 1) % _ringPairs;
                if (next == _ringRead) return;               // full: drop the rest
                int o = _ringWrite * 2;
                // A damaged frame can decode to several times full level; never play that.
                _ring[o] = Math.Max(-1f, Math.Min(1f, l)); _ring[o + 1] = Math.Max(-1f, Math.Min(1f, r));
                _ringWrite = next;
            }
        }

        private static int ParseMetaInt(WebHeaderCollection headers)
        {
            string value = headers["icy-metaint"];
            int metaInt;
            return int.TryParse(value, out metaInt) && metaInt > 0 ? metaInt : 0;
        }

        /// <summary>One MP3 frame off the wire, for <see cref="MpegFrameDecoder"/>: the header is
        /// parsed as NLayer's own MpegFrame does, and the payload's bits are read the same way
        /// (the decoder only needs the interface). Frames carrying a VBR / LAME header ("Xing" /
        /// "Info") are skipped, as MpegFile does.</summary>
        private sealed class RadioFrame : IMpegFrame
        {
            // [version group][layer][bitrate index], as NLayer's MpegFrame table
            private static readonly int[][][] BitRates =
            {
                new int[][]
                {
                    new int[] { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448 },
                    new int[] { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384 },
                    new int[] { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 }
                },
                new int[][]
                {
                    new int[] { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256 },
                    new int[] { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 },
                    new int[] { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 }
                }
            };

            private byte[] _data = new byte[2048];
            private int _length;
            private int _sync;
            private int _readOffset;
            private ulong _bitBucket;
            private int _bitsRead;

            public int Channels { get { return ChannelMode == MpegChannelMode.Mono ? 1 : 2; } }

            public MpegVersion Version
            {
                get
                {
                    switch ((_sync >> 19) & 3)
                    {
                        case 0: return MpegVersion.Version25;
                        case 2: return MpegVersion.Version2;
                        case 3: return MpegVersion.Version1;
                        default: return MpegVersion.Unknown;
                    }
                }
            }

            public MpegLayer Layer { get { return (MpegLayer)((4 - ((_sync >> 17) & 3)) % 4); } }

            public bool HasCrc { get { return (_sync & 0x10000) == 0; } }

            public int BitRateIndex { get { return (_sync >> 12) & 0xF; } }

            public int BitRate { get { return BitRates[(int)Version / 10 - 1][(int)Layer - 1][BitRateIndex] * 1000; } }

            public int SampleRateIndex { get { return (_sync >> 10) & 0x3; } }

            public int SampleRate
            {
                get
                {
                    int sr;
                    switch (SampleRateIndex)
                    {
                        case 0: sr = 44100; break;
                        case 1: sr = 48000; break;
                        case 2: sr = 32000; break;
                        default: return 0;
                    }
                    if (Version == MpegVersion.Version25) return sr / 4;
                    if (Version == MpegVersion.Version2) return sr / 2;
                    return sr;
                }
            }

            private int Padding { get { return (_sync >> 9) & 0x1; } }

            public MpegChannelMode ChannelMode { get { return (MpegChannelMode)((_sync >> 6) & 0x3); } }

            public int ChannelModeExtension { get { return (_sync >> 4) & 0x3; } }

            public bool IsCopyrighted { get { return (_sync & 0x8) != 0; } }

            public bool IsCorrupted { get { return false; } }

            public int SampleCount
            {
                get
                {
                    if (Layer == MpegLayer.LayerI) return 384;
                    if (Layer == MpegLayer.LayerIII && Version > MpegVersion.Version1) return 576;
                    return 1152;
                }
            }

            public int FrameLength { get { return SampleCount / 8 * BitRate / SampleRate + Padding; } }

            public void Reset()
            {
                _readOffset = 4 + (HasCrc ? 2 : 0);
                _bitBucket = 0;
                _bitsRead = 0;
            }

            public int ReadBits(int bitCount)
            {
                if (bitCount < 1 || bitCount > 32) throw new ArgumentOutOfRangeException("bitCount");
                while (_bitsRead < bitCount)
                {
                    if (_readOffset >= _length) throw new EndOfStreamException();
                    _bitBucket <<= 8;
                    _bitBucket |= _data[_readOffset++];
                    _bitsRead += 8;
                }
                int value = (int)((_bitBucket >> (_bitsRead - bitCount)) & ((1UL << bitCount) - 1));
                _bitsRead -= bitCount;
                return value;
            }

            /// <summary>Read the next frame: 1 to decode, 0 to skip (a header frame), -1 when the
            /// stream ended.</summary>
            public int Read(Stream stream)
            {
                while (true)
                {
                    int b = stream.ReadByte();
                    if (b < 0) return -1;
                    _sync = (_sync << 8) | b;
                    if (!ValidSync(_sync)) continue;
                    _data[0] = (byte)(_sync >> 24);
                    _data[1] = (byte)(_sync >> 16);
                    _data[2] = (byte)(_sync >> 8);
                    _data[3] = (byte)_sync;
                    _length = FrameLength;
                    if (_length <= 4 || SampleRate == 0 || _length >= 4096)
                    {
                        _length = 0;
                        continue;                             // a false sync; keep scanning
                    }
                    if (_length > _data.Length) _data = new byte[_length];
                    for (int i = 4; i < _length; )
                    {
                        int got = stream.Read(_data, i, _length - i);
                        if (got <= 0) return -1;
                        i += got;
                    }
                    Reset();
                    return IsHeaderFrame() ? 0 : 1;
                }
            }

            // The sync checks NLayer's MpegFrame.TrySync makes, plus a real bitrate index
            // (index 0, free format, leaves the frame length unknown).
            private static bool ValidSync(int sync)
            {
                if ((sync & 0xFFE00000) != 0xFFE00000) return false;     // frame sync
                if ((sync & 0x00180000) == 0x00080000) return false;      // version reserved
                if ((sync & 0x00060000) == 0) return false;               // layer reserved
                if ((sync & 0x0000F000) == 0 || (sync & 0x0000F000) == 0x0000F000) return false;   // bitrate
                if ((sync & 0x00000C00) == 0x00000C00) return false;      // sample rate reserved
                switch ((sync >> 4) & 0xF)
                {
                    case 0x0: case 0x4: case 0x5: case 0x6: case 0x7: case 0x8: case 0xC:
                        return true;                                     // channel mode / extension
                    default:
                        return false;
                }
            }

            // A "Xing" / "Info" frame carries no audio; the tag sits just after the side info.
            private bool IsHeaderFrame()
            {
                int from = 4 + (HasCrc ? 2 : 0) + 9;
                int to = Math.Min(_length - 4, from + 32);
                for (int i = from; i <= to - 4; i++)
                {
                    if (_data[i] == 'X' && _data[i + 1] == 'i' && _data[i + 2] == 'n' && _data[i + 3] == 'g') return true;
                    if (_data[i] == 'I' && _data[i + 1] == 'n' && _data[i + 2] == 'f' && _data[i + 3] == 'o') return true;
                }
                return false;
            }
        }

        /// <summary>The station's MP3, with the ICY metadata blocks taken out and their song titles
        /// passed along. The stream is read only forward; the decoder never needs to seek.</summary>
        private sealed class IcyStream : Stream
        {
            // Some stations put a mark for their ad server in front of the song: "ADWTAG_200000 - Artist - Song".
            private static readonly Regex AdTag = new Regex(@"^\s*ADWTAG_\w+\s*-\s*");
            private readonly Stream _body;
            private readonly int _metaInt;             // audio bytes between metadata blocks, or 0
            private readonly Action<string> _onTitle;
            private int _untilMeta;                   // audio bytes left before the next block
            private readonly byte[] _meta = new byte[255 * 16];
            private readonly byte[] _one = new byte[1];

            public IcyStream(Stream body, int metaInt, Action<string> onTitle)
            {
                _body = body; _metaInt = metaInt; _onTitle = onTitle;
                _untilMeta = metaInt;
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { return 0; } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int total = 0;
                while (total < count)
                {
                    if (_metaInt > 0 && _untilMeta == 0) ReadMeta();
                    int want = _metaInt > 0 ? Math.Min(count - total, _untilMeta) : count - total;
                    if (want <= 0) continue;
                    int got = _body.Read(buffer, offset + total, want);
                    if (got <= 0) return total > 0 ? total : 0;
                    _untilMeta -= got;
                    total += got;
                    if (_metaInt == 0) return total;  // no metadata: read what was asked for
                }
                return total;
            }

            // One metadata block: a length byte (in 16-byte units), then "key='value';" pairs.
            private void ReadMeta()
            {
                try
                {
                    if (_body.Read(_one, 0, 1) != 1) return;
                    int length = _one[0] * 16;
                    int have = 0;
                    while (have < length)
                    {
                        int got = _body.Read(_meta, have, length - have);
                        if (got <= 0) return;
                        have += got;
                    }
                    string meta = Encoding.UTF8.GetString(_meta, 0, length);
                    const string key = "StreamTitle='";
                    int start = meta.IndexOf(key, StringComparison.Ordinal);
                    if (start < 0) return;
                    start += key.Length;
                    int end = meta.IndexOf("';", start, StringComparison.Ordinal);   // titles can hold a '
                    if (end > start) _onTitle(AdTag.Replace(meta.Substring(start, end - start), "").Trim());
                }
                finally { _untilMeta = _metaInt; }
            }
        }
    }
}
