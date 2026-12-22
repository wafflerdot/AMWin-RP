using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using Timer = System.Timers.Timer;

namespace AMWin_RichPresence {

    internal enum MediaSourceType {
        AppleMusic,
        BbcSounds
    }

    internal class AppleMusicInfo: IEquatable<AppleMusicInfo> {
        // the following fields are only valid if HasSong is true.
        // DateTimes are in UTC.
        public MediaSourceType Source = MediaSourceType.AppleMusic;
        public bool IsMusicTrack = true;
        public bool IsLive = false;
        public string? StationName = null;
        public string? StationId = null;
        public string? StationLogoUrl = null;
        public string? ShowName = null;
        public string SongName;
        public string SongSubTitle;
        public string SongAlbum;
        public string SongArtist;
        public bool IsPaused = true;
        public DateTime? PlaybackStart;
        public DateTime? PlaybackEnd;
        public int? SongDuration = null;
        public List<string>? ArtistList = null;
        public string? CoverArtUrl = null;
        public string? SongUrl = null;
        public string? ArtistUrl = null;
        public int? CurrentTime = null;
        public List<LyricLine>? SyncedLyrics = null;
        public bool LyricsSearched = false;

        public AppleMusicInfo(string songName, string songSubTitle, string songAlbum, string songArtist) {
            this.SongName = Sanitize(songName);
            this.SongSubTitle = Sanitize(songSubTitle);
            this.SongAlbum = Sanitize(songAlbum);
            this.SongArtist = Sanitize(songArtist);
        }

        private static string Sanitize(string s) {
            if (string.IsNullOrEmpty(s)) return s;
            // Remove common invisible/formatting characters used by Apple Music
            return Regex.Replace(s, @"[\u200B-\u200F\u202A-\u202E]", "").Trim();
        }

        public override string ToString() {
            var prefix = Source == MediaSourceType.BbcSounds ? "[BbcSounds]" : "[AppleMusicInfo]";
            var str = $"{prefix} {SongName} by {SongArtist} on {SongAlbum}";
            if (!string.IsNullOrEmpty(StationName)) {
                str += $"\n| Station:   {StationName}";
            }
            if (!string.IsNullOrEmpty(ShowName)) {
                str += $"\n| Show:      {ShowName}";
            }
            if (SongDuration != null) {
                str += $"\n| Duration:  {SongDuration} sec";
            }
            if (CoverArtUrl != null) {
                str += $"\n| Album art: {CoverArtUrl}";
            }
            if (PlaybackStart != null) {
                if (PlaybackEnd != null) {
                    str += $"\n| Timestamps: {PlaybackStart.Value:HH:mm:ss} - {PlaybackEnd.Value:HH:mm:ss} UTC";
                } else {
                    str += $"\n| Timestamps: {PlaybackStart.Value:HH:mm:ss} UTC";
                }
            }
            return str;
        }
        public void Print() {
            Trace.WriteLine(ToString());
        }

        public bool Equals(AppleMusicInfo? other) {
            return other is not null
                && other.Source == Source
                && other.SongName == SongName
                && other.SongArtist == SongArtist
                && other.SongSubTitle == SongSubTitle
                && other.IsMusicTrack == IsMusicTrack;
        }
        public override bool Equals(object? obj) => Equals(obj as AppleMusicInfo);
        public static bool operator == (AppleMusicInfo? a1, AppleMusicInfo? a2) {
            if (a1 is null && a2 is null) {
                return true;
            } else if (a1 is null || a2 is null) {
                return false;
            } else {
                return a1.Equals(a2);
            }
        }
        public static bool operator != (AppleMusicInfo? a1, AppleMusicInfo? a2) {
            return !(a1 == a2);
        }

        public override int GetHashCode() {
            return HashCode.Combine(Source, SongName, SongArtist, SongSubTitle, IsMusicTrack);
        }
    }

    internal class AppleMusicClientScraper {
        struct WebReqFailCounters {
            public int MaxFails = Constants.NumFailedSearchesBeforeAbandon;

            public int SongDuration = 0;
            public int AlbumArt = 0;
            public int ArtistList = 0;
            public int SongUrl = 0;
            public int ArtistUrl = 0;

            public WebReqFailCounters() { }
        };

        private static readonly Regex ComposerPerformerRegex = new Regex(@"By\s.*?\s\u2014", RegexOptions.Compiled);

        public delegate void RefreshHandler(AppleMusicInfo? newInfo);
        string? lastFmApiKey;
        Timer? timer;
        RefreshHandler refreshHandler;
        AppleMusicInfo? currentSong;
        public bool composerAsArtist; // for classical music, treat composer (not performer) as artist
        Logger? logger;
        double? previousSongProgress;
        bool wasUsingMiniPlayer;
        string appleMusicRegion;
        WebReqFailCounters webReqFails = new();
        LRCLibClient lrclibClient;

        public AppleMusicClientScraper(string? lastFmApiKey, int refreshPeriodInSec, bool composerAsArtist, string appleMusicRegion, RefreshHandler refreshHandler, Logger? logger = null, bool startTimer = true) {
            this.refreshHandler = refreshHandler;
            this.logger = logger;
            this.lastFmApiKey = lastFmApiKey;
            this.composerAsArtist = composerAsArtist;
            this.appleMusicRegion = appleMusicRegion;
            this.lrclibClient = new LRCLibClient(logger);

            if (startTimer) {
                timer = new Timer(refreshPeriodInSec * 1000);
                timer.Elapsed += Refresh;
                Refresh(this, null);
                timer.Start();
            }
        }

        ~AppleMusicClientScraper() {
            if (timer != null) {
                timer.Elapsed -= Refresh;
            }
        }

        public void ChangeRegion(string region) {
            this.appleMusicRegion = region;
            if (timer != null) {
                Refresh(this, null);
            }
        }

        public async Task<AppleMusicInfo?> ScrapeOnceAsync() {
            try {
                await GetAppleMusicInfo();
            } catch (Exception ex) {
                logger?.Log($"Something went wrong while scraping: {ex}");
            }
            return currentSong;
        }

        public async void Refresh(object? source, ElapsedEventArgs? e) {
            refreshHandler(await ScrapeOnceAsync());
        }

        public async Task GetAppleMusicInfo() {
            var amProcesses = Process.GetProcessesByName("AppleMusic");
            var processIds = amProcesses.Select(p => p.Id).ToList();
            foreach (var p in amProcesses) {
                p.Dispose();
            }
            if (processIds.Count == 0) {
                logger?.Log("Could not find an AppleMusic.exe process");
                wasUsingMiniPlayer = false;
                currentSong = null;
                return;
            }

            // reads throw COMException 0x80040201 once Apple Music rebuilds its UI tree
            using var automation = new UIA3Automation();

            // find apple music windows
            var windows = new List<AutomationElement>();
            foreach (var processId in processIds) {
                windows.AddRange(Try(() => automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(processId))) ?? []);
            }

            // a display change (docking, undocking, sleep/wake) can drop the windows out of the UIA desktop tree 
            if (windows.Count == 0) {
                logger?.Log("No windows found on desktop, enumerating top-level windows instead");
                foreach (var hWnd in Win32.GetTopLevelWindows(processIds)) {
                    var window = Try(() => automation.FromHandle(hWnd));
                    if (window != null) {
                        windows.Add(window);
                    }
                }
            }

            // find an apple music window that we can extract information from
            AutomationElement? amSongPanel = null;
            var isMiniPlayer = false;
            foreach (var window in windows) {
                // TODO: can localisation change the window name of the Mini Player?
                if (Try(() => window.Name)?.Replace(" ", "") == "MiniPlayer") {
                    // preference the mini player because it always has timestamps visible
                    var miniPanel = Try(() => window.FindFirstDescendant(cf => cf.ByClassName("InputSiteWindowClass")));
                    if (miniPanel != null) {
                        (amSongPanel, isMiniPlayer) = (miniPanel, true);
                        break;
                    }
                } else {
                    amSongPanel ??= Try(() => window.FindFirstDescendant(cf => cf.ByAutomationId("TransportBar")));
                }
            }

            if (isMiniPlayer && !wasUsingMiniPlayer) {
                logger?.Log("Using Mini Player");
            }
            wasUsingMiniPlayer = isMiniPlayer;

            if (amSongPanel == null) {
                logger?.Log("Apple Music song panel is not initialised or missing");
                wasUsingMiniPlayer = false;
                currentSong = null;
                return;
            }

            // ================================================
            //  Get song fields
            // ------------------------------------------------

            var songFieldsPanel = isMiniPlayer ? amSongPanel : amSongPanel.FindFirstChild("LCD");
            var songFields = songFieldsPanel?.FindAllChildren(cf => cf.ByAutomationId("myScrollViewer")) ?? [];

            // ================================================
            //  Check if there is a song playing
            // ------------------------------------------------

            // an active mini player must have a song 
            if (songFields.Length < 2 || (!isMiniPlayer && songFields.Length != 2)) {
                currentSong = null;
                return;
            }

            // ================================================
            //  Get song, artist and album names
            // ------------------------------------------------

            var songNameElement = songFields[0];
            var songAlbumArtistElement = songFields[1];


            // the upper rectangle is the song name; the bottom rectangle is the author/album
            // lower .Bottom = higher up on the screen (?)
            if (songNameElement.BoundingRectangle.Bottom > songAlbumArtistElement.BoundingRectangle.Bottom) {
                songNameElement = songFields[1];
                songAlbumArtistElement = songFields[0];
            }

            var songName = songNameElement.Name;
            var songAlbumArtist = songAlbumArtistElement.Name;

            // the mini player duplicates the album/artist string by a power of two (when hovered over) to mimic an infinite scroll effect
            if (isMiniPlayer) {
                songName = DeduplicatedString(songName) ?? songName;
                songAlbumArtist = DeduplicatedString(songAlbumArtist) ?? songAlbumArtist;
            }

            string songArtist = "";
            string songAlbum = "";
            string? songPerformer = null;

            // parse song string into album and artist
            try {
                var songInfo = ParseSongAlbumArtist(songAlbumArtist, composerAsArtist);
                songArtist = songInfo.Item1;
                songAlbum = songInfo.Item2;
                songPerformer = songInfo.Item3;
            } catch (Exception ex) {
                logger?.Log($"Could not parse '{songAlbumArtist}' into artist and album: {ex}");
            }

            // ================================================
            //  Initialise basic song data and web scraper
            // ------------------------------------------------

            var newSong = new AppleMusicInfo(songName, songAlbumArtist, songAlbum, songArtist);

            // only clear out the current song if song is new
            if (currentSong != newSong) {
                // keep the same album art if it's another song in the same album
                if (newSong.SongAlbum == currentSong?.SongAlbum && newSong.SongArtist == currentSong?.SongArtist) {
                    newSong.CoverArtUrl = currentSong.CoverArtUrl;
                }
                currentSong = newSong;
                webReqFails = new();
                previousSongProgress = null;
            }

            // ================================================
            //  Get song playback status
            // ------------------------------------------------

            // check if the song is paused or not
            var playPauseButton = amSongPanel.FindFirstChild("TransportControl_PlayPauseStop");
            var songProgressSlider = (isMiniPlayer ? amSongPanel.FindFirstChild("Scrubber") : amSongPanel.FindFirstChild("LCD")?.FindFirstChild("LCDScrubber"))?.Patterns.RangeValue.Pattern;
            var songProgressPercent = songProgressSlider == null ? 0 : songProgressSlider.Value / songProgressSlider.Maximum;

            // grab playback status directly from Apple Music for English languages
            if (playPauseButton?.Name == "Play" || playPauseButton?.Name == "Pause") {
                currentSong.IsPaused = playPauseButton.Name == "Play";

            } else { // ... otherwise fallback to tracking song progress
                currentSong.IsPaused = previousSongProgress != null && songProgressPercent == previousSongProgress;
                previousSongProgress = songProgressPercent;
            }

            // ================================================
            //  Get song timestamps
            // ------------------------------------------------

            int? currentTime = null;
            int? remainingDuration = null;
            bool hasVisibleTimestamps = false;

            var currentTimeElement = songFieldsPanel?.FindFirstChild(cf => cf.ByAutomationId("CurrentTime"));
            var remainingDurationElement = songFieldsPanel?.FindFirstChild(cf => cf.ByAutomationId("Duration"));

            // use the Apple Music timestamps, if visible
            if (currentTimeElement != null && remainingDurationElement != null) {
                currentTime = ParseTimeString(currentTimeElement!.Name);
                remainingDuration = ParseTimeString(remainingDurationElement!.Name);

                if (currentTime != null && remainingDuration != null) {
                    currentSong.CurrentTime = currentTime;
                    currentSong.PlaybackStart = DateTime.UtcNow - new TimeSpan(0, 0, currentTime.Value);
                    currentSong.PlaybackEnd = DateTime.UtcNow + new TimeSpan(0, 0, remainingDuration.Value);
                    hasVisibleTimestamps = true;
                }
            }

            if (!hasVisibleTimestamps) {
                UpdateTimestampsFromDuration(songProgressPercent);
            }

            bool needsWebScrape =
                (currentSong.SongDuration == null && webReqFails.SongDuration < webReqFails.MaxFails)
                || (currentSong.CoverArtUrl == null && webReqFails.AlbumArt < webReqFails.MaxFails)
                || (currentSong.ArtistList == null && webReqFails.ArtistList < webReqFails.MaxFails)
                || (currentSong.SongUrl == null && webReqFails.SongUrl < webReqFails.MaxFails)
                || (currentSong.ArtistUrl == null && webReqFails.ArtistUrl < webReqFails.MaxFails)
                || (!currentSong.LyricsSearched && AMWin_RichPresence.Properties.Settings.Default.EnableSyncLyrics);

            if (needsWebScrape) {
                // when searching for song info, use the performer as the artist instead of composer
                var webScraper = new AppleMusicWebScraper(songName, songAlbum, songPerformer ?? songArtist, appleMusicRegion, logger, lastFmApiKey);

                // potentially slow HTTP request — wait up to 2s and cancel delay timer on early completion
                using var delayCts = new CancellationTokenSource();
                var scrapeTask = DoWebScrapes(webScraper, songProgressPercent, hasVisibleTimestamps);
                var delayTask = Task.Delay(2000, delayCts.Token);
                if (await Task.WhenAny(scrapeTask, delayTask) == scrapeTask) {
                    delayCts.Cancel();
                }
            }
        }

        private void UpdateTimestampsFromDuration(double songProgressPercent) {
            if (currentSong?.SongDuration == null) {
                return;
            }
            int currentTime = (int)(songProgressPercent * currentSong.SongDuration);
            int remainingDuration = (int)((1 - songProgressPercent) * currentSong.SongDuration);

            currentSong.CurrentTime = currentTime;
            currentSong.PlaybackStart = DateTime.UtcNow - new TimeSpan(0, 0, currentTime);
            currentSong.PlaybackEnd = DateTime.UtcNow + new TimeSpan(0, 0, remainingDuration);
        }


        private async Task DoWebScrapes(AppleMusicWebScraper webScraper, double songProgressPercent, bool hasVisibleTimestamps = false) {
            var targetSong = currentSong;
            if (targetSong == null) {
                return;
            }

            // web query for song duration if we don't have it
            if (targetSong.SongDuration == null && webReqFails.SongDuration < webReqFails.MaxFails) {
                var result = await webScraper.GetSongDuration();
                if (!ReferenceEquals(currentSong, targetSong)) {
                    return;
                }
                if (result == null) {
                    webReqFails.SongDuration++;
                    if (webReqFails.SongDuration == webReqFails.MaxFails) {
                        logger?.Log("Reached max fails for GetSongDuration.");
                    }
                } else {
                    webReqFails.SongDuration = 0;
                }
                targetSong.SongDuration = ParseTimeString(result);
            }

            if (!hasVisibleTimestamps) {
                UpdateTimestampsFromDuration(songProgressPercent);
            }

            // ================================================
            //  Get song cover art  
            // ------------------------------------------------

            if (targetSong.CoverArtUrl == null && webReqFails.AlbumArt<webReqFails.MaxFails) {
                var result = await webScraper.GetAlbumArtUrl();
                if (!ReferenceEquals(currentSong, targetSong)) {
                    return;
                }
                if (result == null) {
                    webReqFails.AlbumArt++;
                    if (webReqFails.AlbumArt == webReqFails.MaxFails) {
                        logger?.Log("Reached max fails for GetAlbumArt.");
                    }
                } else {
                    webReqFails.AlbumArt = 0;
                }
                targetSong.CoverArtUrl = result;
            }

            // ================================================
            //  Get song artists, as a list
            // ------------------------------------------------

            if (targetSong.ArtistList == null && webReqFails.ArtistList < webReqFails.MaxFails) {
                var result = await webScraper.GetArtistList();
                if (!ReferenceEquals(currentSong, targetSong)) {
                    return;
                }
                if (result.Count == 0) {
                    webReqFails.ArtistList++;
                    if (webReqFails.ArtistList == webReqFails.MaxFails) {
                        logger?.Log("Reached max fails for GetArtistList.");
                    }
                } else {
                    webReqFails.ArtistList = 0;
                }
                targetSong.ArtistList = result;
                if (targetSong.ArtistList.Count == 0) {
                    targetSong.ArtistList = null;
                }

            }

            // ================================================
            // Get music url
            // ------------------------------------------------

            if (targetSong.SongUrl == null && webReqFails.SongUrl < webReqFails.MaxFails) {
                var result = await webScraper.GetSongUrl();
                if (!ReferenceEquals(currentSong, targetSong)) {
                    return;
                }
                if (result == null) {
                    webReqFails.SongUrl++;
                    if (webReqFails.SongUrl == webReqFails.MaxFails) {
                        logger?.Log("Reached max fails for GetSongUrl.");
                    }
                } else {
                    webReqFails.SongUrl = 0;
                }
                targetSong.SongUrl = result;
            }

            // ================================================
            // Get artist url
            // ------------------------------------------------

            if (targetSong.ArtistUrl == null && webReqFails.ArtistUrl < webReqFails.MaxFails) {
                var result = await webScraper.GetArtistUrl();
                if (!ReferenceEquals(currentSong, targetSong)) {
                    return;
                }
                if (result == null) {
                    webReqFails.ArtistUrl++;
                    if (webReqFails.ArtistUrl == webReqFails.MaxFails) {
                        logger?.Log("Reached max fails for GetArtistUrl.");
                    }
                } else {
                    webReqFails.ArtistUrl = 0;
                }
                targetSong.ArtistUrl = result;
            }

            // ================================================
            // Get lyrics
            // ------------------------------------------------

            if (!targetSong.LyricsSearched && AMWin_RichPresence.Properties.Settings.Default.EnableSyncLyrics) {
                targetSong.LyricsSearched = true;
                var result = await lrclibClient.GetSyncedLyrics(targetSong.SongName, targetSong.SongArtist, targetSong.SongDuration);
                if (!ReferenceEquals(currentSong, targetSong)) {
                    return;
                }
                if (result != null) {
                    targetSong.SyncedLyrics = result.Lyrics;
                }
            }
        }

        // one stale window shouldn't abort the whole scrape
        private T? Try<T>(Func<T?> f) where T : class {
            try {
                return f();
            } catch (Exception ex) {
                logger?.Log($"Could not read Apple Music UI: {ex.Message}");
                return null;
            }
        }

        // e.g. parse "-1:30" to 90 seconds
        private static int? ParseTimeString(string? time) {

            if (string.IsNullOrWhiteSpace(time)) {
                return null;
            }

            // A valid time string should not be the song name (case-insensitive check for common time-like titles)
            // Most durations are less than an hour, and Apple Music format is usually M:SS or -M:SS
            if (!Regex.IsMatch(time, @"^-?\d{1,3}:\d{2}$")) {
                return null;
            }

            // remove leading "-"
            string cleanTime = time;
            if (cleanTime.Contains('-')) {
                cleanTime = cleanTime.Split('-')[1];
            }

            var parts = cleanTime.Split(':');
            if (parts.Length < 2) return null;

            if (int.TryParse(parts[0], out int min) && int.TryParse(parts[1], out int sec)) {
                return min * 60 + sec;
            }

            return null;
        }

        private static Tuple<string, string, string?> ParseSongAlbumArtist(string songAlbumArtist, bool composerAsArtist) {
            string songArtist;
            string songAlbum;
            string? songPerformer = null;

            // some classical songs add "By " before the composer's name
            var songComposerPerformer = ComposerPerformerRegex.Matches(songAlbumArtist);
            if (songComposerPerformer.Count > 0) {
                var songComposer = songAlbumArtist.Split(" \u2014 ")[0].Remove(0, 3);
                songPerformer = songAlbumArtist.Split(" \u2014 ")[1];
                songArtist = composerAsArtist ? songComposer : songPerformer;
                songAlbum = songAlbumArtist.Split(" \u2014 ")[2];
            } else {
                // U+2014 is the emdash used by the Apple Music app, not the standard "-" character on the keyboard!
                var songSplit = songAlbumArtist.Split(" \u2014 ");
                if (songSplit.Length > 1) {
                    songArtist = songSplit[0];
                    songAlbum = songSplit[1];
                } else { // no emdash, probably custom music
                    // TODO find a better way to handle this?
                    songArtist = songSplit[0];
                    songAlbum = songSplit[0];
                }
            }
            return new(songArtist, songAlbum, songPerformer);
        }

        // if the string is duplicated, halve it recursively
        private static string? DeduplicatedString(string s) {
            string firstHalf = s.Substring(0, (s.Length + 1) / 2 - 1);
            string secondHalf = s.Substring((s.Length + 1) / 2);
            if (firstHalf == secondHalf) {
                return DeduplicatedString(firstHalf) ?? firstHalf;
            }
            return null;
        }
    }

    internal static class Win32 {
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        public static string? GetProcessImagePath(int processId) {
            var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)processId);
            if (handle == IntPtr.Zero) {
                return null;
            }
            try {
                var buffer = new StringBuilder(1024);
                uint size = (uint)buffer.Capacity;
                return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString() : null;
            } finally {
                CloseHandle(handle);
            }
        }

        public static List<(int ProcessId, string Title)> GetVisibleTopLevelWindowTitles() {
            var result = new List<(int ProcessId, string Title)>();
            EnumWindows((hWnd, _) => {
                if (!IsWindowVisible(hWnd)) {
                    return true;
                }
                int length = GetWindowTextLength(hWnd);
                if (length <= 0) {
                    return true;
                }
                var buffer = new StringBuilder(length + 1);
                if (GetWindowText(hWnd, buffer, buffer.Capacity) > 0) {
                    GetWindowThreadProcessId(hWnd, out var processId);
                    result.Add(((int)processId, buffer.ToString()));
                }
                return true;
            }, IntPtr.Zero);
            return result;
        }

        public static string GetWindowTitle(IntPtr hWnd) {
            int length = GetWindowTextLength(hWnd);
            if (length <= 0) {
                return string.Empty;
            }
            var buffer = new StringBuilder(length + 1);
            return GetWindowText(hWnd, buffer, buffer.Capacity) > 0 ? buffer.ToString() : string.Empty;
        }

        // includes windows that got cloaked or parked off-screen by a display change
        public static List<IntPtr> GetTopLevelWindows(ICollection<int> processIds) {
            var hWnds = new List<IntPtr>();
            EnumWindows((hWnd, _) => {
                GetWindowThreadProcessId(hWnd, out var processId);
                // cloaked windows still report as visible, so this only drops helper windows
                if (processIds.Contains((int)processId) && IsWindowVisible(hWnd)) {
                    hWnds.Add(hWnd);
                }
                return true;
            }, IntPtr.Zero);
            return hWnds;
        }
    }
}
