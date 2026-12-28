using System.Globalization;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Calendar;

public enum CalendarViewMode
{
    Month,
    Agenda
}

public sealed record CalendarTarget
{
    public string ContentId { get; init; } = string.Empty;
    public string ContentType { get; init; } = "series";
    public string Name { get; init; } = string.Empty;
    public string? Poster { get; init; }
    public string? Background { get; init; }
    public string? Logo { get; init; }
    public string AddonBaseUrl { get; init; } = string.Empty;
}

public sealed record CalendarEpisodeRecord
{
    public string VideoId { get; init; } = string.Empty;
    public int Season { get; init; }
    public int Episode { get; init; }
    public string Title { get; init; } = string.Empty;
    public string? Thumbnail { get; init; }
    public string Released { get; init; } = string.Empty;
}

public sealed record CalendarSeriesCacheEntry
{
    public string ContentId { get; init; } = string.Empty;
    public string ContentType { get; init; } = "series";
    public string Name { get; init; } = string.Empty;
    public string? Poster { get; init; }
    public string? Background { get; init; }
    public string? Logo { get; init; }
    public long FetchedAtMs { get; init; }
    public long NextRefreshAtMs { get; init; }
    public List<CalendarEpisodeRecord> Episodes { get; init; } = new();
}

public sealed record CalendarCacheSnapshot
{
    public int ProfileId { get; init; }
    public long UpdatedAtMs { get; init; }
    public List<CalendarSeriesCacheEntry> Series { get; init; } = new();
}

public sealed record CalendarEpisodeItem
{
    public string ContentId { get; init; } = string.Empty;
    public string ContentType { get; init; } = "series";
    public string SeriesName { get; init; } = string.Empty;
    public string? Poster { get; init; }
    public string? Background { get; init; }
    public string? Logo { get; init; }
    public string VideoId { get; init; } = string.Empty;
    public int Season { get; init; }
    public int Episode { get; init; }
    public string EpisodeTitle { get; init; } = string.Empty;
    public string? Thumbnail { get; init; }
    public string Released { get; init; } = string.Empty;
    public DateTime LocalDate { get; init; }
    public long ReleaseTimestampMs { get; init; }
    public bool HasAired { get; init; }
    public bool IsNewSeasonRelease { get; init; }
    public bool IsPremiere { get; init; }
    public bool IsWatched { get; init; }
}

public sealed record CalendarDayBucket
{
    public DateTime Date { get; init; }
    public List<CalendarEpisodeItem> Items { get; init; } = new();
}

public sealed record CalendarMonthCell
{
    public DateTime Date { get; init; }
    public bool InMonth { get; init; }
    public bool IsToday { get; init; }
    public CalendarDayBucket? Day { get; init; }
    public List<string> ArtworkUrls { get; init; } = new();
    public int OverflowCount { get; init; }
}

/// <summary>
/// Motor de domínio do Calendário de Lançamentos (paridade com CalendarTargets, CalendarPolicy e CalendarDays do Nuvio Android).
/// Compatível com net6.0.
/// </summary>
public static class CalendarEngine
{
    public const int MaxTargets = 150;
    public const int MaxEpisodesPerSeries = 60;
    public const int PastAgendaDays = 7;
    public const int FutureHorizonDays = 120;
    public const int GridCellCount = 42;
    public const int CellArtworkLimit = 3;

    private const long HourMs = 3_600_000L;
    private const long DayMs = 24L * HourMs;
    private const long RecentProgressWindowMs = 90L * DayMs;
    private const long PastTrimWindowMs = 62L * DayMs;
    private const long AfterAirRefreshMs = 3L * HourMs;
    private const long MaxWaitRefreshMs = 7L * DayMs;
    private const long AiringRecheckMs = 2L * DayMs;
    private const long RecentAirWindowMs = 14L * DayMs;
    private const long IdleRecheckMs = 14L * DayMs;
    private const long EndedRecheckMs = 30L * DayMs;

    public static List<CalendarTarget> BuildTargets(
        IReadOnlyList<LibraryItem> library,
        IReadOnlyList<WatchProgressEntry> progress,
        IReadOnlyList<WatchedItemEntry> watched,
        long nowMs,
        int limit = MaxTargets)
    {
        var targets = new List<CalendarTarget>(Math.Min(limit, library.Count + progress.Count));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Follow(CalendarTarget t)
        {
            if (string.IsNullOrWhiteSpace(t.ContentId)) return;
            if (!seen.Add(t.ContentId.Trim())) return;
            targets.Add(t);
        }

        long recentCutoff = nowMs - RecentProgressWindowMs;

        var recentItems = new List<(long Ts, CalendarTarget Target)>();
        foreach (var p in progress)
        {
            if (!IsEpisodic(p.ContentType) || p.LastWatchedMs < recentCutoff) continue;
            recentItems.Add((p.LastWatchedMs, new CalendarTarget
            {
                ContentId = p.ContentId,
                ContentType = "series",
                Name = p.Name,
                Poster = p.Poster,
                Background = p.Backdrop,
                Logo = p.Logo
            }));
        }

        foreach (var w in watched)
        {
            if (!IsEpisodic(w.ContentType) || w.WatchedAtMs < recentCutoff) continue;
            recentItems.Add((w.WatchedAtMs, new CalendarTarget
            {
                ContentId = w.ContentId,
                ContentType = "series",
                Name = w.Title
            }));
        }

        recentItems.Sort((a, b) => b.Ts.CompareTo(a.Ts));
        foreach (var (_, t) in recentItems)
        {
            Follow(t);
            if (targets.Count >= limit) return targets;
        }

        var libSeries = new List<LibraryItem>();
        foreach (var item in library)
        {
            if (!IsEpisodic(item.Type) || string.IsNullOrWhiteSpace(item.Id)) continue;
            libSeries.Add(item);
        }
        libSeries.Sort((a, b) => b.AddedAtMs.CompareTo(a.AddedAtMs));

        foreach (var item in libSeries)
        {
            Follow(new CalendarTarget
            {
                ContentId = item.Id,
                ContentType = "series",
                Name = item.Name,
                Poster = item.Poster,
                Background = item.Background,
                Logo = item.Logo,
                AddonBaseUrl = item.AddonBaseUrl
            });
            if (targets.Count >= limit) return targets;
        }

        return targets;
    }

    public static CalendarSeriesCacheEntry BuildCacheEntryFromMeta(
        CalendarTarget target,
        MetaDetail meta,
        long nowMs)
    {
        var rawEpisodes = new List<CalendarEpisodeRecord>();
        bool hasOlder = false;
        long cutoff = nowMs - PastTrimWindowMs;

        foreach (var v in meta.Videos)
        {
            if (string.IsNullOrWhiteSpace(v.Released)) continue;
            if (!TryParseReleaseMs(v.Released!, out long relMs)) continue;
            if (relMs < cutoff)
            {
                hasOlder = true;
                continue;
            }
            rawEpisodes.Add(new CalendarEpisodeRecord
            {
                VideoId = !string.IsNullOrWhiteSpace(v.Id) ? v.Id : $"{meta.Id}:{v.Season}:{v.Episode}",
                Season = v.Season,
                Episode = v.Episode,
                Title = v.Title ?? string.Empty,
                Thumbnail = v.Thumbnail,
                Released = v.Released!
            });
        }

        var trimmed = TrimEpisodes(rawEpisodes, nowMs);
        long nextRefresh = ComputeNextRefreshAt(trimmed, nowMs, hasOlder);

        return new CalendarSeriesCacheEntry
        {
            ContentId = !string.IsNullOrWhiteSpace(target.ContentId) ? target.ContentId : meta.Id,
            ContentType = "series",
            Name = !string.IsNullOrWhiteSpace(meta.Name) ? meta.Name : target.Name,
            Poster = !string.IsNullOrWhiteSpace(meta.Poster) ? meta.Poster : target.Poster,
            Background = !string.IsNullOrWhiteSpace(meta.Background) ? meta.Background : target.Background,
            Logo = !string.IsNullOrWhiteSpace(meta.Logo) ? meta.Logo : target.Logo,
            FetchedAtMs = nowMs,
            NextRefreshAtMs = nextRefresh,
            Episodes = trimmed
        };
    }

    public static bool IsDueForRefresh(CalendarSeriesCacheEntry? entry, long nowMs) =>
        entry is null || entry.NextRefreshAtMs <= nowMs;

    public static List<CalendarEpisodeRecord> TrimEpisodes(IReadOnlyList<CalendarEpisodeRecord> episodes, long nowMs)
    {
        long cutoff = nowMs - PastTrimWindowMs;
        var dated = new List<(long Ts, CalendarEpisodeRecord Ep)>();
        var seen = new HashSet<long>();

        foreach (var ep in episodes)
        {
            if (!TryParseReleaseMs(ep.Released, out long ts) || ts < cutoff) continue;
            long key = ((long)ep.Season << 32) | (uint)ep.Episode;
            if (!seen.Add(key)) continue;
            dated.Add((ts, ep));
        }

        dated.Sort((a, b) => a.Ts.CompareTo(b.Ts));
        if (dated.Count <= MaxEpisodesPerSeries)
        {
            return dated.Select(x => x.Ep).ToList();
        }

        int split = dated.FindIndex(x => x.Ts > nowMs);
        if (split < 0) split = dated.Count;
        int upcoming = Math.Min(dated.Count - split, Math.Max(MaxEpisodesPerSeries / 2, MaxEpisodesPerSeries - split));
        int aired = Math.Min(split, MaxEpisodesPerSeries - upcoming);
        int start = Math.Max(0, split - aired);
        int count = Math.Min(MaxEpisodesPerSeries, dated.Count - start);
        return dated.GetRange(start, count).Select(x => x.Ep).ToList();
    }

    public static long ComputeNextRefreshAt(IReadOnlyList<CalendarEpisodeRecord> episodes, long nowMs, bool hasOlderEpisodes)
    {
        long upcoming = long.MaxValue;
        long latestAired = long.MinValue;

        foreach (var ep in episodes)
        {
            if (!TryParseReleaseMs(ep.Released, out long ts)) continue;
            if (ts > nowMs)
            {
                if (ts < upcoming) upcoming = ts;
            }
            else if (ts > latestAired)
            {
                latestAired = ts;
            }
        }

        if (upcoming != long.MaxValue) return Math.Min(upcoming + AfterAirRefreshMs, nowMs + MaxWaitRefreshMs);
        if (latestAired >= nowMs - RecentAirWindowMs) return nowMs + AiringRecheckMs;
        if (latestAired != long.MinValue) return nowMs + MaxWaitRefreshMs;
        return hasOlderEpisodes ? nowMs + EndedRecheckMs : nowMs + IdleRecheckMs;
    }

    public static List<CalendarDayBucket> BuildCalendarDays(
        IReadOnlyList<CalendarSeriesCacheEntry> seriesList,
        long nowMs,
        TimeZoneInfo localZone,
        DateTime fromDate,
        DateTime toDate,
        ISet<string>? watchedEpisodeKeys = null)
    {
        var buckets = new SortedDictionary<DateTime, List<CalendarEpisodeItem>>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        DateTime fromDay = fromDate.Date;
        DateTime toDay = toDate.Date;

        foreach (var series in seriesList)
        {
            foreach (var ep in series.Episodes)
            {
                if (!TryParseReleaseLocalDate(ep.Released, localZone, out DateTime localDate, out long relMs)) continue;
                if (localDate < fromDay || localDate > toDay) continue;

                string identity = $"{series.Name.ToLowerInvariant()}|{ep.Season}|{ep.Episode}|{ep.Released}";
                if (!seen.Add(identity)) continue;

                string epKey = BuildEpisodeWatchKey(series.ContentId, ep.Season, ep.Episode);
                bool isWatched = watchedEpisodeKeys is not null && watchedEpisodeKeys.Contains(epKey);

                var item = new CalendarEpisodeItem
                {
                    ContentId = series.ContentId,
                    ContentType = series.ContentType,
                    SeriesName = series.Name,
                    Poster = series.Poster,
                    Background = series.Background,
                    Logo = series.Logo,
                    VideoId = ep.VideoId,
                    Season = ep.Season,
                    Episode = ep.Episode,
                    EpisodeTitle = ep.Title,
                    Thumbnail = !string.IsNullOrWhiteSpace(ep.Thumbnail) ? ep.Thumbnail : series.Background,
                    Released = ep.Released,
                    LocalDate = localDate,
                    ReleaseTimestampMs = relMs,
                    HasAired = relMs <= nowMs,
                    IsNewSeasonRelease = ep.Episode == 1 && ep.Season > 1,
                    IsPremiere = ep.Episode == 1 && ep.Season == 1,
                    IsWatched = isWatched
                };

                if (!buckets.TryGetValue(localDate, out var list))
                {
                    list = new List<CalendarEpisodeItem>();
                    buckets[localDate] = list;
                }
                list.Add(item);
            }
        }

        var result = new List<CalendarDayBucket>(buckets.Count);
        foreach (var kv in buckets)
        {
            kv.Value.Sort(static (a, b) =>
            {
                int cmp = a.ReleaseTimestampMs.CompareTo(b.ReleaseTimestampMs);
                if (cmp != 0) return cmp;
                cmp = string.Compare(a.SeriesName, b.SeriesName, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
                cmp = a.Season.CompareTo(b.Season);
                return cmp != 0 ? cmp : a.Episode.CompareTo(b.Episode);
            });
            result.Add(new CalendarDayBucket { Date = kv.Key, Items = kv.Value });
        }

        return result;
    }

    public static List<CalendarMonthCell> BuildMonthGrid(
        int year,
        int month,
        DateTime today,
        IReadOnlyDictionary<DateTime, CalendarDayBucket> daysByDate,
        DayOfWeek firstDayOfWeek = DayOfWeek.Sunday)
    {
        var firstDay = new DateTime(year, month, 1);
        int leading = ((int)firstDay.DayOfWeek - (int)firstDayOfWeek + 7) % 7;
        var start = firstDay.AddDays(-leading);
        var todayDate = today.Date;

        var cells = new List<CalendarMonthCell>(GridCellCount);
        for (int i = 0; i < GridCellCount; i++)
        {
            var date = start.AddDays(i);
            daysByDate.TryGetValue(date, out var day);

            var artwork = new List<string>(CellArtworkLimit);
            int distinctCount = 0;
            if (day is not null)
            {
                var seenShows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in day.Items)
                {
                    if (!seenShows.Add(item.ContentId)) continue;
                    distinctCount++;
                    if (artwork.Count < CellArtworkLimit && !string.IsNullOrWhiteSpace(item.Poster))
                    {
                        artwork.Add(item.Poster!);
                    }
                }
            }

            cells.Add(new CalendarMonthCell
            {
                Date = date,
                InMonth = date.Year == year && date.Month == month,
                IsToday = date == todayDate,
                Day = day,
                ArtworkUrls = artwork,
                OverflowCount = Math.Max(0, distinctCount - CellArtworkLimit)
            });
        }

        return cells;
    }

    public static int FindFocusDayIndex(IReadOnlyList<CalendarDayBucket> days, DateTime today)
    {
        if (days.Count == 0) return 0;
        var todayDate = today.Date;
        for (int i = 0; i < days.Count; i++)
        {
            if (days[i].Date >= todayDate) return i;
        }
        return days.Count - 1;
    }

    public static string BuildEpisodeWatchKey(string contentId, int season, int episode) =>
        $"{contentId.Trim().ToLowerInvariant()}|{season}|{episode}";

    public static HashSet<string> BuildWatchedEpisodeKeys(IReadOnlyList<WatchedItemEntry> watched)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in watched)
        {
            if (w.Season is int s && w.Episode is int e && !string.IsNullOrWhiteSpace(w.ContentId))
            {
                keys.Add(BuildEpisodeWatchKey(w.ContentId, s, e));
            }
        }
        return keys;
    }

    public static bool TryParseReleaseMs(string? raw, out long epochMs)
    {
        epochMs = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.Length == 10 && DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d))
        {
            epochMs = new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            return true;
        }
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            epochMs = dto.ToUnixTimeMilliseconds();
            return true;
        }
        return false;
    }

    public static bool TryParseReleaseLocalDate(string? raw, TimeZoneInfo localZone, out DateTime localDate, out long epochMs)
    {
        localDate = default;
        epochMs = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.Length == 10 && DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dOnly))
        {
            localDate = dOnly.Date;
            epochMs = new DateTimeOffset(DateTime.SpecifyKind(dOnly, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            return true;
        }
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            epochMs = dto.ToUnixTimeMilliseconds();
            var local = TimeZoneInfo.ConvertTime(dto, localZone);
            localDate = local.Date;
            return true;
        }
        return false;
    }

    private static bool IsEpisodic(string? type) =>
        string.Equals(type, "series", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(type, "tv", StringComparison.OrdinalIgnoreCase);
}
