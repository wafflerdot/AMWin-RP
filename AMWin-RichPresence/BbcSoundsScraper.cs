using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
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

        private static readonly Regex MinutesAgoLabelRegex = new(@"^(\d+)\s+minutes?\s+ago$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly BbcSoundsApiClient apiClient;
        private readonly Logger? logger;
        private string? lastFmApiKey;
        private string appleMusicRegion;

        private GlobalSystemMediaTransportControlsSessionManager? smtcManager;
        private bool smtcInitFailureLogged;

        private AppleMusicInfo? currentSong;
        private BbcStationInfo? lastLiveStation;
        private DateTime? currentTrackStartedUtc;
        private string? lastMatchedSessionLog;
        private int coverArtFails;
        private int durationFails;

        private string? trackedStationId;
        private string? trackedBroadcastKey;
        private DateTime? lastProcessedFetchUtc;
        private readonly Dictionary<string, TrackTimingObservation> trackObservations = new(StringComparer.OrdinalIgnoreCase);
        private double? calibratedDriftMinSec;
        private double? calibratedDriftMaxSec;
        private double? calibratedDriftSec;
        private bool driftFromEndObservation;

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

            // Pre-filter SMTC sessions before enumerating any windows or querying process paths
            var candidateSessions = new List<(GlobalSystemMediaTransportControlsSession Session, string Aumid, GlobalSystemMediaTransportControlsSessionPlaybackStatus Status)>();
            foreach (var session in sessions) {
                GlobalSystemMediaTransportControlsSessionPlaybackStatus status;
                string aumid;
                try {
                    aumid = session.SourceAppUserModelId ?? "";
                    var playbackInfo = session.GetPlaybackInfo();
                    status = playbackInfo?.PlaybackStatus ?? GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed;
                } catch (Exception ex) {
                    logger?.Log($"[BbcSounds] Could not read SMTC playback info: {ex.Message}");
                    continue;
                }

                if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed
                    || status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped) {
                    continue;
                }

                if (ExcludedAumidTokens.Any(token => aumid.Contains(token, StringComparison.OrdinalIgnoreCase))) {
                    continue;
                }

                bool isStandaloneBbcAumid = IsStandaloneBbcAumid(aumid);
                bool isPotentialHost = isStandaloneBbcAumid
                    || aumid.Contains("webcatalog", StringComparison.OrdinalIgnoreCase)
                    || aumid.Contains("electron", StringComparison.OrdinalIgnoreCase);

                if (isPotentialHost) {
                    candidateSessions.Add((session, aumid, status));
                }
            }

            if (candidateSessions.Count == 0) {
                ResetState();
                return null;
            }

            var (webCatalogProcessIds, standaloneBbcProcessIds, bbcWindowTitles) = FindWebCatalogWindows();

            MatchedSession? bestMatch = null;
            foreach (var candidateInfo in candidateSessions) {
                var candidate = await TryMatchSessionAsync(
                    candidateInfo.Session,
                    candidateInfo.Aumid,
                    candidateInfo.Status,
                    webCatalogProcessIds,
                    standaloneBbcProcessIds,
                    bbcWindowTitles);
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
            var sessionLog = $"[BbcSounds] Matched SMTC AUMID='{bestMatch.Aumid}' Status={bestMatch.Status} Title='{bestMatch.Title}' Artist='{bestMatch.Artist}' Album='{bestMatch.Album}' Windows='{titleLog}'";
            if (sessionLog != lastMatchedSessionLog) {
                lastMatchedSessionLog = sessionLog;
                logger?.Log(sessionLog);
            }

            var metadataCandidates = new[] {
                bestMatch.Title,
                bestMatch.Artist,
                bestMatch.Album,
                bestMatch.AlbumArtist,
                bestMatch.Subtitle
            };
            var stationCandidates = new[] {
                bestMatch.Album,
                bestMatch.AlbumArtist
            }.Concat(bbcWindowTitles).Concat([
                bestMatch.Title,
                bestMatch.Artist,
                bestMatch.Subtitle
            ]);

            var timelineInfo = ReadTimeline(bestMatch.Session, bestMatch.IsPaused);
            var station = await apiClient.ResolveStationAsync(stationCandidates);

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
            UpdateBroadcastTimingState(station, liveState);
            var showName = liveState?.CurrentBroadcast?.ShowTitle;
            var broadcastArtwork = liveState?.CurrentBroadcast?.ArtworkUrl;
            var stationLogo = liveState?.CurrentBroadcast?.StationLogoUrl;
            var liveUrl = string.Format(Constants.BbcSoundsLiveUrlFormat, station.StationId);

            int delaySeconds = Math.Clamp(Properties.Settings.Default.BbcSoundsStreamDelaySeconds, 0, 600);
            var delay = TimeSpan.FromSeconds(delaySeconds);
            var nowUtc = DateTime.UtcNow;

            if (SelectActiveTrackForDelay(liveState, nowUtc, delay, out var activeTrack, out var realStartUtc, out var realEndUtc)
                && activeTrack != null) {
                var newInfo = new AppleMusicInfo(
                    activeTrack.TrackTitle,
                    $"{activeTrack.Artist} \u2014 {station.DisplayName}",
                    station.DisplayName,
                    activeTrack.Artist) {
                    Source = MediaSourceType.BbcSounds,
                    IsMusicTrack = true,
                    IsLive = true,
                    StationName = station.DisplayName,
                    StationId = station.StationId,
                    StationLogoUrl = stationLogo,
                    ShowName = showName,
                    IsPaused = match.IsPaused,
                    SongUrl = liveUrl,
                    SongDuration = activeTrack.DurationSeconds,
                    CoverArtUrl = activeTrack.ArtworkUrl ?? broadcastArtwork
                };

                if (currentSong != newInfo) {
                    currentTrackStartedUtc = nowUtc;
                    coverArtFails = 0;
                    durationFails = 0;
                    currentSong = newInfo;
                } else {
                    currentSong.IsPaused = match.IsPaused;
                    currentSong.ShowName = showName;
                    currentSong.StationLogoUrl ??= stationLogo;
                    currentSong.SongDuration ??= activeTrack.DurationSeconds;
                    currentSong.CoverArtUrl ??= activeTrack.ArtworkUrl ?? broadcastArtwork;
                }

                await EnrichLiveTrackAsync(broadcastArtwork);

                if (!match.IsPaused) {
                    if (realStartUtc != null) {
                        currentSong.PlaybackStart = realStartUtc;
                        currentSong.PlaybackEnd = realEndUtc ?? (currentSong.SongDuration != null
                            ? realStartUtc.Value.AddSeconds(currentSong.SongDuration.Value)
                            : null);
                        currentSong.CurrentTime = (int)Math.Max(0, (nowUtc - realStartUtc.Value).TotalSeconds);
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

            var showStart = liveState?.CurrentBroadcast?.StartUtc;
            var showEnd = liveState?.CurrentBroadcast?.EndUtc;
            if (!match.IsPaused && showStart != null && showEnd != null && showStart <= nowUtc && showEnd > nowUtc) {
                talkInfo.PlaybackStart = showStart;
                talkInfo.PlaybackEnd = showEnd;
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
                using var delayCts = new CancellationTokenSource();
                var fetchTask = FetchFallbacksAsync(webScraper, needArt, needDuration);
                var delayTask = Task.Delay(2000, delayCts.Token);
                if (await Task.WhenAny(fetchTask, delayTask) == fetchTask) {
                    delayCts.Cancel();
                }
            }

            if (currentSong.CoverArtUrl == null && !string.IsNullOrWhiteSpace(broadcastArtworkFallback)) {
                currentSong.CoverArtUrl = broadcastArtworkFallback;
            }
        }

        private async Task FetchFallbacksAsync(AppleMusicWebScraper webScraper, bool needArt, bool needDuration) {
            var targetSong = currentSong;
            if (targetSong == null) {
                return;
            }

            if (needArt) {
                var artResult = await webScraper.GetAlbumArtUrl();
                if (!ReferenceEquals(currentSong, targetSong)) {
                    return;
                }
                if (artResult == null) {
                    coverArtFails++;
                    if (coverArtFails == Constants.NumFailedSearchesBeforeAbandon) {
                        logger?.Log("[BbcSounds] Reached max fails for fallback GetAlbumArtUrl.");
                    }
                } else {
                    coverArtFails = 0;
                    targetSong.CoverArtUrl = artResult;
                }
            }

            if (needDuration) {
                var durResult = await webScraper.GetSongDuration();
                if (!ReferenceEquals(currentSong, targetSong)) {
                    return;
                }
                var parsed = ParseTimeString(durResult);
                if (parsed == null) {
                    durationFails++;
                    if (durationFails == Constants.NumFailedSearchesBeforeAbandon) {
                        logger?.Log("[BbcSounds] Reached max fails for fallback GetSongDuration.");
                    }
                } else {
                    durationFails = 0;
                    targetSong.SongDuration = parsed;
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

        private static bool IsStandaloneBbcAumid(string aumid) {
            return aumid.Contains("bbc sounds", StringComparison.OrdinalIgnoreCase)
                || aumid.Contains("bbc-sounds", StringComparison.OrdinalIgnoreCase)
                || aumid.Contains("bbcsounds", StringComparison.OrdinalIgnoreCase);
        }

        private async Task<MatchedSession?> TryMatchSessionAsync(
            GlobalSystemMediaTransportControlsSession session,
            string aumid,
            GlobalSystemMediaTransportControlsSessionPlaybackStatus status,
            HashSet<int> webCatalogProcessIds,
            HashSet<int> standaloneBbcProcessIds,
            List<string> bbcWindowTitles) {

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

            bool isStandaloneBbcAumid = IsStandaloneBbcAumid(aumid);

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

        private static (HashSet<int> WebCatalogPids, HashSet<int> StandaloneBbcPids, List<string> BbcWindowTitles) FindWebCatalogWindows() {
            var webCatalogPids = new HashSet<int>();
            var standaloneBbcPids = new HashSet<int>();
            var bbcWindowTitles = new List<string>();
            var imagePathCache = new Dictionary<int, string?>();

            foreach (var (processId, windowTitle) in Win32.GetVisibleTopLevelWindowTitles()) {
                if (!imagePathCache.TryGetValue(processId, out var imagePath)) {
                    imagePath = Win32.GetProcessImagePath(processId);
                    imagePathCache[processId] = imagePath;
                }

                if (string.IsNullOrEmpty(imagePath)) {
                    continue;
                }

                var exeName = Path.GetFileNameWithoutExtension(imagePath);
                bool isWebCatalog = exeName.Contains("webcatalog", StringComparison.OrdinalIgnoreCase)
                    || imagePath.Contains(@"\webcatalog\", StringComparison.OrdinalIgnoreCase);
                bool isStandaloneBbc = exeName.Contains("bbc sounds", StringComparison.OrdinalIgnoreCase)
                    || exeName.Contains("bbcsounds", StringComparison.OrdinalIgnoreCase)
                    || exeName.Contains("bbc-sounds", StringComparison.OrdinalIgnoreCase);

                if (!isWebCatalog && !isStandaloneBbc) {
                    continue;
                }

                if (isWebCatalog) {
                    webCatalogPids.Add(processId);
                }
                if (isStandaloneBbc) {
                    standaloneBbcPids.Add(processId);
                }

                bool matchesBbcTitle = BbcIndicatorTokens.Any(token => windowTitle.Contains(token, StringComparison.OrdinalIgnoreCase));
                if (matchesBbcTitle || (isStandaloneBbc && windowTitle.Contains("BBC", StringComparison.OrdinalIgnoreCase))) {
                    bbcWindowTitles.Add(windowTitle);
                }
            }

            return (webCatalogPids, standaloneBbcPids, bbcWindowTitles);
        }

        private static string GetSegmentKey(BbcLiveSegmentInfo seg) {
            return !string.IsNullOrWhiteSpace(seg.Id)
                ? seg.Id!
                : $"{seg.Artist}|{seg.TrackTitle}|{seg.OffsetStart?.ToString() ?? ""}";
        }

        private static int? ParseMinutesAgoLabel(string? label) {
            if (string.IsNullOrWhiteSpace(label)) {
                return null;
            }
            var trimmed = label.Trim();
            if (string.Equals(trimmed, "Just Now", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("less than a minute", StringComparison.OrdinalIgnoreCase)) {
                return 0;
            }
            var match = MinutesAgoLabelRegex.Match(trimmed);
            if (match.Success && int.TryParse(match.Groups[1].Value, out int minutes)) {
                return minutes;
            }
            return null;
        }

        private void PruneTrackObservations(DateTime referenceUtc) {
            List<string>? staleKeys = null;
            foreach (var kvp in trackObservations) {
                if ((referenceUtc - kvp.Value.LastSeenUtc) > TimeSpan.FromMinutes(15)) {
                    staleKeys ??= new List<string>();
                    staleKeys.Add(kvp.Key);
                }
            }
            if (staleKeys != null) {
                foreach (var key in staleKeys) {
                    trackObservations.Remove(key);
                }
            }
        }

        private void CalibrateDriftFromTrackEnd(
            string stationId,
            DateTime broadcastStart,
            int offsetEnd,
            DateTime prevFetchUtc,
            DateTime currFetchUtc,
            string? trackTitle) {
            var rawEnd = broadcastStart.AddSeconds(offsetEnd);
            double obsMin = (prevFetchUtc - rawEnd).TotalSeconds;
            double obsMax = (currFetchUtc - rawEnd).TotalSeconds;

            if (obsMin < -120 || obsMax > 1800) {
                return;
            }

            if (driftFromEndObservation && calibratedDriftMinSec.HasValue && calibratedDriftMaxSec.HasValue) {
                double interMin = Math.Max(calibratedDriftMinSec.Value, obsMin);
                double interMax = Math.Min(calibratedDriftMaxSec.Value, obsMax);
                if (interMin <= interMax + 5.0) {
                    calibratedDriftMinSec = Math.Min(interMin, interMax);
                    calibratedDriftMaxSec = Math.Max(interMin, interMax);
                } else {
                    calibratedDriftMinSec = obsMin;
                    calibratedDriftMaxSec = obsMax;
                }
            } else {
                calibratedDriftMinSec = obsMin;
                calibratedDriftMaxSec = obsMax;
            }

            calibratedDriftSec = (calibratedDriftMinSec.Value + calibratedDriftMaxSec.Value) / 2.0;
            driftFromEndObservation = true;
            logger?.Log($"[BbcSounds] Calibrated live drift from track end for {stationId}: {calibratedDriftSec.Value:F1}s (track '{trackTitle}')");
        }

        private void UpdateBroadcastTimingState(BbcStationInfo station, BbcLiveState? liveState) {
            if (liveState == null || liveState.FetchedAtUtc == lastProcessedFetchUtc) {
                return;
            }

            if (!string.Equals(station.StationId, trackedStationId, StringComparison.OrdinalIgnoreCase)) {
                trackedStationId = station.StationId;
                trackedBroadcastKey = null;
                lastProcessedFetchUtc = null;
                trackObservations.Clear();
                calibratedDriftMinSec = null;
                calibratedDriftMaxSec = null;
                calibratedDriftSec = null;
                driftFromEndObservation = false;
            }

            string broadcastKey;
            if (liveState.CurrentBroadcast != null) {
                broadcastKey = !string.IsNullOrWhiteSpace(liveState.CurrentBroadcast.Id)
                    ? liveState.CurrentBroadcast.Id!
                    : $"{station.StationId}:{liveState.CurrentBroadcast.StartUtc?.ToString("O") ?? ""}";
            } else {
                broadcastKey = station.StationId;
            }

            if (!string.Equals(broadcastKey, trackedBroadcastKey, StringComparison.OrdinalIgnoreCase)) {
                trackedBroadcastKey = broadcastKey;
                lastProcessedFetchUtc = null;
                calibratedDriftMinSec = null;
                calibratedDriftMaxSec = null;
                calibratedDriftSec = null;
                driftFromEndObservation = false;
                PruneTrackObservations(liveState.FetchedAtUtc);
            }

            var prevFetchUtc = lastProcessedFetchUtc;
            var currFetchUtc = liveState.FetchedAtUtc;
            var broadcastStart = liveState.CurrentBroadcast?.StartUtc;
            bool hasRecentPrevPoll = prevFetchUtc.HasValue && (currFetchUtc - prevFetchUtc.Value) <= TimeSpan.FromSeconds(45);
            DateTime? midpointUtc = hasRecentPrevPoll
                ? prevFetchUtc!.Value + TimeSpan.FromTicks((currFetchUtc - prevFetchUtc.Value).Ticks / 2)
                : null;

            var currentSegmentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var seg in liveState.RecentMusicSegments) {
                var key = GetSegmentKey(seg);
                currentSegmentKeys.Add(key);

                bool exists = trackObservations.TryGetValue(key, out var obs);
                bool wasNowPlaying = exists && obs!.WasNowPlaying;
                bool transitionedToNowPlaying = seg.NowPlaying && (!exists || !wasNowPlaying);

                if (!exists) {
                    obs = new TrackTimingObservation();
                    trackObservations[key] = obs;
                }
                obs!.LastSeenUtc = currFetchUtc;
                obs.OffsetEnd = seg.OffsetEnd ?? obs.OffsetEnd;
                obs.TrackTitle = seg.TrackTitle;

                if (transitionedToNowPlaying && hasRecentPrevPoll) {
                    obs.ObservedEndUtc = null;

                    if (!broadcastStart.HasValue || !seg.OffsetStart.HasValue || seg.OffsetStart.Value < 0) {
                        obs.ObservedStartUtc = midpointUtc;
                    } else {
                        var rawStart = broadcastStart.Value.AddSeconds(seg.OffsetStart.Value);
                        DateTime? rawEnd = null;
                        if (seg.OffsetEnd.HasValue && seg.OffsetEnd.Value > seg.OffsetStart.Value) {
                            rawEnd = broadcastStart.Value.AddSeconds(seg.OffsetEnd.Value);
                        } else if (seg.DurationSeconds.HasValue && seg.DurationSeconds.Value > 0) {
                            rawEnd = rawStart.AddSeconds(seg.DurationSeconds.Value);
                        }

                        double currentDrift = calibratedDriftSec ?? 0.0;
                        var expectedStart = rawStart.AddSeconds(currentDrift);
                        DateTime? expectedEnd = rawEnd?.AddSeconds(currentDrift);
                        double obsMin = (prevFetchUtc!.Value - rawStart).TotalSeconds;
                        double obsMax = (currFetchUtc - rawStart).TotalSeconds;

                        if (currFetchUtc < expectedStart.AddSeconds(-15) && obsMax >= -120 && obsMax <= 1800) {
                            calibratedDriftMinSec = null;
                            calibratedDriftMaxSec = null;
                            calibratedDriftSec = obsMax;
                            driftFromEndObservation = false;
                            logger?.Log($"[BbcSounds] Adjusted drift down for {station.StationId}: {calibratedDriftSec.Value:F1}s (track '{seg.TrackTitle}')");
                        } else if (expectedEnd.HasValue && currFetchUtc > expectedEnd.Value.AddSeconds(-30) && obsMin >= -120 && obsMax <= 1800) {
                            calibratedDriftMinSec = obsMin;
                            calibratedDriftMaxSec = obsMax;
                            calibratedDriftSec = (obsMin + obsMax) / 2.0;
                            driftFromEndObservation = false;
                            obs.ObservedStartUtc = midpointUtc;
                            logger?.Log($"[BbcSounds] Calibrated live drift for {station.StationId}: {calibratedDriftSec.Value:F1}s (track '{seg.TrackTitle}')");
                        }
                    }
                } else if (exists && wasNowPlaying && !seg.NowPlaying && hasRecentPrevPoll) {
                    obs.ObservedEndUtc = midpointUtc;
                    if (broadcastStart.HasValue && seg.OffsetEnd.HasValue && seg.OffsetEnd.Value > 0) {
                        CalibrateDriftFromTrackEnd(station.StationId, broadcastStart.Value, seg.OffsetEnd.Value, prevFetchUtc!.Value, currFetchUtc, seg.TrackTitle);
                    }
                }

                obs.WasNowPlaying = seg.NowPlaying;
            }

            foreach (var kvp in trackObservations) {
                if (!currentSegmentKeys.Contains(kvp.Key) && kvp.Value.WasNowPlaying && hasRecentPrevPoll) {
                    kvp.Value.ObservedEndUtc ??= midpointUtc;
                    kvp.Value.WasNowPlaying = false;
                    if (broadcastStart.HasValue && kvp.Value.OffsetEnd.HasValue && kvp.Value.OffsetEnd.Value > 0) {
                        CalibrateDriftFromTrackEnd(station.StationId, broadcastStart.Value, kvp.Value.OffsetEnd.Value, prevFetchUtc!.Value, currFetchUtc, kvp.Value.TrackTitle);
                    }
                }
            }

            if (!driftFromEndObservation && broadcastStart.HasValue && calibratedDriftSec == null) {
                var samples = new List<double>();
                foreach (var seg in liveState.RecentMusicSegments) {
                    if (seg.NowPlaying || !seg.OffsetEnd.HasValue) {
                        continue;
                    }
                    var minutesAgo = ParseMinutesAgoLabel(seg.OffsetLabel);
                    if (!minutesAgo.HasValue) {
                        continue;
                    }
                    var rawEnd = broadcastStart.Value.AddSeconds(seg.OffsetEnd.Value);
                    double estDrift = (currFetchUtc - rawEnd).TotalSeconds - (minutesAgo.Value * 60.0 + 30.0);
                    if (estDrift >= -120 && estDrift <= 1800) {
                        samples.Add(estDrift);
                    }
                }

                if (samples.Count > 0) {
                    samples.Sort();
                    int mid = samples.Count / 2;
                    double labelMedian = samples.Count % 2 == 1
                        ? samples[mid]
                        : (samples[mid - 1] + samples[mid]) / 2.0;

                    var np = liveState.CurrentTrack;
                    if (np != null && np.OffsetStart.HasValue && np.OffsetStart.Value >= 0) {
                        var npRawStart = broadcastStart.Value.AddSeconds(np.OffsetStart.Value);
                        double maxAllowedDrift = (currFetchUtc - npRawStart).TotalSeconds;
                        double? minAllowedDrift = (np.OffsetEnd.HasValue && np.OffsetEnd.Value > np.OffsetStart.Value)
                            ? (currFetchUtc - broadcastStart.Value.AddSeconds(np.OffsetEnd.Value)).TotalSeconds - 15.0
                            : null;

                        if (maxAllowedDrift >= -120 && maxAllowedDrift <= 1800) {
                            labelMedian = Math.Min(labelMedian, maxAllowedDrift);
                            if (minAllowedDrift.HasValue && minAllowedDrift.Value <= maxAllowedDrift) {
                                labelMedian = Math.Max(labelMedian, minAllowedDrift.Value);
                            }
                        }

                        if (Math.Abs(labelMedian) <= 30.0 && (!minAllowedDrift.HasValue || minAllowedDrift.Value <= 0.0) && maxAllowedDrift >= 0.0) {
                            labelMedian = 0.0;
                        }
                    } else if (Math.Abs(labelMedian) <= 30.0) {
                        labelMedian = 0.0;
                    }

                    calibratedDriftSec = labelMedian;
                    if (Math.Abs(labelMedian) > 1.0) {
                        logger?.Log($"[BbcSounds] Estimated cold-start drift for {station.StationId}: {labelMedian:F1}s");
                    }
                }
            }

            lastProcessedFetchUtc = currFetchUtc;
            PruneTrackObservations(currFetchUtc);
        }

        private bool TryGetTrackAirWindow(
            BbcLiveSegmentInfo seg,
            DateTime? broadcastStart,
            DateTime nowUtc,
            out DateTime airStartUtc,
            out DateTime? airEndUtc,
            out DateTime? activeUntilUtc) {
            trackObservations.TryGetValue(GetSegmentKey(seg), out var obs);

            if (broadcastStart.HasValue && seg.OffsetStart.HasValue && seg.OffsetStart.Value >= 0) {
                double drift = calibratedDriftSec ?? 0.0;
                var candidateStart = broadcastStart.Value.AddSeconds(seg.OffsetStart.Value + drift);
                DateTime? candidateEnd = null;
                if (seg.OffsetEnd.HasValue && seg.OffsetEnd.Value > seg.OffsetStart.Value) {
                    candidateEnd = broadcastStart.Value.AddSeconds(seg.OffsetEnd.Value + drift);
                } else if (seg.DurationSeconds.HasValue && seg.DurationSeconds.Value > 0) {
                    candidateEnd = candidateStart.AddSeconds(seg.DurationSeconds.Value);
                }

                bool fallThroughToObserved = false;
                if (obs?.ObservedStartUtc != null && Math.Abs((candidateStart - obs.ObservedStartUtc.Value).TotalSeconds) > 30.0) {
                    candidateStart = obs.ObservedStartUtc.Value;
                    candidateEnd = seg.DurationSeconds.HasValue && seg.DurationSeconds.Value > 0
                        ? candidateStart.AddSeconds(seg.DurationSeconds.Value)
                        : null;
                } else if (seg.NowPlaying && candidateEnd.HasValue && candidateEnd.Value < nowUtc.AddSeconds(-15)) {
                    fallThroughToObserved = true;
                }

                if (!fallThroughToObserved && candidateStart <= nowUtc.AddSeconds(30) && (nowUtc - candidateStart) <= TimeSpan.FromHours(2)) {
                    DateTime? stopAt = candidateEnd;
                    if (obs?.ObservedEndUtc != null && obs.ObservedEndUtc.Value > candidateStart && (!stopAt.HasValue || obs.ObservedEndUtc.Value < stopAt.Value)) {
                        stopAt = obs.ObservedEndUtc.Value;
                    }
                    airStartUtc = candidateStart;
                    airEndUtc = candidateEnd;
                    activeUntilUtc = stopAt;
                    return true;
                }
            }

            if (obs?.ObservedStartUtc != null) {
                airStartUtc = obs.ObservedStartUtc.Value;
                airEndUtc = seg.DurationSeconds.HasValue && seg.DurationSeconds.Value > 0
                    ? airStartUtc.AddSeconds(seg.DurationSeconds.Value)
                    : obs.ObservedEndUtc;
                activeUntilUtc = obs.ObservedEndUtc ?? airEndUtc;
                if (activeUntilUtc.HasValue && activeUntilUtc.Value <= airStartUtc) {
                    activeUntilUtc = airEndUtc;
                }
                return true;
            }

            airStartUtc = default;
            airEndUtc = null;
            activeUntilUtc = null;
            return false;
        }

        private bool SelectActiveTrackForDelay(
            BbcLiveState? liveState,
            DateTime nowUtc,
            TimeSpan delay,
            out BbcLiveSegmentInfo? selectedTrack,
            out DateTime? realStartUtc,
            out DateTime? realEndUtc) {
            selectedTrack = null;
            realStartUtc = null;
            realEndUtc = null;

            if (liveState == null || liveState.RecentMusicSegments.Count == 0) {
                return false;
            }

            var broadcastStart = liveState.CurrentBroadcast?.StartUtc;
            var effectiveLiveUtc = nowUtc - delay;
            var startTolerance = delay == TimeSpan.Zero ? TimeSpan.FromSeconds(15) : TimeSpan.Zero;

            // Pass 1: Match the music segment active at (nowUtc - delay)
            foreach (var seg in liveState.RecentMusicSegments) {
                if (!TryGetTrackAirWindow(seg, broadcastStart, nowUtc, out var airStart, out var airEnd, out var activeUntil)) {
                    continue;
                }

                bool isActiveAtDelayedTime = airStart <= effectiveLiveUtc + startTolerance
                    && (activeUntil.HasValue
                        ? effectiveLiveUtc < activeUntil.Value
                        : (seg.NowPlaying && (effectiveLiveUtc - airStart) < TimeSpan.FromHours(1)));

                if (isActiveAtDelayedTime) {
                    selectedTrack = seg;
                    var shiftedStart = airStart + delay;
                    if (shiftedStart > nowUtc) {
                        shiftedStart = nowUtc;
                    }
                    DateTime? shiftedEnd = airEnd.HasValue ? airEnd.Value + delay : null;
                    if (shiftedEnd.HasValue && shiftedEnd.Value <= shiftedStart && seg.DurationSeconds.HasValue && seg.DurationSeconds.Value > 0) {
                        shiftedEnd = shiftedStart.AddSeconds(seg.DurationSeconds.Value);
                    }
                    realStartUtc = shiftedStart;
                    realEndUtc = shiftedEnd;
                    return true;
                }
            }

            // Pass 2: If a live now_playing track started less than `delay` seconds ago, wait for it
            var np = liveState.CurrentTrack;
            if (np == null) {
                return false;
            }

            if (TryGetTrackAirWindow(np, broadcastStart, nowUtc, out var npAirStart, out _, out _)
                && delay > TimeSpan.Zero
                && npAirStart > effectiveLiveUtc
                && npAirStart <= nowUtc.AddSeconds(30)) {
                return false;
            }

            // Pass 3: Fallback for unanchored or drifted broadcasts (e.g. pre-recorded/news-delayed shows)
            selectedTrack = np;
            if (TryGetTrackAirWindow(np, broadcastStart, nowUtc, out var fbAirStart, out var fbAirEnd, out _)) {
                var shiftedStart = fbAirStart + delay;
                if (shiftedStart > nowUtc) {
                    shiftedStart = nowUtc;
                }
                DateTime? shiftedEnd = fbAirEnd.HasValue ? fbAirEnd.Value + delay : null;
                if (shiftedEnd.HasValue && shiftedEnd.Value <= shiftedStart && np.DurationSeconds.HasValue && np.DurationSeconds.Value > 0) {
                    shiftedEnd = shiftedStart.AddSeconds(np.DurationSeconds.Value);
                }
                realStartUtc = shiftedStart;
                realEndUtc = shiftedEnd;
            }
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
            lastMatchedSessionLog = null;
            trackedStationId = null;
            trackedBroadcastKey = null;
            lastProcessedFetchUtc = null;
            trackObservations.Clear();
            calibratedDriftMinSec = null;
            calibratedDriftMaxSec = null;
            calibratedDriftSec = null;
            driftFromEndObservation = false;
        }

        private class TrackTimingObservation {
            public DateTime? ObservedStartUtc { get; set; }
            public DateTime? ObservedEndUtc { get; set; }
            public bool WasNowPlaying { get; set; }
            public DateTime LastSeenUtc { get; set; }
            public int? OffsetEnd { get; set; }
            public string? TrackTitle { get; set; }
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
