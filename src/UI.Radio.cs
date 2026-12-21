// MUSIC tab, RADIO page: find stations by city, state or name, TUNE a result to play and keep it. The kept stations are what RADIO's back / next step through on the toast.
using System.Collections.Generic;
using UITK = UnityEngine.UIElements;
using UnityEngine.UIElements;
using UnityEngine;

namespace PoncePuck.Keybinds
{
    public sealed partial class KeybindRunner
    {
        private UITK.VisualElement _radioSection, _radioOffBox, _radioFoundRoot, _radioKeptRoot;
        private UITK.Label _radioStatus;
        private string _radioQuery = "";                  // kept while the tab is rebuilt
        private RadioDirectory.Result _radioShownResult;  // the search result the list shows

        private UITK.VisualElement MakeRadioPage()
        {
            var page = new UITK.VisualElement();
            page.style.flexGrow = 1;
            page.style.minHeight = 0;

            // Radio is off until it is asked for; this is where to ask.
            _radioOffBox = new UITK.VisualElement();
            _radioOffBox.Add(GameUI.Note("Play internet radio in the game, including local stations. Turning it on adds RADIO to the music player."));
            var turnOn = GameUI.Button("TURN ON RADIO", () => { SetRadioOn(true); SaveConfigsAndRefresh(); }, primary: true);
            turnOn.style.alignSelf = UITK.Align.FlexStart;
            _radioOffBox.Add(turnOn);
            page.Add(_radioOffBox);

            var scroll = new UITK.ScrollView(UITK.ScrollViewMode.Vertical)
            {
                horizontalScrollerVisibility = UITK.ScrollerVisibility.Hidden,
                verticalScrollerVisibility = UITK.ScrollerVisibility.Auto
            };
            scroll.style.flexGrow = 1;
            scroll.style.minHeight = 0;
            scroll.Add(MakeRadioSection());
            page.Add(scroll);
            return page;
        }

        private UITK.VisualElement MakeRadioSection()
        {
            _radioSection = new UITK.VisualElement();

            UITK.TextField field;
            var input = GameUI.TextFieldInput(null, _radioQuery, v => _radioQuery = v, out field,
                                              "CITY, STATE OR STATION", false, "full");
            input.style.flexGrow = 1;
            input.style.flexShrink = 1;
            input.style.minWidth = 0;
            input.style.marginRight = 8;
            field.RegisterCallback<KeyDownEvent>(e =>
            {
                if (e.keyCode != KeyCode.Return && e.keyCode != KeyCode.KeypadEnter) return;
                RadioDirectory.Search(_radioQuery);
                e.StopPropagation();
            }, TrickleDown.TrickleDown);

            var row = GameUI.Row();
            row.Add(input);
            row.Add(GameUI.Button("FIND", () => RadioDirectory.Search(_radioQuery), primary: true));
            _radioSection.Add(row);

            _radioStatus = GameUI.Note("");
            _radioSection.Add(_radioStatus);
            _radioFoundRoot = new UITK.VisualElement();
            _radioSection.Add(_radioFoundRoot);
            _radioKeptRoot = new UITK.VisualElement();
            _radioKeptRoot.style.marginBottom = 16;
            _radioSection.Add(_radioKeptRoot);

            _radioShownResult = null;
            _radioStatus.text = RadioStatusText(null);
            ShowKeptStations();
            ShowRadioSection();
            // The search and the stream report from their own threads; look at them a few times a second.
            _radioSection.schedule.Execute(UpdateRadioSection).Every(250);
            return _radioSection;
        }

        // Only there while INTERNET RADIO (and MUSIC CONTROLS) is on.
        private void ShowRadioSection()
        {
            if (_radioSection == null) return;
            bool on = _cmd.enableRadio && _cmd.enableMusicControls;
            _radioSection.style.display = on ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            _radioOffBox.style.display = on ? UITK.DisplayStyle.None : UITK.DisplayStyle.Flex;
            _radioOffBox.SetEnabled(_cmd.enableMusicControls);
        }

        private void UpdateRadioSection()
        {
            if (_radioStatus == null || !_cmd.enableRadio || !IsPanelOpen) return;
            var result = RadioDirectory.Latest;
            if (result != _radioShownResult)
            {
                _radioShownResult = result;
                ShowFoundStations(result);
            }
            string text = RadioStatusText(result);
            if (_radioStatus.text != text) _radioStatus.text = text;
        }

        private static string RadioStatusText(RadioDirectory.Result result)
        {
            if (RadioDirectory.Busy) return "Searching...";
            // A search that found nothing has to say so while a station is on, too.
            string search = null, on = null;
            if (result != null && result.Stations == null) search = "The search didn't get through. Check your connection and try again.";
            else if (result != null && result.Stations.Count == 0) search = "No stations found for \"" + result.Query + "\". Try the state, or the station's call sign.";
            var station = RadioStream.Current;
            if (station != null)
            {
                switch (RadioStream.Status)
                {
                    case RadioStatus.Connecting: on = "Tuning in to " + station.Name + "..."; break;
                    case RadioStatus.Playing: on = "Playing " + station.Name + "."; break;
                    case RadioStatus.Failed: on = station.Name + " can't be played right now. Try another station."; break;
                }
            }
            if (search != null) return on != null ? search + "\n" + on : search;
            return on ?? "Find local stations by city, state or call sign. TUNE plays a station and keeps it in your list.";
        }

        private void ShowFoundStations(RadioDirectory.Result result)
        {
            _radioFoundRoot.Clear();
            if (result == null || result.Stations == null || result.Stations.Count == 0) return;
            var table = MakeStationTable("FOUND");
            table.style.marginBottom = 16;
            foreach (var station in result.Stations)
            {
                var found = station;
                GameUI.AddRow(table, StationLabel(found.Name, found.Place),
                              GameUI.RowButton("TUNE", () => TuneStation(found.Name, found.Url)));
            }
            _radioFoundRoot.Add(table);
        }

        private void ShowKeptStations()
        {
            if (_radioKeptRoot == null) return;
            _radioKeptRoot.Clear();
            var stations = MusicToast.ParseRadioStations(_cmd.radioStations);
            if (stations.Count == 0) return;
            var table = MakeStationTable("MY STATIONS");
            foreach (var station in stations)
            {
                var kept = station;
                var actions = GameUI.Row();
                var tune = GameUI.RowButton("TUNE", () => TuneStation(kept.Name, kept.Url));
                tune.style.marginRight = 8;
                actions.Add(tune);
                actions.Add(GameUI.RowButton("REMOVE", () => RemoveStation(kept.Url)));
                GameUI.AddRow(table, StationLabel(kept.Name, null), actions);
            }
            _radioKeptRoot.Add(table);
        }

        private static global::UI.Table MakeStationTable(string title)
        {
            return GameUI.Table(false, GameUI.Column("Station", title, grow: 1f), GameUI.Column("Actions", "", fit: true));
        }

        // The station's name on one line, with its state or country small below it.
        private static UITK.VisualElement StationLabel(string name, string place)
        {
            var box = new UITK.VisualElement();
            box.style.flexGrow = 1;
            box.style.flexShrink = 1;
            box.style.minWidth = 0;
            // Names come from outside: shown as they are, not read as rich text tags.
            var title = new UITK.Label(name.ToUpperInvariant()) { enableRichText = false };
            title.style.overflow = UITK.Overflow.Hidden;
            title.style.textOverflow = UITK.TextOverflow.Ellipsis;
            title.style.whiteSpace = UITK.WhiteSpace.NoWrap;
            box.Add(title);
            if (!string.IsNullOrEmpty(place))
            {
                var where = new UITK.Label(place) { enableRichText = false };
                where.style.fontSize = 12;
                where.style.opacity = 0.7f;
                box.Add(where);
            }
            return box;
        }

        private void TuneStation(string name, string url)
        {
            if (_cmd.radioStations == null) _cmd.radioStations = new List<string>();
            if (!MusicToast.ParseRadioStations(_cmd.radioStations).Exists(s => s.Url == url))
            {
                _cmd.radioStations.Add(name + "|" + url);
                StationsChanged();
            }
            MusicToast.TuneTo(url);
        }

        private void RemoveStation(string url)
        {
            _cmd.radioStations.RemoveAll(line => line != null && line.EndsWith("|" + url, System.StringComparison.Ordinal));
            StationsChanged();
        }

        private void StationsChanged()
        {
            MusicToast.SetRadioStations(_cmd.radioStations);
            ShowKeptStations();
            SaveConfigsAndRefresh();
        }
    }
}
