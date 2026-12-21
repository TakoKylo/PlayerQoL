// ADD SONGS: pick MP3 / OGG files, and each becomes a song the game can play. The game wants one
// folder per song in its Music folder (song file, cover picture, song.json with artist and name);
// this makes that folder from the file's own tags, or from an "Artist - Title" file name.
//
// The picked files are copied, never moved or changed. A song is put together next to the Music
// folder and moved in whole, because the game reloads its list the moment something appears there.
//
// Everything runs on its own thread. No Unity types here, so it can be tested outside the game.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace PoncePuck.Keybinds
{
    internal static class SongImport
    {
        // The game sends song names over the network in 61 bytes and skips songs with longer ones.
        private const int MaxNameBytes = 61;
        private const string StagingName = ".PlayerQoL_adding";

        private static volatile string _status = string.Empty;
        private static int _busy;

        /// <summary>What the last ADD SONGS did, for the MUSIC tab.</summary>
        public static string Status { get { return _status; } }
        public static bool Busy { get { return Volatile.Read(ref _busy) != 0; } }

        /// <summary>Open Windows' file window over the game, and add what is picked.</summary>
        public static void PickAndAdd(IntPtr gameWindow, string musicFolder)
        {
            if (string.IsNullOrEmpty(musicFolder) || Interlocked.Exchange(ref _busy, 1) != 0) return;
            var thread = new Thread(() =>
            {
                bool com = false;
                try
                {
                    com = CoInitializeEx(IntPtr.Zero, 2) >= 0;   // file windows want a single-threaded apartment
                    var files = PickFiles(gameWindow);
                    if (files.Count > 0) AddAll(files, musicFolder);
                }
                catch (Exception e) { _status = "Adding songs didn't work: " + e.Message; }
                finally
                {
                    if (com) CoUninitialize();
                    Volatile.Write(ref _busy, 0);
                }
            }) { IsBackground = true, Name = "PlayerQoL add songs" };
            try { thread.SetApartmentState(ApartmentState.STA); } catch { }
            thread.Start();
        }

        internal static void AddAll(IList<string> files, string musicFolder)
        {
            int added = 0, had = 0;
            var problems = new List<string>();
            for (int i = 0; i < files.Count; i++)
            {
                _status = "Adding " + (i + 1) + " of " + files.Count + "...";
                try { if (Add(files[i], musicFolder) != null) added++; else had++; }
                catch (Exception e) { problems.Add(Path.GetFileName(files[i]) + " (" + e.Message + ")"); }
            }
            var text = new StringBuilder();
            text.Append(added == 1 ? "Added 1 song." : "Added " + added + " songs.");
            if (had > 0) text.Append(had == 1 ? " 1 was already there." : " " + had + " were already there.");
            if (problems.Count > 0) text.Append(" Couldn't add " + string.Join(", ", problems.ToArray()) + ".");
            _status = text.ToString();
        }

        /// <summary>Make a song folder from one file. Returns its name, or null if the song is there already.</summary>
        internal static string Add(string file, string musicFolder)
        {
            string extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension != ".mp3" && extension != ".ogg") throw new NotSupportedException("only MP3 and OGG files play in the game");
            long length = new FileInfo(file).Length;
            if (length == 0) throw new IOException("the file is empty");

            var tags = extension == ".mp3" ? ReadTags(file) : new Tags();
            string artist, title;
            FromFileName(Path.GetFileNameWithoutExtension(file), out artist, out title);
            // The tags win, but only as a pair: a title tag alone is no better than the file name.
            if (tags.Title != null && (tags.Artist != null || artist == null)) { title = tags.Title; artist = tags.Artist; }

            string name = FolderName(artist, title);
            Directory.CreateDirectory(musicFolder);
            string folder = Path.Combine(musicFolder, name);
            for (int i = 2; Directory.Exists(folder); i++)
            {
                string there = Path.Combine(folder, "song" + extension);
                if (File.Exists(there) && new FileInfo(there).Length == length) return null;
                string suffix = " (" + i + ")";
                name = Shorten(FolderName(artist, title), MaxNameBytes - suffix.Length) + suffix;
                folder = Path.Combine(musicFolder, name);
            }

            string staging = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(musicFolder).TrimEnd('\\', '/')), StagingName);
            string making = Path.Combine(staging, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(making);
            try
            {
                File.Copy(file, Path.Combine(making, "song" + extension));
                if (tags.Cover != null) File.WriteAllBytes(Path.Combine(making, "cover" + tags.CoverExtension), tags.Cover);
                var info = new JObject();
                if (artist != null) info["artist"] = artist;
                info["name"] = title;
                File.WriteAllText(Path.Combine(making, "song.json"), info.ToString());
                Directory.Move(making, folder);
            }
            finally
            {
                // Only this song's own folder, and the staging folder once nothing else is in it.
                try { if (Directory.Exists(making)) Directory.Delete(making, true); } catch { }
                try { Directory.Delete(staging); } catch { }
            }
            return name;
        }

        /// <summary>Save (or clear, with null) a song's goal moment in its song.json, keeping the rest.
        /// Returns the file's path.</summary>
        internal static string SaveDrop(string songFolder, double? seconds)
        {
            var files = Directory.GetFiles(songFolder, "*.json");
            Array.Sort(files, StringComparer.Ordinal);   // the one the game reads
            string path = files.Length > 0 ? files[0] : Path.Combine(songFolder, "song.json");
            var info = files.Length > 0 ? JObject.Parse(File.ReadAllText(path)) : new JObject();
            if (seconds.HasValue) info["drop"] = seconds.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            else info.Remove("drop");
            File.WriteAllText(path, info.ToString());
            return path;
        }

        // ------------------------------------------------------------------ names

        private static readonly Regex Noise = new Regex(
            @"\s*[\(\[][^\)\]]*\b(official|video|audio|lyrics?|visuali[sz]er|hd|hq|4k)\b[^\)\]]*[\)\]]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex TrackNumber = new Regex(@"^(\d{1,2}\s*[.\-]\s+|0\d\s+)(?=\S)", RegexOptions.CultureInvariant);

        /// <summary>"01. Artist - Title (Official Video)" into its artist and title.</summary>
        internal static void FromFileName(string name, out string artist, out string title)
        {
            string text = Noise.Replace((name ?? string.Empty).Replace('_', ' '), string.Empty);
            text = Regex.Replace(text, @"\s+[\u2010-\u2015]\s+", " - ");
            text = TrackNumber.Replace(Regex.Replace(text, @"\s+", " ").Trim(), string.Empty);
            int dash = text.IndexOf(" - ", StringComparison.Ordinal);
            artist = dash > 0 ? text.Substring(0, dash).Trim() : null;
            title = dash > 0 ? text.Substring(dash + 3).Trim() : text;
            if (string.IsNullOrEmpty(title)) title = string.IsNullOrEmpty(text) ? "Song" : text;
            if (string.IsNullOrEmpty(artist)) artist = null;
        }

        internal static string FolderName(string artist, string title)
        {
            var name = new StringBuilder();
            foreach (char c in artist != null ? artist + " - " + title : title)
                name.Append(c < ' ' || "<>:\"/\\|?*".IndexOf(c) >= 0 ? ' ' : c);
            string clean = Shorten(Regex.Replace(name.ToString(), @"\s+", " "), MaxNameBytes);
            // Windows won't have folders called these.
            if (clean.Length == 0 || Regex.IsMatch(clean, @"^(con|prn|aux|nul|com\d|lpt\d)$", RegexOptions.IgnoreCase)) clean = "Song " + clean;
            return clean.Trim();
        }

        private static string Shorten(string text, int maxBytes)
        {
            text = text.Trim(' ', '.');
            while (Encoding.UTF8.GetByteCount(text) > maxBytes)
                text = text.Substring(0, text.Length - (text.Length > 1 && char.IsLowSurrogate(text[text.Length - 1]) ? 2 : 1));
            return text.Trim(' ', '.');
        }

        // ------------------------------------------------------------------ ID3 tags

        internal sealed class Tags
        {
            public string Artist, Title, CoverExtension;
            public byte[] Cover;
        }

        /// <summary>Artist, title and cover from an MP3's ID3v2 tag. Missing or broken tags are just empty.</summary>
        internal static Tags ReadTags(string file)
        {
            var tags = new Tags();
            try
            {
                using (var stream = File.OpenRead(file))
                {
                    var head = new byte[10];
                    if (!Fill(stream, head) || head[0] != 'I' || head[1] != 'D' || head[2] != '3') return tags;
                    int version = head[3];
                    int size = SyncSafe(head, 6);
                    if (version < 2 || version > 4 || size <= 0 || size > 32 * 1024 * 1024 || size > stream.Length) return tags;
                    var data = new byte[size];
                    if (!Fill(stream, data)) return tags;
                    if ((head[5] & 0x80) != 0 && version < 4) data = Unsync(data, 0, data.Length);
                    int at = 0;
                    if ((head[5] & 0x40) != 0 && version >= 3)   // skip the extended header
                        at = version == 4 ? SyncSafe(data, 0) : 4 + BigEndian(data, 0, 4);
                    ReadFrames(data, at, version, tags);
                }
            }
            catch (IOException) { throw; }
            catch (Exception) { }
            return tags;
        }

        private static void ReadFrames(byte[] data, int at, int version, Tags tags)
        {
            int idLength = version == 2 ? 3 : 4, headLength = version == 2 ? 6 : 10;
            bool frontCover = false;
            while (at >= 0 && at + headLength <= data.Length && data[at] != 0)
            {
                string id = Encoding.ASCII.GetString(data, at, idLength);
                int size = version == 2 ? BigEndian(data, at + 3, 3) : version == 4 ? SyncSafe(data, at + 4) : BigEndian(data, at + 4, 4);
                int flags = version == 2 ? 0 : data[at + 9];
                int start = at + headLength;
                if (size <= 0 || size > data.Length - start) return;
                at = start + size;
                // Compressed or encrypted frames are left out.
                if (version == 4 ? (flags & 0x0C) != 0 : (flags & 0xC0) != 0) continue;
                if (version == 4 && (flags & 0x01) != 0) { start += 4; size -= 4; }   // data length in front
                if (size <= 1) continue;
                byte[] frame;
                if (version == 4 && (flags & 0x02) != 0) frame = Unsync(data, start, size);
                else { frame = new byte[size]; Buffer.BlockCopy(data, start, frame, 0, size); }

                if (id == "TIT2" || id == "TT2") tags.Title = Text(frame);
                else if (id == "TPE1" || id == "TP1") tags.Artist = Text(frame);
                else if (id == "APIC" || id == "PIC")
                {
                    int type;
                    byte[] picture = Picture(frame, version == 2, out type);
                    string extension = PictureExtension(picture);
                    if (extension == null || (tags.Cover != null && (frontCover || type != 3))) continue;
                    tags.Cover = picture;
                    tags.CoverExtension = extension;
                    frontCover = type == 3;
                }
            }
        }

        private static string Text(byte[] frame)
        {
            var encoding = TextEncoding(frame[0]);
            string text = encoding.GetString(frame, 1, frame.Length - 1).TrimStart('\uFEFF');
            int end = text.IndexOf('\0');   // several artists are separated by zeros: the first one will do
            if (end >= 0) text = text.Substring(0, end);
            text = Regex.Replace(text, @"\s+", " ").Trim();
            return text.Length > 0 ? text : null;
        }

        private static Encoding TextEncoding(byte kind)
        {
            switch (kind)
            {
                case 1: return new BomUtf16();
                case 2: return Encoding.BigEndianUnicode;
                case 3: return Encoding.UTF8;
                default: return Encoding.GetEncoding(28591);   // Latin-1
            }
        }

        // UTF-16 whose first two bytes say which way round it is.
        private sealed class BomUtf16 : UnicodeEncoding
        {
            public override string GetString(byte[] bytes, int index, int count)
            {
                bool big = count >= 2 && bytes[index] == 0xFE && bytes[index + 1] == 0xFF;
                return (big ? BigEndianUnicode : Unicode).GetString(bytes, index, count & ~1);
            }
        }

        private static byte[] Picture(byte[] frame, bool old, out int type)
        {
            type = 0;
            int at = 1;
            if (old) at += 3;                                  // "JPG" / "PNG"
            else { while (at < frame.Length && frame[at] != 0) at++; at++; }
            if (at >= frame.Length) return null;
            type = frame[at++];
            bool wide = frame[0] == 1 || frame[0] == 2;
            if (wide) { while (at + 1 < frame.Length && (frame[at] != 0 || frame[at + 1] != 0)) at += 2; at += 2; }
            else { while (at < frame.Length && frame[at] != 0) at++; at++; }
            if (at >= frame.Length) return null;
            var picture = new byte[frame.Length - at];
            Buffer.BlockCopy(frame, at, picture, 0, picture.Length);
            return picture;
        }

        // The game shows JPEG and PNG covers.
        private static string PictureExtension(byte[] p)
        {
            if (p == null || p.Length < 8) return null;
            if (p[0] == 0xFF && p[1] == 0xD8) return ".jpg";
            if (p[0] == 0x89 && p[1] == 'P' && p[2] == 'N' && p[3] == 'G') return ".png";
            return null;
        }

        private static bool Fill(Stream stream, byte[] buffer)
        {
            for (int have = 0; have < buffer.Length; )
            {
                int got = stream.Read(buffer, have, buffer.Length - have);
                if (got <= 0) return false;
                have += got;
            }
            return true;
        }

        private static int SyncSafe(byte[] b, int at) { return (b[at] & 127) << 21 | (b[at + 1] & 127) << 14 | (b[at + 2] & 127) << 7 | (b[at + 3] & 127); }

        private static int BigEndian(byte[] b, int at, int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++) value = value << 8 | b[at + i];
            return value;
        }

        // ID3 can put a zero after every 0xFF so players don't mistake the tag for sound.
        private static byte[] Unsync(byte[] data, int start, int count)
        {
            var clean = new List<byte>(count);
            for (int i = 0; i < count; i++)
            {
                clean.Add(data[start + i]);
                if (data[start + i] == 0xFF && i + 1 < count && data[start + i + 1] == 0) i++;
            }
            return clean.ToArray();
        }

        // ------------------------------------------------------------------ Windows' file window

        [StructLayout(LayoutKind.Sequential)]
        internal struct OpenFileName
        {
            public int StructSize;
            public IntPtr Owner, Instance, Filter, CustomFilter;
            public int MaxCustomFilter, FilterIndex;
            public IntPtr File;
            public int MaxFile;
            public IntPtr FileTitle;
            public int MaxFileTitle;
            public IntPtr InitialDirectory, Title;
            public int Flags;
            public short FileOffset, FileExtension;
            public IntPtr DefaultExtension, CustomData, Hook, TemplateName, Reserved;
            public int Reserved2, FlagsEx;
        }

        private static List<string> PickFiles(IntPtr owner)
        {
            const int maxChars = 65536;   // many files, picked at once
            var files = new List<string>();
            string here = Environment.CurrentDirectory;
            IntPtr buffer = Marshal.AllocHGlobal(maxChars * 2);
            IntPtr filter = Marshal.StringToHGlobalUni("Songs (MP3, OGG)\0*.mp3;*.ogg\0\0");
            IntPtr title = Marshal.StringToHGlobalUni("Add songs to Puck");
            try
            {
                Marshal.WriteInt16(buffer, 0);
                var dialog = new OpenFileName
                {
                    StructSize = Marshal.SizeOf(typeof(OpenFileName)),
                    Owner = owner, Filter = filter, FilterIndex = 1, File = buffer, MaxFile = maxChars, Title = title,
                    // Explorer look, several files, files that exist, and leave the current folder
                    // alone: the game finds its files through it. (Windows doesn't promise that last
                    // one for opening files, so it is also put back below.)
                    Flags = 0x80000 | 0x200 | 0x1000 | 0x800 | 0x8 | 0x4
                };
                if (!GetOpenFileName(ref dialog))
                {
                    int error = CommDlgExtendedError();
                    if (error == 0x3003) _status = "That was too many files at once. Pick fewer.";
                    else if (error != 0) _status = "Windows couldn't open the file window. Use OPEN FOLDER instead.";
                    return files;
                }
                // One file: its path. Several: the folder, then each name, separated by zeros.
                var parts = new List<string>();
                for (int at = 0; at < maxChars; )
                {
                    string part = Marshal.PtrToStringUni(new IntPtr(buffer.ToInt64() + at * 2L));
                    if (string.IsNullOrEmpty(part)) break;
                    parts.Add(part);
                    at += part.Length + 1;
                }
                if (parts.Count == 1) files.Add(parts[0]);
                for (int i = 1; i < parts.Count; i++) files.Add(Path.Combine(parts[0], parts[i]));
                return files;
            }
            finally
            {
                try { Environment.CurrentDirectory = here; } catch { }
                Marshal.FreeHGlobal(buffer);
                Marshal.FreeHGlobal(filter);
                Marshal.FreeHGlobal(title);
            }
        }

        /// <summary>The game's window, to open the file window over. Call it from the game's thread.</summary>
        [DllImport("user32.dll", EntryPoint = "GetActiveWindow")] internal static extern IntPtr GameWindow();
        [DllImport("comdlg32.dll", EntryPoint = "GetOpenFileNameW")] private static extern bool GetOpenFileName(ref OpenFileName dialog);
        [DllImport("comdlg32.dll")] private static extern int CommDlgExtendedError();
        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, int coInit);
        [DllImport("ole32.dll")] private static extern void CoUninitialize();
    }
}
