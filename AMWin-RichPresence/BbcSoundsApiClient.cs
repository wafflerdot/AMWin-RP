using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AMWin_RichPresence {
    internal record BbcStationInfo(string StationId, string DisplayName);

    internal class BbcLiveSegmentInfo {
        public string? Id { get; init; }
        public string Artist { get; init; } = "";
        public string TrackTitle { get; init; } = "";
        public string? TertiaryTitle { get; init; }
        public string? ArtworkUrl { get; init; }
        public int? DurationSeconds { get; init; }
        public int? OffsetStart { get; init; }
        public int? OffsetEnd { get; init; }
        public string? OffsetLabel { get; init; }
        public bool NowPlaying { get; init; }
    }

    internal class BbcLiveBroadcastInfo {
        public string? Id { get; init; }
        public string? ShowTitle { get; init; }
        public string? Subtitle { get; init; }
        public string? ArtworkUrl { get; init; }
        public string? StationLogoUrl { get; init; }
        public DateTime? StartUtc { get; init; }
        public DateTime? EndUtc { get; init; }
    }

    internal class BbcLiveState {
        public required BbcStationInfo Station { get; init; }
        public BbcLiveSegmentInfo? CurrentTrack { get; init; }
        public IReadOnlyList<BbcLiveSegmentInfo> RecentMusicSegments { get; init; } = [];
        public BbcLiveBroadcastInfo? CurrentBroadcast { get; init; }
        public DateTime FetchedAtUtc { get; init; }
    }

    internal class BbcSoundsApiClient {
        private static readonly Regex LiveIdRegex = new Regex(@"live:([a-z0-9_]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly string[] PlaceholderImageIds = ["p0bqcdzf"];
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(2);

        private readonly Logger? logger;
        private readonly Dictionary<string, BbcStationInfo> stationsById = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, BbcStationInfo> aliases = new(StringComparer.OrdinalIgnoreCase);
        private List<KeyValuePair<string, BbcStationInfo>> sortedAliases = [];
        private bool servicesLoadedAttempted;

        private BbcLiveState? cachedLiveState;

        public BbcSoundsApiClient(Logger? logger = null) {
            this.logger = logger;
            SeedBuiltInStations();
        }

        private void SeedBuiltInStations() {
            RegisterStation("bbc_radio_one_dance", "BBC Radio 1 Dance", "Radio 1 Dance");
            RegisterStation("bbc_radio_one_anthems", "BBC Radio 1 Anthems", "Radio 1 Anthems");
            RegisterStation("bbc_1xtra", "BBC Radio 1Xtra", "BBC 1Xtra", "Radio 1Xtra", "1Xtra");
            RegisterStation("bbc_radio_one", "BBC Radio 1", "Radio 1");
            RegisterStation("bbc_radio_two", "BBC Radio 2", "Radio 2");
            RegisterStation("bbc_radio_three_unwind", "BBC Radio 3 Unwind", "Radio 3 Unwind");
            RegisterStation("bbc_radio_three", "BBC Radio 3", "Radio 3");
            RegisterStation("bbc_radio_four_extra", "BBC Radio 4 Extra", "Radio 4 Extra", "Radio 4X");
            RegisterStation("bbc_radio_fourlw", "BBC Radio 4 LW", "Radio 4 LW");
            RegisterStation("bbc_radio_fourfm", "BBC Radio 4", "BBC Radio 4 FM", "Radio 4");
            RegisterStation("bbc_radio_five_live_sports_extra", "BBC Radio 5 Live Sports Extra", "BBC Radio 5 Sports Extra", "Radio 5 Sports Extra", "5 Live Sports Extra", "5 Sports Extra");
            RegisterStation("bbc_radio_five_live", "BBC Radio 5 Live", "Radio 5 Live", "5 Live");
            RegisterStation("bbc_6music", "BBC Radio 6 Music", "BBC 6 Music", "Radio 6 Music", "6 Music");
            RegisterStation("bbc_asian_network", "BBC Asian Network", "Asian Network");
            RegisterStation("bbc_world_service", "BBC World Service", "World Service");
            RegisterStation("bbc_radio_scotland_fm", "BBC Radio Scotland", "Radio Scotland");
            RegisterStation("bbc_radio_wales_fm", "BBC Radio Wales", "Radio Wales");
            RegisterStation("bbc_radio_ulster", "BBC Radio Ulster", "Radio Ulster");
            RegisterStation("bbc_radio_foyle", "BBC Radio Foyle", "Radio Foyle");
            RegisterStation("bbc_radio_cymru", "BBC Radio Cymru", "Radio Cymru");
            RegisterStation("bbc_radio_nan_gaidheal", "BBC Radio nan Gàidheal", "Radio nan Gàidheal");
            RegisterStation("bbc_london", "BBC Radio London", "Radio London");
            RebuildSortedAliases();
        }

        private void RegisterStation(string stationId, string displayName, params string[] extraAliases) {
            var info = new BbcStationInfo(stationId, displayName);
            stationsById[stationId] = info;
            aliases[displayName] = info;
            foreach (var alias in extraAliases) {
                if (!string.IsNullOrWhiteSpace(alias)) {
                    aliases[alias.Trim()] = info;
                }
            }
        }

        private void RebuildSortedAliases() {
            sortedAliases = aliases
                .OrderByDescending(kv => kv.Key.Length)
                .ToList();
        }

        public async Task EnsureServicesLoadedAsync() {
            if (servicesLoadedAttempted) {
                return;
            }
            servicesLoadedAttempted = true;

            try {
                using var cts = new CancellationTokenSource(RequestTimeout);
                var json = await GetJsonWithFallbackAsync(
                    $"{Constants.BbcRmsBaseUrl}/networks?experience=domestic&limit=100",
                    $"{Constants.BbcRmsBaseUrl}/networks?limit=100",
                    cts.Token,
                    "BbcNetworks");

                if (json == null) {
                    return;
                }

                using (json) {
                    if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) {
                        return;
                    }

                    int added = 0;
                    foreach (var item in data.EnumerateArray()) {
                        var defaultServiceId = GetString(item, "default_service_id");
                        var id = !string.IsNullOrWhiteSpace(defaultServiceId) ? defaultServiceId : GetString(item, "id");
                        if (string.IsNullOrWhiteSpace(id)) {
                            continue;
                        }

                        var shortTitle = GetString(item, "short_title");
                        var longTitle = GetString(item, "long_title");

                        var displayName = !string.IsNullOrWhiteSpace(longTitle)
                            ? longTitle!
                            : shortTitle;

                        if (string.IsNullOrWhiteSpace(displayName)) {
                            continue;
                        }

                        var stationInfo = new BbcStationInfo(id, displayName);
                        stationsById[id] = stationInfo;
                        aliases[displayName] = stationInfo;
                        if (!string.IsNullOrWhiteSpace(shortTitle)) {
                            aliases[shortTitle!] = stationInfo;
                        }
                        if (!string.IsNullOrWhiteSpace(longTitle)) {
                            aliases[longTitle!] = stationInfo;
                        }

                        if (item.TryGetProperty("services", out var services) && services.ValueKind == JsonValueKind.Array) {
                            foreach (var svc in services.EnumerateArray()) {
                                var svcId = GetString(svc, "id");
                                if (string.IsNullOrWhiteSpace(svcId)) {
                                    continue;
                                }
                                var svcShortTitle = GetString(svc, "short_title");
                                var svcInfo = new BbcStationInfo(svcId, displayName);
                                stationsById[svcId] = svcInfo;
                                bool isDefaultService = string.Equals(svcId, id, StringComparison.OrdinalIgnoreCase);
                                if (!string.IsNullOrWhiteSpace(svcShortTitle) && (isDefaultService || !aliases.ContainsKey(svcShortTitle!))) {
                                    aliases[svcShortTitle!] = svcInfo;
                                }
                            }
                        }

                        added++;
                    }

                    if (added > 0) {
                        RebuildSortedAliases();
                        logger?.Log($"[BbcSoundsApi] Loaded {added} networks from BBC RMS directory");
                    }
                }
            } catch (Exception ex) {
                logger?.Log($"[BbcSoundsApi] Could not load BBC networks directory: {ex.Message}");
            }
        }

        public async Task<BbcStationInfo?> ResolveStationAsync(IEnumerable<string?> candidateTexts) {
            await EnsureServicesLoadedAsync();

            var candidates = candidateTexts
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!.Trim())
                .ToList();

            foreach (var text in candidates) {
                var liveMatch = LiveIdRegex.Match(text);
                if (liveMatch.Success) {
                    var stationId = liveMatch.Groups[1].Value;
                    if (stationsById.TryGetValue(stationId, out var known)) {
                        return known;
                    }
                    return new BbcStationInfo(stationId, HumanizeStationId(stationId));
                }
            }

            foreach (var text in candidates) {
                if (aliases.TryGetValue(text, out var exact)) {
                    return exact;
                }
            }

            foreach (var text in candidates) {
                foreach (var entry in sortedAliases) {
                    if (ContainsWholeToken(text, entry.Key)) {
                        return entry.Value;
                    }
                }
            }

            return null;
        }

        private static bool ContainsWholeToken(string text, string token) {
            int startIndex = 0;
            while (startIndex <= text.Length - token.Length) {
                int idx = text.IndexOf(token, startIndex, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) {
                    return false;
                }
                bool leftOk = idx == 0 || !IsAsciiAlphaNum(text[idx - 1]);
                int end = idx + token.Length;
                bool rightOk = end == text.Length || !IsAsciiAlphaNum(text[end]);
                if (leftOk && rightOk) {
                    return true;
                }
                startIndex = idx + 1;
            }
            return false;
        }

        private static bool IsAsciiAlphaNum(char c) {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
        }

        public async Task<BbcLiveState?> GetLiveStateAsync(BbcStationInfo station) {
            var now = DateTime.UtcNow;
            if (cachedLiveState != null
                && string.Equals(cachedLiveState.Station.StationId, station.StationId, StringComparison.OrdinalIgnoreCase)
                && (now - cachedLiveState.FetchedAtUtc).TotalSeconds < Constants.BbcRmsPollIntervalSeconds - 0.5) {
                return cachedLiveState;
            }

            try {
                using var cts = new CancellationTokenSource(RequestTimeout);
                var segmentsTask = FetchRecentMusicSegmentsAsync(station.StationId, cts.Token);
                var broadcastTask = FetchCurrentBroadcastAsync(station.StationId, cts.Token);

                await Task.WhenAll(segmentsTask, broadcastTask);

                var segments = segmentsTask.Result;
                var state = new BbcLiveState {
                    Station = station,
                    CurrentTrack = segments.FirstOrDefault(s => s.NowPlaying),
                    RecentMusicSegments = segments,
                    CurrentBroadcast = broadcastTask.Result,
                    FetchedAtUtc = DateTime.UtcNow
                };

                cachedLiveState = state;
                return state;
            } catch (Exception ex) {
                logger?.Log($"[BbcSoundsApi] Error fetching live state for {station.StationId}: {ex.Message}");
                return cachedLiveState != null && string.Equals(cachedLiveState.Station.StationId, station.StationId, StringComparison.OrdinalIgnoreCase)
                    ? cachedLiveState
                    : null;
            }
        }

        private async Task<List<BbcLiveSegmentInfo>> FetchRecentMusicSegmentsAsync(string stationId, CancellationToken ct) {
            var segments = new List<BbcLiveSegmentInfo>();
            try {
                var encodedId = Uri.EscapeDataString(stationId);
                var json = await GetJsonWithFallbackAsync(
                    $"{Constants.BbcRmsBaseUrl}/services/{encodedId}/segments/latest?experience=domestic&limit=4",
                    $"{Constants.BbcRmsBaseUrl}/services/{encodedId}/segments/latest?limit=4",
                    ct,
                    "BbcSegments");

                if (json == null) {
                    return segments;
                }

                using (json) {
                    if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) {
                        return segments;
                    }

                    foreach (var item in data.EnumerateArray()) {
                        var segmentType = GetString(item, "segment_type");
                        if (!string.Equals(segmentType, "music", StringComparison.OrdinalIgnoreCase)) {
                            continue;
                        }

                        bool nowPlaying = false;
                        int? offsetStart = null;
                        int? offsetEnd = null;
                        string? offsetLabel = null;
                        if (item.TryGetProperty("offset", out var offset) && offset.ValueKind == JsonValueKind.Object) {
                            if (offset.TryGetProperty("now_playing", out var npProp) && (npProp.ValueKind == JsonValueKind.True || npProp.ValueKind == JsonValueKind.False)) {
                                nowPlaying = npProp.GetBoolean();
                            }
                            offsetStart = GetInt(offset, "start");
                            offsetEnd = GetInt(offset, "end");
                            offsetLabel = GetString(offset, "label");
                        }

                        string? primary = null;
                        string? secondary = null;
                        string? tertiary = null;
                        if (item.TryGetProperty("titles", out var titles) && titles.ValueKind == JsonValueKind.Object) {
                            primary = GetString(titles, "primary");
                            secondary = GetString(titles, "secondary");
                            tertiary = GetString(titles, "tertiary");
                        }

                        if (string.IsNullOrWhiteSpace(primary) && string.IsNullOrWhiteSpace(secondary)) {
                            continue;
                        }

                        int? duration = (offsetStart.HasValue && offsetEnd.HasValue && offsetEnd.Value > offsetStart.Value)
                            ? offsetEnd.Value - offsetStart.Value
                            : null;

                        segments.Add(new BbcLiveSegmentInfo {
                            Id = GetString(item, "id"),
                            Artist = primary?.Trim() ?? "",
                            TrackTitle = secondary?.Trim() ?? "",
                            TertiaryTitle = tertiary?.Trim(),
                            ArtworkUrl = FormatImageUrl(GetString(item, "image_url")),
                            DurationSeconds = duration,
                            OffsetStart = offsetStart,
                            OffsetEnd = offsetEnd,
                            OffsetLabel = offsetLabel?.Trim(),
                            NowPlaying = nowPlaying
                        });
                    }
                }
            } catch (Exception ex) {
                logger?.Log($"[BbcSoundsApi] Segment fetch failed for {stationId}: {ex.Message}");
            }

            return segments;
        }

        private async Task<BbcLiveBroadcastInfo?> FetchCurrentBroadcastAsync(string stationId, CancellationToken ct) {
            try {
                var encodedId = Uri.EscapeDataString(stationId);
                var json = await GetJsonWithFallbackAsync(
                    $"{Constants.BbcRmsBaseUrl}/broadcasts/poll/{encodedId}?experience=domestic&offset=0&limit=2",
                    $"{Constants.BbcRmsBaseUrl}/broadcasts/poll/{encodedId}?offset=0&limit=2",
                    ct,
                    "BbcBroadcast");

                if (json == null) {
                    return null;
                }

                using (json) {
                    if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0) {
                        return null;
                    }

                    var now = DateTime.UtcNow;
                    JsonElement item = data[0];
                    foreach (var candidate in data.EnumerateArray()) {
                        var candidateStart = GetDateTimeUtc(candidate, "start");
                        var candidateEnd = GetDateTimeUtc(candidate, "end");
                        if (candidateStart.HasValue && candidateEnd.HasValue
                            && candidateStart.Value <= now && candidateEnd.Value > now) {
                            item = candidate;
                            break;
                        }
                    }

                    string? showTitle = null;
                    string? subtitle = null;
                    string? stationLogoUrl = null;
                    if (item.TryGetProperty("titles", out var titles) && titles.ValueKind == JsonValueKind.Object) {
                        showTitle = GetString(titles, "primary");
                        subtitle = GetString(titles, "secondary");
                    }
                    if (item.TryGetProperty("network", out var network) && network.ValueKind == JsonValueKind.Object) {
                        stationLogoUrl = FormatNetworkLogoUrl(GetString(network, "logo_url"));
                    }

                    return new BbcLiveBroadcastInfo {
                        Id = GetString(item, "id"),
                        ShowTitle = showTitle?.Trim(),
                        Subtitle = subtitle?.Trim(),
                        ArtworkUrl = FormatImageUrl(GetString(item, "image_url")),
                        StationLogoUrl = stationLogoUrl,
                        StartUtc = GetDateTimeUtc(item, "start"),
                        EndUtc = GetDateTimeUtc(item, "end")
                    };
                }
            } catch (Exception ex) {
                logger?.Log($"[BbcSoundsApi] Broadcast fetch failed for {stationId}: {ex.Message}");
            }

            return null;
        }

        private async Task<JsonDocument?> GetJsonWithFallbackAsync(string primaryUrl, string fallbackUrl, CancellationToken ct, string tag) {
            var doc = await GetJsonAsync(primaryUrl, ct, tag);
            if (doc != null) {
                return doc;
            }
            return await GetJsonAsync(fallbackUrl, ct, tag);
        }

        private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct, string tag) {
            try {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", "AMWin-RP");
                using var response = await Constants.HttpClient.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode) {
                    logger?.Log($"[{tag}] HTTP {(int)response.StatusCode} for {url}");
                    return null;
                }
                var body = await response.Content.ReadAsStringAsync(ct);
                return JsonDocument.Parse(body);
            } catch (Exception ex) {
                logger?.Log($"[{tag}] Request failed for {url}: {ex.Message}");
                return null;
            }
        }

        private static string? FormatImageUrl(string? url) {
            if (string.IsNullOrWhiteSpace(url)) {
                return null;
            }
            if (PlaceholderImageIds.Any(id => url.Contains(id, StringComparison.OrdinalIgnoreCase))) {
                return null;
            }
            var formatted = url.Replace("{recipe}", "512x512", StringComparison.OrdinalIgnoreCase);
            if (formatted.StartsWith("http://ichef.bbci.co.uk", StringComparison.OrdinalIgnoreCase)) {
                formatted = "https://" + formatted["http://".Length..];
            }
            if (!formatted.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !formatted.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) {
                return null;
            }
            return formatted;
        }

        private static string? FormatNetworkLogoUrl(string? template) {
            if (string.IsNullOrWhiteSpace(template)) {
                return null;
            }
            var formatted = template
                .Replace("{type}", "colour", StringComparison.OrdinalIgnoreCase)
                .Replace("{size}", "450", StringComparison.OrdinalIgnoreCase)
                .Replace("{format}", "png", StringComparison.OrdinalIgnoreCase);
            if (formatted.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                && formatted.Contains("bbci.co.uk", StringComparison.OrdinalIgnoreCase)) {
                formatted = "https://" + formatted["http://".Length..];
            }
            if (!formatted.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !formatted.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) {
                return null;
            }
            return formatted;
        }

        private static string HumanizeStationId(string stationId) {
            var parts = stationId.Split('_', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++) {
                if (string.Equals(parts[i], "bbc", StringComparison.OrdinalIgnoreCase)) {
                    parts[i] = "BBC";
                } else {
                    parts[i] = char.ToUpperInvariant(parts[i][0]) + parts[i][1..];
                }
            }
            return string.Join(" ", parts);
        }

        private static string? GetString(JsonElement element, string propertyName) {
            return element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
        }

        private static int? GetInt(JsonElement element, string propertyName) {
            if (!element.TryGetProperty(propertyName, out var prop)) {
                return null;
            }
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int intVal)) {
                return intVal;
            }
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double dblVal)) {
                return (int)dblVal;
            }
            if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out int parsed)) {
                return parsed;
            }
            return null;
        }

        private static DateTime? GetDateTimeUtc(JsonElement element, string propertyName) {
            var raw = GetString(element, propertyName);
            if (string.IsNullOrWhiteSpace(raw)) {
                return null;
            }
            if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt)) {
                return dt;
            }
            return null;
        }
    }
}
