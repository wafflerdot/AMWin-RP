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

    public RPStatusDisplayOptions statusDisplayOptions;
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

    public AppleMusicDiscordClient(
        string discordClientID,
        bool enabled = true,
        RPStatusDisplayOptions statusDisplayOptions = RPStatusDisplayOptions.Artist,
        Logger? logger = null,
        DiscordClientType preferredClient = DiscordClientType.Auto,
        string? bbcSoundsClientID = null
    ) {
        this.defaultClientID = discordClientID;
        this.bbcSoundsClientID = NormalizeClientId(bbcSoundsClientID);
        this.activeClientID = this.defaultClientID;
        this.enabled = enabled;
        this.statusDisplayOptions = statusDisplayOptions;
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

        try {
            var rp = new RichPresence() {
                Details = songName,
                State = songArtist,
                Assets = new Assets() {
                    LargeImageKey = (showBigImage ? amInfo.CoverArtUrl : null) ?? Constants.DiscordAppleMusicImageKey ?? "",
                    LargeImageText = songLyrics ?? (showAlbumTitle ? songAlbum : ""),
                    SmallImageKey = "",
                    SmallImageText = ""
                },
                Type = ActivityType.Listening,
                StatusDisplay = statusDisplay,
            };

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

            if (buttons.Count > 0) {
                rp.Buttons = buttons.ToArray();
            }

            if (amInfo.IsPaused) {
                rp.Assets.SmallImageKey = Constants.DiscordAppleMusicPauseImageKey ?? "";
            } else if (showSmallImage) {
                rp.Assets.SmallImageKey = ((!showBigImage || amInfo.CoverArtUrl == null) ? Constants.DiscordAppleMusicPlayImageKey : Constants.DiscordAppleMusicImageKey) ?? "";
            }

            // add timestamps, if they're there
            if (!amInfo.IsPaused && amInfo.PlaybackStart != null && amInfo.PlaybackEnd != null) {
                rp = rp.WithTimestamps(new Timestamps((DateTime)amInfo.PlaybackStart, (DateTime)amInfo.PlaybackEnd));
            }

            if (client == null) {
                logger?.Log($"Tried to set Discord RP, but no client");
            } else {
                client.SetPresence(rp);
                // the IPC pipe can be down while the client keeps retrying, e.g. Discord
                // restarting, or the pipe dropping along with a dock change
                var what = isConnected ? "Set" : "Queued (not connected to Discord)";
                logger?.Log($"{what} Discord RP:\n{amInfo}");
            }

            } catch (Exception ex) {
                logger?.Log($"Couldn't set Discord RP:\n{ex}");
            }

    }
    private void SetBbcSoundsPresence(AppleMusicInfo amInfo, bool showSmallImage, bool showBigImage, bool showAlbumTitle, bool hasCustomBbcClientId) {
        string stationLabel = !string.IsNullOrWhiteSpace(amInfo.StationName) ? amInfo.StationName! : "BBC Sounds";
        bool useStationStatusFallback = statusDisplayOptions == RPStatusDisplayOptions.AppleMusic && !hasCustomBbcClientId;

        string rawDetails;
        string rawState;
        StatusDisplayType statusDisplay;

        if (useStationStatusFallback) {
            statusDisplay = StatusDisplayType.State;
            rawDetails = amInfo.IsMusicTrack && !string.IsNullOrWhiteSpace(amInfo.SongArtist)
                ? $"{amInfo.SongName} \u2014 {amInfo.SongArtist}"
                : (!string.IsNullOrWhiteSpace(amInfo.ShowName) ? amInfo.ShowName! : amInfo.SongName);
            rawState = stationLabel;
        } else {
            rawDetails = amInfo.SongName;
            rawState = amInfo.SongArtist;
            statusDisplay = statusDisplayOptions switch {
                RPStatusDisplayOptions.Artist => StatusDisplayType.State,
                RPStatusDisplayOptions.AppleMusic => StatusDisplayType.Name,
                _ => StatusDisplayType.Details
            };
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
            if (!string.IsNullOrWhiteSpace(amInfo.StationName)
                && !string.IsNullOrWhiteSpace(amInfo.ShowName)
                && !string.Equals(amInfo.ShowName, rawDetails, StringComparison.OrdinalIgnoreCase)) {
                largeImageText = $"{amInfo.StationName} \u2014 {amInfo.ShowName}";
            } else if (!string.IsNullOrWhiteSpace(amInfo.StationName)
                && !string.Equals(amInfo.StationName, rawState, StringComparison.OrdinalIgnoreCase)) {
                largeImageText = amInfo.StationName!;
            } else {
                largeImageText = amInfo.SongAlbum;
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

            if (!string.IsNullOrWhiteSpace(amInfo.SongUrl)) {
                rp.Buttons = [
                    new Button() {
                        Label = Localisation.DiscordButton_ListenOnBbcSounds,
                        Url = amInfo.SongUrl
                    }
                ];
            }

            if (!amInfo.IsPaused && amInfo.PlaybackStart != null) {
                if (amInfo.PlaybackEnd != null && amInfo.PlaybackEnd > amInfo.PlaybackStart) {
                    rp = rp.WithTimestamps(new Timestamps(amInfo.PlaybackStart.Value, amInfo.PlaybackEnd.Value));
                } else if (amInfo.IsLive) {
                    rp = rp.WithTimestamps(new Timestamps(amInfo.PlaybackStart.Value));
                }
            }

            if (client == null) {
                logger?.Log($"Tried to set Discord RP, but no client");
            } else {
                client.SetPresence(rp);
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
        client?.ClearPresence();
        DeinitClient();
    }
    public void SetPreferredClient(DiscordClientType newClient) {
        if (preferredClient == newClient) {
            return;
        }
        preferredClient = newClient;

        if (enabled) {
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
        client.OnReady += (_, _) => isConnected = true;
        client.OnConnectionFailed += (_, _) => isConnected = false;
        client.OnClose += (_, _) => isConnected = false;
        client.Initialize();
    }
    private void DeinitClient() {
        isConnected = false;
        if (client != null) {
            client.Deinitialize();
            client.Dispose();
            client = null;
        }
    }
}
