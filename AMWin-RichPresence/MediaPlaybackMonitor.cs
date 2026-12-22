using System;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using Timer = System.Timers.Timer;

namespace AMWin_RichPresence {
    internal class MediaPlaybackMonitor : IDisposable {
        private readonly AppleMusicClientScraper amScraper;
        private readonly BbcSoundsScraper bbcScraper;
        private readonly AppleMusicClientScraper.RefreshHandler refreshHandler;
        private readonly Logger? logger;
        private readonly Timer timer;
        private readonly SemaphoreSlim pollLock = new(1, 1);

        private AppleMusicInfo? lastAppleMusicInfo;
        private AppleMusicInfo? lastBbcInfo;
        private DateTime lastAppleMusicActiveUtc = DateTime.MinValue;
        private DateTime lastBbcActiveUtc = DateTime.MinValue;
        private MediaSourceType? lastSelectedSource;

        public bool EnableBbcSounds { get; set; }

        public MediaPlaybackMonitor(
            AppleMusicClientScraper amScraper,
            BbcSoundsScraper bbcScraper,
            int refreshPeriodInSec,
            bool enableBbcSounds,
            AppleMusicClientScraper.RefreshHandler refreshHandler,
            Logger? logger = null) {
            this.amScraper = amScraper;
            this.bbcScraper = bbcScraper;
            this.EnableBbcSounds = enableBbcSounds;
            this.refreshHandler = refreshHandler;
            this.logger = logger;

            timer = new Timer(refreshPeriodInSec * 1000);
            timer.Elapsed += OnTimerElapsed;
            _ = PollAsync();
            timer.Start();
        }

        private void OnTimerElapsed(object? source, ElapsedEventArgs e) {
            _ = PollAsync();
        }

        public void TriggerRefresh() {
            _ = PollAsync();
        }

        private async Task PollAsync() {
            if (!await pollLock.WaitAsync(0)) {
                return;
            }

            try {
                var amInfo = await amScraper.ScrapeOnceAsync();
                var bbcInfo = EnableBbcSounds ? await bbcScraper.ScrapeOnceAsync() : null;

                var now = DateTime.UtcNow;
                if (amInfo != null && (amInfo != lastAppleMusicInfo || (lastAppleMusicInfo?.IsPaused != false && !amInfo.IsPaused))) {
                    lastAppleMusicActiveUtc = now;
                }
                if (bbcInfo != null && (bbcInfo != lastBbcInfo || (lastBbcInfo?.IsPaused != false && !bbcInfo.IsPaused))) {
                    lastBbcActiveUtc = now;
                }

                lastAppleMusicInfo = amInfo;
                lastBbcInfo = bbcInfo;

                var selected = SelectActiveSource(amInfo, bbcInfo);
                lastSelectedSource = selected?.Source;
                refreshHandler(selected);
            } catch (Exception ex) {
                logger?.Log($"[MediaPlaybackMonitor] Poll failed: {ex}");
            } finally {
                pollLock.Release();
            }
        }

        private AppleMusicInfo? SelectActiveSource(AppleMusicInfo? amInfo, AppleMusicInfo? bbcInfo) {
            if (amInfo == null) {
                return bbcInfo;
            }
            if (bbcInfo == null) {
                return amInfo;
            }

            bool amPlaying = !amInfo.IsPaused;
            bool bbcPlaying = !bbcInfo.IsPaused;

            if (amPlaying && !bbcPlaying) {
                return amInfo;
            }
            if (bbcPlaying && !amPlaying) {
                return bbcInfo;
            }
            if (amPlaying && bbcPlaying) {
                return lastBbcActiveUtc > lastAppleMusicActiveUtc ? bbcInfo : amInfo;
            }

            // Both paused: keep last selected source to avoid RP flickering
            if (lastSelectedSource == MediaSourceType.BbcSounds) {
                return bbcInfo;
            }
            return amInfo;
        }

        public void Dispose() {
            timer.Elapsed -= OnTimerElapsed;
            timer.Stop();
            timer.Dispose();
        }
    }
}
