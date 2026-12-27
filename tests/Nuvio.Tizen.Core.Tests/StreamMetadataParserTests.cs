using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Core.Streams;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class StreamMetadataParserTests
{
    [Fact]
    public void Parse_ExtractsCleanNameResolutionQualityHdrAudioCodecSizeAndGroup()
    {
        var stream = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] Torrentio\n4K DV",
            Title = "Dark.Matter.2024.S01E01.2160p.ATVP.WEB-DL.DDP5.1.Atmos.DV.HDR10+.H.265-NTb.mkv\n👤 142 💾 6.42 GB ⚙️ Torrentio 🇧🇷 Dual",
            Url = "https://debrid.local/stream/1"
        };

        var parsed = StreamMetadataParser.Parse(stream);

        Assert.Equal("Dark Matter 2024 S01E01", parsed.CleanName);
        Assert.Equal("4K", parsed.Resolution);
        Assert.Equal("WEB-DL", parsed.Quality);
        Assert.True(parsed.HasDolbyVision);
        Assert.Equal("HDR10+", parsed.HdrFormat);
        Assert.Equal("HEVC", parsed.VideoCodec);
        Assert.True(parsed.HasDolbyAtmos);
        Assert.Equal("DD+", parsed.AudioCodec);
        Assert.Equal("5.1", parsed.AudioChannels);
        Assert.Equal("NTb", parsed.ReleaseGroup);
        Assert.Equal("RD+", parsed.DebridService);
        Assert.Equal(142, parsed.Seeders);
        Assert.NotNull(parsed.FileSizeBytes);
        Assert.Equal("6.4 GB", StreamMetadataParser.FormatBytes(parsed.FileSizeBytes!.Value));
        Assert.Equal("PT-BR · DUAL", parsed.LanguageTag);
    }

    [Fact]
    public void Parse_ExtractsAnimeFansubGroup1080pRemuxAndTrueHd71()
    {
        var stream = new AddonStreamItem
        {
            AddonName = "AIOStreams",
            Name = "TB+ 1080p",
            Title = "[SubsPlease] Diarios de uma Apotecaria - 07 (1080p) BluRay REMUX TrueHD 7.1 10bit FLAC [A1B2C3D4].mkv",
            VideoSize = 2_450_000_000L,
            Url = "https://cdn.local/ep07.mkv"
        };

        var parsed = StreamMetadataParser.Parse(stream);

        Assert.Equal("1080p", parsed.Resolution);
        Assert.Equal("REMUX", parsed.Quality);
        Assert.True(parsed.HasTenBit);
        Assert.Equal("TrueHD", parsed.AudioCodec);
        Assert.Equal("7.1", parsed.AudioChannels);
        Assert.Equal("SubsPlease", parsed.ReleaseGroup);
        Assert.Equal("TB+", parsed.DebridService);
        Assert.Equal(2_450_000_000L, parsed.FileSizeBytes);
        Assert.Contains("Apotecaria", parsed.CleanName);
    }

    [Fact]
    public void RankStreams_PrefersRememberedReleaseGroupAcrossEpisodesAndRestarts()
    {
        var ep5Chosen = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] Torrentio 1080p",
            Title = "[WF] Blue.Box.S01E05.1080p.WEB-DL.PT-BR.mkv\n👤 35 💾 1.4 GB",
            Url = "https://rd.local/ep05"
        };

        var remembered = StreamRankingEngine.CaptureRememberedSource("tt30093910", ep5Chosen);
        Assert.Equal("WF", remembered.ReleaseGroup);

        var ep6Other4k = new AddonStreamItem
        {
            AddonName = "Comet",
            Name = "[RD+] Comet 4K",
            Title = "Blue.Box.S01E06.2160p.WEB-DL.DDP5.1-SubsPlease.mkv\n👤 200 💾 4.2 GB",
            Url = "https://rd.local/ep06-other"
        };
        var ep6SameGroupWf = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] Torrentio 1080p",
            Title = "[WF] Blue.Box.S01E06.1080p.WEB-DL.PT-BR.mkv\n👤 40 💾 1.5 GB",
            Url = "https://rd.local/ep06-wf"
        };

        var ep6 = new EpisodeItem { Id = "tt30093910:1:6", Season = 1, Episode = 6 };
        var ranked = StreamRankingEngine.RankStreams(
            new[] { ep6Other4k, ep6SameGroupWf },
            ep6,
            hasDebrid: true,
            new AppUserSettings { PreferredAudioLanguage = "pt" },
            remembered,
            expectedTitle: "Blue Box");

        Assert.Equal(2, ranked.Count);
        Assert.Equal("https://rd.local/ep06-wf", ranked[0].Url);
    }

    [Fact]
    public void RankStreams_PrioritizesCachedPreferredLanguageAndHighQualityOverUncachedOrCam()
    {
        var uncachedCam = new AddonStreamItem
        {
            AddonName = "AddonA",
            Name = "⏳ 480p CAM",
            Title = "Movie.2025.480p.CAM.PT-BR.mkv",
            InfoHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        };
        var english4k = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] 4K",
            Title = "Movie.2025.2160p.WEB-DL.ENG.mkv",
            Url = "https://rd.local/en4k"
        };
        var spanish4k = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] 4K",
            Title = "Movie.2025.2160p.WEB-DL.ESP.LATINO.mkv",
            Url = "https://rd.local/es4k"
        };
        var ptBr1080Cached = new AddonStreamItem
        {
            AddonName = "AddonB",
            Name = "⚡ 1080p",
            Title = "Movie.2025.1080p.WEB-DL.PT-BR.DUAL.5.1.mkv\n👤 80 💾 3.1 GB",
            Url = "https://rd.local/pt1080"
        };
        var ptBr4kCached = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] 4K",
            Title = "Movie.2025.2160p.WEB-DL.DDP5.1.Atmos.PT-BR.DUAL.mkv\n👤 110 💾 12.4 GB",
            Url = "https://rd.local/pt4k"
        };

        var rankedPt = StreamRankingEngine.RankStreams(
            new[] { uncachedCam, english4k, spanish4k, ptBr1080Cached, ptBr4kCached },
            episode: null,
            hasDebrid: true,
            new AppUserSettings { PreferredAudioLanguage = "pt" },
            rememberedForSeries: null,
            expectedTitle: "Movie");

        Assert.Equal("https://rd.local/pt4k", rankedPt[0].Url);
        Assert.Equal("https://rd.local/pt1080", rankedPt[1].Url);
        Assert.Equal("https://rd.local/en4k", rankedPt[2].Url);

        // Internacionalização: quando o usuário configura Espanhol ("es"), o mesmo motor prioriza ES sem bias regional!
        var rankedEs = StreamRankingEngine.RankStreams(
            new[] { uncachedCam, english4k, spanish4k, ptBr1080Cached, ptBr4kCached },
            episode: null,
            hasDebrid: true,
            new AppUserSettings { PreferredAudioLanguage = "es" },
            rememberedForSeries: null,
            expectedTitle: "Movie");

        Assert.Equal("https://rd.local/es4k", rankedEs[0].Url);
    }

    [Fact]
    public void RankStreams_NeverPromotes4kEnglishHindiAbovePtOrCleanEnglish_AndShowsAccurateEnHiTag()
    {
        var engHindi4k = new AddonStreamItem
        {
            AddonName = "MediaFusion",
            Name = "⚡ 4K",
            Title = "Dune.Part.Two.2024.2160p.WEB-DL.DDP5.1.Atmos.H.265-GRP.mkv\n👤 95 💾 14.8 GB\n🌐 English + Hindi",
            Url = "https://rd.local/en-hi-4k"
        };
        var engHindiIso4k = new AddonStreamItem
        {
            AddonName = "Comet",
            Name = "⚡ 4K",
            Title = "Dune.Part.Two.2024.2160p.WEB-DL.DDP5.1.H.265-GRP.mkv\n🔊 DDP 5.1 | 🌐 EN, HI",
            Url = "https://rd.local/en-hi-iso-4k"
        };
        var cleanEnglish1080 = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] 1080p",
            Title = "Dune.Part.Two.2024.1080p.WEB-DL.DDP5.1.H.265-FLUX.mkv\n👤 60 💾 4.2 GB\n🇬🇧",
            Url = "https://rd.local/en-1080"
        };
        var ptBr1080Debrid = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "1080p",
            Title = "Dune.Part.Two.2024.1080p.WEB-DL.DDP5.1.mkv\n👤 40 💾 3.9 GB\n🌐 PT / EN",
            InfoHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
        };

        // Badge precisa expor EN · HI em vez de esconder o Hindi como apenas "EN"
        var parsedEngHi = StreamMetadataParser.Parse(engHindi4k, expectedTitle: "Dune: Part Two");
        var parsedEngHiIso = StreamMetadataParser.Parse(engHindiIso4k, expectedTitle: "Dune: Part Two");
        Assert.Equal("EN · HI", parsedEngHi.LanguageTag);
        Assert.Equal("EN · HI", parsedEngHiIso.LanguageTag);

        // 1. Usuário com idioma PT (ou "device" com AppLanguage="pt-BR"): PT (mesmo infoHash Debrid 1080p) > EN limpo 1080p > EN+HI 4K
        var rankedPt = StreamRankingEngine.RankStreams(
            new[] { engHindi4k, engHindiIso4k, cleanEnglish1080, ptBr1080Debrid },
            episode: null,
            hasDebrid: true,
            new AppUserSettings { PreferredAudioLanguage = "device", AppLanguage = "pt-BR" },
            rememberedForSeries: null,
            expectedTitle: "Dune: Part Two");

        Assert.Equal("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", rankedPt[0].InfoHash);
        Assert.Equal("https://rd.local/en-1080", rankedPt[1].Url);

        // 2. Usuário com idioma EN ou Original: EN limpo 1080p vence 4K English+Hindi
        var rankedEn = StreamRankingEngine.RankStreams(
            new[] { engHindi4k, engHindiIso4k, cleanEnglish1080 },
            episode: null,
            hasDebrid: true,
            new AppUserSettings { PreferredAudioLanguage = "en" },
            rememberedForSeries: null,
            expectedTitle: "Dune: Part Two");
        Assert.Equal("https://rd.local/en-1080", rankedEn[0].Url);

        var rankedOrig = StreamRankingEngine.RankStreams(
            new[] { engHindi4k, engHindiIso4k, cleanEnglish1080 },
            episode: null,
            hasDebrid: true,
            new AppUserSettings { PreferredAudioLanguage = "orig" },
            rememberedForSeries: null,
            expectedTitle: "Dune: Part Two");
        Assert.Equal("https://rd.local/en-1080", rankedOrig[0].Url);

        // 3. Simetria internacional: usuário com idioma Hindi ("hi") recebe EN+HI em 1º!
        var rankedHi = StreamRankingEngine.RankStreams(
            new[] { cleanEnglish1080, engHindi4k },
            episode: null,
            hasDebrid: true,
            new AppUserSettings { PreferredAudioLanguage = "hi" },
            rememberedForSeries: null,
            expectedTitle: "Dune: Part Two");
        Assert.Equal("https://rd.local/en-hi-4k", rankedHi[0].Url);
    }

    [Fact]
    public void LanguageDetection_IgnoresTitleWordsAndPartNumbers_AndQualityPenalizesYtsAndUpscale()
    {
        var dunePt2 = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] 1080p",
            Title = "Dune.Pt.2.2024.1080p.iT.WEB-DL.DDP5.1-FLUX.mkv",
            Url = "https://rd.local/dune-pt2"
        };
        var porTitle = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] 1080p",
            Title = "Por.Lugares.Incriveis.2020.1080p.WEB-DL-YTS.mkv",
            Url = "https://rd.local/yts"
        };
        var upscale4k = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] 4K",
            Title = "Movie.2025.2160p.AI.Upscale.WEB-DL-YIFY.mkv",
            Url = "https://rd.local/upscale"
        };
        var flux1080 = new AddonStreamItem
        {
            AddonName = "Torrentio",
            Name = "[RD+] 1080p",
            Title = "Movie.2025.1080p.WEB-DL.DDP5.1-FLUX.mkv",
            Url = "https://rd.local/flux"
        };

        // "Pt.2" e "iT" (iTunes) NÃO podem gerar falso positivo de Português ou Italiano!
        var duneLangs = StreamEpisodeMatcher.ExtractDetectedLanguages(dunePt2, "Dune Pt 2");
        Assert.Empty(duneLangs.Codes);

        // Preposição "Por" no título NÃO pode gerar falso positivo de Português!
        var porLangs = StreamEpisodeMatcher.ExtractDetectedLanguages(porTitle, "Por Lugares Incriveis");
        Assert.Empty(porLangs.Codes);

        // AI Upscale + YIFY 4K deve perder para WEB-DL limpo FLUX 1080p (paridade Nuvio Android StreamRankingPresets)
        var ranked = StreamRankingEngine.RankStreams(
            new[] { upscale4k, flux1080 },
            episode: null,
            hasDebrid: true,
            new AppUserSettings { PreferredAudioLanguage = "orig" },
            rememberedForSeries: null,
            expectedTitle: "Movie");
        Assert.Equal("https://rd.local/flux", ranked[0].Url);
    }

    [Fact]
    public void RankStreams_PrioritizesDebridCachedOverWebScrapers_AndPenalizesFlacOnTizen()
    {
        var webDubScraper = new AddonStreamItem
        {
            AddonName = "AIOStreams",
            Name = "◈ AniKoto · Vidstream 2\n1080p · DUB",
            Title = "Diarios de uma Apotecaria - 15 (1080p) PT-BR Dublado",
            Url = "https://anilabx.dpdns.org/master.m3u8"
        };
        var fenixWebScraper = new AddonStreamItem
        {
            AddonName = "AIOStreams",
            Name = "FenixFlix 1080p",
            Title = "Diarios de uma Apotecaria S01E15 1080p PT-BR Dublado",
            Url = "https://fenixflix.example/stream/15"
        };
        var tbFlacMkv = new AddonStreamItem
        {
            AddonName = "AIOStreams",
            Name = "⚡ 🧲 TB",
            Title = "[DBD-Raws] Kusuriya no Hitorigoto - 15 (1080p) HEVC FLAC.mkv\n💾 581 MB",
            Url = "https://stremthru.notprod.fyi/dbd.mkv"
        };
        var tbOpusMkv = new AddonStreamItem
        {
            AddonName = "AIOStreams",
            Name = "⚡ 🧲 TB 📚",
            Title = "[WF] Kusuriya no Hitorigoto - 15 (1080p) HEVC Opus.mkv\n💾 852 MB",
            Url = "https://yamata.duckdns.org/wf.mkv"
        };

        var ep15 = new EpisodeItem { Id = "kitsu:47083:15", Season = 1, Episode = 15 };
        var ranked = StreamRankingEngine.RankStreams(
            new[] { webDubScraper, fenixWebScraper, tbFlacMkv, tbOpusMkv },
            ep15,
            hasDebrid: true,
            new AppUserSettings { PreferredAudioLanguage = "pt" },
            rememberedForSeries: null,
            expectedTitle: "Diários de uma Apotecária");

        // Debrid em cache (⚡ TB) SEMPRE vence scrapers Web HTTP (AniKoto/FenixFlix),
        // e Opus/AAC/DD+ vence FLAC no Tizen TV!
        Assert.Equal("https://yamata.duckdns.org/wf.mkv", ranked[0].Url);
        Assert.Equal("https://stremthru.notprod.fyi/dbd.mkv", ranked[1].Url);
        Assert.Contains(ranked[2].Url, new[] { webDubScraper.Url, fenixWebScraper.Url });
        Assert.Contains(ranked[3].Url, new[] { webDubScraper.Url, fenixWebScraper.Url });
    }
}
