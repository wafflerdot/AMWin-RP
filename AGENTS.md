# AGENTS.md

Guide for AI coding agents working on **AMWin-RP** (`AMWin-RichPresence`), a Windows desktop Discord Rich Presence client and Last.FM / ListenBrainz scrobbler for the Microsoft Store Apple Music app.

## Project Overview

- **Solution / Project:** `AMWin-RichPresence.sln` -> single WPF application `AMWin-RichPresence/AMWin-RichPresence.csproj`.
- **Target Platform:** `net10.0-windows10.0.26100.0` (Windows 11 24H2+), `<OutputType>WinExe</OutputType>`, `<UseWPF>true</UseWPF>`, `<Nullable>enable</Nullable>`.
- **Runtime Model:** Tray-only background WPF app (`ShutdownMode="OnExplicitShutdown"`, no `StartupUri` in `App.xaml`). System tray icon and context menu live in `TaskbarIconResources.xaml` / `Taskbar.cs`; double-clicking opens `SettingsWindow`.
- **Automated Tests:** None currently exist in the repository. Verification relies on building and manual testing against Microsoft Store `AppleMusic.exe` and Discord.

## Build, Run & Release

- **Build (requires .NET 10 SDK with Windows Desktop targeting):**
  ```powershell
  dotnet build AMWin-RichPresence.sln
  ```
- **Release Packaging:** `BuildReleases.ps1` runs `dotnet publish` for 4 publish profiles (`NoRuntime-arm64`, `NoRuntime-x64`, `WithRuntime-arm64`, `WithRuntime-x64`) and zips outputs under `AMWin-RichPresence/bin/Publish` using `<FileVersion>` from `AMWin-RichPresence.csproj`. Note that `*.pubxml` publish profiles are gitignored and must be supplied locally.
- **Versioning:** `<FileVersion>` in `AMWin-RichPresence.csproj` drives both `Constants.ProgramVersionBase` (via `FileVersionInfo.GetVersionInfo`) and release zip filenames. Non-`RELEASE` builds append `-dev` (`Constants.ProgramVersion`).
- **CLI Arguments:** `--open-settings-window` opens `SettingsWindow` on startup (used by `App.RestartApplication(openSettingsWindow: true)` after a language change).
- **Runtime Data & Logs:**
  - Logs: `%LOCALAPPDATA%\AMWin-RichPresence\yyyy-MM-dd.log` (max 10 files rotated on startup by `Logger`).
  - Lyrics cache: `%LOCALAPPDATA%\AMWin-RichPresence\LyricCache\<Artist> - <Title>.json`.
  - User settings: `System.Configuration.ApplicationSettingsBase` (`Properties.Settings.Default`).
  - Last.FM password: Windows Credential Manager under target `"Last FM Password"` (`Constants.LastFMCredentialTargetName`).
  - Run on startup: WSH COM shortcut at `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\AMWin-RP.lnk`.

## Architecture & Data Flow

`App` (`App.xaml.cs`) is the composition root initialized in the `App()` constructor:

1. Applies UI language (`ApplyLanguagePreference()`), initializes `Logger`, auto-detects `AppleMusicRegion` from `RegionInfo.CurrentRegion` if unset, and optionally checks GitHub Releases (`CheckForUpdates()`).
2. Creates `AppleMusicDiscordClient` (initially disabled), `AppleMusicLastFmScrobbler`, `AppleMusicListenBrainzScrobbler`, and `AppleMusicClientScraper`.
3. `AppleMusicClientScraper` runs a `System.Timers.Timer` every `Constants.RefreshPeriod` (5s):
   - Scrapes `AppleMusic.exe` via UI Automation (`FlaUI.UIA3`), falling back to Win32 `EnumWindows` when windows drop out of the UIA desktop tree.
   - Builds/updates `AppleMusicInfo`, then runs `DoWebScrapes(...)` bounded by `Task.WhenAny(..., Task.Delay(2000))` to fetch duration, cover art, artist list, song/artist URLs (`AppleMusicWebScraper`), and synced lyrics (`LRCLibClient`).
   - Invokes the `RefreshHandler` callback in `App` with `AppleMusicInfo?`.
4. `App`'s callback checks `newInfo != null && (ShowRPWhenMusicPaused || !newInfo.IsPaused)`:
   - If true: updates `AppleMusicDiscordClient` (when `EnableDiscordRP` is true) and calls `Scrobbleit(newInfo)` on enabled scrobblers.
   - Otherwise: disables `AppleMusicDiscordClient`.
5. `SettingsWindow` mutates `Properties.Settings.Default`, calls `SaveSettings()`, and notifies live services via `((App)Application.Current).Update*(...)`.

## Codebase Map

All application files live in `AMWin-RichPresence/`:

| File | Responsibility |
| --- | --- |
| `App.xaml` / `App.xaml.cs` | App lifecycle, Fluent/WPF-UI theme dictionaries, language switching, update check, wiring scraper -> Discord & scrobblers. |
| `AppleMusicClientScraper.cs` | UIA3 scraping of `AppleMusic.exe` (main window & Mini Player), `AppleMusicInfo` model, em-dash / classical composer parsing, play/pause detection, 2s-capped web enrichment, `Win32.GetTopLevelWindows` P/Invoke. |
| `AppleMusicWebScraper.cs` | Scrapes `music.apple.com/{region}/search` and album pages (`HtmlAgilityPack`) plus Last.FM JSON API (`album.getinfo`, `track.getinfo`) for artwork (upscaled to `1024x1024bb.jpg`), duration, artists, and Apple Music URLs. |
| `AppleMusicDiscordClient.cs` | Wraps `DiscordRpcClient` (`ActivityType.Listening`); handles status display mode, 1-char padding, length trimming, lyrics/album tooltip, URL buttons, timestamps, and client reconnection. |
| `DiscordPipeFinder.cs` | `DiscordClientType` enum (`Auto`, `Stable`, `PTB`, `Canary`); maps `\\.\pipe\discord-ipc-*` to process name via Win32 `GetNamedPipeServerProcessId`. |
| `AppleMusicScrobbler.cs` | Base `AppleMusicScrobbler<C>` + `AppleMusicLastFmScrobbler` + `AppleMusicListenBrainzScrobbler`; `AlbumCleaner` (strips ` - Single` / ` - EP`) and `SongCleaner` (strips ` (Mixed)` / `[Mixed]` variants). Real-time only (no offline queue). |
| `LRCLibClient.cs` | Fetches synced LRC lyrics from `https://lrclib.net/api/search` (±5s duration filter, primary-artist fallback), caches JSON under `LyricCache/`, resolves current lyric line. |
| `SettingsWindow.xaml(.cs)` | WPF-UI `FluentWindow` with left `NavigationView` scrolling a single `ScrollViewer` across General / Discord RP / Scrobbling sections; manages startup shortcut, Credential Manager, and lyric cache actions. |
| `TaskbarIconResources.xaml` / `Taskbar.cs` | `Hardcodet.Wpf.TaskbarNotification` tray icon and context menu (Settings, Exit). |
| `Constants.cs` | Shared `static readonly HttpClient`, Discord client ID & asset keys, polling/retry constants, valid Apple Music regions, paths, version strings. |
| `Logger.cs` | Implements `DiscordRPC.Logging.ILogger`; deduplicates consecutive identical messages and logs to `%LOCALAPPDATA%\AMWin-RichPresence\yyyy-MM-dd.log`. |
| `Properties/Settings.settings` & `Settings.Designer.cs` & `App.config` | Strongly-typed user settings definition and defaults. |
| `Properties/Localisation*.resx` & `Localisation.Designer.cs` | UI strings: default English (`Localisation.resx`, 91 keys) + 7 satellite cultures (`de`, `es`, `es-MX`, `ja`, `ko`, `ru`, `tr`). |

## Key Dependencies

- `FlaUI.UIA3` (`5.0.0`) — UI Automation tree inspection of `AppleMusic.exe`.
- `DiscordRichPresence` (`1.6.1.70`) — Discord IPC Rich Presence client.
- `HtmlAgilityPack` (`1.12.4`) — HTML parsing for `music.apple.com` search and album pages.
- `Inflatable.Lastfm` (`1.2.0`) — Last.FM authentication, now-playing, and `MemoryScrobbler`.
- `MetaBrainz.ListenBrainz` (`4.0.0`) — ListenBrainz token validation, now-playing, and single-listen submission.
- `Meziantou.Framework.Win32.CredentialManager` (`1.7.11`) — Secure storage of Last.FM password.
- `Hardcodet.NotifyIcon.Wpf` (`2.0.1`) — System tray icon.
- `WPF-UI` (`4.2.0`) — Fluent window, navigation view, cards, toggle switches, and `Wpf.Ui.Controls.MessageBox`.

## Coding Conventions

- **Namespaces:** Root namespace is `AMWin_RichPresence` (underscore), while the project/assembly/exe name is `AMWin-RichPresence` (hyphen). Note that `AppleMusicDiscordClient.cs` is declared in the **global namespace** (no `namespace` block).
- **Formatting:** K&R braces (opening `{` on the same line), 4-space indentation, explicit `internal` access modifiers on non-public classes, nullable reference types enabled.
- **HTTP:** Reuse `Constants.HttpClient`; do not allocate `new HttpClient()` per request or mutate `DefaultRequestHeaders` unsafely across calls.
- **Dialogs & UI:** Use `Wpf.Ui.Controls.MessageBox` (aliased as `MessageBox`) rather than `System.Windows.MessageBox`. Marshal any UI call made from scraper/update background tasks onto `Application.Current.Dispatcher`.
- **Secrets:** Never log or commit Last.FM credentials or ListenBrainz tokens. Keep `.idea/` and `*.pubxml` untracked.

## Settings & Localization Workflows

- **Adding a user setting:** Update **all three** files to keep defaults in sync:
  1. `AMWin-RichPresence/Properties/Settings.settings`
  2. `AMWin-RichPresence/Properties/Settings.Designer.cs`
  3. `AMWin-RichPresence/App.config`
- **Adding localized strings:**
  - Add the key to `Properties/Localisation.resx` (and satellite `.resx` files where translations are available).
  - XAML `{x:Static properties:Localisation.Key}` requires a matching generated static property in `Properties/Localisation.Designer.cs`. If `Designer.cs` is not regenerated, code-behind uses `SettingsWindow.GetLocalisedString(key, fallback)` (`Localisation.ResourceManager.GetString`).
- **Index-coupled ComboBoxes:** Do not reorder `ComboBoxItem` entries in `SettingsWindow.xaml` without updating the backing enums:
  - `ComboBox_RPDisplayChoice` -> `AppleMusicDiscordClient.RPStatusDisplayOptions` (`Artist = 0`, `AppleMusic = 1`, `SongName = 2`).
  - `ComboBox_DiscordClient` -> `DiscordClientType` (`Auto = 0`, `Stable = 1`, `PTB = 2`, `Canary = 3`).

## Critical Invariants & Pitfalls

### UI Automation & Apple Music Scraping (`AppleMusicClientScraper.cs`)
- **Fresh `UIA3Automation` per tick:** `GetAppleMusicInfo()` intentionally creates `using var automation = new UIA3Automation()` on every scrape. Reusing a long-lived instance causes `COMException 0x80040201` after Apple Music rebuilds its UI tree.
- **Resilient element reads:** Wrap UIA property/descendant lookups in `Try(...)` so a single stale window cannot abort scraping.
- **Display-change fallback:** Keep `Win32.GetTopLevelWindows(processIds)` + `automation.FromHandle(hWnd)` fallback; docking/undocking or sleep/wake can drop Apple Music windows from the UIA desktop tree while they remain enumerable via `EnumWindows`.
- **Virtual Desktops:** UIA cannot inspect Apple Music if it runs on a different Windows Virtual Desktop than AMWin-RP.
- **Mini Player preference:** Mini Player (`window.Name?.Replace(" ", "") == "MiniPlayer"`, descendant class `InputSiteWindowClass`) is preferred over the main window (`AutomationId == "TransportBar"` -> `LCD`) because timestamps (`CurrentTime` / `Duration`) are always visible. Mini Player duplicates scrolling text by powers of two when hovered (`DeduplicatedString` halves it).
- **Metadata delimiters & classical format:** Apple Music separates artist and album with em-dash `" \u2014 "` (not `-`). Classical tracks use `"By <Composer> \u2014 <Performer> \u2014 <Album>"` (`ComposerPerformerRegex`); `AppleMusicWebScraper` intentionally receives `songPerformer ?? songArtist` for lookup accuracy.
- **Play/Pause detection:** Uses `TransportControl_PlayPauseStop.Name == "Play"/"Pause"` for English UI, falling back to comparing `Scrubber`/`LCDScrubber` `RangeValue` progress across 5s ticks for non-English UI.

### Threading, Web Scraping, Discord & Scrobbling
- **Background timer callbacks:** `AppleMusicClientScraper.Refresh` and `AppleMusicScrobbler.Scrobbleit` are `async void` invoked from `System.Timers.Timer` on thread-pool threads. Watch for re-entrancy and unsynchronized shared state (`currentSong`, `webReqFails`, `Logger.lastMsg`, `scrobbleInProgress`).
- **Web scraper fragility:** `AppleMusicWebScraper` relies on `music.apple.com` DOM classes and `data-testid` attributes (`desktop-search-page`, `shelf-grid__list--grid-type-TrackLockupsShelf`, `track-lockup-title`, `track-lockup-subtitle`, `click-action`, `grid--top-results`). `GetURL` replaces `&` with spaces and HTML-encodes the URL. A fresh `AppleMusicWebScraper` is created each tick, while `AppleMusicInfo` caches resolved fields on `currentSong` and abandons each failing lookup after `Constants.NumFailedSearchesBeforeAbandon` (5) attempts.
- **Discord RPC limits:** Discord rejects strings shorter than 2 chars (1-char song/album/artist names are padded with `\u0000`) and enforces 128-byte field limits. `DiscordPipeFinder` only inspects existing `\\.\pipe\discord-ipc-*` pipes and falls back to auto (`-1`) if the selected client isn't running.
- **Scrobbling thresholds:** Tracks with `SongDuration >= 30` scrobble once `elapsedSeconds >= SongDuration / 2` or `elapsedSeconds >= ScrobbleMaxWait` (default `240`s); unknown or `< 30`s durations fall back to `elapsedSeconds > Constants.LastFMTimeBeforeScrobbling` (`20`s). `IsRepeating` resets `hasScrobbled` when progress wraps near `1.5 * RefreshPeriod` (7.5s).

### Known Pre-Existing Quirks (Watch Out When Touching Nearby Code)
- `App.NormalizeLanguageCode` (`App.xaml.cs`) calls `.ToLowerInvariant()` then matches `"es-MX"`, so `es-MX` currently falls through to `""` (system default).
- `App.config` omits `Language` and `DiscordClientPreference` (both exist in `Settings.settings` and `Settings.Designer.cs`); `RPSubtitleChoice` is an unused legacy setting still present in all three files.
- `Localisation.Designer.cs` is missing generated properties for `Settings_Discord_ClientChoice*` (those are currently read via `GetLocalisedString` in `SettingsWindow.xaml.cs`).
- In `SettingsWindow.xaml(.cs)`, `CheckBox_ScrobblePreferAppleMusicWebDuration` hooks `Checked` instead of `Click` (unchecking doesn't immediately call `SaveSettings()`), and `SaveListenBrainzCreds_Click` omits `SaveSettings()`.
- In `App.xaml.cs`, when `ShowRPWhenMusicPaused` is enabled, `Scrobbleit(newInfo)` is still invoked even while `newInfo.IsPaused` is `true`.
- In `AppleMusicDiscordClient.cs`, `TrimString(string str, uint maxLength = 127)` ignores `maxLength` and checks the `maxStringLength` field, and artist byte-length checking uses `ASCIIEncoding.Unicode.GetByteCount` (UTF-16LE, not UTF-8).

## Verification Checklist

Before wrapping up changes:
1. Build `AMWin-RichPresence.sln` (`dotnet build AMWin-RichPresence.sln`) with zero errors (requires .NET 10 SDK).
2. If settings changed, verify `Settings.settings`, `Settings.Designer.cs`, and `App.config` are all aligned.
3. If UI/strings changed, verify `Localisation.resx` keys match `Localisation.Designer.cs` (for `{x:Static}` bindings) or `GetLocalisedString` calls, and confirm ComboBox item order matches its enum.
4. For runtime changes, test manually against Microsoft Store Apple Music (both main window and Mini Player) and Discord, checking `%LOCALAPPDATA%\AMWin-RichPresence\yyyy-MM-dd.log` for exceptions.
