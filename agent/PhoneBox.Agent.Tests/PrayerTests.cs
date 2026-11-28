using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public class PrayerTests
{
    private static (ConfigStore Store, string Dir) MakeConfig(string json)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"phonebox-prayer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, json);
        return (new ConfigStore(path), dir);
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    [Fact]
    public void CatalogCoversMalaysiaJakimZonesAndGlobalPlaces()
    {
        Assert.True(PrayerCatalog.MalaysiaZones.Count >= 59);
        var kl = PrayerCatalog.FindMalaysiaZone("wly01");
        Assert.NotNull(kl);
        Assert.Equal("W.P. Kuala Lumpur", kl.Region);
        Assert.Contains("Kuala Lumpur", kl.Name);

        var selangor = PrayerCatalog.FindMalaysiaZone("SGR01");
        Assert.NotNull(selangor);
        Assert.Equal("Selangor", selangor.Region);

        var mecca = PrayerCatalog.FindGlobalPlace("Saudi Arabia", "Mecca");
        Assert.NotNull(mecca);
        Assert.Equal(4, mecca.Method);
    }

    [Fact]
    public void BuiltInAudioSynthesizesValidWavFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"phonebox-prayer-wav-{Guid.NewGuid():N}");
        try
        {
            var audio = new PrayerAudio(dir);
            var path = audio.EnsureBuiltInWav();
            Assert.True(File.Exists(path));
            var bytes = File.ReadAllBytes(path);
            Assert.True(bytes.Length > 100_000); // ~16s of 44.1kHz 16-bit PCM
            Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(bytes, 8, 4));

            // Missing custom file gracefully falls back to the built-in WAV
            Assert.Equal(path, audio.ResolveAudioPath(Path.Combine(dir, "does-not-exist.mp3")));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void ParsesEsolatWaktuSolatAlAdhanAndOfflineFallback()
    {
        var zone = PrayerCatalog.FindMalaysiaZone("WLY01")!;
        var date = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.FromHours(8));

        var esolat = """
        {
          "prayerTime": [{
            "hijri": "1448-06-18",
            "fajr": "05:48:00",
            "syuruk": "07:03:00",
            "dhuhr": "13:06:00",
            "asr": "16:28:00",
            "maghrib": "19:04:00",
            "isha": "20:18:00"
          }]
        }
        """;
        Assert.True(PrayerMonitor.TryParseEsolat(esolat, zone, date, out var s1));
        Assert.Equal("JAKIM e-Solat", s1.Source);
        Assert.Equal("19:04", s1.Prayers.First(p => p.Name == "Maghrib").Time);

        var aladhan = """
        {
          "data": {
            "timings": {
              "Fajr": "05:15 (+03)",
              "Sunrise": "06:36 (+03)",
              "Dhuhr": "12:12 (+03)",
              "Asr": "15:24 (+03)",
              "Maghrib": "17:42 (+03)",
              "Isha": "19:12 (+03)"
            },
            "date": { "hijri": { "day": "18", "month": { "en": "Jumada al-Akhirah" }, "year": "1448" } }
          }
        }
        """;
        Assert.True(PrayerMonitor.TryParseAlAdhan(aladhan, "global", "Saudi Arabia", "Mecca", "Mecca, Saudi Arabia", date, out var s2));
        Assert.Equal("AlAdhan", s2.Source);
        Assert.Equal("17:42", s2.Prayers.First(p => p.Name == "Maghrib").Time);
        Assert.Contains("1448", s2.Hijri);

        var offline = PrayerMonitor.CalculateSolarTimes(date, zone.Lat, zone.Lon, 20.0, 18.0);
        Assert.True(string.CompareOrdinal(offline.Fajr, offline.Sunrise) < 0);
        Assert.True(string.CompareOrdinal(offline.Sunrise, offline.Dhuhr) < 0);
        Assert.True(string.CompareOrdinal(offline.Dhuhr, offline.Asr) < 0);
        Assert.True(string.CompareOrdinal(offline.Asr, offline.Maghrib) < 0);
        Assert.True(string.CompareOrdinal(offline.Maghrib, offline.Isha) < 0);
    }

    [Fact]
    public async Task PlaysFullPrayerSoundThenLocksPcForTenMinutes()
    {
        var (cfg, dir) = MakeConfig("""
        {
          "pages": [{
            "id": "home",
            "title": "Home",
            "enabled": true,
            "widgets": [{
              "id": "prayer-1",
              "type": "prayer",
              "options": {
                "mode": "malaysia",
                "region": "W.P. Kuala Lumpur",
                "place": "WLY01",
                "soundEnabled": true,
                "soundVolume": 90,
                "lockPc": true,
                "lockMinutes": 10
              }
            }]
          }]
        }
        """);

        try
        {
            var audio = new PrayerAudio(dir);
            var soundStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseSound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var playedCount = 0;
            audio.TestPlayAsync = async (_, _, _) =>
            {
                Interlocked.Increment(ref playedCount);
                soundStarted.TrySetResult();
                await releaseSound.Task;
            };

            var now = new DateTimeOffset(2026, 11, 28, 19, 4, 5, TimeSpan.FromHours(8));
            var lockCalls = 0;
            var overlayStarts = 0;
            using var prayerLock = new PrayerLock(dir)
            {
                ClockUtcMs = () => now.ToUnixTimeMilliseconds(),
                TestLockOs = () => Interlocked.Increment(ref lockCalls),
                TestOverlayStart = (_, _) => Interlocked.Increment(ref overlayStarts),
                TestOverlayStop = () => { },
            };

            var push = new PushStore(NullLogger<PushStore>.Instance);
            var monitor = new PrayerMonitor(cfg, push, audio, prayerLock, NullLogger<PrayerMonitor>.Instance)
            {
                Now = () => now,
                TestFetchJsonAsync = (_, _) => Task.FromResult<string?>("""
                {
                  "prayerTime": [{
                    "fajr": "05:48:00",
                    "syuruk": "07:03:00",
                    "dhuhr": "13:06:00",
                    "asr": "16:28:00",
                    "maghrib": "19:04:00",
                    "isha": "20:18:00"
                  }]
                }
                """),
            };

            // Trigger at Maghrib (19:04:05)
            await monitor.TickAsync(CancellationToken.None);
            await soundStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // While sound is still playing, PC must NOT be locked yet!
            Assert.Equal(1, playedCount);
            Assert.False(prayerLock.IsLocked);
            Assert.Equal(0, lockCalls);

            // Finish full sound playback -> PC must lock immediately for 10 minutes (600s)
            releaseSound.TrySetResult();
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!prayerLock.IsLocked && DateTime.UtcNow < deadline) await Task.Delay(20);

            Assert.True(prayerLock.IsLocked);
            Assert.Equal(1, lockCalls);
            Assert.Equal(1, overlayStarts);
            var snap = prayerLock.Snapshot();
            Assert.Equal("Maghrib", snap.Prayer);
            Assert.Equal(600, snap.TotalSec);
            Assert.InRange(snap.RemainingSec, 595, 600);

            // Unlock attempt before 10 minutes expires must immediately re-lock
            prayerLock.HandleSessionUnlocked();
            Assert.Equal(2, lockCalls);

            // Restarting the agent mid-lock must restore the active lock from disk
            using var resumedLock = new PrayerLock(dir)
            {
                ClockUtcMs = () => now.AddMinutes(4).ToUnixTimeMilliseconds(),
                TestLockOs = () => Interlocked.Increment(ref lockCalls),
                TestOverlayStart = (_, _) => Interlocked.Increment(ref overlayStarts),
                TestOverlayStop = () => { },
            };
            resumedLock.ResumeIfActive();
            Assert.True(resumedLock.IsLocked);
            Assert.InRange(resumedLock.Snapshot().RemainingSec, 355, 365);

            // Advancing clock past 10 minutes unlocks cleanly
            now = now.AddMinutes(10).AddSeconds(2);
            Assert.False(prayerLock.IsLocked);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void PrayerLocationEditUpdatesRegionPlaceWithoutTouchingLockOptions()
    {
        var (cfg, dir) = MakeConfig("""
        {
          "pages": [{
            "id": "home",
            "title": "Home",
            "enabled": true,
            "widgets": [{
              "id": "pr",
              "type": "prayer",
              "options": {
                "mode": "malaysia",
                "region": "W.P. Kuala Lumpur",
                "place": "WLY01",
                "soundFile": "C:\\adhan.mp3",
                "lockPc": true,
                "lockMinutes": 10
              }
            }]
          }]
        }
        """);

        try
        {
            var r1 = PrayerLocationEdit.Apply(cfg, "home", "pr", "malaysia", "ignored", "SGR01");
            Assert.Equal(200, r1.Status);
            var w = cfg.Get().Pages.First(p => p.Id == "home").Widgets!.First(x => x.Id == "pr");
            Assert.Equal("malaysia", w.Str("mode"));
            Assert.Equal("Selangor", w.Str("region"));
            Assert.Equal("SGR01", w.Str("place"));
            // Security: lock and sound file options remain untouched
            Assert.Equal("C:\\adhan.mp3", w.Str("soundFile"));
            Assert.True(w.Bool("lockPc"));
            Assert.Equal(10, w.Int("lockMinutes"));

            // Global mode works
            var r2 = PrayerLocationEdit.Apply(cfg, "home", "pr", "global", "Turkey", "Istanbul", "13");
            Assert.Equal(200, r2.Status);
            w = cfg.Get().Pages.First(p => p.Id == "home").Widgets!.First(x => x.Id == "pr");
            Assert.Equal("global", w.Str("mode"));
            Assert.Equal("Turkey", w.Str("region"));
            Assert.Equal("Istanbul", w.Str("place"));
            Assert.Equal("13", w.Str("method"));

            // Invalid Malaysia zone refused
            Assert.Equal(400, PrayerLocationEdit.Apply(cfg, "home", "pr", "malaysia", "Selangor", "INVALID99").Status);
            // Stale version conflict
            Assert.Equal(409, PrayerLocationEdit.Apply(cfg, "home", "pr", "malaysia", "Selangor", "SGR01", null, expectedVersion: -1).Status);
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void PrayerLocationEditWorksForSmartStackCardWithoutExplicitId()
    {
        var (cfg, dir) = MakeConfig("""
        {
          "pages": [{
            "id": "home",
            "title": "Home",
            "enabled": true,
            "widgets": [{
              "id": "stack-1",
              "type": "stack",
              "options": {
                "widgets": [
                  { "type": "clock", "enabled": true },
                  { "type": "prayer", "enabled": true, "options": { "mode": "malaysia", "place": "WLY01", "lockMinutes": 10 } }
                ]
              }
            }]
          }]
        }
        """);

        try
        {
            var r = PrayerLocationEdit.Apply(cfg, "home", "stack-1:card-1", "malaysia", "Johor", "JHR02");
            Assert.Equal(200, r.Status);
            var stack = cfg.Get().Pages.First(p => p.Id == "home").Widgets!.First(x => x.Id == "stack-1");
            var prayerCard = StackWidgets.Children(stack).First(c => c.Type == "prayer");
            Assert.Equal("JHR02", prayerCard.Options!["place"].GetString());
            Assert.Equal("Johor", prayerCard.Options!["region"].GetString());
            Assert.Equal(10, prayerCard.Options!["lockMinutes"].GetInt32());
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void SecurityRulesAllowPrayerApiAndStripSoundFileFromPublicConfig()
    {
        Assert.True(Lan.AllowedOverLan(new PathString("/api/prayer")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/prayer/places")));
        Assert.False(Lan.AllowedOverLan(new PathString("/api/prayer/test-sound")));
        Assert.False(Lan.AllowedOverLan(new PathString("/api/prayer/stop-test-sound")));

        var w = new WidgetConfig
        {
            Id = "pr",
            Type = "prayer",
            Options = new Dictionary<string, JsonElement>
            {
                ["mode"] = JsonSerializer.SerializeToElement("malaysia"),
                ["place"] = JsonSerializer.SerializeToElement("WLY01"),
                ["soundFile"] = JsonSerializer.SerializeToElement("C:\\secret\\adhan.mp3"),
                ["lockMinutes"] = JsonSerializer.SerializeToElement(10),
            },
        };
        var pub = StackWidgets.PublicOptions(w);
        Assert.NotNull(pub);
        Assert.False(pub.ContainsKey("soundFile"));
        Assert.True(pub.ContainsKey("place"));
        Assert.True(pub.ContainsKey("lockMinutes"));
    }
}
