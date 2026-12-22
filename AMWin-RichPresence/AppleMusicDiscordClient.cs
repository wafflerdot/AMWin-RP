using System;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using AMWin_RichPresence;
using DiscordRPC;
using Localisation = AMWin_RichPresence.Properties.Localisation;

internal class AppleMusicDiscordClient {
    public enum RPStatusDisplayOptions {
        Artist = 0, AppleMusic = 1, SongName = 2
     }

    public static RPStatusDisplayOptions StatusDisplayOptionFromIndex(int i) {
        return (RPStatusDisplayOptions)i;
    }

    public enum BbcSoundsRPStatusDisplayOptions {
        FollowGlobal = 0,
        BbcSounds = 1,
        RadioStation = 2,
        Artist = 3,
        SongOrShow = 4
    }

    public static BbcSoundsRPStatusDisplayOptions BbcSoundsStatusDisplayOptionFromIndex(int i) {
        return Enum.IsDefined(typeof(BbcSoundsRPStatusDisplayOptions), i)
            ? (BbcSoundsRPStatusDisplayOptions)i
            : BbcSoundsRPStatusDisplayOptions.FollowGlobal;
    }

    private sealed record PresenceSnapshot(
        string ActiveClientId,
        bool WasConnected,
        string Details,
        string State,
        string LargeImageKey,
        string LargeImageText,
        string SmallImageKey,
        string SmallImageText,
        StatusDisplayType StatusDisplay,
        string? Button1Label,
        string? Button1Url,
        string? Button2Label,
        string? Button2Url,
        DateTime? StartUtc,
        DateTime? EndUtc
    ) {
        public bool IsEquivalentTo(PresenceSnapshot other) {
            return ActiveClientId == other.ActiveClientId
                && WasConnected == other.WasConnected
                && Details == other.Details
                && State == other.State
                && LargeImageKey == other.LargeImageKey
                && LargeImageText == other.LargeImageText
                && SmallImageKey == other.SmallImageKey
                && SmallImageText == other.SmallImageText
                && StatusDisplay == other.StatusDisplay
                && Button1Label == other.Button1Label
                && Button1Url == other.Button1Url
                && Button2Label == other.Button2Label
                && Button2Url == other.Button2Url
                && TimestampsClose(StartUtc, other.StartUtc)
                && TimestampsClose(EndUtc, other.EndUtc);
        }

        private static bool TimestampsClose(DateTime? a, DateTime? b) {
            if (a.HasValue && b.HasValue) {
                return Math.Abs((a.Value - b.Value).TotalSeconds) <= 2.0;
            }
            return a.HasValue == b.HasValue;
        }
    }

    public RPStatusDisplayOptions statusDisplayOptions;
    public BbcSoundsRPStatusDisplayOptions bbcSoundsStatusDisplayOptions;
    DiscordRpcClient? client;
    string defaultClientID;
    string bbcSoundsClientID;
    string activeClientID;
    bool enabled = false;
    Logger? logger;
    int maxStringLength = 127;
    string? songLyrics = null;
    volatile bool isConnected = false;
    DiscordClientType preferredClient;
    volatile PresenceSnapshot? lastSentPresence = null;

    public AppleMusicDiscordClient(
        string discordClientID,
        bool enabled = true,
        RPStatusDisplayOptions statusDisplayOptions = RPStatusDisplayOptions.Artist,
        Logger? logger = null,
        DiscordClientType preferredClient = DiscordClientType.Auto,
        string? bbcSoundsClientID = null,
        BbcSoundsRPStatusDisplayOptions bbcSoundsStatusDisplayOptions = BbcSoundsRPStatusDisplayOptions.FollowGlobal
    ) {
        this.defaultClientID = discordClientID;
        this.bbcSoundsClientID = NormalizeClientId(bbcSoundsClientID);
        this.activeClientID = this.defaultClientID;
        this.enabled = enabled;
        this.statusDisplayOptions = statusDisplayOptions;
        this.bbcSoundsStatusDisplayOptions = bbcSoundsStatusDisplayOptions;
        this.logger = logger;
        this.preferredClient = preferredClient;

        if (enabled) {
            InitClient();
        }
    }

    public static bool IsValidClientId(string? id) {
        if (string.IsNullOrWhiteSpace(id)) {
            return true;
        }
        return ulong.TryParse(id.Trim(), out _);
    }

    private static string NormalizeClientId(string? id) {
        if (string.IsNullOrWhiteSpace(id)) {
            return "";
        }
        var trimmed = id.Trim();
        return ulong.TryParse(trimmed, out _) ? trimmed : "";
    }

    private string TrimString(string str, uint maxLength = 127) {
        return str.Length > maxStringLength ? str.Substring(0, maxStringLength - 1) : str;
    }

    private string GetTrimmedArtistList(AppleMusicInfo amInfo) {
        if (amInfo.ArtistList?.Count > 1) {
            return $"{amInfo.ArtistList.First()}, Various Artists";
        } else {
            return amInfo.SongArtist; // TODO fix this so it always prevents string length violations
        }
    }

    public void SetPresence(AppleMusicInfo amInfo, bool showSmallImage, bool showBigImage, bool showAlbumTitle) {
        if (!enabled) {
            return;
        }

        bool isBbcSounds = amInfo.Source == MediaSourceType.BbcSounds;
        bool hasCustomBbcClientId = !string.IsNullOrEmpty(bbcSoundsClientID);
        string targetClientID = (isBbcSounds && hasCustomBbcClientId) ? bbcSoundsClientID : defaultClientID;

        if (targetClientID != activeClientID) {
            activeClientID = targetClientID;
            client?.ClearPresence();
            DeinitClient();
            InitClient();
        }

        if (isBbcSounds) {
            SetBbcSoundsPresence(amInfo, showSmallImage, showBigImage, showAlbumTitle, hasCustomBbcClientId);
            return;
        }

        var songName = TrimString(amInfo.SongName);
        var songSubtitle = amInfo.SongSubTitle.Length > maxStringLength ? amInfo.SongSubTitle.Replace(amInfo.SongArtist, GetTrimmedArtistList(amInfo)) : amInfo.SongSubTitle;
        var songArtist = amInfo.SongArtist.Length > maxStringLength ? GetTrimmedArtistList(amInfo) : amInfo.SongArtist;
        var songAlbum = TrimString(amInfo.SongAlbum);

        // hack to show 1-character song names
        while (songName.Length < 2) {
            songName += "\u0000";
        }
        //
        // hack to show 1-character album names
        while (songAlbum.Length < 2) {
            songAlbum += "\u0000";
        }

        // hack to show 1-character artist names
        while (songArtist.Length < 2) {
            songArtist += "\u0000";
        }

        // pick the subtitle format to show
        var statusDisplay = StatusDisplayType.Details;
        switch (statusDisplayOptions) {
            case RPStatusDisplayOptions.Artist:
                statusDisplay = StatusDisplayType.State;
                break;
            case RPStatusDisplayOptions.AppleMusic:
                statusDisplay = StatusDisplayType.Name;
                break;
            case RPStatusDisplayOptions.SongName:
                statusDisplay = StatusDisplayType.Details;
                break;
        }

        if (ASCIIEncoding.Unicode.GetByteCount(songArtist) > 128) {
            // TODO fix this to account for multibyte unicode characters
            songArtist = songArtist.Substring(0, 60) + "...";
        }
        // update lyrics
        if (AMWin_RichPresence.Properties.Settings.Default.EnableSyncLyrics && amInfo.SyncedLyrics != null) {
            var currentTime = amInfo.CurrentTime != null ? TimeSpan.FromSeconds((int)amInfo.CurrentTime) : (DateTime.UtcNow - (amInfo.PlaybackStart ?? DateTime.UtcNow));
            songLyrics = LRCLibClient.GetCurrentLyric(amInfo.SyncedLyrics, currentTime);
        } else {
            songLyrics = null;
        }

        string largeImageKey = (showBigImage ? amInfo.CoverArtUrl : null) ?? Constants.DiscordAppleMusicImageKey ?? "";
        string largeImageText = songLyrics ?? (showAlbumTitle ? songAlbum : "");
        string smallImageKey = "";
        if (amInfo.IsPaused) {
            smallImageKey = Constants.DiscordAppleMusicPauseImageKey ?? "";
        } else if (showSmallImage) {
            smallImageKey = ((!showBigImage || amInfo.CoverArtUrl == null) ? Constants.DiscordAppleMusicPlayImageKey : Constants.DiscordAppleMusicImageKey) ?? "";
        }

        var buttons = new List<Button>();
        if (amInfo.SongUrl != null) {
            buttons.Add(new Button() {
                Label = Localisation.DiscordButton_ListenOnAppleMusic,
                Url = amInfo.SongUrl
            });
        }
        if (amInfo.ArtistUrl != null) {
            buttons.Add(new Button() {
                Label = Localisation.DiscordButton_ViewArtist,
                Url = amInfo.ArtistUrl
            });
        }

        DateTime? startUtc = (!amInfo.IsPaused && amInfo.PlaybackStart != null && amInfo.PlaybackEnd != null)
            ? amInfo.PlaybackStart
            : null;
        DateTime? endUtc = startUtc != null ? amInfo.PlaybackEnd : null;

        SendPresenceIfChanged(
            amInfo,
            songName,
            songArtist,
            largeImageKey,
            largeImageText,
            smallImageKey,
            "",
            statusDisplay,
            buttons,
            startUtc,
            endUtc);

    }
    private void SetBbcSoundsPresence(AppleMusicInfo amInfo, bool showSmallImage, bool showBigImage, bool showAlbumTitle, bool hasCustomBbcClientId) {
        string stationLabel = !string.IsNullOrWhiteSpace(amInfo.StationName) ? amInfo.StationName! : "BBC Sounds";
        var effectiveDisplay = bbcSoundsStatusDisplayOptions == BbcSoundsRPStatusDisplayOptions.FollowGlobal
            ? statusDisplayOptions switch {
                RPStatusDisplayOptions.Artist => BbcSoundsRPStatusDisplayOptions.Artist,
                RPStatusDisplayOptions.AppleMusic => hasCustomBbcClientId
                    ? BbcSoundsRPStatusDisplayOptions.BbcSounds
                    : BbcSoundsRPStatusDisplayOptions.RadioStation,
                _ => BbcSoundsRPStatusDisplayOptions.SongOrShow
            }
            : bbcSoundsStatusDisplayOptions;

        string rawDetails;
        string rawState;
        StatusDisplayType statusDisplay;

        switch (effectiveDisplay) {
            case BbcSoundsRPStatusDisplayOptions.BbcSounds:
                if (hasCustomBbcClientId) {
                    statusDisplay = StatusDisplayType.Name;
                    rawDetails = amInfo.SongName;
                    rawState = amInfo.SongArtist;
                } else {
                    statusDisplay = StatusDisplayType.State;
                    rawDetails = amInfo.IsMusicTrack && !string.IsNullOrWhiteSpace(amInfo.SongArtist)
                        ? $"{amInfo.SongName} - {amInfo.SongArtist}"
                        : (!string.IsNullOrWhiteSpace(amInfo.ShowName) ? amInfo.ShowName! : amInfo.SongName);
                    rawState = "BBC Sounds";
                }
                break;
            case BbcSoundsRPStatusDisplayOptions.RadioStation:
                statusDisplay = StatusDisplayType.State;
                rawDetails = amInfo.IsMusicTrack && !string.IsNullOrWhiteSpace(amInfo.SongArtist)
                    ? $"{amInfo.SongName} - {amInfo.SongArtist}"
                    : (!string.IsNullOrWhiteSpace(amInfo.ShowName) ? amInfo.ShowName! : amInfo.SongName);
                rawState = stationLabel;
                break;
            case BbcSoundsRPStatusDisplayOptions.Artist:
                statusDisplay = StatusDisplayType.State;
                rawDetails = amInfo.SongName;
                rawState = amInfo.SongArtist;
                break;
            default:
                statusDisplay = StatusDisplayType.Details;
                rawDetails = amInfo.SongName;
                rawState = amInfo.SongArtist;
                break;
        }

        if (!amInfo.IsLive && AMWin_RichPresence.Properties.Settings.Default.EnableSyncLyrics && amInfo.SyncedLyrics != null) {
            var currentTime = amInfo.CurrentTime != null ? TimeSpan.FromSeconds((int)amInfo.CurrentTime) : (DateTime.UtcNow - (amInfo.PlaybackStart ?? DateTime.UtcNow));
            songLyrics = LRCLibClient.GetCurrentLyric(amInfo.SyncedLyrics, currentTime);
        } else {
            songLyrics = null;
        }

        string largeImageText;
        if (songLyrics != null) {
            largeImageText = songLyrics;
        } else if (showAlbumTitle) {
            bool stationAlreadyInState = !string.IsNullOrWhiteSpace(amInfo.StationName)
                && string.Equals(amInfo.StationName, rawState, StringComparison.OrdinalIgnoreCase);

            if (stationAlreadyInState) {
                if (!string.IsNullOrWhiteSpace(amInfo.ShowName)
                    && !string.Equals(amInfo.ShowName, rawDetails, StringComparison.OrdinalIgnoreCase)) {
                    largeImageText = amInfo.ShowName!;
                } else if (!string.IsNullOrWhiteSpace(amInfo.SongAlbum)
                    && !string.Equals(amInfo.SongAlbum, rawState, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(amInfo.SongAlbum, rawDetails, StringComparison.OrdinalIgnoreCase)) {
                    largeImageText = amInfo.SongAlbum;
                } else {
                    largeImageText = "";
                }
            } else {
                if (!string.IsNullOrWhiteSpace(amInfo.StationName)
                    && !string.IsNullOrWhiteSpace(amInfo.ShowName)
                    && !string.Equals(amInfo.ShowName, rawDetails, StringComparison.OrdinalIgnoreCase)) {
                    largeImageText = $"{amInfo.StationName} - {amInfo.ShowName}";
                } else if (!string.IsNullOrWhiteSpace(amInfo.StationName)
                    && !string.Equals(amInfo.StationName, rawDetails, StringComparison.OrdinalIgnoreCase)) {
                    largeImageText = amInfo.StationName!;
                } else if (!string.IsNullOrWhiteSpace(amInfo.SongAlbum)
                    && !string.Equals(amInfo.SongAlbum, rawState, StringComparison.OrdinalIgnoreCase)) {
                    largeImageText = amInfo.SongAlbum;
                } else {
                    largeImageText = "";
                }
            }
        } else {
            largeImageText = "";
        }

        var details = TrimString(rawDetails);
        var state = TrimString(rawState);
        largeImageText = TrimString(largeImageText);

        if (details.Length > 0) {
            while (details.Length < 2) {
                details += "\u0000";
            }
        }
        if (state.Length > 0) {
            while (state.Length < 2) {
                state += "\u0000";
            }
        }
        if (largeImageText.Length > 0) {
            while (largeImageText.Length < 2) {
                largeImageText += "\u0000";
            }
        }

        if (ASCIIEncoding.Unicode.GetByteCount(state) > 128) {
            state = state.Substring(0, 60) + "...";
        }

        string largeImageKey = (showBigImage ? (amInfo.CoverArtUrl ?? amInfo.StationLogoUrl) : null) ?? "";
        string smallImageKey = (showSmallImage
            && !string.IsNullOrWhiteSpace(amInfo.StationLogoUrl)
            && !string.Equals(amInfo.StationLogoUrl, largeImageKey, StringComparison.OrdinalIgnoreCase))
            ? amInfo.StationLogoUrl!
            : "";
        string smallImageText = !string.IsNullOrEmpty(smallImageKey) ? TrimString(stationLabel) : "";
        if (smallImageText.Length > 0) {
            while (smallImageText.Length < 2) {
                smallImageText += "\u0000";
            }
        }

        var buttons = new List<Button>();
        if (!string.IsNullOrWhiteSpace(amInfo.SongUrl)) {
            buttons.Add(new Button() {
                Label = Localisation.DiscordButton_ListenOnBbcSounds,
                Url = amInfo.SongUrl
            });
        }

        DateTime? startUtc = null;
        DateTime? endUtc = null;
        if (!amInfo.IsPaused && amInfo.PlaybackStart != null) {
            if (amInfo.PlaybackEnd != null && amInfo.PlaybackEnd > amInfo.PlaybackStart) {
                startUtc = amInfo.PlaybackStart.Value;
                endUtc = amInfo.PlaybackEnd.Value;
            } else if (amInfo.IsLive) {
                startUtc = amInfo.PlaybackStart.Value;
            }
        }

        SendPresenceIfChanged(
            amInfo,
            details,
            state,
            largeImageKey,
            largeImageText,
            smallImageKey,
            smallImageText,
            statusDisplay,
            buttons,
            startUtc,
            endUtc);
    }

    private void SendPresenceIfChanged(
        AppleMusicInfo amInfo,
        string details,
        string state,
        string largeImageKey,
        string largeImageText,
        string smallImageKey,
        string smallImageText,
        StatusDisplayType statusDisplay,
        List<Button> buttons,
        DateTime? startUtc,
        DateTime? endUtc) {

        var snapshot = new PresenceSnapshot(
            ActiveClientId: activeClientID,
            WasConnected: isConnected,
            Details: details,
            State: state,
            LargeImageKey: largeImageKey,
            LargeImageText: largeImageText,
            SmallImageKey: smallImageKey,
            SmallImageText: smallImageText,
            StatusDisplay: statusDisplay,
            Button1Label: buttons.Count > 0 ? buttons[0].Label : null,
            Button1Url: buttons.Count > 0 ? buttons[0].Url : null,
            Button2Label: buttons.Count > 1 ? buttons[1].Label : null,
            Button2Url: buttons.Count > 1 ? buttons[1].Url : null,
            StartUtc: startUtc,
            EndUtc: endUtc);

        if (client != null && lastSentPresence != null && lastSentPresence.IsEquivalentTo(snapshot)) {
            return;
        }

        try {
            var rp = new RichPresence() {
                Details = details,
                State = state,
                Assets = new Assets() {
                    LargeImageKey = largeImageKey,
                    LargeImageText = largeImageText,
                    SmallImageKey = smallImageKey,
                    SmallImageText = smallImageText
                },
                Type = ActivityType.Listening,
                StatusDisplay = statusDisplay,
            };

            if (buttons.Count > 0) {
                rp.Buttons = buttons.ToArray();
            }

            if (startUtc != null) {
                if (endUtc != null && endUtc > startUtc) {
                    rp = rp.WithTimestamps(new Timestamps(startUtc.Value, endUtc.Value));
                } else {
                    rp = rp.WithTimestamps(new Timestamps(startUtc.Value));
                }
            }

            if (client == null) {
                logger?.Log($"Tried to set Discord RP, but no client");
            } else {
                client.SetPresence(rp);
                lastSentPresence = snapshot;
                // the IPC pipe can be down while the client keeps retrying, e.g. Discord
                // restarting, or the pipe dropping along with a dock change
                var what = isConnected ? "Set" : "Queued (not connected to Discord)";
                logger?.Log($"{what} Discord RP:\n{amInfo}");
            }
        } catch (Exception ex) {
            logger?.Log($"Couldn't set Discord RP:\n{ex}");
        }
    }

    public void Enable() {
        if (enabled) {
            return;
        }
        enabled = true;
        InitClient();
    }
    public void Disable() {
        if (!enabled) {
            return;
        }
        enabled = false;
        lastSentPresence = null;
        client?.ClearPresence();
        DeinitClient();
    }
    public void SetPreferredClient(DiscordClientType newClient) {
        if (preferredClient == newClient) {
            return;
        }
        preferredClient = newClient;

        if (enabled) {
            lastSentPresence = null;
            client?.ClearPresence();
            DeinitClient();
            InitClient();
        }
    }
    public void SetBbcSoundsClientId(string? newClientId) {
        var normalized = NormalizeClientId(newClientId);
        if (bbcSoundsClientID == normalized) {
            return;
        }
        bbcSoundsClientID = normalized;

        if (enabled && activeClientID != defaultClientID) {
            activeClientID = string.IsNullOrEmpty(bbcSoundsClientID) ? defaultClientID : bbcSoundsClientID;
            lastSentPresence = null;
            client?.ClearPresence();
            DeinitClient();
            InitClient();
        }
    }
    private void InitClient() {
        int pipe = -1;
        if (preferredClient != DiscordClientType.Auto) {
            var resolved = DiscordPipeFinder.FindPipeForClient(preferredClient, logger);
            if (resolved != null) {
                pipe = resolved.Value;
            }
        }
        client = new DiscordRpcClient(activeClientID, pipe: pipe, logger: logger);
        client.OnReady += (_, _) => {
            isConnected = true;
            lastSentPresence = null;
        };
        client.OnConnectionFailed += (_, _) => isConnected = false;
        client.OnClose += (_, _) => isConnected = false;
        client.Initialize();
    }
    private void DeinitClient() {
        isConnected = false;
        lastSentPresence = null;
        if (client != null) {
            client.Deinitialize();
            client.Dispose();
            client = null;
        }
    }
}
