namespace Nuvio.Tizen.Core.Models;

public sealed record NuvioServerConfig
{
    public string BackendUrl { get; init; } = string.Empty;
    public string PublishableKey { get; init; } = string.Empty;
    public string TvLoginWebBaseUrl { get; init; } = "https://nuvio.tv/tv-login";
    public string DeviceLoginWebBaseUrl { get; init; } = "https://nuvio.tv/link";
    public bool IsCustom { get; init; }
}

public sealed record NuvioAuthSession
{
    public string AccessToken { get; init; } = string.Empty;
    public string RefreshToken { get; init; } = string.Empty;
    public string UserId { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string? EffectiveOwnerId { get; init; }
    public DateTimeOffset? ExpiresAtUtc { get; init; }

    public bool IsAuthenticated => !string.IsNullOrWhiteSpace(AccessToken) && !string.IsNullOrWhiteSpace(UserId);
}

public sealed record NuvioProfile
{
    public int Id { get; init; } = 1;
    public string Name { get; init; } = "Principal";
    public string AvatarColorHex { get; init; } = "#38BDF8";
    public string? AvatarId { get; init; }
    public string? AvatarUrl { get; init; }
    public bool UsesPrimaryAddons { get; init; }
}

public sealed record DebridKeys
{
    public string TorboxApiKey { get; init; } = string.Empty;
    public string PremiumizeApiKey { get; init; } = string.Empty;
    public string RealDebridApiKey { get; init; } = string.Empty;

    public bool HasAny =>
        !string.IsNullOrWhiteSpace(TorboxApiKey) ||
        !string.IsNullOrWhiteSpace(PremiumizeApiKey) ||
        !string.IsNullOrWhiteSpace(RealDebridApiKey);

    public string ApiKeyFor(string? providerId) => (providerId ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "torbox" => TorboxApiKey.Trim(),
        "premiumize" => PremiumizeApiKey.Trim(),
        "realdebrid" or "real-debrid" => RealDebridApiKey.Trim(),
        _ => string.Empty
    };
}

public sealed record WatchProgressEntry
{
    public string ProgressKey { get; init; } = string.Empty;
    public string ContentId { get; init; } = string.Empty;
    public string ContentType { get; init; } = "movie";
    public string VideoId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? Poster { get; init; }
    public string? Backdrop { get; init; }
    public string? Logo { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public string? EpisodeTitle { get; init; }
    public long PositionMs { get; init; }
    public long DurationMs { get; init; }
    public long LastWatchedMs { get; init; }

    public bool IsNextUp { get; init; }
    public int? NextUpVerifiedSeason { get; init; }
    public int? NextUpVerifiedEpisode { get; init; }
    public bool? HasNextAiredEpisode { get; init; }
    public int? NextAiredSeason { get; init; }
    public int? NextAiredEpisode { get; init; }
    public string? NextAiredVideoId { get; init; }
    public string? NextAiredEpisodeTitle { get; init; }
    public long? NextAiredReleasedMs { get; init; }

    /// <summary>
    /// Verdadeiro quando um novo episódio ou nova temporada estreou DEPOIS da última vez que o usuário
    /// concluiu o episódio anterior (janela de 60 dias, paridade com `isReleaseAlert` do Nuvio Android),
    /// promovendo automaticamente o card para a frente da fileira Continue Assistindo.
    /// </summary>
    public bool IsNewReleasePromotion(long? nowMs = null)
    {
        if (!IsNextUp || NextAiredReleasedMs is not long relMs || relMs <= 0) return false;
        long now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        const long sixtyDaysMs = 60L * 24 * 60 * 60 * 1000;
        const long oneDayToleranceMs = 24L * 60 * 60 * 1000;
        return relMs > LastWatchedMs &&
               relMs <= now + oneDayToleranceMs &&
               (now - relMs) < sixtyDaysMs;
    }

    public long GetEffectiveSortTimestampMs(long? nowMs = null)
    {
        long now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (IsNewReleasePromotion(now))
        {
            return Math.Min(NextAiredReleasedMs!.Value, now);
        }
        return LastWatchedMs;
    }

    public long EffectiveSortTimestampMs => GetEffectiveSortTimestampMs();

    public double ProgressFraction =>
        DurationMs > 0 ? Math.Clamp((double)PositionMs / DurationMs, 0.0, 1.0) : 0.0;

    public bool IsCompleted =>
        DurationMs > 0 && PositionMs >= DurationMs * 0.90;

    public static string BuildProgressKey(string contentId, int? season, int? episode) =>
        season is > 0 && episode is > 0 ? $"{contentId}_s{season.Value}e{episode.Value}" : contentId;

    /// <summary>
    /// Normalizes the series/movie root ContentId (stripping trailing ":season:episode" or "_sXeY")
    /// so all episodes of the same series collapse into a single Continue Watching card (matching Nuvio Android).
    /// Preserves namespaced IDs such as "kitsu:47083" or "tmdb:12345".
    /// </summary>
    public string NormalizedSeriesKey =>
        NormalizeContentKey(!string.IsNullOrWhiteSpace(ContentId) ? ContentId : ProgressKey);

    public static string NormalizeContentKey(string? rawId)
    {
        var raw = rawId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        // Strip trailing "_sXeY" suffix first (e.g. "kitsu:47083_s1e40" -> "kitsu:47083")
        int sIdx = raw.LastIndexOf("_s", StringComparison.OrdinalIgnoreCase);
        if (sIdx > 0)
        {
            int eIdx = raw.IndexOf('e', sIdx + 2);
            if (eIdx > sIdx + 2)
            {
                bool digitsAfterS = true;
                for (int i = sIdx + 2; i < eIdx; i++)
                {
                    if (!char.IsDigit(raw[i])) { digitsAfterS = false; break; }
                }
                if (digitsAfterS)
                {
                    raw = raw[..sIdx];
                }
            }
        }

        // Handle namespaced IDs ("kitsu:47083:40", "tmdb:12345:1:40", "mal:123:40", "tvdb:123:1:40", etc.)
        if (raw.StartsWith("kitsu:", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("mal:", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("anilist:", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("tvdb:", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("trakt:", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("simkl:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = raw.Split(':');
            return parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1])
                ? $"{parts[0]}:{parts[1]}"
                : raw;
        }

        // IMDb IDs ("tt1234567:1:40" -> "tt1234567")
        if (raw.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            int colon = raw.IndexOf(':');
            return colon > 0 ? raw[..colon] : raw;
        }

        // Generic colon-delimited video IDs ("foo:1:40" -> "foo")
        int firstColon = raw.IndexOf(':');
        if (firstColon > 0)
        {
            var parts = raw.Split(':');
            if (parts.Length >= 3 && int.TryParse(parts[^1], out _) && int.TryParse(parts[^2], out _))
            {
                return string.Join(":", parts[..^2]);
            }
        }

        return raw;
    }

    private static string BuildNextEpisodeVideoId(WatchProgressEntry completed, int nextSeason, int nextEpisode)
    {
        var raw = completed.VideoId?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(raw))
        {
            var parts = raw.Split(':');
            // Ex.: "kitsu:13209:78" -> "kitsu:13209:79"
            if (parts.Length == 3 &&
                parts[0].Equals("kitsu", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(parts[2], out _))
            {
                return $"{parts[0]}:{parts[1]}:{nextEpisode}";
            }
            // Ex.: "tt7441658:1:78" -> "tt7441658:1:79"
            if (parts.Length == 3 && int.TryParse(parts[1], out _) && int.TryParse(parts[2], out _))
            {
                return $"{parts[0]}:{nextSeason}:{nextEpisode}";
            }
        }
        return $"{completed.ContentId}:{nextSeason}:{nextEpisode}";
    }

    private static bool IsSeriesContentType(string? contentType) =>
        !string.IsNullOrWhiteSpace(contentType) &&
        (contentType.Equals("series", StringComparison.OrdinalIgnoreCase) ||
         contentType.Equals("tv", StringComparison.OrdinalIgnoreCase) ||
         contentType.Equals("anime", StringComparison.OrdinalIgnoreCase));

    private static string CleanWatchedSeriesName(string? rawTitle, string fallbackId)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return fallbackId;
        var s = rawTitle.Trim();
        int dashIdx = s.LastIndexOf(" — S", StringComparison.OrdinalIgnoreCase);
        if (dashIdx <= 0) dashIdx = s.LastIndexOf(" - S", StringComparison.OrdinalIgnoreCase);
        if (dashIdx > 0 && dashIdx + 5 < s.Length && char.IsDigit(s[dashIdx + 4]))
        {
            s = s[..dashIdx].Trim();
        }
        return string.IsNullOrWhiteSpace(s) ? fallbackId : s;
    }

    private static bool IsNonRawName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        !name.StartsWith("tt", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("kitsu:", StringComparison.OrdinalIgnoreCase) &&
        !name.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds Continue Watching cards matching Nuvio Android's `nextUpFromFurthestEpisode` policy:
    /// - At most ONE card per movie/series, ordered by most recent activity (`LastWatchedMs`).
    /// - For series, finds the furthest completed episode `(Season, Episode)` across `WatchProgress` + `WatchedItems`
    ///   (including series present only in `WatchedItems`, matching Android `observeNextUpSeeds`).
    /// - An older incomplete episode (e.g. Ep 67) NEVER overrides a further completed episode (e.g. Ep 78 -> NextUp Ep 79),
    ///   unless the user actively played it MORE RECENTLY than the furthest completed episode.
    /// </summary>
    public static List<WatchProgressEntry> DeduplicateForContinueWatching(
        IEnumerable<WatchProgressEntry> entries,
        Func<WatchProgressEntry, bool>? predicate = null,
        int maxCount = 20,
        IEnumerable<WatchedItemEntry>? watchedItems = null,
        Func<string, int, int, NextEpisodeResolution>? nextEpisodeResolver = null)
    {
        var watchedByKey = new Dictionary<string, List<WatchedItemEntry>>(StringComparer.OrdinalIgnoreCase);
        if (watchedItems is not null)
        {
            foreach (var wi in watchedItems)
            {
                var k = NormalizeContentKey(wi.ContentId);
                if (string.IsNullOrEmpty(k)) continue;
                if (!watchedByKey.TryGetValue(k, out var list))
                {
                    list = new List<WatchedItemEntry>();
                    watchedByKey[k] = list;
                }
                list.Add(wi);
            }
        }

        var groups = new Dictionary<string, List<WatchProgressEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (predicate is not null && !predicate(entry)) continue;
            var key = entry.NormalizedSeriesKey;
            if (string.IsNullOrEmpty(key)) continue;
            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<WatchProgressEntry>();
                groups[key] = list;
            }
            list.Add(entry);
        }

        var allKeys = new HashSet<string>(groups.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var wk in watchedByKey.Keys)
        {
            allKeys.Add(wk);
        }

        var candidates = new List<WatchProgressEntry>();
        foreach (var key in allKeys)
        {
            groups.TryGetValue(key, out var list);
            watchedByKey.TryGetValue(key, out var wItems);

            if (list is null || list.Count == 0)
            {
                // Série presente apenas em WatchedItems (ex.: sincronizada de Supabase/Trakt/Simkl):
                // só emite card NextUp diretamente se houver resolver em memória confirmando o próximo episódio.
                if (nextEpisodeResolver is null || wItems is null || wItems.Count == 0) continue;

                var (wSeedS, wSeedE, wSeedTs, _, wBest) = ResolveEffectiveCompletedSeed(null, wItems);
                if (wBest is null || wSeedS <= 0 || wSeedE <= 0) continue;

                var res = nextEpisodeResolver(key, wSeedS, wSeedE);
                if (!res.HasKnownCatalog || !res.HasNextEpisode || res.NextSeason <= 0 || res.NextEpisode <= 0) continue;

                var cType = IsSeriesContentType(wBest.ContentType) ? wBest.ContentType : "series";
                var cleanName = wItems
                    .Select(w => CleanWatchedSeriesName(w.Title, string.Empty))
                    .FirstOrDefault(IsNonRawName)
                    ?? CleanWatchedSeriesName(wBest.Title, key);

                var syntheticCard = new WatchProgressEntry
                {
                    ProgressKey = BuildProgressKey(key, res.NextSeason, res.NextEpisode),
                    ContentId = key,
                    ContentType = cType,
                    VideoId = !string.IsNullOrWhiteSpace(res.NextVideoId) ? res.NextVideoId! : $"{key}:{res.NextSeason}:{res.NextEpisode}",
                    Name = cleanName,
                    Season = res.NextSeason,
                    Episode = res.NextEpisode,
                    EpisodeTitle = res.NextEpisodeTitle,
                    PositionMs = 0,
                    DurationMs = 0,
                    LastWatchedMs = wSeedTs,
                    NextAiredReleasedMs = res.NextReleasedMs,
                    IsNextUp = true
                };
                if (predicate is null || predicate(syntheticCard))
                {
                    candidates.Add(syntheticCard);
                }
                continue;
            }

            bool isSeries = list.Any(e => e.Season is > 0 && e.Episode is > 0) ||
                            list.Any(e => IsSeriesContentType(e.ContentType)) ||
                            (wItems is not null && wItems.Any(w => w.Season is > 0 && w.Episode is > 0));

            if (!isSeries)
            {
                // Filme: mantém o progresso em andamento mais recente, desde que não tenha sido concluído depois
                var latestInProgress = list
                    .Where(e => !e.IsCompleted && e.PositionMs > 0)
                    .OrderByDescending(e => e.LastWatchedMs)
                    .FirstOrDefault();
                if (latestInProgress is null) continue;

                long latestCompletedTs = list
                    .Where(e => e.IsCompleted)
                    .Select(e => e.LastWatchedMs)
                    .DefaultIfEmpty(-1)
                    .Max();
                if (wItems is not null)
                {
                    long wmTs = wItems
                        .Where(w => w.Season is null or <= 0)
                        .Select(w => w.WatchedAtMs)
                        .DefaultIfEmpty(-1)
                        .Max();
                    if (wmTs > latestCompletedTs) latestCompletedTs = wmTs;
                }

                if (latestInProgress.LastWatchedMs >= latestCompletedTs)
                {
                    candidates.Add(latestInProgress);
                }
                continue;
            }

            // Série: resolve o episódio concluído efetivo (mais avançado OU rewatch mais recente, paridade Nuvio Android applyRewatchRunPositions)
            var (seedS, seedE, seedTs, seedProgTemplate, _) = ResolveEffectiveCompletedSeed(list, wItems);

            var latestIp = list
                .Where(e => !e.IsCompleted && e.PositionMs > 0 && e.Season is > 0 && e.Episode is > 0)
                .OrderByDescending(e => e.LastWatchedMs)
                .FirstOrDefault();

            if (latestIp is not null)
            {
                int ipS = latestIp.Season!.Value;
                int ipE = latestIp.Episode!.Value;
                bool isAheadOrSame = seedS < 0 || ipS > seedS || (ipS == seedS && ipE >= seedE);
                bool activelyRewatchedAfter = seedTs >= 0 && latestIp.LastWatchedMs > seedTs;

                if (isAheadOrSame || activelyRewatchedAfter)
                {
                    candidates.Add(latestIp);
                    continue;
                }
            }

            // Nenhum episódio em andamento válido mais recente -> avança para o Próximo Episódio (NextUp)
            if (seedS > 0 && seedE > 0)
            {
                var template = seedProgTemplate ?? list.OrderByDescending(e => e.LastWatchedMs).First();
                var richName = list
                    .Select(e => e.Name)
                    .FirstOrDefault(IsNonRawName)
                    ?? template.Name;
                var richPoster = list.Select(e => e.Poster).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) ?? template.Poster;
                var richBackdrop = list.Select(e => e.Backdrop).FirstOrDefault(b => !string.IsNullOrWhiteSpace(b)) ?? template.Backdrop;
                var richLogo = list.Select(e => e.Logo).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? template.Logo;

                int nextS = 0;
                int nextE = 0;
                string? nextVideoId = null;
                string? nextEpTitle = null;
                long? nextReleasedMs = null;
                bool hasVerifiedNext = false;

                // Paridade com Nuvio Android (`resolveNextUpVideoFromMeta` + `applyRewatchRunPositions`):
                // NUNCA sintetiza `seedE + 1` às cegas! Um card NextUp só é exibido quando o catálogo
                // real da série (via resolver em memória ou verificação persistida para o mesmo seed)
                // confirma que existe um próximo episódio já lançado.
                if (nextEpisodeResolver is not null)
                {
                    var res = nextEpisodeResolver(key, seedS, seedE);
                    if (res.HasKnownCatalog)
                    {
                        if (!res.HasNextEpisode)
                        {
                            continue;
                        }
                        nextS = res.NextSeason;
                        nextE = res.NextEpisode;
                        nextVideoId = res.NextVideoId;
                        nextEpTitle = res.NextEpisodeTitle;
                        nextReleasedMs = res.NextReleasedMs;
                        hasVerifiedNext = true;
                    }
                }

                if (!hasVerifiedNext)
                {
                    var verifiedEntry = list.FirstOrDefault(e =>
                        e.HasNextAiredEpisode.HasValue &&
                        e.NextUpVerifiedSeason == seedS &&
                        e.NextUpVerifiedEpisode == seedE);

                    if (verifiedEntry is not null &&
                        verifiedEntry.HasNextAiredEpisode == true &&
                        verifiedEntry.NextAiredSeason is > 0 &&
                        verifiedEntry.NextAiredEpisode is > 0)
                    {
                        nextS = verifiedEntry.NextAiredSeason.Value;
                        nextE = verifiedEntry.NextAiredEpisode.Value;
                        nextVideoId = verifiedEntry.NextAiredVideoId;
                        nextEpTitle = verifiedEntry.NextAiredEpisodeTitle;
                        nextReleasedMs = verifiedEntry.NextAiredReleasedMs;
                        hasVerifiedNext = true;
                    }
                }

                if (!hasVerifiedNext || nextS <= 0 || nextE <= 0)
                {
                    continue;
                }

                candidates.Add(template with
                {
                    Name = richName,
                    Poster = richPoster,
                    Backdrop = richBackdrop,
                    Logo = richLogo,
                    ProgressKey = BuildProgressKey(template.ContentId, nextS, nextE),
                    VideoId = !string.IsNullOrWhiteSpace(nextVideoId) ? nextVideoId! : BuildNextEpisodeVideoId(template, nextS, nextE),
                    Season = nextS,
                    Episode = nextE,
                    EpisodeTitle = nextEpTitle,
                    PositionMs = 0,
                    DurationMs = 0,
                    LastWatchedMs = Math.Max(seedTs, template.LastWatchedMs),
                    NextAiredReleasedMs = nextReleasedMs,
                    IsNextUp = true
                });
            }
        }

        // Deduplicação final por título normalizado entre IDs distintos da mesma série
        // (ex.: kitsu:47083 "Blue Box" T1 E5 vs tt30093910 "Blue Box" T2 E6 -> mantém somente a última visualização!)
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var deduped = CollapseDuplicateTitleCandidates(candidates, nowMs);

        return deduped
            .OrderByDescending(c => c.GetEffectiveSortTimestampMs(nowMs))
            .ThenByDescending(c => c.LastWatchedMs)
            .Take(maxCount)
            .ToList();
    }

    /// <summary>
    /// Resolve o episódio concluído que serve de semente (NextUp) para uma série:
    /// - Por padrão, usa o episódio mais avançado `(Season, Episode)` já assistido (evita voltar para trás por entradas antigas).
    /// - Paridade Nuvio Android (`applyRewatchRunPositions`): se o usuário estiver REASSISTINDO uma série já concluída
    ///   (isto é, o episódio concluído com timestamp MAIS RECENTE é estritamente mais novo que o episódio mais avançado,
    ///   ex.: já tinha visto S01E12 meses atrás e acabou de concluir S01E01 hoje), a semente passa a ser o episódio
    ///   reassistido (S01E01 -> NextUp oferece S01E02!).
    /// </summary>
    private static (int Season, int Episode, long TimestampMs, WatchProgressEntry? ProgTemplate, WatchedItemEntry? WatchedTemplate)
        ResolveEffectiveCompletedSeed(IReadOnlyList<WatchProgressEntry>? progressList, IReadOnlyList<WatchedItemEntry>? watchedList)
    {
        int furthestS = -1, furthestE = -1;
        long furthestTs = -1;
        WatchProgressEntry? furthestProg = null;
        WatchedItemEntry? furthestWatched = null;

        int recentS = -1, recentE = -1;
        long recentTs = -1;
        WatchProgressEntry? recentProg = null;
        WatchedItemEntry? recentWatched = null;

        if (progressList is not null)
        {
            foreach (var e in progressList)
            {
                if (!e.IsCompleted || e.Season is not > 0 || e.Episode is not > 0) continue;
                int s = e.Season.Value;
                int ep = e.Episode.Value;
                long ts = e.LastWatchedMs;

                if (s > furthestS || (s == furthestS && ep > furthestE) || (s == furthestS && ep == furthestE && ts > furthestTs))
                {
                    furthestS = s;
                    furthestE = ep;
                    furthestTs = ts;
                    furthestProg = e;
                }

                if (ts > recentTs || (ts == recentTs && (s > recentS || (s == recentS && ep > recentE))))
                {
                    recentS = s;
                    recentE = ep;
                    recentTs = ts;
                    recentProg = e;
                }
            }
        }

        if (watchedList is not null)
        {
            foreach (var w in watchedList)
            {
                if (w.Season is not > 0 || w.Episode is not > 0) continue;
                int s = w.Season.Value;
                int ep = w.Episode.Value;
                long ts = w.WatchedAtMs;

                if (s > furthestS || (s == furthestS && ep > furthestE) || (s == furthestS && ep == furthestE && ts > furthestTs))
                {
                    furthestS = s;
                    furthestE = ep;
                    furthestTs = ts;
                    furthestWatched = w;
                }

                if (ts > recentTs || (ts == recentTs && (s > recentS || (s == recentS && ep > recentE))))
                {
                    recentS = s;
                    recentE = ep;
                    recentTs = ts;
                    recentWatched = w;
                    // Se há um WatchProgressEntry do mesmo (s, ep), preserva-o como template
                    if (progressList is not null)
                    {
                        var matchProg = progressList.FirstOrDefault(p => p.IsCompleted && p.Season == s && p.Episode == ep);
                        if (matchProg is not null) recentProg = matchProg;
                    }
                }
            }
        }

        // Rewatch ativo: um episódio anterior foi concluído ESTRITAMENTE DEPOIS do episódio mais avançado da série
        bool isActiveRewatch = recentS > 0 && recentE > 0 &&
                               furthestS > 0 && furthestE > 0 &&
                               recentTs > furthestTs &&
                               (recentS < furthestS || (recentS == furthestS && recentE < furthestE));

        if (isActiveRewatch)
        {
            return (recentS, recentE, recentTs, recentProg ?? furthestProg, recentWatched ?? furthestWatched);
        }

        return (furthestS, furthestE, furthestTs, furthestProg, furthestWatched);
    }

    /// <summary>
    /// Resolve o episódio concluído efetivo (respeitando rewatch ativo!) para uma série específica.
    /// Usado por ReconcileSeriesNextUpFromMeta para nunca regredir um rewatch para o último episódio antigo.
    /// </summary>
    public static (int Season, int Episode, string? VideoId) ResolveEffectiveCompletedEpisodeForSeries(
        IReadOnlyList<WatchProgressEntry> watchProgress,
        IReadOnlyList<WatchedItemEntry>? watchedItems,
        string seriesKey)
    {
        var normKey = NormalizeContentKey(seriesKey);
        if (string.IsNullOrEmpty(normKey)) return (-1, -1, null);

        var progForSeries = watchProgress
            .Where(e => string.Equals(e.NormalizedSeriesKey, normKey, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var watchedForSeries = watchedItems?
            .Where(w => string.Equals(NormalizeContentKey(w.ContentId), normKey, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var (s, ep, _, progTemplate, _) = ResolveEffectiveCompletedSeed(progForSeries, watchedForSeries);
        if (s <= 0 || ep <= 0) return (-1, -1, null);

        var exactProg = progForSeries.FirstOrDefault(p => p.IsCompleted && p.Season == s && p.Episode == ep);
        return (s, ep, exactProg?.VideoId ?? progTemplate?.VideoId);
    }

    private static string NormalizeTitleForDedup(string? name)
    {
        if (!IsNonRawName(name)) return string.Empty;
        var clean = CleanWatchedSeriesName(name, string.Empty);
        if (string.IsNullOrWhiteSpace(clean)) return string.Empty;
        var decomposed = clean.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            var cat = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.Length >= 3 ? sb.ToString() : string.Empty;
    }

    private static List<WatchProgressEntry> CollapseDuplicateTitleCandidates(List<WatchProgressEntry> candidates, long nowMs)
    {
        if (candidates.Count <= 1) return candidates;
        var byTitle = new Dictionary<string, WatchProgressEntry>(StringComparer.Ordinal);
        var unkeyed = new List<WatchProgressEntry>();

        foreach (var c in candidates)
        {
            bool isSeries = (c.Season is > 0 && c.Episode is > 0) || IsSeriesContentType(c.ContentType);
            var normTitle = NormalizeTitleForDedup(c.Name);
            if (string.IsNullOrEmpty(normTitle))
            {
                unkeyed.Add(c);
                continue;
            }
            var bucketKey = $"{(isSeries ? "s" : "m")}:{normTitle}";
            if (!byTitle.TryGetValue(bucketKey, out var cur))
            {
                byTitle[bucketKey] = c;
                continue;
            }

            // Mantém a atividade mais recente (ou episódio recém-lançado promovido); em empate, prefere temporada/ep maior e arte rica
            long curSort = cur.GetEffectiveSortTimestampMs(nowMs);
            long candSort = c.GetEffectiveSortTimestampMs(nowMs);
            bool candWins = candSort > curSort ||
                            (candSort == curSort && c.LastWatchedMs > cur.LastWatchedMs) ||
                            (candSort == curSort && c.LastWatchedMs == cur.LastWatchedMs &&
                             ((c.Season ?? 0) > (cur.Season ?? 0) ||
                              ((c.Season ?? 0) == (cur.Season ?? 0) && (c.Episode ?? 0) > (cur.Episode ?? 0))));
            if (candWins)
            {
                byTitle[bucketKey] = c with
                {
                    Poster = !string.IsNullOrWhiteSpace(c.Poster) ? c.Poster : cur.Poster,
                    Backdrop = !string.IsNullOrWhiteSpace(c.Backdrop) ? c.Backdrop : cur.Backdrop,
                    Logo = !string.IsNullOrWhiteSpace(c.Logo) ? c.Logo : cur.Logo
                };
            }
            else
            {
                byTitle[bucketKey] = cur with
                {
                    Poster = !string.IsNullOrWhiteSpace(cur.Poster) ? cur.Poster : c.Poster,
                    Backdrop = !string.IsNullOrWhiteSpace(cur.Backdrop) ? cur.Backdrop : c.Backdrop,
                    Logo = !string.IsNullOrWhiteSpace(cur.Logo) ? cur.Logo : c.Logo
                };
            }
        }

        unkeyed.AddRange(byTitle.Values);
        return unkeyed;
    }

    /// <summary>
    /// Extracts completed-series NextUp seeds (matching Nuvio Android `observeNextUpSeeds` + `buildLightweightNextUpItems`):
    /// returns every series whose latest activity is a completed episode — across BOTH `WatchProgress` AND `WatchedItems` —
    /// so the background enrichment pipeline can validate the real next aired episode against metadata.
    /// </summary>
    public static List<WatchProgressEntry> ExtractCompletedSeriesSeeds(
        IEnumerable<WatchProgressEntry> entries,
        IEnumerable<WatchedItemEntry>? watchedItems = null,
        int maxCount = 32)
    {
        var watchedByKey = new Dictionary<string, List<WatchedItemEntry>>(StringComparer.OrdinalIgnoreCase);
        if (watchedItems is not null)
        {
            foreach (var wi in watchedItems)
            {
                var k = NormalizeContentKey(wi.ContentId);
                if (string.IsNullOrEmpty(k)) continue;
                if (!watchedByKey.TryGetValue(k, out var list))
                {
                    list = new List<WatchedItemEntry>();
                    watchedByKey[k] = list;
                }
                list.Add(wi);
            }
        }

        var groups = new Dictionary<string, List<WatchProgressEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var key = entry.NormalizedSeriesKey;
            if (string.IsNullOrEmpty(key)) continue;
            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<WatchProgressEntry>();
                groups[key] = list;
            }
            list.Add(entry);
        }

        var allKeys = new HashSet<string>(groups.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var wk in watchedByKey.Keys)
        {
            allKeys.Add(wk);
        }

        var seeds = new List<WatchProgressEntry>();
        foreach (var key in allKeys)
        {
            groups.TryGetValue(key, out var list);
            watchedByKey.TryGetValue(key, out var wEps);

            if (list is null || list.Count == 0)
            {
                // Série existente apenas em WatchedItems (Supabase watched_items / Trakt / Simkl)
                if (wEps is null || wEps.Count == 0) continue;

                var (wSeedS, wSeedE, wSeedTs, _, wBest) = ResolveEffectiveCompletedSeed(null, wEps);
                if (wBest is null || wSeedS <= 0 || wSeedE <= 0) continue;

                var cleanTitle = wEps
                    .Select(w => CleanWatchedSeriesName(w.Title, string.Empty))
                    .FirstOrDefault(IsNonRawName)
                    ?? CleanWatchedSeriesName(wBest.Title, key);
                var cType = IsSeriesContentType(wBest.ContentType) ? wBest.ContentType : "series";

                seeds.Add(new WatchProgressEntry
                {
                    ProgressKey = BuildProgressKey(key, wSeedS, wSeedE),
                    ContentId = key,
                    ContentType = cType,
                    VideoId = $"{key}:{wSeedS}:{wSeedE}",
                    Name = cleanTitle,
                    Season = wSeedS,
                    Episode = wSeedE,
                    PositionMs = 1,
                    DurationMs = 1,
                    LastWatchedMs = wSeedTs
                });
                continue;
            }

            bool isSeries = list.Any(e => e.Season is > 0 && e.Episode is > 0) ||
                            list.Any(e => IsSeriesContentType(e.ContentType)) ||
                            (wEps is not null && wEps.Any(w => w.Season is > 0 && w.Episode is > 0));
            if (!isSeries) continue;

            var (seedS, seedE, seedTs, seedProgTemplate, _) = ResolveEffectiveCompletedSeed(list, wEps);
            if (seedS <= 0 || seedE <= 0) continue;

            var latestIp = list
                .Where(e => !e.IsCompleted && e.PositionMs > 0 && e.Season is > 0 && e.Episode is > 0)
                .OrderByDescending(e => e.LastWatchedMs)
                .FirstOrDefault();

            if (latestIp is not null)
            {
                int ipS = latestIp.Season!.Value;
                int ipE = latestIp.Episode!.Value;
                bool isAheadOrSame = ipS > seedS || (ipS == seedS && ipE >= seedE);
                bool activelyRewatchedAfter = seedTs >= 0 && latestIp.LastWatchedMs > seedTs;
                if (isAheadOrSame || activelyRewatchedAfter)
                {
                    continue;
                }
            }

            var template = seedProgTemplate ?? list.OrderByDescending(e => e.LastWatchedMs).First();
            var verifiedEntry = list.FirstOrDefault(e =>
                e.HasNextAiredEpisode.HasValue &&
                e.NextUpVerifiedSeason == seedS &&
                e.NextUpVerifiedEpisode == seedE);

            seeds.Add(template with
            {
                Season = seedS,
                Episode = seedE,
                LastWatchedMs = Math.Max(seedTs, template.LastWatchedMs),
                NextUpVerifiedSeason = verifiedEntry?.NextUpVerifiedSeason,
                NextUpVerifiedEpisode = verifiedEntry?.NextUpVerifiedEpisode,
                HasNextAiredEpisode = verifiedEntry?.HasNextAiredEpisode,
                NextAiredSeason = verifiedEntry?.NextAiredSeason,
                NextAiredEpisode = verifiedEntry?.NextAiredEpisode,
                NextAiredVideoId = verifiedEntry?.NextAiredVideoId,
                NextAiredEpisodeTitle = verifiedEntry?.NextAiredEpisodeTitle,
                NextAiredReleasedMs = verifiedEntry?.NextAiredReleasedMs
            });
        }

        return seeds
            .OrderByDescending(s => s.LastWatchedMs)
            .Take(maxCount)
            .ToList();
    }
}

public sealed record LibraryItem
{
    public string Id { get; init; } = string.Empty;
    public string Type { get; init; } = "movie";
    public string Name { get; init; } = string.Empty;
    public string? Poster { get; init; }
    public string? Background { get; init; }
    public string? Logo { get; init; }
    public string? Description { get; init; }
    public string? ReleaseInfo { get; init; }
    public string? ImdbRating { get; init; }
    public List<string> Genres { get; init; } = new();
    public string AddonBaseUrl { get; init; } = string.Empty;
    public long AddedAtMs { get; init; }

    public CatalogItem ToCatalogItem() => new()
    {
        Id = Id,
        Type = Type,
        Name = Name,
        Poster = Poster,
        Background = Background,
        Logo = Logo,
        Description = Description,
        ReleaseInfo = ReleaseInfo,
        ImdbRating = ImdbRating,
        Genres = Genres,
        AddonBaseUrl = AddonBaseUrl
    };
}

public sealed record WatchedItemEntry
{
    public string ContentId { get; init; } = string.Empty;
    public string ContentType { get; init; } = "movie";
    public string Title { get; init; } = string.Empty;
    public int? Season { get; init; }
    public int? Episode { get; init; }
    public long WatchedAtMs { get; init; }
}

public sealed record HomeCatalogOrderEntry
{
    public string AddonId { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string CatalogId { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public int Order { get; init; }
    public string CustomTitle { get; init; } = string.Empty;
}

public sealed record TmdbCollectionInfo
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Overview { get; init; }
    public string? Poster { get; init; }
    public string? Backdrop { get; init; }
    public List<CatalogItem> Parts { get; init; } = new();
}

public sealed record SyncedCollectionSummary
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? Backdrop { get; init; }
    public List<CatalogItem> Items { get; init; } = new();
}

public sealed record AppUserSettings
{
    public string AppLanguage { get; init; } = "pt-BR";
    public string PreferredAudioLanguage { get; init; } = "pt";
    public string PreferredSubtitleLanguage { get; init; } = "pt";
    public int SubtitleFontSize { get; init; } = 36;
    public string SubtitleColorHex { get; init; } = "#FFFFFF";
    public float SubtitleBackgroundAlpha { get; init; } = 0.72f;
    public bool SubtitleBold { get; init; }
    public bool SubtitleOutlineEnabled { get; init; } = true;
    public string SubtitleOutlineColorHex { get; init; } = "#000000";
    public float SubtitleTextOpacity { get; init; } = 1.0f;
    public int SubtitleBottomOffset { get; init; } = 5;
    public int PreferredAspectModeIndex { get; init; }
    public float DefaultPlaybackSpeed { get; init; } = 1.0f;
    public bool OsdClockEnabled { get; init; } = true;
    public bool PauseOverlayEnabled { get; init; } = true;
    public bool HideUnsafeTizenStreams { get; init; }
    public bool AutoNextEpisode { get; init; } = true;
    public bool EnrichMetadataWithTmdbPtBr { get; init; } = true;
    public bool ForceLocalProxy { get; init; }
    public bool AutoPlayBestSource { get; init; }
    public string AccentTheme { get; init; } = "ocean";
    public string LastStreamAddonName { get; init; } = string.Empty;
    public string LastStreamQualityHint { get; init; } = string.Empty;
    public string LastStreamBingeGroup { get; init; } = string.Empty;
    public bool AnimeSkipEnabled { get; init; } = true;
    public string AnimeSkipClientId { get; init; } = string.Empty;
    public bool AnimeSkipAutoSkipIntro { get; init; }
    public bool StillWatchingEnabled { get; init; } = true;
    public int StillWatchingThreshold { get; init; } = 3;
    public int StillWatchingMinutes { get; init; } = 240;
    public bool SubtitleSdhFilter { get; init; }
    public bool SubtitleAutoSyncEnabled { get; init; } = true;
    public bool TraktScrobbleEnabled { get; init; } = true;
    public bool SimklScrobbleEnabled { get; init; } = true;
    public bool MdbListEnabled { get; init; } = true;
    public string MdbListApiKey { get; init; } = string.Empty;
    public bool MdbListScrobbleEnabled { get; init; } = true;
    public bool MdbListShowOnHero { get; init; }
    public bool MdbListShowImdb { get; init; } = true;
    public bool MdbListShowTrakt { get; init; } = true;
    public bool MdbListShowTmdb { get; init; } = true;
    public bool MdbListShowTomatoes { get; init; } = true;
    public bool MdbListShowAudience { get; init; } = true;
    public bool MdbListShowLetterboxd { get; init; } = true;
    public bool MdbListShowMetacritic { get; init; } = true;
    public bool MdbListShowMal { get; init; } = true;
    public List<string> MdbListRatingOrder { get; init; } = new();
    public List<string> MdbListHiddenListKeys { get; init; } = new();
    public bool AmbientModeEnabled { get; init; } = true;
    public int AmbientModeTimeoutMinutes { get; init; } = AmbientModeConstants.DefaultTimeoutMinutes;
    public List<string> AmbientModeCatalogKeys { get; init; } = new();
    public bool DebridEnabled { get; init; } = true;
    public string PreferredDebridProvider { get; init; } = "auto";
    public int DebridPreResolveLimit { get; init; } = 2;
    public string CalendarViewMode { get; init; } = "month";

    public IReadOnlyList<string> GetEffectiveMdbListRatingOrder()
    {
        var result = new List<string>(MdbListRatings.DefaultRatingOrder.Length);
        if (MdbListRatingOrder is { Count: > 0 })
        {
            foreach (var raw in MdbListRatingOrder)
            {
                var norm = (raw ?? string.Empty).Trim().ToLowerInvariant();
                if (Array.IndexOf(MdbListRatings.DefaultRatingOrder, norm) >= 0 && !result.Contains(norm))
                {
                    result.Add(norm);
                }
            }
        }
        foreach (var def in MdbListRatings.DefaultRatingOrder)
        {
            if (!result.Contains(def)) result.Add(def);
        }
        return result;
    }
}

public sealed record TraktAuthSession
{
    public string AccessToken { get; init; } = string.Empty;
    public string RefreshToken { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public long ExpiresAtEpochSec { get; init; }
    public bool IsAuthenticated => !string.IsNullOrWhiteSpace(AccessToken);
}

public sealed record SimklAuthSession
{
    public string AccessToken { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public long? AccountId { get; init; }
    public string AccountType { get; init; } = string.Empty;
    public bool IsAuthenticated => !string.IsNullOrWhiteSpace(AccessToken);
}

public sealed record MdbListAuthSession
{
    public string AccessToken { get; init; } = string.Empty;
    public string RefreshToken { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public long? UserId { get; init; }
    public bool IsSupporter { get; init; }
    public long ExpiresAtEpochSec { get; init; }
    public bool IsAuthenticated => !string.IsNullOrWhiteSpace(AccessToken);
}

public sealed record MdbListRatings
{
    public static readonly string[] DefaultRatingOrder =
    {
        "imdb", "trakt", "tmdb", "tomatoes", "audience", "letterboxd", "metacritic", "mal"
    };

    public double? Imdb { get; init; }
    public int? Trakt { get; init; }
    public int? Tmdb { get; init; }
    public int? Tomatoes { get; init; }
    public int? Audience { get; init; }
    public double? Letterboxd { get; init; }
    public int? Metacritic { get; init; }
    public double? Mal { get; init; }
    public bool TomatoesCertified { get; init; }
    public bool AudienceCertified { get; init; }

    public bool HasAnyRating =>
        Imdb is > 0 || Trakt is > 0 || Tmdb is > 0 || Tomatoes is > 0 ||
        Audience is > 0 || Letterboxd is > 0 || Metacritic is > 0 || Mal is > 0;
}

public sealed record MdbListLibraryList
{
    public string Key { get; init; } = string.Empty;
    public long Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Kind { get; init; } = "personal"; // personal, dynamic, external, liked, trakt, simkl
    public string? Description { get; init; }
    public List<LibraryItem> Items { get; init; } = new();
}

public sealed record TraktUserStats
{
    public int MoviesWatched { get; init; }
    public int ShowsWatched { get; init; }
    public int EpisodesWatched { get; init; }
    public int TotalWatchedHours { get; init; }
}

public sealed record RememberedStreamSource
{
    public string SeriesKey { get; init; } = string.Empty;
    public string BingeGroup { get; init; } = string.Empty;
    public string ReleaseGroup { get; init; } = string.Empty;
    public string AddonName { get; init; } = string.Empty;
    public string Filename { get; init; } = string.Empty;
    public string QualityHint { get; init; } = string.Empty;
    public string Resolution { get; init; } = string.Empty;
    public bool PreferPortugueseOrDub { get; init; }
    public long UpdatedAtMs { get; init; }
}

public sealed record AppPersistedState
{
    public NuvioServerConfig ServerConfig { get; init; } = new();
    public NuvioAuthSession? AuthSession { get; init; }
    public TraktAuthSession? TraktSession { get; init; }
    public SimklAuthSession? SimklSession { get; init; }
    public MdbListAuthSession? MdbListSession { get; init; }
    public int ActiveProfileId { get; init; } = 1;
    public List<NuvioProfile> Profiles { get; init; } = new();
    public List<string> AddonUrls { get; init; } = new();
    public Dictionary<string, string> AddonNames { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public DebridKeys DebridKeys { get; init; } = new();
    public DateTimeOffset? LastSyncAtUtc { get; init; }
    public List<WatchProgressEntry> WatchProgress { get; init; } = new();
    public List<LibraryItem> LibraryItems { get; init; } = new();
    public List<MdbListLibraryList> MdbListLists { get; init; } = new();
    public List<MdbListLibraryList> TraktLists { get; init; } = new();
    public List<MdbListLibraryList> SimklLists { get; init; } = new();
    public TraktUserStats? TraktStats { get; init; }
    public List<WatchedItemEntry> WatchedItems { get; init; } = new();
    public List<HomeCatalogOrderEntry> HomeCatalogOrder { get; init; } = new();
    public List<SyncedCollectionSummary> Collections { get; init; } = new();
    public Dictionary<string, RememberedStreamSource> RememberedSeriesSources { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public AppUserSettings Settings { get; init; } = new();
}

public sealed record DeviceLoginSession
{
    public string DeviceCode { get; init; } = string.Empty;
    public string UserCode { get; init; } = string.Empty;
    public string VerificationUri { get; init; } = string.Empty;
    public string VerificationUriComplete { get; init; } = string.Empty;
    public string DeviceNonce { get; init; } = string.Empty;
    public string ExpiresAt { get; init; } = string.Empty;
    public int PollIntervalSeconds { get; init; } = 3;
    public bool Legacy { get; init; }
}

public sealed record SyncPullResult
{
    public NuvioAuthSession Session { get; init; } = new();
    public string EffectiveOwnerId { get; init; } = string.Empty;
    public int EffectiveProfileId { get; init; } = 1;
    public List<NuvioProfile> Profiles { get; init; } = new();
    public List<string> AddonUrls { get; init; } = new();
    public Dictionary<string, string> AddonNames { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public DebridKeys DebridKeys { get; init; } = new();
    public string MdbListApiKey { get; init; } = string.Empty;
    public string AnimeSkipClientId { get; init; } = string.Empty;
    public HashSet<string> PulledCredentialProviders { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string? ProfileSettingsBlobJson { get; init; }
    public List<WatchProgressEntry> WatchProgress { get; init; } = new();
    public List<LibraryItem> LibraryItems { get; init; } = new();
    public List<WatchedItemEntry> WatchedItems { get; init; } = new();
    public List<HomeCatalogOrderEntry> HomeCatalogOrder { get; init; } = new();
    public List<SyncedCollectionSummary> Collections { get; init; } = new();
}

public sealed record AddonCatalogDescriptor
{
    public string Id { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool HasSearch { get; init; }
    public bool IsSearchOnly { get; init; }
    public bool RequiresExtra { get; init; }
    public bool SupportsSkip { get; init; }
    public int SkipStep { get; init; } = 100;
}

public sealed record AddonManifest
{
    public string BaseUrl { get; init; } = string.Empty;
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string? Description { get; init; }
    public List<string> Types { get; init; } = new();
    public List<string> Resources { get; init; } = new();
    public List<string> StreamTypes { get; init; } = new();
    public List<string> SubtitleTypes { get; init; } = new();
    public List<string> MetaTypes { get; init; } = new();
    public List<string> IdPrefixes { get; init; } = new();
    public List<string> MetaIdPrefixes { get; init; } = new();
    public List<string> StreamIdPrefixes { get; init; } = new();
    public List<AddonCatalogDescriptor> Catalogs { get; init; } = new();

    public bool SupportsStream(string type) =>
        Resources.Contains("stream", StringComparer.OrdinalIgnoreCase) &&
        (StreamTypes.Count == 0
            ? (Types.Count == 0 || Types.Contains(type, StringComparer.OrdinalIgnoreCase))
            : StreamTypes.Contains(type, StringComparer.OrdinalIgnoreCase));

    public bool SupportsSubtitles(string type) =>
        Resources.Contains("subtitles", StringComparer.OrdinalIgnoreCase) &&
        (SubtitleTypes.Count == 0
            ? (Types.Count == 0 || Types.Contains(type, StringComparer.OrdinalIgnoreCase))
            : SubtitleTypes.Contains(type, StringComparer.OrdinalIgnoreCase));

    public bool SupportsMeta(string type) =>
        Resources.Contains("meta", StringComparer.OrdinalIgnoreCase) &&
        (MetaTypes.Count == 0
            ? (Types.Count == 0 || Types.Contains(type, StringComparer.OrdinalIgnoreCase))
            : MetaTypes.Contains(type, StringComparer.OrdinalIgnoreCase));

    public bool MatchesIdPrefix(string id, List<string>? resourcePrefixes = null)
    {
        var prefixes = resourcePrefixes is { Count: > 0 } ? resourcePrefixes : IdPrefixes;
        if (prefixes.Count == 0 || string.IsNullOrWhiteSpace(id)) return true;
        return prefixes.Any(p => !string.IsNullOrWhiteSpace(p) && id.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record CatalogItem
{
    public string Id { get; init; } = string.Empty;
    public string Type { get; init; } = "movie";
    public string Name { get; init; } = string.Empty;
    public string? Poster { get; init; }
    public string? Background { get; init; }
    public string? Logo { get; init; }
    public string? Description { get; init; }
    public string? ReleaseInfo { get; init; }
    public string? Released { get; init; }
    public string? Status { get; init; }
    public string? ImdbRating { get; init; }
    public List<string> Genres { get; init; } = new();
    public string AddonBaseUrl { get; init; } = string.Empty;
    public bool HasCleanTextlessPoster { get; init; }
    public bool HasCleanTextlessBackground { get; init; }
    public string? PosterShape { get; init; }
    public bool IsSourceLandscape { get; init; }
    public string? TmdbId { get; init; }
    public string? LandscapePoster { get; init; }
    public string? Certification { get; init; }

    /// <summary>
    /// Verdadeiro quando o filme ou série já foi lançado até a data atual (UTC).
    /// Filtra títulos com status não lançado (Planned, In Production, Post Production, Rumored)
    /// ou data/ano de lançamento no futuro.
    /// </summary>
    public bool IsReleased => IsReleasedAsOf(DateTime.UtcNow.Date);

    public bool IsReleasedAsOf(DateTime utcTodayDate)
    {
        if (!string.IsNullOrWhiteSpace(Status))
        {
            var st = Status.Trim().ToLowerInvariant();
            if (st is "planned" or "rumored" or "in production" or "post production" or "upcoming" or "announced" or "pilot" or "canceled" or "cancelled")
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(Released) &&
            DateTimeOffset.TryParse(
                Released,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal,
                out var relDt))
        {
            return relDt.UtcDateTime.Date <= utcTodayDate.Date;
        }

        if (!string.IsNullOrWhiteSpace(ReleaseInfo))
        {
            var ri = ReleaseInfo.Trim();
            if (ri.Length >= 10 &&
                DateTimeOffset.TryParse(
                    ri[..10],
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal,
                    out var riDt))
            {
                return riDt.UtcDateTime.Date <= utcTodayDate.Date;
            }

            if (ri.Length >= 4 &&
                char.IsDigit(ri[0]) && char.IsDigit(ri[1]) && char.IsDigit(ri[2]) && char.IsDigit(ri[3]) &&
                int.TryParse(ri[..4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int year) &&
                year > utcTodayDate.Year)
            {
                return false;
            }
        }

        return true;
    }

    public bool IsLandscapePoster =>
        string.Equals(PosterShape, "landscape", StringComparison.OrdinalIgnoreCase) ||
        (!string.IsNullOrWhiteSpace(Poster) &&
         (Poster.Contains("/landscape/", StringComparison.OrdinalIgnoreCase) ||
          Poster.Contains("shape=landscape", StringComparison.OrdinalIgnoreCase) ||
          Poster.Contains("shape%3Dlandscape", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Verdadeiro quando o item já possui arte limpa (sem texto/logo embutido) confirmada pelo TMDB
    /// para evitar chamadas redundantes e troca visual de imagens após o carregamento.
    /// </summary>
    public bool HasCompleteHomeArt =>
        IsSourceLandscape
            ? (HasCleanTextlessBackground && !string.IsNullOrWhiteSpace(Background) && !string.IsNullOrWhiteSpace(Logo))
            : (HasCleanTextlessPoster && !string.IsNullOrWhiteSpace(Poster) && !string.IsNullOrWhiteSpace(Logo));

    public bool HasHeroArt =>
        !string.IsNullOrWhiteSpace(Background) && !string.IsNullOrWhiteSpace(Logo);
}

public sealed record CatalogRowData
{
    public string Key { get; init; } = string.Empty;
    public string CatalogId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Type { get; init; } = "movie";
    public string AddonBaseUrl { get; init; } = string.Empty;
    public bool SupportsSkip { get; init; }
    public int SkipStep { get; init; } = 100;
    public int NextSkip { get; init; }
    public bool HasMore { get; init; }
    public List<CatalogItem> Items { get; init; } = new();

    public bool IsLandscapeRow =>
        Items.Count > 0 &&
        Items.Take(6).Count(i => i.IsSourceLandscape || i.IsLandscapePoster) * 2 >= Math.Min(6, Items.Count);
}

public sealed record EpisodeItem
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public int Season { get; init; }
    public int Episode { get; init; }
    public string? Overview { get; init; }
    public string? Thumbnail { get; init; }
    public string? Released { get; init; }
    public bool? Available { get; init; }
    public int? RuntimeMinutes { get; init; }
    public string? Rating { get; init; }

    /// <summary>
    /// Returns true if the episode has already aired (or has no release date); returns false for future/unreleased air dates.
    /// </summary>
    public bool IsReleased
    {
        get
        {
            if (Available == false) return false;
            if (string.IsNullOrWhiteSpace(Released)) return true;
            if (DateTimeOffset.TryParse(
                Released,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal,
                out var dt))
            {
                return dt.UtcDateTime.Date <= DateTime.UtcNow.Date;
            }
            return true;
        }
    }

    /// <summary>
    /// Strict airing check matching Nuvio Android `isNextUpEpisodeUnaired`:
    /// an episode with `Available == false` or a future air date is unaired;
    /// an episode with no release date is treated as unaired unless explicitly marked `Available == true`.
    /// </summary>
    public bool IsAiredForNextUp
    {
        get
        {
            if (Available == false) return false;
            if (string.IsNullOrWhiteSpace(Released)) return Available == true;
            if (DateTimeOffset.TryParse(
                Released,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal,
                out var dt))
            {
                return dt.UtcDateTime.Date <= DateTime.UtcNow.Date;
            }
            return Available == true;
        }
    }

    public long? TryGetReleaseUtcMs()
    {
        if (string.IsNullOrWhiteSpace(Released)) return null;
        if (DateTimeOffset.TryParse(
            Released,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal,
            out var dt))
        {
            return dt.ToUnixTimeMilliseconds();
        }
        return null;
    }
}

public sealed record CastMemberItem
{
    public int? TmdbId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Character { get; init; } = string.Empty;
    public string? ProfileUrl { get; init; }
}

public sealed record PersonDetail
{
    public int Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Biography { get; init; }
    public string? ProfileUrl { get; init; }
    public string? KnownForDepartment { get; init; }
    public List<CatalogItem> Movies { get; init; } = new();
    public List<CatalogItem> Series { get; init; } = new();
}

public sealed record TrailerVideoItem
{
    public string Key { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Type { get; init; } = "Trailer";
    public string Language { get; init; } = "en";
    public bool Official { get; init; }
    public string ThumbnailUrl => string.IsNullOrWhiteSpace(Key)
        ? string.Empty
        : $"https://img.youtube.com/vi/{Key}/maxresdefault.jpg";

    public string FallbackThumbnailUrl => string.IsNullOrWhiteSpace(Key)
        ? string.Empty
        : $"https://img.youtube.com/vi/{Key}/mqdefault.jpg";
}

public sealed record MetaDetail
{
    public string Id { get; init; } = string.Empty;
    public string? ImdbId { get; init; }
    public string Type { get; init; } = "movie";
    public string Name { get; init; } = string.Empty;
    public string? Poster { get; init; }
    public string? Background { get; init; }
    public string? Logo { get; init; }
    public string? Description { get; init; }
    public string? ReleaseInfo { get; init; }
    public string? ImdbRating { get; init; }
    public string? Certification { get; init; }
    public string? Runtime { get; init; }
    public List<string> Genres { get; init; } = new();
    public List<string> Cast { get; init; } = new();
    public List<CastMemberItem> CastMembers { get; init; } = new();
    public string? Director { get; init; }
    public int? CollectionId { get; init; }
    public string? CollectionName { get; init; }
    public string? TrailerKey { get; init; }
    public string? TrailerName { get; init; }
    public List<TrailerVideoItem> Trailers { get; init; } = new();
    public List<EpisodeItem> Videos { get; init; } = new();
    public string AddonBaseUrl { get; init; } = string.Empty;

    /// <summary>
    /// Retorna as temporadas da série ordenadas como no Nuvio: Temporadas regulares (1, 2, 3, ...)
    /// seguidas de Especiais (Temporada 0) sempre no final quando existirem.
    /// </summary>
    public List<int> GetOrderedSeasons()
    {
        var regular = Videos
            .Select(v => v.Season)
            .Where(s => s > 0)
            .Distinct()
            .OrderBy(s => s)
            .ToList();
        if (Videos.Any(v => v.Season == 0))
        {
            regular.Add(0);
        }
        return regular;
    }

    /// <summary>
    /// Retorna todos os episódios de todas as temporadas em ordem contínua (T1 -> T2 -> ... -> Especiais no final).
    /// </summary>
    public List<EpisodeItem> GetAllEpisodesInDisplayOrder()
    {
        return Videos
            .Where(v => v.Season >= 0)
            .OrderBy(v => v.Season > 0 ? 0 : 1)
            .ThenBy(v => v.Season)
            .ThenBy(v => v.Episode)
            .ToList();
    }

    /// <summary>
    /// Resolve o próximo episódio já lançado após (currentSeason, currentEpisode) em paridade
    /// com `resolveNextUpVideoFromMeta` + `watchableEpisodes` do Nuvio Android:
    /// - Localiza o episódio assistido por (Season, Episode), por `currentVideoId`, ou por índice global
    ///   (animes com numeração absoluta S1E40 mapeados para múltiplas temporadas no catálogo).
    /// - Ignora temporadas indisponíveis (cujo 1º episódio é futuro ou `Available == false`) e episódios
    ///   sem data de lançamento (a menos que marcados explicitamente como `Available == true`).
    /// - Se não houver episódio posterior lançado (ex.: fim da série no ep 40), retorna
    ///   `HasKnownCatalog = true, HasNextEpisode = false` para ocultar a série do Continue Assistindo.
    /// </summary>
    public NextEpisodeResolution TryResolveNextAiredEpisode(int currentSeason, int currentEpisode, string? currentVideoId = null)
    {
        if (currentSeason <= 0 || currentEpisode <= 0 || Videos.Count == 0)
        {
            return new NextEpisodeResolution(HasKnownCatalog: false, HasNextEpisode: false, 0, 0);
        }

        var episodes = Videos
            .Where(v => v.Season > 0 && v.Episode > 0)
            .OrderBy(v => v.Season)
            .ThenBy(v => v.Episode)
            .ToList();

        if (episodes.Count == 0)
        {
            return new NextEpisodeResolution(HasKnownCatalog: false, HasNextEpisode: false, 0, 0);
        }

        int watchedIndex = episodes.FindIndex(v => v.Season == currentSeason && v.Episode == currentEpisode);

        if (watchedIndex < 0 && !string.IsNullOrWhiteSpace(currentVideoId))
        {
            watchedIndex = episodes.FindIndex(v =>
                string.Equals(v.Id, currentVideoId, StringComparison.OrdinalIgnoreCase));
        }

        if (watchedIndex < 0)
        {
            // Fallback por índice global (animes com numeração absoluta S1 E40 em catálogo multi-temporada)
            var distinctSeasons = episodes.Select(v => v.Season).Distinct().Count();
            if (currentSeason == 1 && distinctSeasons > 1 && currentEpisode > 0)
            {
                int globalIdx = currentEpisode - 1;
                if (globalIdx >= 0 && globalIdx < episodes.Count)
                {
                    watchedIndex = globalIdx;
                }
                else if (currentEpisode >= episodes.Count)
                {
                    return new NextEpisodeResolution(HasKnownCatalog: true, HasNextEpisode: false, 0, 0);
                }
            }
        }

        if (watchedIndex < 0)
        {
            // Seed não encontrado no catálogo (ex.: ep além do fim da série) -> não inventar próximo episódio
            return new NextEpisodeResolution(HasKnownCatalog: true, HasNextEpisode: false, 0, 0);
        }

        // Identifica temporadas cujo 1º episódio ainda não estreou ou está marcado indisponível
        var unavailableSeasons = new HashSet<int>();
        foreach (var grp in episodes.GroupBy(e => e.Season))
        {
            var first = grp.First();
            if (first.Available == false || !first.IsReleased)
            {
                unavailableSeasons.Add(grp.Key);
            }
        }

        int watchedSeason = episodes[watchedIndex].Season;
        var seasonsWithReleaseDates = episodes
            .Where(e => !string.IsNullOrWhiteSpace(e.Released))
            .Select(e => e.Season)
            .ToHashSet();

        EpisodeItem? bestNext = null;
        for (int i = watchedIndex + 1; i < episodes.Count; i++)
        {
            var candidate = episodes[i];
            if (unavailableSeasons.Contains(candidate.Season)) continue;

            bool isSeasonRollover = candidate.Season != watchedSeason;
            bool sameSeasonHasNoDates = !isSeasonRollover && !seasonsWithReleaseDates.Contains(candidate.Season);

            if (sameSeasonHasNoDates)
            {
                if (candidate.Available == false) continue;
            }
            else
            {
                if (!candidate.IsAiredForNextUp) continue;
            }

            // Virada de temporada exige data válida já lançada (ou confirmação explícita Available==true)
            if (isSeasonRollover && string.IsNullOrWhiteSpace(candidate.Released) && candidate.Available != true)
            {
                continue;
            }

            bestNext = candidate;
            break;
        }

        if (bestNext is null)
        {
            return new NextEpisodeResolution(HasKnownCatalog: true, HasNextEpisode: false, 0, 0);
        }

        return new NextEpisodeResolution(
            HasKnownCatalog: true,
            HasNextEpisode: true,
            NextSeason: bestNext.Season,
            NextEpisode: bestNext.Episode,
            NextVideoId: string.IsNullOrWhiteSpace(bestNext.Id) ? null : bestNext.Id,
            NextEpisodeTitle: string.IsNullOrWhiteSpace(bestNext.Title) ? null : bestNext.Title,
            NextReleasedMs: bestNext.TryGetReleaseUtcMs());
    }
}

public readonly record struct NextEpisodeResolution(
    bool HasKnownCatalog,
    bool HasNextEpisode,
    int NextSeason,
    int NextEpisode,
    string? NextVideoId = null,
    string? NextEpisodeTitle = null,
    long? NextReleasedMs = null);

public sealed record ExternalSubtitleItem
{
    public string Id { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string Lang { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
}

public sealed record AddonStreamItem
{
    public string AddonName { get; init; } = string.Empty;
    public string AddonBaseUrl { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string? Url { get; init; }
    public string? InfoHash { get; init; }
    public int? FileIdx { get; init; }
    public string? Filename { get; init; }
    public long? VideoSize { get; init; }
    public string? BingeGroup { get; init; }
    public Dictionary<string, string>? ProxyRequestHeaders { get; init; }
    public string? ClientResolveService { get; init; }
    public string? ClientResolveMagnetUri { get; init; }
    public string? ClientResolveInfoHash { get; init; }
    public int? ClientResolveFileIdx { get; init; }
    public string? ClientResolveFilename { get; init; }
    public bool? DebridCacheVerified { get; init; }
    public string? DebridCacheProvider { get; init; }
    public List<ExternalSubtitleItem> Subtitles { get; init; } = new();
    public StreamCompatibilityReport Compatibility { get; init; } = new();

    public bool IsDirectHttp =>
        !string.IsNullOrWhiteSpace(Url) &&
        (Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
         Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    public bool HasTorrentReference =>
        !string.IsNullOrWhiteSpace(ClientResolveService) ||
        !string.IsNullOrWhiteSpace(ClientResolveMagnetUri) ||
        !string.IsNullOrWhiteSpace(ClientResolveInfoHash) ||
        !string.IsNullOrWhiteSpace(InfoHash);

    public string DisplayTitle =>
        !string.IsNullOrWhiteSpace(Title) ? Title
        : !string.IsNullOrWhiteSpace(Description) ? Description
        : !string.IsNullOrWhiteSpace(Filename) ? Filename!
        : Name;
}

public sealed record DebridResolveOutcome
{
    public bool Success { get; init; }
    public string? Url { get; init; }
    public string? Filename { get; init; }
    public string? ProviderUsed { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record LanConfigSnapshot
{
    public string BackendUrl { get; init; } = string.Empty;
    public bool HasPublishableKey { get; init; }
    public bool IsCustomServer { get; init; }
    public bool IsAuthenticated { get; init; }
    public string? Email { get; init; }
    public int ActiveProfileId { get; init; } = 1;
    public List<NuvioProfile> Profiles { get; init; } = new();
    public DeviceLoginSession? PendingTvLogin { get; init; }
    public string? TvLoginStatus { get; init; }
    public List<string> AddonUrls { get; init; } = new();
    public Dictionary<string, string> AddonNames { get; init; } = new();
    public bool HasTorboxKey { get; init; }
    public bool HasPremiumizeKey { get; init; }
    public bool HasRealDebridKey { get; init; }
    public DateTimeOffset? LastSyncAtUtc { get; init; }
}
