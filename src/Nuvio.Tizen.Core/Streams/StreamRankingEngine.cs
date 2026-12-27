using System.Text.RegularExpressions;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Streams;

/// <summary>
/// Motor unificado de ranqueamento de fontes (Auto-Play + lista manual), em paridade com
/// `StreamAutoPlaySelector` e `BingeGroupCacheDataStore` do Nuvio Android:
/// - Prioriza a última fonte/grupo lembrado da série (bingeGroup exato, release group como "WF",
///   ou padrão de arquivo + addon), persistido em disco mesmo após sair do episódio ou reiniciar o app.
/// - Destaca fontes em cache/instantâneas, afinidade PT-BR/Dublado, episódio exato e qualidade técnica
///   (4K/1080p, REMUX/BluRay/WEB-DL, Atmos/DD+/5.1, seeders).
/// </summary>
public static class StreamRankingEngine
{
    public enum RememberedMatchTier
    {
        None = 0,
        AddonAndQuality = 1,
        FilenamePattern = 2,
        ReleaseGroup = 3,
        ExactBingeGroup = 4
    }

    private static readonly Regex EpisodeStripRegex = new(
        @"(?:\b[ST]\d{1,2}[._\s-]*E\d{1,4}\b|\b\d{1,2}x\d{1,4}\b|\bEP?\.?\s*\d{1,4}\b|\b\d{2,4}\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> GenericFilenameTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "mkv", "mp4", "avi", "webm", "mov", "1080p", "2160p", "720p", "480p", "4k", "uhd", "fhd",
        "x264", "x265", "h264", "h265", "hevc", "avc", "aac", "ddp", "ac3", "eac3", "web", "dl",
        "webdl", "webrip", "bluray", "bdrip", "hdr", "hdr10", "dv", "10bit", "dual", "multi", "audio",
        "the", "and", "for", "with", "season", "episode"
    };

    public static RememberedStreamSource CaptureRememberedSource(string seriesKey, AddonStreamItem stream)
    {
        var normKey = WatchProgressEntry.NormalizeContentKey(seriesKey);
        var parsed = StreamMetadataParser.Parse(stream);
        var badges = StreamEpisodeMatcher.EvaluateDisplayBadges(stream);
        return new RememberedStreamSource
        {
            SeriesKey = normKey,
            BingeGroup = stream.BingeGroup?.Trim() ?? string.Empty,
            ReleaseGroup = parsed.ReleaseGroup?.Trim() ?? string.Empty,
            AddonName = stream.AddonName?.Trim() ?? string.Empty,
            Filename = parsed.RawFilename?.Trim() ?? string.Empty,
            QualityHint = parsed.Quality?.Trim() ?? string.Empty,
            Resolution = parsed.Resolution?.Trim() ?? string.Empty,
            PreferPortugueseOrDub = badges.IsPortugueseOrDub,
            UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
    }

    public static RememberedMatchTier EvaluateRememberedMatch(
        AddonStreamItem stream,
        ParsedStreamMetadata parsed,
        RememberedStreamSource? remembered)
    {
        if (remembered is null) return RememberedMatchTier.None;

        if (!string.IsNullOrWhiteSpace(remembered.BingeGroup) &&
            !string.IsNullOrWhiteSpace(stream.BingeGroup) &&
            string.Equals(stream.BingeGroup.Trim(), remembered.BingeGroup.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return RememberedMatchTier.ExactBingeGroup;
        }

        if (!string.IsNullOrWhiteSpace(remembered.ReleaseGroup))
        {
            var remGrp = remembered.ReleaseGroup.Trim();
            if (!string.IsNullOrWhiteSpace(parsed.ReleaseGroup) &&
                string.Equals(parsed.ReleaseGroup.Trim(), remGrp, StringComparison.OrdinalIgnoreCase))
            {
                return RememberedMatchTier.ReleaseGroup;
            }
            // Também verifica se o grupo aparece explicitamente no bingeGroup, filename, título ou descrição da fonte candidata
            if (!string.IsNullOrWhiteSpace(stream.BingeGroup) &&
                ContainsWholeToken(stream.BingeGroup, remGrp))
            {
                return RememberedMatchTier.ReleaseGroup;
            }
            if (!string.IsNullOrWhiteSpace(parsed.RawFilename) &&
                ContainsWholeToken(parsed.RawFilename, remGrp))
            {
                return RememberedMatchTier.ReleaseGroup;
            }
            if (!string.IsNullOrWhiteSpace(stream.Title) &&
                ContainsWholeToken(stream.Title, remGrp))
            {
                return RememberedMatchTier.ReleaseGroup;
            }
            if (!string.IsNullOrWhiteSpace(stream.Description) &&
                ContainsWholeToken(stream.Description, remGrp))
            {
                return RememberedMatchTier.ReleaseGroup;
            }
        }

        if (!string.IsNullOrWhiteSpace(remembered.Filename) && !string.IsNullOrWhiteSpace(parsed.RawFilename))
        {
            var remTokens = ExtractIdentityTokens(remembered.Filename);
            var candTokens = ExtractIdentityTokens(parsed.RawFilename);
            if (remTokens.Count >= 2 && candTokens.Count >= 2)
            {
                int overlap = remTokens.Count(t => candTokens.Contains(t));
                int minCount = Math.Min(remTokens.Count, candTokens.Count);
                if (overlap >= 2 && overlap * 2 >= minCount)
                {
                    return RememberedMatchTier.FilenamePattern;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(remembered.AddonName) &&
            string.Equals(stream.AddonName?.Trim(), remembered.AddonName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            bool sameRes = string.IsNullOrWhiteSpace(remembered.Resolution) ||
                           string.Equals(parsed.Resolution, remembered.Resolution, StringComparison.OrdinalIgnoreCase);
            if (sameRes)
            {
                return RememberedMatchTier.AddonAndQuality;
            }
        }

        return RememberedMatchTier.None;
    }

    // Grupos internacionais de referência / penalidade (paridade Nuvio Android StreamRankingPresets / TRaSH Guides)
    private static readonly HashSet<string> LeadingRemuxGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "3L", "ATELiER", "BiZKiT", "BLURANiUM", "BMF", "CiNEPHiLES", "FraMeSToR", "PiRAMiDHEAD", "PmP", "WiLDCAT", "ZQ",
        "NCmt", "playBD", "SiCFoI", "SURFINBIRD", "TEPES", "EPSiLON", "HiFi", "NTb", "TRiToN"
    };

    private static readonly HashSet<string> LeadingWebGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "ABBIE", "AJP69", "APEX", "PAXA", "PEXA", "XEPA", "BLUTONiUM", "BYNDR", "CMRG", "CRFW", "CRUD", "FLUX",
        "GNOME", "HONE", "KiNGS", "Kitsune", "MADSKY", "NOSiViD", "NTb", "NTG", "RAWR", "SiC", "TEPES", "TheFarm",
        "ZoroSenpai", "playWEB", "SMURF", "TOMMY", "MZABI", "PHOENiX", "SubsPlease", "Erai-raws"
    };

    private static readonly HashSet<string> LeadingBluRayGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "ATELiER", "BBQ", "BMF", "c0kE", "Chotab", "CRiSC", "CtrlHD", "D-Z0N3", "Dariush", "decibeL", "DON", "EbP",
        "EDPH", "Geek", "LolHD", "NCmt", "PTer", "TayTO", "TDD", "TnP", "VietHD", "ZQ", "ZoroSenpai", "MainFrame", "W4NK3R"
    };

    private static readonly HashSet<string> HeavilyCompressedGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        "aXXo", "MeGusta", "mSD", "mHD", "nHD", "nSD", "YIFY", "YTS"
    };

    private static readonly Regex UpscaleLabelRegex = new(
        @"(?:^|[ ._-])(?:upscaled?|ai[ ._-]?enhanced|ai[ ._-]?upscale)(?:$|[ ._-])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RepackProperRegex = new(
        @"(?:^|[ ._-])(?:repack\d*|proper\d*)(?:$|[ ._-])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<AddonStreamItem> RankStreams(
        IEnumerable<AddonStreamItem> streams,
        EpisodeItem? episode,
        bool hasDebrid,
        AppUserSettings settings,
        RememberedStreamSource? rememberedForSeries,
        string? expectedTitle = null,
        IReadOnlySet<string>? failedKeys = null,
        Func<AddonStreamItem, string>? failureKeyBuilder = null,
        IReadOnlyList<string>? installedAddonOrder = null)
    {
        var list = streams.ToList();
        if (list.Count == 0) return list;

        if (settings.HideUnsafeTizenStreams)
        {
            var safeOnly = list.Where(s => s.Compatibility.IsSafe).ToList();
            if (safeOnly.Count > 0) list = safeOnly;
        }

        var consensusTokens = StreamEpisodeMatcher.BuildBatchTitleConsensusTokens(list, expectedTitle);
        var lastGlobalAddon = settings.LastStreamAddonName?.Trim() ?? string.Empty;
        var lastGlobalQuality = settings.LastStreamQualityHint?.Trim() ?? string.Empty;
        var prefLang = settings.PreferredAudioLanguage;
        var appLang = settings.AppLanguage;
        bool isEpisode = episode is not null;

        var addonOrderMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (installedAddonOrder is not null)
        {
            for (int i = 0; i < installedAddonOrder.Count; i++)
            {
                var name = installedAddonOrder[i]?.Trim();
                if (!string.IsNullOrEmpty(name) && !addonOrderMap.ContainsKey(name))
                {
                    addonOrderMap[name] = i;
                }
            }
        }

        var evaluated = list.Select((s, originalIdx) =>
        {
            bool isFailed = failedKeys is not null && failureKeyBuilder is not null &&
                            (failedKeys.Contains(failureKeyBuilder(s)) ||
                             (!string.IsNullOrWhiteSpace(s.Url) && failedKeys.Contains(s.Url!.Trim())));
            var parsed = StreamMetadataParser.Parse(s, isFailed, expectedTitle, prefLang, appLang);
            var badges = StreamEpisodeMatcher.EvaluateDisplayBadges(s, isFailed, prefLang, appLang, expectedTitle);
            var epEval = episode is not null
                ? StreamEpisodeMatcher.EvaluateStream(s, episode.Season, episode.Episode)
                : new StreamEpisodeEvaluation(EpisodeMatchKind.NotApplicable, null, null, false, string.Empty, parsed.RawFilename);
            var remMatch = EvaluateRememberedMatch(s, parsed, rememberedForSeries);
            // Animes com título PT-BR no TMDB e filename em Romaji/JP (ex.: [WF] Kusuriya no Hitorigoto) não devem
            // ser rebaixados como título errado quando correspondem ao grupo/bingeGroup lembrado da série!
            bool wrongTitle = remMatch < RememberedMatchTier.ReleaseGroup &&
                              StreamEpisodeMatcher.IsLikelyWrongSeriesOrMovie(s, consensusTokens);
            bool wrongEp = epEval.Kind == EpisodeMatchKind.Mismatch;
            bool playable = s.IsDirectHttp || (s.HasTorrentReference && hasDebrid);
            int langTier = StreamEpisodeMatcher.EvaluateLanguageTier(s, prefLang, appLang, expectedTitle);
            int availRank = badges.Availability switch
            {
                StreamEpisodeMatcher.StreamAvailabilityKind.Cached => 0,
                StreamEpisodeMatcher.StreamAvailabilityKind.Usenet => 1,
                StreamEpisodeMatcher.StreamAvailabilityKind.Direct => 2,
                StreamEpisodeMatcher.StreamAvailabilityKind.Uncached => 3,
                StreamEpisodeMatcher.StreamAvailabilityKind.P2P => 4,
                _ => 5
            };
            // Somente fontes explicitamente marcadas como uncached (⏳ / DebridCacheVerified == false) ou P2P ficam
            // atrás de fontes prontas; infoHashes Debrid ainda não verificados competem por idioma normalmente!
            bool explicitlyUncached = badges.IsExplicitlyUncached || availRank >= 4;
            // Paridade Nuvio Android: fontes Debrid/Usenet/Torrent (ex.: ⚡ 🧲 TB / RD+ / TorBox) SEMPRE vêm antes
            // de scrapers Web HTTP genéricos (ex.: AniKoto Vidstream, FenixFlix, HLS .m3u8) — nunca priorizar Web sobre Debrid!
            bool isWebDirectOnly = badges.Availability == StreamEpisodeMatcher.StreamAvailabilityKind.Direct &&
                                   string.IsNullOrWhiteSpace(parsed.DebridService);
            bool hasUnwantedForeign = langTier >= 3;
            int epRank = epEval.Kind switch
            {
                EpisodeMatchKind.Match => 0,
                EpisodeMatchKind.Pack => 1,
                EpisodeMatchKind.Unknown => 2,
                EpisodeMatchKind.NotApplicable => 0,
                _ => 3
            };
            int qualityScore = ComputeTechnicalQualityScore(parsed, s, isEpisode);
            int installedAddonRank = !string.IsNullOrWhiteSpace(s.AddonName) && addonOrderMap.TryGetValue(s.AddonName.Trim(), out int idx)
                ? idx
                : int.MaxValue;
            bool matchesGlobalAddon = !string.IsNullOrEmpty(lastGlobalAddon) &&
                                      string.Equals(s.AddonName?.Trim(), lastGlobalAddon, StringComparison.OrdinalIgnoreCase);
            bool matchesGlobalQuality = !string.IsNullOrEmpty(lastGlobalQuality) &&
                                        string.Equals(parsed.Resolution ?? string.Empty, lastGlobalQuality, StringComparison.OrdinalIgnoreCase);

            return (
                Stream: s,
                OriginalIdx: originalIdx,
                IsFailed: isFailed,
                WrongTitle: wrongTitle,
                WrongEp: wrongEp,
                IsSafe: s.Compatibility.IsSafe,
                Playable: playable,
                RememberedTier: (int)remMatch,
                ExplicitlyUncached: explicitlyUncached,
                IsWebDirectOnly: isWebDirectOnly,
                HasUnwantedForeign: hasUnwantedForeign,
                AvailRank: availRank,
                LangTier: langTier,
                EpRank: epRank,
                QualityScore: qualityScore,
                InstalledAddonRank: installedAddonRank,
                MatchesGlobalAddon: matchesGlobalAddon,
                MatchesGlobalQuality: matchesGlobalQuality,
                Seeders: parsed.Seeders ?? 0);
        });

        // Ordem de prioridade (paridade Nuvio Android StreamAutoPlaySelector + StreamRankingPresets + BingeGroup):
        // 1. Não falhou na sessão / não é título errado / não é episódio errado
        // 2. Reproduzível (HTTP direto ou Debrid) & seguro para Tizen TV
        // 3. Mesmo grupo/fonte lembrado da série (BingeGroup -> ReleaseGroup ex.: WF -> padrão de arquivo) se pronto
        // 4. Não explicitamente uncached (⏳ / NOT_CACHED vai depois de fontes prontas)
        // 5. Proteção contra dublagem estrangeira indesejada (ex.: EN+HI, RU-only fica abaixo de fontes limpas)
        // 6. Debrid/Usenet/Torrent ANTES de scrapers Web HTTP genéricos (AniKoto/FenixFlix nunca passam na frente de ⚡ TB/RD+)
        // 7. Idioma preferido do usuário (0=Preferido limpo > 1=Leg/Multi/Dual limpo > 2=Neutro/EN/JA limpo)
        // 8. Match de addon+qualidade lembrado / Match exato de episódio > Pack > Desconhecido
        // 9. Disponibilidade (Em Cache > Usenet > Online > Debrid)
        // 10. Qualidade técnica (4K/1080p, REMUX/BluRay/WEB-DL, grupos TRaSH/Nuvio, penalidade YTS/upscale/CAM/FLAC, HDR/Atmos)
        // 11. Ordem dos addons instalados + preferência global + seeders + ordem original do addon (ex.: AIOStreams)
        return evaluated
            .OrderBy(x => x.IsFailed ? 1 : 0)
            .ThenBy(x => x.WrongTitle ? 1 : 0)
            .ThenBy(x => x.WrongEp ? 1 : 0)
            .ThenByDescending(x => x.Playable)
            .ThenByDescending(x => x.IsSafe)
            .ThenByDescending(x => !x.ExplicitlyUncached && x.RememberedTier >= (int)RememberedMatchTier.FilenamePattern ? x.RememberedTier : 0)
            .ThenBy(x => x.ExplicitlyUncached ? 1 : 0)
            .ThenBy(x => x.HasUnwantedForeign ? 1 : 0)
            .ThenBy(x => x.IsWebDirectOnly ? 1 : 0)
            .ThenBy(x => x.LangTier)
            .ThenByDescending(x => x.RememberedTier)
            .ThenBy(x => x.EpRank)
            .ThenBy(x => x.AvailRank)
            .ThenByDescending(x => x.QualityScore)
            .ThenBy(x => x.InstalledAddonRank)
            .ThenByDescending(x => x.MatchesGlobalAddon)
            .ThenByDescending(x => x.MatchesGlobalQuality)
            .ThenByDescending(x => x.Seeders)
            .ThenBy(x => x.OriginalIdx)
            .Select(x => x.Stream)
            .ToList();
    }

    public static int ComputeTechnicalQualityScore(ParsedStreamMetadata parsed, AddonStreamItem stream, bool isEpisode = false)
    {
        int score = 0;

        // Resolução (4K > 1440p > 1080p > 720p > 576p > 480p)
        var res = (parsed.Resolution ?? string.Empty).ToUpperInvariant();
        score += res switch
        {
            "4K" => 400,
            "1440P" => 340,
            "1080P" => 300,
            "720P" => 180,
            "576P" => 90,
            "480P" => 60,
            _ => 120
        };

        // Origem / Rip quality (penaliza fortemente CAM/TS!)
        var quality = (parsed.Quality ?? string.Empty).ToUpperInvariant();
        score += quality switch
        {
            "REMUX" => 95,
            "BLURAY" => 85,
            "WEB-DL" => 80,
            "WEBRIP" => 60,
            "HDRIP" => 45,
            "HDTV" => 35,
            "DVDRIP" => 20,
            "TS" => -300,
            "CAM" => -400,
            _ => 25
        };

        // Reputação internacional de release group + proteção contra upscales/re-encodes (paridade Nuvio Android StreamRankingPresets)
        var group = parsed.ReleaseGroup?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(group))
        {
            if (HeavilyCompressedGroups.Contains(group))
            {
                score -= 160;
            }
            else if (quality == "REMUX" && LeadingRemuxGroups.Contains(group))
            {
                score += 35;
            }
            else if (quality is "WEB-DL" or "WEBRIP" or "" && LeadingWebGroups.Contains(group))
            {
                score += 30;
            }
            else if (quality == "BLURAY" && LeadingBluRayGroups.Contains(group))
            {
                score += 30;
            }
        }

        var fullTitle = $"{stream.Name} {stream.Title} {parsed.RawFilename}";
        if (UpscaleLabelRegex.IsMatch(fullTitle)) score -= 180;
        if (RepackProperRegex.IsMatch(fullTitle)) score += 12;

        // HDR / Dolby Vision / 10-bit (bônus extra para híbrido HDR+DV igual Nuvio Android)
        bool hasHdr = !string.IsNullOrWhiteSpace(parsed.HdrFormat);
        if (parsed.HasDolbyVision) score += 20;
        if (hasHdr) score += 16;
        if (parsed.HasDolbyVision && hasHdr) score += 10;
        if (parsed.HasTenBit) score += 6;

        // Áudio
        if (parsed.HasDolbyAtmos) score += 18;
        score += (parsed.AudioCodec ?? string.Empty).ToUpperInvariant() switch
        {
            "TRUEHD" => 16,
            "DTS:X" => 16,
            "DTS-HD MA" => 14,
            "DD+" => 14,
            "DD" => 10,
            "OPUS" => 8,
            "AAC" => 8,
            // Samsung Tizen mmplayer frequentemente retorna AudioCodecNotSupported em MKV com FLAC (ex.: 24-bit/multi-canal)
            "FLAC" => -25,
            _ => 0
        };
        if (parsed.AudioChannels is "7.1" or "5.1") score += 8;

        // Codec eficiente (HEVC/H.264 preferidos no Tizen)
        if (parsed.VideoCodec is "HEVC" or "H.264") score += 8;
        if (stream.IsDirectHttp) score += 12;

        // Sanidade balanceada de tamanho para TV (evita 4K micro-re-encode suspeito ou Remux extremo >50GB sobre WEB-DL limpo)
        if (parsed.FileSizeBytes is > 0)
        {
            double gb = parsed.FileSizeBytes.Value / (1024.0 * 1024.0 * 1024.0);
            if (res == "4K")
            {
                double minHealthy = isEpisode ? 0.5 : 2.0;
                double maxBalanced = isEpisode ? 12.0 : 45.0;
                if (gb < minHealthy) score -= 50;
                else if (gb > maxBalanced) score -= 20;
            }
            else if (res == "1080P")
            {
                double maxBalanced = isEpisode ? 6.0 : 25.0;
                if (gb > maxBalanced) score -= 12;
            }
        }

        return score;
    }

    private static bool ContainsWholeToken(string text, string token)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(token)) return false;
        var escaped = Regex.Escape(token.Trim());
        return Regex.IsMatch(text, $@"(?<![A-Za-z0-9]){escaped}(?![A-Za-z0-9])", RegexOptions.IgnoreCase);
    }

    private static HashSet<string> ExtractIdentityTokens(string filename)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stripped = EpisodeStripRegex.Replace(filename, " ");
        foreach (var raw in Regex.Split(stripped, @"[^A-Za-z0-9]+"))
        {
            if (raw.Length >= 2 && !GenericFilenameTokens.Contains(raw) && !raw.All(char.IsDigit))
            {
                result.Add(raw);
            }
        }
        return result;
    }
}
