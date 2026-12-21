// Finds radio stations by city, state or name in Radio Browser (radio-browser.info), a free public
// directory of internet streams, many of them local FM / AM stations. It has no key or account.
// What is sent: the words typed and a country code (from the Windows region setting), nothing else.
//
// Only MP3 streams are asked for, because that is what RadioStream can decode. Stations that only
// stream AAC or HLS don't show up.
//
// The search runs on a background thread. No Unity types here, so the file can be tested outside
// the game.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace PoncePuck.Keybinds
{
    internal static class RadioDirectory
    {
        internal sealed class Found
        {
            public string Name;
            public string Url;
            public string Place;     // state or country, may be empty
            public int Clicks;
            public bool OnAir;       // the name has a frequency or a call sign: a broadcast station
        }

        /// <summary>The outcome of the latest search. Immutable once published.</summary>
        internal sealed class Result
        {
            public string Query;
            public List<Found> Stations;   // null when the search failed
        }

        private const int MaxStations = 25;
        // "all" is every server of the directory behind one name; the other is one of them by name.
        private static readonly string[] Servers =
            { "https://all.api.radio-browser.info", "https://de1.api.radio-browser.info" };

        private static int _search;                   // counts searches: only the latest one publishes
        private static volatile Result _latest;
        private static volatile bool _busy;

        public static Result Latest { get { return _latest; } }
        public static bool Busy { get { return _busy; } }

        /// <summary>Where warnings go (the mod points this at Unity's log).</summary>
        public static Action<string> Logger = Console.WriteLine;

        /// <summary>Look for stations; Latest gets the result, Busy is true until then.</summary>
        public static void Search(string words)
        {
            words = (words ?? string.Empty).Trim();
            if (words.Length == 0) return;
            string country = CountryCode();
            int id = Interlocked.Increment(ref _search);
            _busy = true;
            new Thread(() =>
            {
                var result = new Result { Query = words };
                try { result.Stations = Find(words, country); }
                catch (Exception e)
                {
                    try { Logger?.Invoke("[PPKB] Radio search failed: " + e.Message); } catch { }
                }
                if (id != Volatile.Read(ref _search)) return;
                _latest = result;
                _busy = false;
            }) { IsBackground = true, Name = "PlayerQoL radio search" }.Start();
        }

        /// <summary>The two-letter country of the Windows region setting, or null.</summary>
        internal static string CountryCode()
        {
            try
            {
                string code = RegionInfo.CurrentRegion.TwoLetterISORegionName;
                return code != null && code.Length == 2 && char.IsLetter(code[0]) ? code.ToUpperInvariant() : null;
            }
            catch { return null; }
        }

        /// <summary>Stations in the country whose name, state or tags match; anywhere if none do.</summary>
        internal static List<Found> Find(string words, string country)
        {
            // "Cleveland, OH": the directory has no city field, so the part before the comma is what
            // names and tags can match.
            int comma = words.IndexOf(',');
            string term = (comma > 0 ? words.Substring(0, comma) : words).Trim();

            var found = Gather(term, country);
            if (found.Count == 0 && country != null) found = Gather(term, null);
            found.Sort((a, b) => a.OnAir != b.OnAir ? (a.OnAir ? -1 : 1) : b.Clicks.CompareTo(a.Clicks));
            if (found.Count > MaxStations) found.RemoveRange(MaxStations, found.Count - MaxStations);
            return found;
        }

        private static List<Found> Gather(string term, string country)
        {
            var found = new List<Found>();
            var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string field in new[] { "name", "state", "tag" })
            {
                string query = "/json/stations/search?codec=MP3&hidebroken=true&order=clickcount&reverse=true&limit=300&"
                               + field + "=" + Uri.EscapeDataString(term)
                               + (country != null ? "&countrycode=" + country : string.Empty);
                foreach (var item in JArray.Parse(Get(query)))
                {
                    if ((int?)item["hls"] == 1) continue;
                    string url = ((string)item["url_resolved"] ?? (string)item["url"] ?? string.Empty).Trim();
                    // One line, and no "|": a station is saved as "Name|URL".
                    string name = Regex.Replace((string)item["name"] ?? string.Empty, @"[\s|]+", " ").Trim();
                    if (name.Length == 0 || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!urls.Add(url) || !names.Add(name)) continue;
                    string place = ((string)item["state"] ?? string.Empty).Trim();
                    if (place.Length == 0) place = ((string)item["country"] ?? string.Empty).Trim();
                    found.Add(new Found
                    {
                        Name = name, Url = url, Place = place,
                        Clicks = (int?)item["clickcount"] ?? 0,
                        OnAir = IsBroadcast(name)
                    });
                }
            }
            return found;
        }

        // An FM / AM frequency ("88.5", "1100 AM", "Q104 FM") or a North American call sign ("WXPN").
        private static readonly Regex Broadcast = new Regex(
            @"\b(8[7-9]|9\d|10[0-8])[.,]\d\b|\b\d{2,4}\s?(AM|FM)\b|\b[WK][A-Z]{2,3}\b|\bC[BFHIJK][A-Z]{2}\b",
            RegexOptions.CultureInvariant);

        internal static bool IsBroadcast(string name) { return Broadcast.IsMatch(name); }

        private static string Get(string path)
        {
            Exception last = null;
            foreach (string server in Servers)
            {
                try
                {
                    var request = (HttpWebRequest)WebRequest.Create(server + path);
                    request.UserAgent = RadioStream.UserAgent;
                    request.Timeout = 8000;
                    request.ReadWriteTimeout = 8000;
                    using (var response = request.GetResponse())
                    using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                        return reader.ReadToEnd();
                }
                catch (Exception e) { last = e; }
            }
            throw last;
        }
    }
}
