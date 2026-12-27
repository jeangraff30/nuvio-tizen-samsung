using Nuvio.Tizen.Core.Models;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class ContinueWatchingNextUpTests
{
    [Fact]
    public void TryResolveNextAiredEpisode_ReturnsNoNext_WhenSeriesEndsAtEp40()
    {
        var meta = new MetaDetail
        {
            Id = "tt1234567",
            Type = "series",
            Name = "Série 40 Eps",
            Videos = Enumerable.Range(1, 40)
                .Select(e => new EpisodeItem { Id = $"tt1234567:1:{e}", Season = 1, Episode = e, Released = "2024-01-01" })
                .ToList()
        };

        var res = meta.TryResolveNextAiredEpisode(1, 40);
        Assert.True(res.HasKnownCatalog);
        Assert.False(res.HasNextEpisode);

        var entry = new WatchProgressEntry
        {
            ProgressKey = "tt1234567:1:40",
            ContentId = "tt1234567",
            ContentType = "series",
            VideoId = "tt1234567:1:40",
            Name = "Série 40 Eps",
            Season = 1,
            Episode = 40,
            PositionMs = 2_600_000,
            DurationMs = 2_700_000,
            LastWatchedMs = 10_000,
            NextUpVerifiedSeason = 1,
            NextUpVerifiedEpisode = 40,
            HasNextAiredEpisode = res.HasNextEpisode
        };

        var cw = WatchProgressEntry.DeduplicateForContinueWatching(new[] { entry });
        Assert.Empty(cw);
    }

    [Fact]
    public void TryResolveNextAiredEpisode_IgnoresFutureUnreleasedEp41()
    {
        var videos = Enumerable.Range(1, 40)
            .Select(e => new EpisodeItem { Id = $"tt999:1:{e}", Season = 1, Episode = e, Released = "2024-01-01" })
            .ToList();
        videos.Add(new EpisodeItem { Id = "tt999:1:41", Season = 1, Episode = 41, Released = "2099-12-31" });

        var meta = new MetaDetail { Id = "tt999", Type = "series", Name = "Em andamento", Videos = videos };
        var res = meta.TryResolveNextAiredEpisode(1, 40);

        Assert.True(res.HasKnownCatalog);
        Assert.False(res.HasNextEpisode);
    }

    [Fact]
    public void TryResolveNextAiredEpisode_RollsOverToNextSeasonEpisode1_InsteadOfBogusEp41()
    {
        var videos = Enumerable.Range(1, 40)
            .Select(e => new EpisodeItem { Id = $"tt555:1:{e}", Season = 1, Episode = e, Released = "2023-05-01" })
            .ToList();
        videos.Add(new EpisodeItem { Id = "tt555:2:1", Season = 2, Episode = 1, Title = "Season 2 Premiere", Released = "2024-05-01" });

        var meta = new MetaDetail { Id = "tt555", Type = "series", Name = "Duas Temporadas", Videos = videos };
        var res = meta.TryResolveNextAiredEpisode(1, 40);

        Assert.True(res.HasKnownCatalog);
        Assert.True(res.HasNextEpisode);
        Assert.Equal(2, res.NextSeason);
        Assert.Equal(1, res.NextEpisode);
        Assert.Equal("tt555:2:1", res.NextVideoId);

        var entry = new WatchProgressEntry
        {
            ProgressKey = "tt555:1:40",
            ContentId = "tt555",
            ContentType = "series",
            VideoId = "tt555:1:40",
            Name = "Duas Temporadas",
            Season = 1,
            Episode = 40,
            PositionMs = 2_700_000,
            DurationMs = 2_700_000,
            LastWatchedMs = 10_000,
            NextUpVerifiedSeason = 1,
            NextUpVerifiedEpisode = 40,
            HasNextAiredEpisode = res.HasNextEpisode,
            NextAiredSeason = res.NextSeason,
            NextAiredEpisode = res.NextEpisode,
            NextAiredVideoId = res.NextVideoId,
            NextAiredEpisodeTitle = res.NextEpisodeTitle
        };

        var cw = WatchProgressEntry.DeduplicateForContinueWatching(new[] { entry });
        Assert.Single(cw);
        Assert.True(cw[0].IsNextUp);
        Assert.Equal(2, cw[0].Season);
        Assert.Equal(1, cw[0].Episode);
        Assert.Equal("tt555:2:1", cw[0].VideoId);
    }

    [Fact]
    public void DeduplicateForContinueWatching_NeverFabricatesPhantomEp41_WhenUnverified()
    {
        // Paridade com Nuvio Android: sem verificação de catálogo real, Ep 40 concluído NÃO inventa Ep 41
        var entry = new WatchProgressEntry
        {
            ProgressKey = "kitsu:47083_s1e40",
            ContentId = "kitsu:47083",
            ContentType = "series",
            VideoId = "kitsu:47083:40",
            Name = "Anime 40 Eps",
            Season = 1,
            Episode = 40,
            PositionMs = 1_440_000,
            DurationMs = 1_440_000,
            LastWatchedMs = 20_000
        };

        var cw = WatchProgressEntry.DeduplicateForContinueWatching(new[] { entry });
        Assert.Empty(cw);

        var seeds = WatchProgressEntry.ExtractCompletedSeriesSeeds(new[] { entry });
        Assert.Single(seeds);
        Assert.Equal("kitsu:47083", seeds[0].NormalizedSeriesKey);
        Assert.Equal(1, seeds[0].Season);
        Assert.Equal(40, seeds[0].Episode);
    }

    [Fact]
    public void NormalizeContentKey_PreservesKitsuAndTmdbNamespaces()
    {
        Assert.Equal("kitsu:47083", WatchProgressEntry.NormalizeContentKey("kitsu:47083:40"));
        Assert.Equal("kitsu:47083", WatchProgressEntry.NormalizeContentKey("kitsu:47083_s1e40"));
        Assert.Equal("kitsu:47083", WatchProgressEntry.NormalizeContentKey("kitsu:47083"));
        Assert.Equal("tmdb:12345", WatchProgressEntry.NormalizeContentKey("tmdb:12345:1:40"));
        Assert.Equal("tt7441658", WatchProgressEntry.NormalizeContentKey("tt7441658:1:40"));
        Assert.Equal("tt7441658", WatchProgressEntry.NormalizeContentKey("tt7441658_s1e40"));
    }

    [Fact]
    public void TryResolveNextAiredEpisode_MapsAbsoluteAnimeSeedToMultiSeasonCatalog()
    {
        // Anime com 40 eps divididos em S1 (1..24) + S2 (1..16), progresso salvo como S1 E40 (numeração absoluta)
        var videos = Enumerable.Range(1, 24)
            .Select(e => new EpisodeItem { Id = $"tt888:1:{e}", Season = 1, Episode = e, Released = "2023-01-01" })
            .Concat(Enumerable.Range(1, 16)
                .Select(e => new EpisodeItem { Id = $"tt888:2:{e}", Season = 2, Episode = e, Released = "2024-01-01" }))
            .ToList();

        var meta = new MetaDetail { Id = "tt888", Type = "series", Name = "Anime Multi-Temporada", Videos = videos };

        // Concluiu ep absoluto 40 (= S2 E16, o último) -> NÃO deve oferecer S2 E1 nem Ep 41!
        var resEnd = meta.TryResolveNextAiredEpisode(1, 40);
        Assert.True(resEnd.HasKnownCatalog);
        Assert.False(resEnd.HasNextEpisode);

        // Concluiu ep absoluto 24 (= S1 E24) -> avança para S2 E1
        var resMid = meta.TryResolveNextAiredEpisode(1, 24);
        Assert.True(resMid.HasKnownCatalog);
        Assert.True(resMid.HasNextEpisode);
        Assert.Equal(2, resMid.NextSeason);
        Assert.Equal(1, resMid.NextEpisode);
    }

    [Fact]
    public void TryResolveNextAiredEpisode_TreatsUndatedOrUnavailableNextEpisodeAsUnaired()
    {
        var videos = Enumerable.Range(1, 40)
            .Select(e => new EpisodeItem { Id = $"tt777:1:{e}", Season = 1, Episode = e, Released = "2024-01-01" })
            .ToList();
        videos.Add(new EpisodeItem { Id = "tt777:1:41", Season = 1, Episode = 41, Released = null, Available = null });
        videos.Add(new EpisodeItem { Id = "tt777:1:42", Season = 1, Episode = 42, Released = "2024-02-01", Available = false });

        var meta = new MetaDetail { Id = "tt777", Type = "series", Name = "Sem Data Ep41", Videos = videos };
        var res = meta.TryResolveNextAiredEpisode(1, 40);

        Assert.True(res.HasKnownCatalog);
        Assert.False(res.HasNextEpisode);
    }

    [Fact]
    public void ExtractCompletedSeriesSeeds_IncludesWatchedItemsOnlySeries_AndCleansEpisodeSuffix()
    {
        var watched = new[]
        {
            new WatchedItemEntry
            {
                ContentId = "tt1111111",
                ContentType = "series",
                Title = "Severance — S01E03",
                Season = 1,
                Episode = 3,
                WatchedAtMs = 10_000
            },
            new WatchedItemEntry
            {
                ContentId = "tt1111111",
                ContentType = "series",
                Title = "Severance — S01E05",
                Season = 1,
                Episode = 5,
                WatchedAtMs = 20_000
            },
            new WatchedItemEntry
            {
                ContentId = "tt2222222",
                ContentType = "movie",
                Title = "Watched Movie Only",
                WatchedAtMs = 30_000
            }
        };

        var seeds = WatchProgressEntry.ExtractCompletedSeriesSeeds(
            Array.Empty<WatchProgressEntry>(),
            watchedItems: watched);

        Assert.Single(seeds);
        Assert.Equal("tt1111111", seeds[0].ContentId);
        Assert.Equal("Severance", seeds[0].Name);
        Assert.Equal(1, seeds[0].Season);
        Assert.Equal(5, seeds[0].Episode);
        Assert.Equal(20_000, seeds[0].LastWatchedMs);
        Assert.True(seeds[0].IsCompleted);
    }

    [Fact]
    public void DeduplicateForContinueWatching_EmitsVerifiedNextUpForWatchedItemsOnlySeries()
    {
        var watched = new[]
        {
            new WatchedItemEntry
            {
                ContentId = "tt3333333",
                ContentType = "tv",
                Title = "Frieren — S01E12",
                Season = 1,
                Episode = 12,
                WatchedAtMs = 50_000
            }
        };

        // Sem resolver, nunca fabrica Ep 13 às cegas
        var unverified = WatchProgressEntry.DeduplicateForContinueWatching(
            Array.Empty<WatchProgressEntry>(),
            watchedItems: watched);
        Assert.Empty(unverified);

        // Com resolver confirmando S01E13, gera card NextUp limpo
        var verified = WatchProgressEntry.DeduplicateForContinueWatching(
            Array.Empty<WatchProgressEntry>(),
            watchedItems: watched,
            nextEpisodeResolver: (key, s, e) =>
                key == "tt3333333" && s == 1 && e == 12
                    ? new NextEpisodeResolution(true, true, 1, 13, "tt3333333:1:13", "Aversion to One's Own Kind")
                    : default);

        Assert.Single(verified);
        Assert.True(verified[0].IsNextUp);
        Assert.Equal("Frieren", verified[0].Name);
        Assert.Equal(1, verified[0].Season);
        Assert.Equal(13, verified[0].Episode);
        Assert.Equal("tt3333333:1:13", verified[0].VideoId);
        Assert.Equal(50_000, verified[0].LastWatchedMs);
    }

    [Fact]
    public void DeduplicateForContinueWatching_PreservesEarlyInProgressItems_WithPositionAboveZero()
    {
        var entry = new WatchProgressEntry
        {
            ProgressKey = "tt4444444",
            ContentId = "tt4444444",
            ContentType = "movie",
            VideoId = "tt4444444",
            Name = "Filme Recém Iniciado",
            PositionMs = 2_500,
            DurationMs = 6_000_000,
            LastWatchedMs = 99_000
        };

        var cw = WatchProgressEntry.DeduplicateForContinueWatching(new[] { entry });
        Assert.Single(cw);
        Assert.Equal("tt4444444", cw[0].ContentId);
        Assert.False(cw[0].IsNextUp);
    }

    [Fact]
    public void DeduplicateForContinueWatching_CollapsesDuplicateSeriesAcrossDifferentIdNamespaces()
    {
        // Mesmo título ("Blue Box") em IDs diferentes (tt vs kitsu) -> exibe APENAS a última visualização (T2 E6)!
        var entries = new[]
        {
            new WatchProgressEntry
            {
                ProgressKey = "kitsu:47083_s1e5",
                ContentId = "kitsu:47083",
                ContentType = "series",
                VideoId = "kitsu:47083:5",
                Name = "Blue Box",
                Season = 1,
                Episode = 5,
                PositionMs = 400_000,
                DurationMs = 1_440_000,
                LastWatchedMs = 100_000
            },
            new WatchProgressEntry
            {
                ProgressKey = "tt30093910_s2e6",
                ContentId = "tt30093910",
                ContentType = "series",
                VideoId = "tt30093910:2:6",
                Name = "Blue Box",
                Season = 2,
                Episode = 6,
                PositionMs = 600_000,
                DurationMs = 1_440_000,
                LastWatchedMs = 200_000
            }
        };

        var cw = WatchProgressEntry.DeduplicateForContinueWatching(entries);
        Assert.Single(cw);
        Assert.Equal("tt30093910", cw[0].ContentId);
        Assert.Equal(2, cw[0].Season);
        Assert.Equal(6, cw[0].Episode);
    }

    [Fact]
    public void DeduplicateForContinueWatching_PromotesNewlyAiredEpisodeOrRenewedSeasonToFront()
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long tenDaysAgo = nowMs - (10L * 24 * 60 * 60 * 1000);
        long twoDaysAgo = nowMs - (2L * 24 * 60 * 60 * 1000);
        long airedToday = nowMs - (2L * 60 * 60 * 1000);

        // Série antiga cuja nova temporada/ep estreou HOJE deve pular para a frente de outra série vista há 2 dias!
        var renewedSeries = new WatchProgressEntry
        {
            ProgressKey = "tt9001_s1e12",
            ContentId = "tt9001",
            ContentType = "series",
            VideoId = "tt9001:1:12",
            Name = "Série Renovada",
            Season = 1,
            Episode = 12,
            PositionMs = 1_440_000,
            DurationMs = 1_440_000,
            LastWatchedMs = tenDaysAgo,
            NextUpVerifiedSeason = 1,
            NextUpVerifiedEpisode = 12,
            HasNextAiredEpisode = true,
            NextAiredSeason = 2,
            NextAiredEpisode = 1,
            NextAiredVideoId = "tt9001:2:1",
            NextAiredReleasedMs = airedToday
        };

        var recentShow = new WatchProgressEntry
        {
            ProgressKey = "tt9002_s1e3",
            ContentId = "tt9002",
            ContentType = "series",
            VideoId = "tt9002:1:3",
            Name = "Série Vista Ontem",
            Season = 1,
            Episode = 3,
            PositionMs = 500_000,
            DurationMs = 2_400_000,
            LastWatchedMs = twoDaysAgo
        };

        var cw = WatchProgressEntry.DeduplicateForContinueWatching(new[] { recentShow, renewedSeries });
        Assert.Equal(2, cw.Count);
        Assert.Equal("tt9001", cw[0].ContentId);
        Assert.Equal(2, cw[0].Season);
        Assert.Equal(1, cw[0].Episode);
        Assert.True(cw[0].IsNewReleasePromotion());
        Assert.Equal("tt9002", cw[1].ContentId);
    }

    [Fact]
    public void DeduplicateForContinueWatching_AdvancesNextUpWhenRewatchingAlreadyCompletedSeries()
    {
        // Série de 12 episódios já 100% assistida anteriormente (T=10_000..22_000)
        var oldWatched = Enumerable.Range(1, 12)
            .Select(ep => new WatchedItemEntry
            {
                ContentId = "tt8080",
                ContentType = "series",
                Title = $"Dark Matter — S01E{ep:00}",
                Season = 1,
                Episode = ep,
                WatchedAtMs = 10_000 + ep * 1_000L
            })
            .ToList();

        // Usuário decide reassistir S01E01 hoje (T=999_000 > T_S01E12) e conclui o episódio (atingiu limite de concluído)
        var rewatchedEp1Progress = new WatchProgressEntry
        {
            ProgressKey = "tt8080_s1e1",
            ContentId = "tt8080",
            ContentType = "series",
            VideoId = "tt8080:1:1",
            Name = "Dark Matter",
            Season = 1,
            Episode = 1,
            PositionMs = 2_600_000,
            DurationMs = 2_700_000,
            LastWatchedMs = 999_000,
            NextUpVerifiedSeason = 1,
            NextUpVerifiedEpisode = 1,
            HasNextAiredEpisode = true,
            NextAiredSeason = 1,
            NextAiredEpisode = 2,
            NextAiredVideoId = "tt8080:1:2",
            NextAiredEpisodeTitle = "Trip of a Lifetime"
        };
        // WatchedItems atualizado com novo timestamp para S01E01
        oldWatched[0] = oldWatched[0] with { WatchedAtMs = 999_000 };

        var meta = new MetaDetail
        {
            Id = "tt8080",
            Type = "series",
            Name = "Dark Matter",
            Videos = Enumerable.Range(1, 12)
                .Select(e => new EpisodeItem { Id = $"tt8080:1:{e}", Season = 1, Episode = e, Released = "2024-05-01" })
                .ToList()
        };

        var cw = WatchProgressEntry.DeduplicateForContinueWatching(
            new[] { rewatchedEp1Progress },
            watchedItems: oldWatched,
            nextEpisodeResolver: (k, s, e) => k == "tt8080" ? meta.TryResolveNextAiredEpisode(s, e) : default);

        // Deve oferecer S01E02 no Continue Assistindo (paridade Nuvio Android applyRewatchRunPositions)!
        Assert.Single(cw);
        Assert.True(cw[0].IsNextUp);
        Assert.Equal(1, cw[0].Season);
        Assert.Equal(2, cw[0].Episode);
        Assert.Equal("tt8080:1:2", cw[0].VideoId);

        // E ExtractCompletedSeriesSeeds + ResolveEffectiveCompletedEpisodeForSeries também devem semear a partir do S01E01 reassistido
        var seeds = WatchProgressEntry.ExtractCompletedSeriesSeeds(new[] { rewatchedEp1Progress }, oldWatched);
        Assert.Single(seeds);
        Assert.Equal(1, seeds[0].Season);
        Assert.Equal(1, seeds[0].Episode);
        Assert.Equal(999_000, seeds[0].LastWatchedMs);

        var (effS, effE, effVid) = WatchProgressEntry.ResolveEffectiveCompletedEpisodeForSeries(
            new[] { rewatchedEp1Progress }, oldWatched, "tt8080");
        Assert.Equal(1, effS);
        Assert.Equal(1, effE);
        Assert.Equal("tt8080:1:1", effVid);

        // Quando reassistir até o último episódio (S01E12) novamente, não inventa E13!
        var rewatchedFinale = rewatchedEp1Progress with
        {
            ProgressKey = "tt8080_s1e12",
            VideoId = "tt8080:1:12",
            Episode = 12,
            LastWatchedMs = 1_500_000,
            NextUpVerifiedEpisode = 12,
            HasNextAiredEpisode = false,
            NextAiredSeason = null,
            NextAiredEpisode = null,
            NextAiredVideoId = null
        };
        oldWatched[11] = oldWatched[11] with { WatchedAtMs = 1_500_000 };
        var cwAfterFinale = WatchProgressEntry.DeduplicateForContinueWatching(
            new[] { rewatchedEp1Progress, rewatchedFinale },
            watchedItems: oldWatched,
            nextEpisodeResolver: (k, s, e) => k == "tt8080" ? meta.TryResolveNextAiredEpisode(s, e) : default);
        Assert.Empty(cwAfterFinale);
    }

    [Fact]
    public void MetaDetail_GetOrderedSeasonsAndEpisodes_PlacesSpecialsLastWithoutBreakingNextUp()
    {
        var meta = new MetaDetail
        {
            Id = "tt7070",
            Type = "series",
            Name = "Série Com Especiais",
            Videos = new List<EpisodeItem>
            {
                new() { Id = "tt7070:0:2", Season = 0, Episode = 2, Title = "OVA 2", Released = "2023-06-01" },
                new() { Id = "tt7070:0:1", Season = 0, Episode = 1, Title = "OVA 1", Released = "2023-03-01" },
                new() { Id = "tt7070:2:1", Season = 2, Episode = 1, Title = "S2 Ep 1", Released = "2024-01-01" },
                new() { Id = "tt7070:1:2", Season = 1, Episode = 2, Title = "S1 Ep 2", Released = "2023-01-08" },
                new() { Id = "tt7070:1:1", Season = 1, Episode = 1, Title = "S1 Ep 1", Released = "2023-01-01" }
            }
        };

        // Temporadas: Temporada 1, Temporada 2, Especiais (0 sempre no final!)
        var seasons = meta.GetOrderedSeasons();
        Assert.Equal(new[] { 1, 2, 0 }, seasons);

        // Episódios contínuos: S1E1 -> S1E2 -> S2E1 -> S0E1 -> S0E2
        var orderedEps = meta.GetAllEpisodesInDisplayOrder();
        Assert.Equal(
            new[] { (1, 1), (1, 2), (2, 1), (0, 1), (0, 2) },
            orderedEps.Select(e => (e.Season, e.Episode)).ToArray());

        // NextUp de S1E2 continua indo para S2E1 (nunca cai para Especial S0E1!)
        var next = meta.TryResolveNextAiredEpisode(1, 2);
        Assert.True(next.HasNextEpisode);
        Assert.Equal(2, next.NextSeason);
        Assert.Equal(1, next.NextEpisode);
    }
}
