using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace AMWin_RichPresence {
    internal class BbcSoundsScraper {
        private static readonly string[] ExcludedAumidTokens = [
            "applemusic",
            "chrome",
            "msedge",
            "firefox",
            "brave",
            "opera",
            "vivaldi",
            "spotify",
            "tidal",
            "deezer",
            "vlc",
            "musicbee",
            "foobar"
        ];

        private static readonly string[] BbcIndicatorTokens = [
            "bbc sounds",
            "bbc radio",
            "bbc world service",
            "bbc asian network",
            "1xtra",
            "6 music"
        ];

        private static readonly string[] BbcMetadataTokens = [
            "bbc",
            "bbc sounds",
            "1xtra",
            "6 music",
            "asian network",
            "world service"
        ];

        private readonly BbcSoundsApiClient apiClient;
        private readonly Logger? logger;
        private string? lastFmApiKey;
        private string appleMusicRegion;

        private GlobalSystemMediaTransportControlsSessionManager? smtcManager;
        private bool smtcInitFailureLogged;

        private AppleMusicInfo? currentSong;
        private BbcStationInfo? lastLiveStation;
        private DateTime? currentTrackStartedUtc;
        private int coverArtFails;
        private int durationFails;

        public BbcSoundsScraper(string? lastFmApiKey, string appleMusicRegion, Logger? logger = null) {
            this.lastFmApiKey = lastFmApiKey;
            this.appleMusicRegion = appleMusicRegion;
            this.logger = logger;
            this.apiClient = new BbcSoundsApiClient(logger);
        }

        public void ChangeRegion(string region) {
            this.appleMusicRegion = region;
        }

        public async Task<AppleMusicInfo?> ScrapeOnceAsync() {
            if (smtcManager == null) {
                try {
                    smtcManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                    smtcInitFailureLogged = false;
                } catch (Exception ex) {
                    if (!smtcInitFailureLogged) {
                        logger?.Log($"[BbcSounds] Could not initialize Windows SMTC manager: {ex.Message}");
                        smtcInitFailureLogged = true;
                    }
                    smtcManager = null;
                    ResetState();
                    return null;
                }
            }

            IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions;
            try {
                sessions = smtcManager.GetSessions();
            } catch (Exception ex) {
                logger?.Log($"[BbcSounds] Could not enumerate SMTC sessions: {ex.Message}");
                smtcManager = null;
                ResetState();
                return null;
            }

            if (sessions.Count == 0) {
                ResetState();
                return null;
            }

            var (webCatalogProcessIds, standaloneBbcProcessIds, bbcWindowTitles) = FindWebCatalogWindows();

            MatchedSession? bestMatch = null;
            foreach (var session in sessions) {
                var candidate = await TryMatchSessionAsync(session, webCatalogProcessIds, standaloneBbcProcessIds, bbcWindowTitles);
                if (candidate == null) {
                    continue;
                }

                if (bestMatch == null || (!candidate.IsPaused && bestMatch.IsPaused)) {
                    bestMatch = candidate;
                    if (!bestMatch.IsPaused) {
                        break;
                    }
                }
            }

            if (bestMatch == null) {
                ResetState();
                return null;
            }

            var titleLog = bbcWindowTitles.Count > 0 ? string.Join(" | ", bbcWindowTitles) : "(none)";
            logger?.Log($"[BbcSounds] Matched SMTC AUMID='{bestMatch.Aumid}' Status={bestMatch.Status} Title='{bestMatch.Title}' Artist='{bestMatch.Artist}' Album='{bestMatch.Album}' Windows='{titleLog}'");

            var metadataCandidates = new[] {
                bestMatch.Title,
                bestMatch.Artist,
                bestMatch.Album,
                bestMatch.AlbumArtist,
                bestMatch.Subtitle
            };
            var allCandidates = metadataCandidates.Concat(bbcWindowTitles);

            var timelineInfo = ReadTimeline(bestMatch.Session, bestMatch.IsPaused);
            var station = await apiClient.ResolveStationAsync(allCandidates);

            bool windowSaysLive = bbcWindowTitles.Any(t =>
                t.Contains("- Live -", StringComparison.OrdinalIgnoreCase)
                || t.Contains("Live - BBC Sounds", StringComparison.OrdinalIgnoreCase));

            bool smtcLooksBbc = metadataCandidates.Any(ContainsBbcMetadataToken);
            if (station == null && !timelineInfo.HasFiniteTimeline && lastLiveStation != null && (smtcLooksBbc || bbcWindowTitles.Count > 0)) {
                station = lastLiveStation;
            }

            bool isLive = station != null && (windowSaysLive || !timelineInfo.HasFiniteTimeline);

            if (station != null && isLive) {
                return await BuildLiveInfoAsync(station, bestMatch, timelineInfo);
            }

            return await BuildOnDemandInfoAsync(station, bestMatch, timelineInfo);
        }

        private async Task<AppleMusicInfo> BuildLiveInfoAsync(BbcStationInfo station, MatchedSession match, TimelineInfo timeline) {
            lastLiveStation = station;

            var liveState = await apiClient.GetLiveStateAsync(station);
            var showName = liveState?.CurrentBroadcast?.ShowTitle;
            var broadcastArtwork = liveState?.CurrentBroadcast?.ArtworkUrl;
            var stationLogo = liveState?.CurrentBroadcast?.StationLogoUrl;
            var liveUrl = string.Format(Constants.BbcSoundsLiveUrlFormat, station.StationId);

            if (liveState?.CurrentTrack != null) {
                var track = liveState.CurrentTrack;
                var newInfo = new AppleMusicInfo(
                    track.TrackTitle,
                    $"{track.Artist} \u2014 {station.DisplayName}",
                    station.DisplayName,
                    track.Artist) {
                    Source = MediaSourceType.BbcSounds,
                    IsMusicTrack = true,
                    IsLive = true,
                    StationName = station.DisplayName,
                    StationId = station.StationId,
                    StationLogoUrl = stationLogo,
                    ShowName = showName,
                    IsPaused = match.IsPaused,
                    SongUrl = liveUrl,
                    SongDuration = track.DurationSeconds,
                    CoverArtUrl = track.ArtworkUrl ?? broadcastArtwork
                };

                if (currentSong != newInfo) {
                    currentTrackStartedUtc = DateTime.UtcNow;
                    coverArtFails = 0;
                    durationFails = 0;
                    currentSong = newInfo;
                } else {
                    currentSong.IsPaused = match.IsPaused;
                    currentSong.ShowName = showName;
                    currentSong.StationLogoUrl ??= stationLogo;
                    currentSong.SongDuration ??= track.DurationSeconds;
                    currentSong.CoverArtUrl ??= track.ArtworkUrl ?? broadcastArtwork;
                }

                await EnrichLiveTrackAsync(broadcastArtwork);

                if (!match.IsPaused) {
                    var nowUtc = DateTime.UtcNow;
                    if (TryComputeTrackWindow(liveState.CurrentBroadcast, track, nowUtc, out var realStart, out var realEnd)) {
                        currentSong.PlaybackStart = realStart;
                        currentSong.PlaybackEnd = realEnd ?? (currentSong.SongDuration != null
                            ? realStart.AddSeconds(currentSong.SongDuration.Value)
                            : null);
                        currentSong.CurrentTime = (int)Math.Max(0, (nowUtc - realStart).TotalSeconds);
                    } else if (currentTrackStartedUtc != null) {
                        currentSong.PlaybackStart = currentTrackStartedUtc;
                        currentSong.PlaybackEnd = currentSong.SongDuration != null
                            ? currentTrackStartedUtc.Value.AddSeconds(currentSong.SongDuration.Value)
                            : null;
                        currentSong.CurrentTime = (int)Math.Max(0, (nowUtc - currentTrackStartedUtc.Value).TotalSeconds);
                    } else {
                        currentSong.PlaybackStart = null;
                        currentSong.PlaybackEnd = null;
                        currentSong.CurrentTime = null;
                    }
                } else {
                    currentSong.PlaybackStart = null;
                    currentSong.PlaybackEnd = null;
                }

                return currentSong;
            }

            // Spoken / news / non-music segment
            var displayTitle = !string.IsNullOrWhiteSpace(showName)
                ? showName!
                : (!string.IsNullOrWhiteSpace(match.Title) && !string.Equals(match.Title, station.DisplayName, StringComparison.OrdinalIgnoreCase)
                    ? match.Title
                    : station.DisplayName);

            var talkInfo = new AppleMusicInfo(
                displayTitle,
                station.DisplayName,
                "BBC Sounds",
                station.DisplayName) {
                Source = MediaSourceType.BbcSounds,
                IsMusicTrack = false,
                IsLive = true,
                StationName = station.DisplayName,
                StationId = station.StationId,
                StationLogoUrl = stationLogo,
                ShowName = showName,
                IsPaused = match.IsPaused,
                SongUrl = liveUrl,
                CoverArtUrl = broadcastArtwork ?? stationLogo
            };

            if (!match.IsPaused
                && liveState?.CurrentBroadcast?.StartUtc != null
                && liveState.CurrentBroadcast.EndUtc != null
                && liveState.CurrentBroadcast.EndUtc > DateTime.UtcNow) {
                talkInfo.PlaybackStart = liveState.CurrentBroadcast.StartUtc;
                talkInfo.PlaybackEnd = liveState.CurrentBroadcast.EndUtc;
            }

            currentTrackStartedUtc = null;
            currentSong = talkInfo;
            return talkInfo;
        }

        private async Task EnrichLiveTrackAsync(string? broadcastArtworkFallback) {
            if (currentSong == null) {
                return;
            }

            bool needArt = currentSong.CoverArtUrl == null && coverArtFails < Constants.NumFailedSearchesBeforeAbandon;
            bool needDuration = currentSong.SongDuration == null && durationFails < Constants.NumFailedSearchesBeforeAbandon;

            if (needArt || needDuration) {
                var webScraper = new AppleMusicWebScraper(currentSong.SongName, "", currentSong.SongArtist, appleMusicRegion, logger, lastFmApiKey);
                await Task.WhenAny(FetchFallbacksAsync(webScraper, needArt, needDuration), Task.Delay(2000));
            }

            if (currentSong.CoverArtUrl == null && !string.IsNullOrWhiteSpace(broadcastArtworkFallback)) {
                currentSong.CoverArtUrl = broadcastArtworkFallback;
            }
        }

        private async Task FetchFallbacksAsync(AppleMusicWebScraper webScraper, bool needArt, bool needDuration) {
            if (currentSong == null) {
                return;
            }

            if (needArt) {
                var artResult = await webScraper.GetAlbumArtUrl();
                if (artResult == null) {
                    coverArtFails++;
                    if (coverArtFails == Constants.NumFailedSearchesBeforeAbandon) {
                        logger?.Log("[BbcSounds] Reached max fails for fallback GetAlbumArtUrl.");
                    }
                } else {
                    coverArtFails = 0;
                    currentSong.CoverArtUrl = artResult;
                }
            }

            if (needDuration) {
                var durResult = await webScraper.GetSongDuration();
                var parsed = ParseTimeString(durResult);
                if (parsed == null) {
                    durationFails++;
                    if (durationFails == Constants.NumFailedSearchesBeforeAbandon) {
                        logger?.Log("[BbcSounds] Reached max fails for fallback GetSongDuration.");
                    }
                } else {
                    durationFails = 0;
                    currentSong.SongDuration = parsed;
                }
            }
        }

        private async Task<AppleMusicInfo> BuildOnDemandInfoAsync(BbcStationInfo? station, MatchedSession match, TimelineInfo timeline) {
            lastLiveStation = null;
            currentTrackStartedUtc = null;

            var title = !string.IsNullOrWhiteSpace(match.Title)
                ? match.Title
                : (station?.DisplayName ?? "BBC Sounds");
            var artist = !string.IsNullOrWhiteSpace(match.Artist) && !string.Equals(match.Artist, "BBC Sounds", StringComparison.OrdinalIgnoreCase)
                ? match.Artist
                : (station?.DisplayName ?? "BBC Sounds");
            var album = !string.IsNullOrWhiteSpace(match.Album)
                ? match.Album
                : (station?.DisplayName ?? "BBC Sounds");

            var info = new AppleMusicInfo(
                title,
                $"{artist} \u2014 {album}",
                album,
                artist) {
                Source = MediaSourceType.BbcSounds,
                IsMusicTrack = false,
                IsLive = false,
                StationName = station?.DisplayName ?? "BBC Sounds",
                StationId = station?.StationId,
                ShowName = title,
                IsPaused = match.IsPaused,
                SongUrl = Constants.BbcSoundsBaseUrl
            };

            if (timeline.HasFiniteTimeline) {
                info.SongDuration = (int)timeline.TotalDuration.TotalSeconds;
                info.CurrentTime = (int)timeline.EffectivePosition.TotalSeconds;
                if (!match.IsPaused) {
                    info.PlaybackStart = DateTime.UtcNow - timeline.EffectivePosition;
                    info.PlaybackEnd = DateTime.UtcNow + (timeline.TotalDuration - timeline.EffectivePosition);
                }
            }

            if (station != null) {
                var liveState = await apiClient.GetLiveStateAsync(station);
                info.StationLogoUrl = liveState?.CurrentBroadcast?.StationLogoUrl;
                info.CoverArtUrl = liveState?.CurrentBroadcast?.ArtworkUrl ?? liveState?.CurrentBroadcast?.StationLogoUrl;
            }

            currentSong = info;
            return info;
        }

        private async Task<MatchedSession?> TryMatchSessionAsync(
            GlobalSystemMediaTransportControlsSession session,
            HashSet<int> webCatalogProcessIds,
            HashSet<int> standaloneBbcProcessIds,
            List<string> bbcWindowTitles) {

            GlobalSystemMediaTransportControlsSessionPlaybackStatus status;
            string aumid;
            try {
                aumid = session.SourceAppUserModelId ?? "";
                var playbackInfo = session.GetPlaybackInfo();
                status = playbackInfo?.PlaybackStatus ?? GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed;
            } catch (Exception ex) {
                logger?.Log($"[BbcSounds] Could not read SMTC playback info: {ex.Message}");
                return null;
            }

            if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed
                || status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped) {
                return null;
            }

            if (ExcludedAumidTokens.Any(token => aumid.Contains(token, StringComparison.OrdinalIgnoreCase))) {
                return null;
            }

            GlobalSystemMediaTransportControlsSessionMediaProperties? props;
            try {
                props = await session.TryGetMediaPropertiesAsync();
            } catch (Exception ex) {
                logger?.Log($"[BbcSounds] Could not read SMTC media properties for '{aumid}': {ex.Message}");
                return null;
            }

            var title = props?.Title ?? "";
            var artist = props?.Artist ?? "";
            var album = props?.AlbumTitle ?? "";
            var albumArtist = props?.AlbumArtist ?? "";
            var subtitle = props?.Subtitle ?? "";

            bool isStandaloneBbcAumid = aumid.Contains("bbc sounds", StringComparison.OrdinalIgnoreCase)
                || aumid.Contains("bbc-sounds", StringComparison.OrdinalIgnoreCase)
                || aumid.Contains("bbcsounds", StringComparison.OrdinalIgnoreCase);

            bool isWebCatalogHost = aumid.Contains("webcatalog", StringComparison.OrdinalIgnoreCase)
                || (aumid.Contains("electron", StringComparison.OrdinalIgnoreCase)
                    && (webCatalogProcessIds.Count > 0 || standaloneBbcProcessIds.Count > 0));

            bool bbcConfirmed = ContainsBbcMetadataToken(title)
                || ContainsBbcMetadataToken(artist)
                || ContainsBbcMetadataToken(album)
                || ContainsBbcMetadataToken(albumArtist)
                || ContainsBbcMetadataToken(subtitle)
                || bbcWindowTitles.Count > 0;

            if (!isStandaloneBbcAumid && !(isWebCatalogHost && bbcConfirmed)) {
                return null;
            }

            return new MatchedSession {
                Session = session,
                Aumid = aumid,
                Status = status,
                IsPaused = status != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                Title = title,
                Artist = artist,
                Album = album,
                AlbumArtist = albumArtist,
                Subtitle = subtitle
            };
        }

        private (HashSet<int> WebCatalogPids, HashSet<int> StandaloneBbcPids, List<string> BbcWindowTitles) FindWebCatalogWindows() {
            var webCatalogPids = new HashSet<int>();
            var standaloneBbcPids = new HashSet<int>();
            var bbcWindowTitles = new List<string>();

            var processes = Process.GetProcesses();
            try {
                foreach (var p in processes) {
                    try {
                        var name = p.ProcessName;
                        if (string.IsNullOrEmpty(name)) {
                            continue;
                        }
                        if (name.Contains("webcatalog", StringComparison.OrdinalIgnoreCase)) {
                            webCatalogPids.Add(p.Id);
                        } else if (name.Contains("bbc sounds", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("bbcsounds", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("bbc-sounds", StringComparison.OrdinalIgnoreCase)) {
                            standaloneBbcPids.Add(p.Id);
                        }
                    } catch {
                        // Ignore processes that exit mid-enumeration
                    }
                }
            } finally {
                foreach (var p in processes) {
                    p.Dispose();
                }
            }

            var allCandidatePids = new HashSet<int>(webCatalogPids);
            allCandidatePids.UnionWith(standaloneBbcPids);

            if (allCandidatePids.Count == 0) {
                return (webCatalogPids, standaloneBbcPids, bbcWindowTitles);
            }

            foreach (var hWnd in Win32.GetTopLevelWindows(allCandidatePids)) {
                var windowTitle = Win32.GetWindowTitle(hWnd);
                if (string.IsNullOrWhiteSpace(windowTitle)) {
                    continue;
                }

                bool matchesBbcTitle = BbcIndicatorTokens.Any(token => windowTitle.Contains(token, StringComparison.OrdinalIgnoreCase));
                if (matchesBbcTitle || standaloneBbcPids.Count > 0) {
                    if (matchesBbcTitle || windowTitle.Contains("BBC", StringComparison.OrdinalIgnoreCase)) {
                        bbcWindowTitles.Add(windowTitle);
                    }
                }
            }

            return (webCatalogPids, standaloneBbcPids, bbcWindowTitles);
        }

        private static bool TryComputeTrackWindow(
            BbcLiveBroadcastInfo? broadcast,
            BbcLiveSegmentInfo track,
            DateTime nowUtc,
            out DateTime startUtc,
            out DateTime? endUtc) {
            startUtc = default;
            endUtc = null;

            if (broadcast?.StartUtc == null || track.OffsetStart == null || track.OffsetStart.Value < 0) {
                return false;
            }

            var calcStart = broadcast.StartUtc.Value.AddSeconds(track.OffsetStart.Value);
            DateTime? calcEnd = null;
            if (track.OffsetEnd.HasValue && track.OffsetEnd.Value > track.OffsetStart.Value) {
                calcEnd = broadcast.StartUtc.Value.AddSeconds(track.OffsetEnd.Value);
            } else if (track.DurationSeconds.HasValue && track.DurationSeconds.Value > 0) {
                calcEnd = calcStart.AddSeconds(track.DurationSeconds.Value);
            }

            if (calcStart > nowUtc.AddSeconds(30)) {
                return false;
            }
            if ((nowUtc - calcStart) > TimeSpan.FromHours(2)) {
                return false;
            }
            if (calcEnd.HasValue && calcEnd.Value <= nowUtc.AddSeconds(-15)) {
                return false;
            }

            if (calcStart > nowUtc) {
                calcStart = nowUtc;
                if (calcEnd.HasValue && calcEnd.Value <= calcStart && track.DurationSeconds.HasValue && track.DurationSeconds.Value > 0) {
                    calcEnd = calcStart.AddSeconds(track.DurationSeconds.Value);
                }
            }

            startUtc = calcStart;
            endUtc = calcEnd;
            return true;
        }

        private static TimelineInfo ReadTimeline(GlobalSystemMediaTransportControlsSession session, bool isPaused) {
            try {
                var timeline = session.GetTimelineProperties();
                if (timeline == null) {
                    return default;
                }

                var totalDuration = timeline.EndTime - timeline.StartTime;
                bool hasFiniteTimeline = totalDuration > TimeSpan.FromSeconds(10) && totalDuration < TimeSpan.FromHours(24);
                if (!hasFiniteTimeline) {
                    return default;
                }

                var elapsedSinceUpdate = !isPaused && timeline.LastUpdatedTime != default
                    ? DateTimeOffset.UtcNow - timeline.LastUpdatedTime
                    : TimeSpan.Zero;
                if (elapsedSinceUpdate < TimeSpan.Zero) {
                    elapsedSinceUpdate = TimeSpan.Zero;
                }

                var effectivePosition = timeline.Position + elapsedSinceUpdate;
                if (effectivePosition < timeline.StartTime) {
                    effectivePosition = timeline.StartTime;
                } else if (effectivePosition > timeline.EndTime) {
                    effectivePosition = timeline.EndTime;
                }

                return new TimelineInfo {
                    HasFiniteTimeline = true,
                    TotalDuration = totalDuration,
                    EffectivePosition = effectivePosition - timeline.StartTime
                };
            } catch {
                return default;
            }
        }

        private static bool ContainsBbcMetadataToken(string? text) {
            if (string.IsNullOrWhiteSpace(text)) {
                return false;
            }
            return BbcMetadataTokens.Any(token => text.Contains(token, StringComparison.OrdinalIgnoreCase));
        }

        private static int? ParseTimeString(string? time) {
            if (string.IsNullOrWhiteSpace(time) || !Regex.IsMatch(time, @"^-?\d{1,3}:\d{2}$")) {
                return null;
            }
            var cleanTime = time.Contains('-') ? time.Split('-')[1] : time;
            var parts = cleanTime.Split(':');
            if (parts.Length < 2) {
                return null;
            }
            if (int.TryParse(parts[0], out int min) && int.TryParse(parts[1], out int sec)) {
                return min * 60 + sec;
            }
            return null;
        }

        private void ResetState() {
            currentSong = null;
            lastLiveStation = null;
            currentTrackStartedUtc = null;
        }

        private readonly struct TimelineInfo {
            public bool HasFiniteTimeline { get; init; }
            public TimeSpan TotalDuration { get; init; }
            public TimeSpan EffectivePosition { get; init; }
        }

        private class MatchedSession {
            public required GlobalSystemMediaTransportControlsSession Session { get; init; }
            public string Aumid { get; init; } = "";
            public GlobalSystemMediaTransportControlsSessionPlaybackStatus Status { get; init; }
            public bool IsPaused { get; init; }
            public string Title { get; init; } = "";
            public string Artist { get; init; } = "";
            public string Album { get; init; } = "";
            public string AlbumArtist { get; init; } = "";
            public string Subtitle { get; init; } = "";
        }
    }
}
