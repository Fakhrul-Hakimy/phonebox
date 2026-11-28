using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Fetches/caches daily prayer times (Malaysia JAKIM zones + Global Country/City + offline astronomical fallback),
/// plays the full prayer sound when a prayer time arrives, and activates the enforced PC lock once playback finishes.
/// </summary>
public sealed class PrayerMonitor : BackgroundService
{
    private static readonly string[] ObligatoryOrder = ["Fajr", "Dhuhr", "Asr", "Maghrib", "Isha"];
    private static readonly TimeSpan TriggerWindow = TimeSpan.FromSeconds(90);

    private readonly ConfigStore _cfg;
    private readonly PushStore _push;
    private readonly PrayerAudio _audio;
    private readonly PrayerLock _lock;
    private readonly ILogger<PrayerMonitor> _log;
    private readonly HttpClient _http;
    private readonly string _triggeredPath;

    private readonly ConcurrentDictionary<string, CachedDay> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _triggered = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _stateGate = new();
    private string? _playingPrayer;
    private long? _playingStartedUtcMs;
    private int _sequenceRunning;

    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;
    internal Func<string, CancellationToken, Task<string?>>? TestFetchJsonAsync { get; set; }

    public sealed record PrayerEntry(string Name, string Time, long EpochMs, bool Obligatory);

    public sealed record DaySchedule(
        string Date,
        string Mode,
        string Region,
        string Place,
        string PlaceLabel,
        string Source,
        string? Hijri,
        IReadOnlyList<PrayerEntry> Prayers);

    private sealed record CachedDay(DaySchedule Schedule, long FetchedAtMs, bool IsFallback);

    public sealed record WidgetSpec(
        string Mode,
        string Region,
        string Place,
        string Method,
        bool ShowSunrise,
        bool SoundEnabled,
        string? SoundFile,
        int SoundVolume,
        bool LockPc,
        int LockMinutes)
    {
        public string LocationKey => $"{Mode}|{Region}|{Place}|{Method}".ToLowerInvariant();
    }

    public PrayerMonitor(
        ConfigStore cfg,
        PushStore push,
        PrayerAudio audio,
        PrayerLock prayerLock,
        ILogger<PrayerMonitor> log,
        HttpClient? http = null)
    {
        _cfg = cfg;
        _push = push;
        _audio = audio;
        _lock = prayerLock;
        _log = log;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        _triggeredPath = Path.Combine(cfg.DataDir, "prayer-triggered.json");
        LoadTriggered();
    }

    public void SettingsSaved()
    {
        // Keep fetched data for unchanged keys; unknown keys naturally expire on date change.
    }

    public static WidgetSpec SpecFrom(WidgetConfig? w)
    {
        var mode = (w?.Str("mode") ?? "malaysia").Trim().ToLowerInvariant();
        if (mode is not ("malaysia" or "global")) mode = "malaysia";
        var region = (w?.Str("region") ?? (mode == "malaysia" ? "W.P. Kuala Lumpur" : "Malaysia")).Trim();
        var place = (w?.Str("place") ?? (mode == "malaysia" ? "WLY01" : "Kuala Lumpur")).Trim();
        if (mode == "malaysia" && PrayerCatalog.FindMalaysiaZone(place) is { } mz)
            region = mz.Region;
        var method = (w?.Str("method") ?? "").Trim();
        var showSunrise = w?.Bool("showSunrise") == true;
        var soundEnabled = w?.Bool("soundEnabled") != false;
        var soundFile = w?.Str("soundFile");
        var soundVolume = Math.Clamp(w?.Int("soundVolume") ?? 85, 10, 100);
        var lockPc = w?.Bool("lockPc") != false;
        var lockMinutes = Math.Clamp(w?.Int("lockMinutes") ?? PrayerLock.DefaultLockMinutes, 1, 60);
        return new(mode, region, place, method, showSunrise, soundEnabled, soundFile, soundVolume, lockPc, lockMinutes);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _lock.ResumeIfActive();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Prayer monitor tick failed");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(1), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One monitor evaluation step (public/internal so tests can drive it deterministically).</summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        var widgets = _cfg.Get().Widgets(enabledPagesOnly: true)
            .Where(w => w.Type == "prayer")
            .Select(SpecFrom)
            .ToList();

        if (widgets.Count == 0) return;

        var now = Now();
        foreach (var spec in widgets)
        {
            var schedule = await GetOrFetchDayAsync(spec, now, ct);
            CheckTrigger(spec, schedule, now, ct);
        }
    }

    private void CheckTrigger(WidgetSpec spec, DaySchedule schedule, DateTimeOffset now, CancellationToken ct)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        if (_lock.IsLocked || Volatile.Read(ref _sequenceRunning) != 0) return;

        foreach (var p in schedule.Prayers)
        {
            if (!p.Obligatory) continue;
            var diffMs = nowMs - p.EpochMs;
            if (diffMs < 0 || diffMs > TriggerWindow.TotalMilliseconds) continue;

            var trigKey = $"{schedule.Date}:{spec.LocationKey}:{p.Name}";
            lock (_stateGate)
            {
                if (_triggered.Contains(trigKey)) continue;
                if (Interlocked.CompareExchange(ref _sequenceRunning, 1, 0) != 0) return;
                _triggered.Add(trigKey);
                SaveTriggered();
            }

            _ = Task.Run(() => RunPrayerSequenceAsync(spec, p.Name, ct), ct);
            return;
        }
    }

    internal async Task RunPrayerSequenceAsync(WidgetSpec spec, string prayerName, CancellationToken ct)
    {
        try
        {
            _log.LogInformation("Prayer time reached: {Prayer} ({Place})", prayerName, spec.Place);
            try
            {
                _push.Emit("notify", JsonSerializer.SerializeToElement(new
                {
                    title = $"🕌 {prayerName}",
                    text = spec.LockPc
                        ? $"It is time for {prayerName} prayer. Computer will lock for {spec.LockMinutes} min after the sound finishes."
                        : $"It is time for {prayerName} prayer.",
                    level = "info",
                    vibrate = true,
                    seconds = 10,
                }));
            }
            catch { }

            if (spec.SoundEnabled)
            {
                lock (_stateGate)
                {
                    _playingPrayer = prayerName;
                    _playingStartedUtcMs = Now().ToUnixTimeMilliseconds();
                }

                try
                {
                    await _audio.PlayFullAsync(spec.SoundFile, spec.SoundVolume, ct);
                }
                finally
                {
                    lock (_stateGate)
                    {
                        _playingPrayer = null;
                        _playingStartedUtcMs = null;
                    }
                }
            }

            if (spec.LockPc && !ct.IsCancellationRequested)
            {
                _lock.Activate(prayerName, TimeSpan.FromMinutes(spec.LockMinutes));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Prayer sequence failed for {Prayer}", prayerName);
        }
        finally
        {
            Interlocked.Exchange(ref _sequenceRunning, 0);
        }
    }

    public async Task<object> SnapshotAsync(
        string? deviceId,
        string? widgetKey,
        CancellationToken ct,
        string? overrideMode = null,
        string? overrideRegion = null,
        string? overridePlace = null,
        string? overrideMethod = null)
    {
        var cfg = _cfg.Get();
        var widget = PanelWidgets.Find(cfg, deviceId, widgetKey, "prayer")
            ?? cfg.Widgets(enabledPagesOnly: true).FirstOrDefault(w => w.Type == "prayer");
        var spec = SpecFrom(widget);
        if (!string.IsNullOrWhiteSpace(overrideMode) && !string.IsNullOrWhiteSpace(overridePlace))
        {
            var m = overrideMode.Trim().ToLowerInvariant();
            if (m is "malaysia" or "global")
            {
                var p = overridePlace.Trim();
                var r = (overrideRegion ?? "").Trim();
                if (m == "malaysia" && PrayerCatalog.FindMalaysiaZone(p) is { } mz)
                {
                    p = mz.Code;
                    r = mz.Region;
                }
                spec = spec with { Mode = m, Region = r, Place = p, Method = (overrideMethod ?? "").Trim() };
            }
        }
        var now = Now();
        var schedule = await GetOrFetchDayAsync(spec, now, ct);

        var nowMs = now.ToUnixTimeMilliseconds();
        var prayers = schedule.Prayers
            .Where(p => p.Obligatory || spec.ShowSunrise)
            .ToList();

        var next = schedule.Prayers.FirstOrDefault(p => p.Obligatory && p.EpochMs > nowMs);
        var nextIsTomorrow = false;
        if (next is null)
        {
            var tomorrow = await GetOrFetchDayAsync(spec, now.AddDays(1), ct);
            next = tomorrow.Prayers.FirstOrDefault(p => p.Obligatory)
                ?? schedule.Prayers.FirstOrDefault(p => p.Obligatory);
            nextIsTomorrow = true;
        }

        string? playingPrayer;
        long? playingStarted;
        lock (_stateGate)
        {
            playingPrayer = _playingPrayer;
            playingStarted = _playingStartedUtcMs;
        }

        var lockSnap = _lock.Snapshot();
        var status = lockSnap.Active ? "locked"
            : playingPrayer is not null ? "playing"
            : "idle";

        return new
        {
            date = schedule.Date,
            hijri = schedule.Hijri,
            mode = schedule.Mode,
            region = schedule.Region,
            place = schedule.Place,
            placeLabel = schedule.PlaceLabel,
            method = spec.Method,
            source = schedule.Source,
            showSunrise = spec.ShowSunrise,
            soundEnabled = spec.SoundEnabled,
            lockPc = spec.LockPc,
            lockMinutes = spec.LockMinutes,
            status,
            playingPrayer,
            playingStartedUtcMs = playingStarted,
            lockState = new
            {
                active = lockSnap.Active,
                prayer = lockSnap.Prayer,
                untilUtcMs = lockSnap.UntilUtcMs,
                remainingSec = lockSnap.RemainingSec,
                totalSec = lockSnap.TotalSec,
            },
            next = next is null ? null : new
            {
                name = next.Name,
                time = next.Time,
                epochMs = next.EpochMs,
                tomorrow = nextIsTomorrow,
            },
            prayers = prayers.Select(p => new
            {
                name = p.Name,
                time = p.Time,
                epochMs = p.EpochMs,
                obligatory = p.Obligatory,
                passed = p.EpochMs <= nowMs,
            }).ToList(),
        };
    }

    public async Task<DaySchedule> GetOrFetchDayAsync(WidgetSpec spec, DateTimeOffset forLocalDate, CancellationToken ct)
    {
        var dateStr = forLocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var cacheKey = $"{dateStr}:{spec.LocationKey}";
        var nowMs = Now().ToUnixTimeMilliseconds();

        if (_cache.TryGetValue(cacheKey, out var hit))
        {
            // Retry fallback calculations every 15 minutes in case internet returned.
            if (!hit.IsFallback || nowMs - hit.FetchedAtMs < 15 * 60_000)
                return hit.Schedule;
        }

        DaySchedule? fetched = null;
        if (spec.Mode == "malaysia")
            fetched = await FetchMalaysiaAsync(spec, forLocalDate, ct);
        else
            fetched = await FetchGlobalAsync(spec, forLocalDate, ct);

        var isFallback = false;
        if (fetched is null)
        {
            isFallback = true;
            fetched = BuildOfflineFallback(spec, forLocalDate);
        }

        _cache[cacheKey] = new CachedDay(fetched, nowMs, isFallback);
        PruneOldCache(dateStr);
        return fetched;
    }

    private void PruneOldCache(string todayStr)
    {
        if (_cache.Count <= 24) return;
        foreach (var k in _cache.Keys.ToArray())
            if (!k.StartsWith(todayStr, StringComparison.Ordinal))
                _cache.TryRemove(k, out _);
    }

    private async Task<string?> FetchStringAsync(string url, CancellationToken ct)
    {
        if (TestFetchJsonAsync is { } hook)
            return await hook(url, ct);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("PhoneBox/1.0");
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;
            return await res.Content.ReadAsStringAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private async Task<DaySchedule?> FetchMalaysiaAsync(WidgetSpec spec, DateTimeOffset date, CancellationToken ct)
    {
        var zone = PrayerCatalog.FindMalaysiaZone(spec.Place) ?? PrayerCatalog.FindMalaysiaZone("WLY01")!;
        var zoneCode = zone.Code;
        var dateStr = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var isToday = date.Date == Now().Date;

        // 1. Official JAKIM e-Solat API (for today)
        if (isToday)
        {
            var esolatUrl = $"https://www.e-solat.gov.my/index.php?r=esolatApi/takwimsolat&period=today&zone={Uri.EscapeDataString(zoneCode)}";
            var json = await FetchStringAsync(esolatUrl, ct);
            if (json is not null && TryParseEsolat(json, zone, date, out var parsed))
                return parsed;
        }

        // 2. WaktuSolat Malaysia v2 API (covers every day of the current month)
        var wsUrl = $"https://api.waktusolat.app/v2/solat/{Uri.EscapeDataString(zoneCode)}";
        var wsJson = await FetchStringAsync(wsUrl, ct);
        if (wsJson is not null && TryParseWaktuSolat(wsJson, zone, date, out var wsParsed))
            return wsParsed;

        // 3. AlAdhan coordinates fallback with Method 17 (JAKIM)
        var alUrl = $"https://api.aladhan.com/v1/timings/{date:dd-MM-yyyy}?latitude={zone.Lat.ToString(CultureInfo.InvariantCulture)}&longitude={zone.Lon.ToString(CultureInfo.InvariantCulture)}&method=17";
        var alJson = await FetchStringAsync(alUrl, ct);
        if (alJson is not null && TryParseAlAdhan(alJson, "malaysia", zone.Region, zone.Code, $"{zone.Code} · {zone.Name}", date, out var alParsed))
            return alParsed;

        return null;
    }

    private async Task<DaySchedule?> FetchGlobalAsync(WidgetSpec spec, DateTimeOffset date, CancellationToken ct)
    {
        var city = string.IsNullOrWhiteSpace(spec.Place) ? "Kuala Lumpur" : spec.Place;
        var country = string.IsNullOrWhiteSpace(spec.Region) ? "Malaysia" : spec.Region;
        var known = PrayerCatalog.FindGlobalPlace(country, city);
        var methodPart = !string.IsNullOrEmpty(spec.Method)
            ? $"&method={Uri.EscapeDataString(spec.Method)}"
            : known is not null ? $"&method={known.Method}" : "";

        var url = $"https://api.aladhan.com/v1/timingsByCity/{date:dd-MM-yyyy}?city={Uri.EscapeDataString(city)}&country={Uri.EscapeDataString(country)}{methodPart}";
        var json = await FetchStringAsync(url, ct);
        if (json is not null && TryParseAlAdhan(json, "global", country, city, $"{city}, {country}", date, out var parsed))
            return parsed;

        return null;
    }

    internal static bool TryParseEsolat(string json, PrayerCatalog.MalaysiaZone zone, DateTimeOffset date, out DaySchedule schedule)
    {
        schedule = null!;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("prayerTime", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                return false;
            var item = arr[0];
            var fajr = ReadHm(item, "fajr");
            var syuruk = ReadHm(item, "syuruk");
            var dhuhr = ReadHm(item, "dhuhr");
            var asr = ReadHm(item, "asr");
            var maghrib = ReadHm(item, "maghrib");
            var isha = ReadHm(item, "isha");
            if (fajr is null || dhuhr is null || asr is null || maghrib is null || isha is null) return false;

            var hijri = item.TryGetProperty("hijri", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
            var list = BuildPrayerList(date, fajr, syuruk, dhuhr, asr, maghrib, isha);
            schedule = new DaySchedule(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "malaysia", zone.Region, zone.Code,
                $"{zone.Code} · {zone.Name}", "JAKIM e-Solat", hijri, list);
            return true;
        }
        catch { return false; }
    }

    internal static bool TryParseWaktuSolat(string json, PrayerCatalog.MalaysiaZone zone, DateTimeOffset date, out DaySchedule schedule)
    {
        schedule = null!;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("prayers", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return false;
            JsonElement? match = null;
            foreach (var el in arr.EnumerateArray())
            {
                if (el.TryGetProperty("day", out var d) && d.ValueKind == JsonValueKind.Number && d.GetInt32() == date.Day)
                {
                    match = el;
                    break;
                }
            }
            if (match is null) return false;
            var item = match.Value;
            var tz = date.Offset;
            string? EpochToHm(string prop)
            {
                if (!item.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Number) return null;
                var dt = DateTimeOffset.FromUnixTimeSeconds(v.GetInt64()).ToOffset(tz);
                return dt.ToString("HH:mm", CultureInfo.InvariantCulture);
            }
            var fajr = EpochToHm("fajr");
            var syuruk = EpochToHm("syuruk");
            var dhuhr = EpochToHm("dhuhr");
            var asr = EpochToHm("asr");
            var maghrib = EpochToHm("maghrib");
            var isha = EpochToHm("isha");
            if (fajr is null || dhuhr is null || asr is null || maghrib is null || isha is null) return false;

            var hijri = item.TryGetProperty("hijri", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
            var list = BuildPrayerList(date, fajr, syuruk, dhuhr, asr, maghrib, isha);
            schedule = new DaySchedule(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "malaysia", zone.Region, zone.Code,
                $"{zone.Code} · {zone.Name}", "WaktuSolat (JAKIM)", hijri, list);
            return true;
        }
        catch { return false; }
    }

    internal static bool TryParseAlAdhan(string json, string mode, string region, string place, string label, DateTimeOffset date, out DaySchedule schedule)
    {
        schedule = null!;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("timings", out var t))
                return false;
            var fajr = ReadHm(t, "Fajr");
            var sunrise = ReadHm(t, "Sunrise");
            var dhuhr = ReadHm(t, "Dhuhr");
            var asr = ReadHm(t, "Asr");
            var maghrib = ReadHm(t, "Maghrib");
            var isha = ReadHm(t, "Isha");
            if (fajr is null || dhuhr is null || asr is null || maghrib is null || isha is null) return false;

            string? hijri = null;
            if (data.TryGetProperty("date", out var dObj) && dObj.TryGetProperty("hijri", out var hObj))
            {
                var day = hObj.TryGetProperty("day", out var hd) ? hd.GetString() : null;
                var month = hObj.TryGetProperty("month", out var hm) && hm.TryGetProperty("en", out var hme) ? hme.GetString() : null;
                var year = hObj.TryGetProperty("year", out var hy) ? hy.GetString() : null;
                if (!string.IsNullOrEmpty(day) && !string.IsNullOrEmpty(month) && !string.IsNullOrEmpty(year))
                    hijri = $"{day} {month} {year} AH";
            }

            var list = BuildPrayerList(date, fajr, sunrise, dhuhr, asr, maghrib, isha);
            schedule = new DaySchedule(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), mode, region, place,
                label, "AlAdhan", hijri, list);
            return true;
        }
        catch { return false; }
    }

    private static string? ReadHm(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.String) return null;
        var raw = v.GetString()?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        // Strip timezone suffixes like "05:42 (+08)" or seconds "05:42:00"
        var space = raw.IndexOf(' ');
        if (space > 0) raw = raw[..space];
        var parts = raw.Split(':');
        if (parts.Length < 2) return null;
        if (!int.TryParse(parts[0], out var hh) || !int.TryParse(parts[1], out var mm)) return null;
        if (hh is < 0 or > 23 || mm is < 0 or > 59) return null;
        return $"{hh:00}:{mm:00}";
    }

    private static List<PrayerEntry> BuildPrayerList(DateTimeOffset date, string fajr, string? sunrise, string dhuhr, string asr, string maghrib, string isha)
    {
        PrayerEntry Make(string name, string hm, bool obligatory)
        {
            var parts = hm.Split(':');
            var dt = new DateTimeOffset(date.Year, date.Month, date.Day, int.Parse(parts[0]), int.Parse(parts[1]), 0, date.Offset);
            return new PrayerEntry(name, hm, dt.ToUnixTimeMilliseconds(), obligatory);
        }

        var list = new List<PrayerEntry>(6) { Make("Fajr", fajr, true) };
        if (sunrise is not null) list.Add(Make("Sunrise", sunrise, false));
        list.Add(Make("Dhuhr", dhuhr, true));
        list.Add(Make("Asr", asr, true));
        list.Add(Make("Maghrib", maghrib, true));
        list.Add(Make("Isha", isha, true));
        return list;
    }

    /// <summary>
    /// Built-in offline astronomical solar prayer time calculator (standard solar declination + equation of time),
    /// ensuring the widget always displays accurate times even with zero internet connection.
    /// </summary>
    internal DaySchedule BuildOfflineFallback(WidgetSpec spec, DateTimeOffset date)
    {
        double lat, lon;
        string label;
        double fajrAngle = 18.0, ishaAngle = 18.0;

        if (spec.Mode == "malaysia")
        {
            var z = PrayerCatalog.FindMalaysiaZone(spec.Place) ?? PrayerCatalog.FindMalaysiaZone("WLY01")!;
            lat = z.Lat; lon = z.Lon;
            label = $"{z.Code} · {z.Name}";
            fajrAngle = 20.0; ishaAngle = 18.0; // JAKIM angles
        }
        else
        {
            var gp = PrayerCatalog.FindGlobalPlace(spec.Region, spec.Place);
            if (gp is not null)
            {
                lat = gp.Lat; lon = gp.Lon;
                if (gp.Method is 17 or 20 or 11) { fajrAngle = 20.0; ishaAngle = 18.0; }
                else if (gp.Method == 2) { fajrAngle = 15.0; ishaAngle = 15.0; }
                else if (gp.Method == 4) { fajrAngle = 18.5; ishaAngle = 18.0; }
            }
            else
            {
                var w = _cfg.Get().Weather;
                lat = w.Lat; lon = w.Lon;
            }
            label = string.IsNullOrWhiteSpace(spec.Region) ? spec.Place : $"{spec.Place}, {spec.Region}";
        }

        var (fajr, sunrise, dhuhr, asr, maghrib, isha) = CalculateSolarTimes(date, lat, lon, fajrAngle, ishaAngle);
        var list = BuildPrayerList(date, fajr, sunrise, dhuhr, asr, maghrib, isha);
        return new DaySchedule(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), spec.Mode, spec.Region, spec.Place,
            label, "Offline calculation", null, list);
    }

    internal static (string Fajr, string Sunrise, string Dhuhr, string Asr, string Maghrib, string Isha)
        CalculateSolarTimes(DateTimeOffset date, double lat, double lon, double fajrAngle = 18.0, double ishaAngle = 18.0)
    {
        // Julian day at noon local date
        var y = date.Year;
        var m = date.Month;
        var d = date.Day;
        if (m <= 2) { y -= 1; m += 12; }
        var a = y / 100;
        var b = 2 - a + a / 4;
        var jd = Math.Floor(365.25 * (y + 4716)) + Math.Floor(30.6001 * (m + 1)) + d + b - 1524.5;
        var n = jd - 2451545.0;

        // Mean anomaly & longitude of the sun (degrees)
        var g = NormalizeDeg(357.529 + 0.98560028 * n);
        var q = NormalizeDeg(280.459 + 0.98564736 * n);
        var l = NormalizeDeg(q + 1.915 * Math.Sin(Rad(g)) + 0.020 * Math.Sin(Rad(2 * g)));
        var e = 23.439 - 0.00000036 * n;

        var ra = Deg(Math.Atan2(Math.Cos(Rad(e)) * Math.Sin(Rad(l)), Math.Cos(Rad(l)))) / 15.0;
        ra = ((ra % 24.0) + 24.0) % 24.0;
        var decl = Deg(Math.Asin(Math.Sin(Rad(e)) * Math.Sin(Rad(l))));
        var eqTime = q / 15.0 - ra;
        if (eqTime > 12) eqTime -= 24;
        if (eqTime < -12) eqTime += 24;

        var tz = date.Offset.TotalHours;
        var noon = 12.0 + tz - lon / 15.0 - eqTime;

        double HourAngle(double altitudeDeg)
        {
            var cosH = (Math.Sin(Rad(altitudeDeg)) - Math.Sin(Rad(lat)) * Math.Sin(Rad(decl))) /
                       (Math.Cos(Rad(lat)) * Math.Cos(Rad(decl)));
            cosH = Math.Clamp(cosH, -0.9999, 0.9999);
            return Deg(Math.Acos(cosH)) / 15.0;
        }

        // Standard Shafi'i / Maliki / Hanbali Asr (shadow = 1 + tan(|lat - decl|))
        var asrAlt = Deg(Math.Atan(1.0 / (1.0 + Math.Tan(Rad(Math.Abs(lat - decl))))));

        var fajr = noon - HourAngle(-fajrAngle);
        var sunrise = noon - HourAngle(-0.833);
        var dhuhr = noon + 2.0 / 60.0; // +2 min safety margin
        var asr = noon + HourAngle(asrAlt);
        var maghrib = noon + HourAngle(-0.833) + 1.0 / 60.0;
        var isha = noon + HourAngle(-ishaAngle);

        static string Fmt(double hours)
        {
            var h = ((hours % 24.0) + 24.0) % 24.0;
            var totalMin = (int)Math.Round(h * 60.0) % (24 * 60);
            return $"{totalMin / 60:00}:{totalMin % 60:00}";
        }

        return (Fmt(fajr), Fmt(sunrise), Fmt(dhuhr), Fmt(asr), Fmt(maghrib), Fmt(isha));
    }

    private static double Rad(double deg) => deg * Math.PI / 180.0;
    private static double Deg(double rad) => rad * 180.0 / Math.PI;
    private static double NormalizeDeg(double deg) => ((deg % 360.0) + 360.0) % 360.0;

    private void LoadTriggered()
    {
        try
        {
            if (!File.Exists(_triggeredPath)) return;
            var items = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_triggeredPath));
            if (items is null) return;
            var today = Now().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            lock (_stateGate)
            {
                foreach (var it in items)
                    if (it.StartsWith(today, StringComparison.Ordinal))
                        _triggered.Add(it);
            }
        }
        catch { }
    }

    private void SaveTriggered()
    {
        try
        {
            var today = Now().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var keep = _triggered.Where(x => x.StartsWith(today, StringComparison.Ordinal)).ToList();
            var dir = Path.GetDirectoryName(_triggeredPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            AppPaths.WriteAllTextPrivate(_triggeredPath, JsonSerializer.Serialize(keep));
        }
        catch { }
    }
}
