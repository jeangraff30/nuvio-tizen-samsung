using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Tracking;

public sealed record MdbListDeviceCodeInfo
{
    public string DeviceCode { get; init; } = string.Empty;
    public string UserCode { get; init; } = string.Empty;
    public string VerificationUrl { get; init; } = string.Empty;
    public string VerificationUriComplete { get; init; } = string.Empty;
    public int ExpiresInSeconds { get; init; } = 600;
    public int PollIntervalSeconds { get; init; } = 5;
}

public sealed record MdbListPollResult
{
    public string Status { get; init; } = "pending"; // pending, approved, expired, denied, slow_down, failed
    public MdbListAuthSession? Session { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Cliente MDBList em paridade com o Nuvio Android:
/// - OAuth Device Code (/oauth/device-authorization/, /oauth/token/, /oauth/revoke_token/, /user)
/// - API de Ratings multi-fonte (/{provider}/{mediaType}/{mediaId}?append_to_response=keyword) via OAuth Bearer ou API key, com cache 30 min
/// - Sync completo: assistidos (/sync/watched), progresso (/sync/playback) e watchlist (/watchlist/items)
/// - Scrobble (/v2/scrobble/{start|pause|stop}?min_progress=80) com deduplicação e tratamento de 409
/// - Histórico assistido (/sync/watched, /sync/watched/remove) e Watchlist (/watchlist/items/add, /watchlist/items/remove)
/// </summary>
public sealed class MdbListClient
{
    private const string BaseUrl = "https://api.mdblist.com";
    private const int RatingsCacheTtlMinutes = 30;
    private const int DiskCacheTtlHours = 24;
    private const int RatingsCacheMaxEntries = 500;
    private const int BatchChunkSize = 20;
    private const int MinWriteIntervalMs = 500;

    private sealed record DiskRatingEntry(long CachedAtUnixSec, MdbListRatings Ratings);

    private static readonly JsonSerializerOptions DiskCacheJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly string _clientId;
    private readonly string? _diskCachePath;
    private readonly object _diskLock = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private long _lastWriteTicks;

    private readonly object _scrobbleLock = new();
    private string? _lastScrobbleAction;
    private string? _lastScrobbleKey;
    private double _lastScrobbleProgress;
    private long _lastScrobbleTicks;

    private readonly ConcurrentDictionary<string, (DateTimeOffset CachedAt, MdbListRatings Ratings)> _ratingsCache =
        new(StringComparer.OrdinalIgnoreCase);

    public MdbListClient(HttpClient httpClient, string clientId, string? cacheDirectory = null)
    {
        _http = httpClient;
        _clientId = (clientId ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(cacheDirectory))
        {
            try
            {
                Directory.CreateDirectory(cacheDirectory);
                _diskCachePath = Path.Combine(cacheDirectory, "mdblist_ratings_cache.json");
                LoadDiskCache();
            }
            catch
            {
                _diskCachePath = null;
            }
        }
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_clientId);

    public async Task<MdbListDeviceCodeInfo?> RequestDeviceCodeAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) return null;

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/oauth/device-authorization/");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = _clientId,
            ["scope"] = "write"
        });

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            NuvioDiagnosticsLog.Write("MDBLIST", $"device-authorization HTTP {(int)resp.StatusCode}: {Trunc(body, 180)}");
            return null;
        }

        if (JsonNode.Parse(body) is not JsonObject obj) return null;
        var deviceCode = Str(obj, "device_code");
        var userCode = Str(obj, "user_code");
        var verifyUri = Str(obj, "verification_uri");
        if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(userCode) || string.IsNullOrWhiteSpace(verifyUri))
        {
            return null;
        }

        var verifyComplete = Str(obj, "verification_uri_complete");
        if (string.IsNullOrWhiteSpace(verifyComplete))
        {
            verifyComplete = $"{verifyUri.TrimEnd('/')}?user_code={Uri.EscapeDataString(userCode)}";
        }

        return new MdbListDeviceCodeInfo
        {
            DeviceCode = deviceCode,
            UserCode = userCode,
            VerificationUrl = verifyUri,
            VerificationUriComplete = verifyComplete,
            ExpiresInSeconds = Math.Max(60, Int(obj, "expires_in", 600)),
            PollIntervalSeconds = Math.Max(3, Int(obj, "interval", 5))
        };
    }

    public async Task<MdbListPollResult> PollDeviceTokenAsync(string deviceCode, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(deviceCode))
        {
            return new MdbListPollResult { Status = "failed", ErrorMessage = "MDBList não configurado." };
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/oauth/token/");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = _clientId,
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["device_code"] = deviceCode,
            ["scope"] = "write"
        });

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        JsonObject? obj = null;
        try { obj = JsonNode.Parse(body) as JsonObject; } catch { }

        if (!resp.IsSuccessStatusCode)
        {
            var err = Str(obj, "error").ToLowerInvariant();
            if (err == "authorization_pending") return new MdbListPollResult { Status = "pending" };
            if (err == "slow_down") return new MdbListPollResult { Status = "slow_down" };
            if (err == "access_denied") return new MdbListPollResult { Status = "denied", ErrorMessage = "Acesso negado" };
            if (err == "expired_token") return new MdbListPollResult { Status = "expired", ErrorMessage = "Código expirado" };
            return new MdbListPollResult
            {
                Status = "failed",
                ErrorMessage = !string.IsNullOrWhiteSpace(err) ? err : $"HTTP {(int)resp.StatusCode}"
            };
        }

        var accessToken = Str(obj, "access_token");
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return new MdbListPollResult { Status = "failed", ErrorMessage = "Token vazio" };
        }

        var refreshToken = Str(obj, "refresh_token");
        long expiresIn = Long(obj, "expires_in", 86400L * 30);
        long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (username, userId, isSupporter) = await FetchUserAsync(accessToken, ct).ConfigureAwait(false);

        var session = new MdbListAuthSession
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            Username = string.IsNullOrWhiteSpace(username) ? "mdblist" : username,
            UserId = userId,
            IsSupporter = isSupporter,
            ExpiresAtEpochSec = nowSec + Math.Max(300, expiresIn)
        };
        return new MdbListPollResult { Status = "approved", Session = session };
    }

    public async Task<MdbListAuthSession?> EnsureValidSessionAsync(MdbListAuthSession? session, CancellationToken ct = default)
    {
        if (session is null || !session.IsAuthenticated) return null;
        long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (session.ExpiresAtEpochSec <= 0 || session.ExpiresAtEpochSec - nowSec > 300)
        {
            return session;
        }
        if (string.IsNullOrWhiteSpace(session.RefreshToken) || !IsConfigured)
        {
            return session;
        }

        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/oauth/token/");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _clientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = session.RefreshToken
            });

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                NuvioDiagnosticsLog.Write("MDBLIST", $"refresh token HTTP {(int)resp.StatusCode}");
                return session;
            }
            if (JsonNode.Parse(body) is not JsonObject obj) return session;
            var newAccess = Str(obj, "access_token");
            if (string.IsNullOrWhiteSpace(newAccess)) return session;

            var newRefresh = Str(obj, "refresh_token");
            long expiresIn = Long(obj, "expires_in", 86400L * 30);
            return session with
            {
                AccessToken = newAccess,
                RefreshToken = string.IsNullOrWhiteSpace(newRefresh) ? session.RefreshToken : newRefresh,
                ExpiresAtEpochSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Math.Max(300, expiresIn)
            };
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("MDBLIST", $"refresh token erro: {ex.Message}");
            return session;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task RevokeAsync(MdbListAuthSession? session, CancellationToken ct = default)
    {
        if (session is null || !IsConfigured) return;
        var token = !string.IsNullOrWhiteSpace(session.RefreshToken) ? session.RefreshToken : session.AccessToken;
        if (string.IsNullOrWhiteSpace(token)) return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/oauth/revoke_token/");
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _clientId,
                ["token"] = token,
                ["token_type_hint"] = !string.IsNullOrWhiteSpace(session.RefreshToken) ? "refresh_token" : "access_token"
            });
            using var _ = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task<(bool Valid, string? Username, bool IsSupporter)> ValidateApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        var key = (apiKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(key)) return (false, null, false);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/user?apikey={Uri.EscapeDataString(key)}");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, null, false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (JsonNode.Parse(body) is not JsonObject obj) return (true, null, false);
            return (true, Str(obj, "username"), Bool(obj, "is_supporter"));
        }
        catch
        {
            return (false, null, false);
        }
    }

    private async Task<(string Username, long? UserId, bool IsSupporter)> FetchUserAsync(string accessToken, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/user");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (string.Empty, null, false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (JsonNode.Parse(body) is not JsonObject obj) return (string.Empty, null, false);
            var uid = LongNullable(obj, "user_id");
            return (Str(obj, "username"), uid, Bool(obj, "is_supporter"));
        }
        catch
        {
            return (string.Empty, null, false);
        }
    }

    /// <summary>
    /// Busca ratings multi-fonte do MDBList (IMDb, Trakt, TMDb, Rotten Tomatoes, Audience, Letterboxd, Metacritic, MAL)
    /// com suporte a OAuth Bearer ou API key e cache em memória de 30 minutos.
    /// </summary>
    public async Task<MdbListRatings?> GetRatingsAsync(
        string mediaId,
        string mediaType,
        MdbListAuthSession? session,
        string? apiKey,
        CancellationToken ct = default)
    {
        var bearer = session is { IsAuthenticated: true } ? session.AccessToken : string.Empty;
        var key = (apiKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(bearer) && string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        if (!TryResolveRatingTarget(mediaId, mediaType, out var provider, out var resolvedType, out var normalizedId))
        {
            return null;
        }

        var cacheKey = $"{provider}:{resolvedType}:{normalizedId}";
        if (_ratingsCache.TryGetValue(cacheKey, out var cached) &&
            (DateTimeOffset.UtcNow - cached.CachedAt).TotalMinutes < RatingsCacheTtlMinutes)
        {
            return cached.Ratings;
        }

        try
        {
            var url = $"{BaseUrl}/{provider}/{resolvedType}/{Uri.EscapeDataString(normalizedId)}?append_to_response=keyword";
            if (string.IsNullOrWhiteSpace(bearer))
            {
                url += $"&apikey={Uri.EscapeDataString(key)}";
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrWhiteSpace(bearer))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            }

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = ParseRatingsResponse(body);
            if (parsed is null || !parsed.HasAnyRating) return null;

            StoreRatingCache(cacheKey, parsed);
            SaveDiskCacheAsync();
            return parsed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("MDBLIST", $"ratings erro ({cacheKey}): {ex.Message}");
            return null;
        }
    }

    /// <summary>Busca ratings em lote (POST /{provider}/{mediaType}/, chunks de 20) em paridade com MdbListRatingsClient.getMediaBatch.</summary>
    public async Task<Dictionary<string, MdbListRatings>> GetRatingsBatchAsync(
        IEnumerable<(string Id, string Type)> items,
        MdbListAuthSession? session,
        string? apiKey,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, MdbListRatings>(StringComparer.OrdinalIgnoreCase);
        var bearer = session is { IsAuthenticated: true } ? session.AccessToken : string.Empty;
        var key = (apiKey ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(bearer) && string.IsNullOrWhiteSpace(key)) return result;

        var toFetch = new List<(string OriginalId, string Provider, string MediaType, string NormalizedId, string CacheKey)>();
        foreach (var (rawId, rawType) in items)
        {
            if (string.IsNullOrWhiteSpace(rawId) || result.ContainsKey(rawId)) continue;
            if (!TryResolveRatingTarget(rawId, rawType, out var provider, out var resolvedType, out var normalizedId)) continue;
            var cacheKey = $"{provider}:{resolvedType}:{normalizedId}";
            if (_ratingsCache.TryGetValue(cacheKey, out var cached) &&
                (DateTimeOffset.UtcNow - cached.CachedAt).TotalMinutes < RatingsCacheTtlMinutes)
            {
                result[rawId] = cached.Ratings;
                continue;
            }
            toFetch.Add((rawId, provider, resolvedType, normalizedId, cacheKey));
        }

        if (toFetch.Count == 0) return result;
        bool diskDirty = false;

        foreach (var group in toFetch.GroupBy(x => (x.Provider, x.MediaType)))
        {
            var list = group.ToList();
            for (int i = 0; i < list.Count; i += BatchChunkSize)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = list.Skip(i).Take(BatchChunkSize).ToList();
                if (chunk.Count == 1)
                {
                    var one = chunk[0];
                    var r = await GetRatingsAsync(one.OriginalId, one.MediaType == "movie" ? "movie" : "series", session, apiKey, ct).ConfigureAwait(false);
                    if (r is not null) result[one.OriginalId] = r;
                    continue;
                }

                try
                {
                    var url = $"{BaseUrl}/{group.Key.Provider}/{group.Key.MediaType}/?append_to_response=keyword";
                    if (string.IsNullOrWhiteSpace(bearer))
                    {
                        url += $"&apikey={Uri.EscapeDataString(key)}";
                    }

                    var idsArr = new JsonArray();
                    foreach (var entry in chunk) idsArr.Add(entry.NormalizedId);
                    var bodyJson = new JsonObject { ["ids"] = idsArr }.ToJsonString();

                    using var req = new HttpRequestMessage(HttpMethod.Post, url);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    if (!string.IsNullOrWhiteSpace(bearer))
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                    }
                    req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

                    using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) continue;
                    var respBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (JsonNode.Parse(respBody) is not JsonArray arr) continue;

                    var byNorm = new Dictionary<string, MdbListRatings>(StringComparer.OrdinalIgnoreCase);
                    foreach (var obj in arr.OfType<JsonObject>())
                    {
                        var parsed = ParseRatingsObject(obj);
                        if (parsed is null || !parsed.HasAnyRating) continue;
                        var respId = ResolveResponseId(obj, group.Key.Provider);
                        if (!string.IsNullOrWhiteSpace(respId)) byNorm[respId] = parsed;
                    }

                    foreach (var entry in chunk)
                    {
                        if (byNorm.TryGetValue(entry.NormalizedId, out var r))
                        {
                            StoreRatingCache(entry.CacheKey, r);
                            result[entry.OriginalId] = r;
                            diskDirty = true;
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    NuvioDiagnosticsLog.Write("MDBLIST", $"batch ratings erro: {ex.Message}");
                }
            }
        }

        if (diskDirty) SaveDiskCacheAsync();
        return result;
    }

    public void ClearRatingsCache()
    {
        _ratingsCache.Clear();
        if (!string.IsNullOrWhiteSpace(_diskCachePath))
        {
            lock (_diskLock)
            {
                try { if (File.Exists(_diskCachePath)) File.Delete(_diskCachePath); } catch { }
            }
        }
    }

    private void StoreRatingCache(string cacheKey, MdbListRatings ratings)
    {
        if (_ratingsCache.Count >= RatingsCacheMaxEntries)
        {
            var oldest = _ratingsCache.OrderBy(kv => kv.Value.CachedAt).Take(100).Select(kv => kv.Key).ToList();
            foreach (var k in oldest) _ratingsCache.TryRemove(k, out _);
        }
        _ratingsCache[cacheKey] = (DateTimeOffset.UtcNow, ratings);
    }

    private void LoadDiskCache()
    {
        if (string.IsNullOrWhiteSpace(_diskCachePath) || !File.Exists(_diskCachePath)) return;
        try
        {
            var json = File.ReadAllText(_diskCachePath);
            var entries = JsonSerializer.Deserialize<Dictionary<string, DiskRatingEntry>>(json, DiskCacheJsonOptions);
            if (entries is null) return;
            var cutoff = DateTimeOffset.UtcNow.AddHours(-DiskCacheTtlHours).ToUnixTimeSeconds();
            foreach (var kv in entries)
            {
                if (kv.Value.CachedAtUnixSec >= cutoff && kv.Value.Ratings.HasAnyRating)
                {
                    _ratingsCache[kv.Key] = (DateTimeOffset.FromUnixTimeSeconds(kv.Value.CachedAtUnixSec), kv.Value.Ratings);
                }
            }
        }
        catch { }
    }

    private void SaveDiskCacheAsync()
    {
        if (string.IsNullOrWhiteSpace(_diskCachePath)) return;
        _ = Task.Run(() =>
        {
            lock (_diskLock)
            {
                try
                {
                    var cutoff = DateTimeOffset.UtcNow.AddHours(-DiskCacheTtlHours);
                    var snapshot = _ratingsCache
                        .Where(kv => kv.Value.CachedAt >= cutoff && kv.Value.Ratings.HasAnyRating)
                        .OrderByDescending(kv => kv.Value.CachedAt)
                        .Take(RatingsCacheMaxEntries)
                        .ToDictionary(kv => kv.Key, kv => new DiskRatingEntry(kv.Value.CachedAt.ToUnixTimeSeconds(), kv.Value.Ratings));
                    var tmp = _diskCachePath + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, DiskCacheJsonOptions));
                    File.Move(tmp, _diskCachePath, overwrite: true);
                }
                catch { }
            }
        });
    }

    private static string ResolveResponseId(JsonObject obj, string provider)
    {
        var ids = obj["ids"] as JsonObject ?? obj;
        return provider switch
        {
            "imdb" => Str(ids, "imdb") is { Length: > 0 } im ? im : Str(obj, "imdbid"),
            "tmdb" => (Int(ids, "tmdb", 0) is > 0 and var tm ? tm : Int(obj, "tmdbid", 0)) is > 0 and var tm2 ? tm2.ToString(CultureInfo.InvariantCulture) : string.Empty,
            "tvdb" => (Int(ids, "tvdb", 0) is > 0 and var tv ? tv : Int(obj, "tvdbid", 0)) is > 0 and var tv2 ? tv2.ToString(CultureInfo.InvariantCulture) : string.Empty,
            "mal" => (Int(ids, "mal", 0) is > 0 and var ml ? ml : Int(obj, "malid", 0)) is > 0 and var ml2 ? ml2.ToString(CultureInfo.InvariantCulture) : string.Empty,
            _ => string.Empty
        };
    }

    public async Task<TrackingSyncSnapshot> PullSyncSnapshotAsync(MdbListAuthSession session, CancellationToken ct = default)
    {
        var watchedItems = new List<WatchedItemEntry>();
        var watchlistItems = new List<LibraryItem>();
        var playbackProgress = new List<WatchProgressEntry>();

        var watchedTask = GetAuthedAsync(session, "/sync/watched?append_to_response=poster&limit=1000", ct);
        var playbackTask = GetAuthedAsync(session, "/sync/playback", ct);
        var watchlistTask = GetAuthedAsync(session, "/watchlist/items?limit=1000&unified=true&append_to_response=poster", ct);

        await Task.WhenAll(watchedTask, playbackTask, watchlistTask).ConfigureAwait(false);

        // 1. Watched (movies, shows with seasons/episodes, and flat episodes)
        var watchedBody = watchedTask.Result;
        if (!string.IsNullOrWhiteSpace(watchedBody))
        {
            try
            {
                if (JsonNode.Parse(watchedBody) is JsonObject root)
                {
                    if (root["movies"] is JsonArray moviesArr)
                    {
                        foreach (var m in moviesArr.OfType<JsonObject>())
                        {
                            var movieObj = m["movie"] as JsonObject ?? m;
                            var id = ExtractBestContentId(movieObj);
                            if (string.IsNullOrWhiteSpace(id)) continue;
                            long ts = ParseIsoMs(Str(m, "last_watched_at") is { Length: > 0 } lw ? lw : Str(m, "watched_at"));
                            watchedItems.Add(new WatchedItemEntry
                            {
                                ContentId = id,
                                ContentType = "movie",
                                Title = Str(movieObj, "title"),
                                WatchedAtMs = ts
                            });
                        }
                    }

                    if (root["shows"] is JsonArray showsArr)
                    {
                        foreach (var s in showsArr.OfType<JsonObject>())
                        {
                            var showObj = s["show"] as JsonObject ?? s;
                            var showId = ExtractBestContentId(showObj);
                            if (string.IsNullOrWhiteSpace(showId)) continue;
                            var showTitle = Str(showObj, "title");
                            if (s["seasons"] is not JsonArray seasonsArr) continue;

                            foreach (var sea in seasonsArr.OfType<JsonObject>())
                            {
                                int sNum = Int(sea, "number", 0);
                                if (sNum <= 0 || sea["episodes"] is not JsonArray epsArr) continue;
                                foreach (var ep in epsArr.OfType<JsonObject>())
                                {
                                    int eNum = Int(ep, "number", 0);
                                    if (eNum <= 0) continue;
                                    long ts = ParseIsoMs(Str(ep, "last_watched_at") is { Length: > 0 } lw ? lw : Str(ep, "watched_at"));
                                    watchedItems.Add(new WatchedItemEntry
                                    {
                                        ContentId = showId,
                                        ContentType = "series",
                                        Title = showTitle,
                                        Season = sNum,
                                        Episode = eNum,
                                        WatchedAtMs = ts
                                    });
                                }
                            }
                        }
                    }

                    if (root["episodes"] is JsonArray flatEpsArr)
                    {
                        foreach (var e in flatEpsArr.OfType<JsonObject>())
                        {
                            var epObj = e["episode"] as JsonObject ?? e;
                            var showObj = epObj["show"] as JsonObject ?? e["show"] as JsonObject;
                            var showId = showObj is not null ? ExtractBestContentId(showObj) : ExtractShowIdFromEpisode(epObj);
                            int sNum = Int(epObj, "season", 0);
                            int eNum = Int(epObj, "number", 0);
                            if (eNum <= 0) eNum = Int(epObj, "episode", 0);
                            if (string.IsNullOrWhiteSpace(showId) || sNum <= 0 || eNum <= 0) continue;
                            long ts = ParseIsoMs(Str(e, "last_watched_at") is { Length: > 0 } lw ? lw : Str(e, "watched_at"));
                            watchedItems.Add(new WatchedItemEntry
                            {
                                ContentId = showId,
                                ContentType = "series",
                                Title = showObj is not null ? Str(showObj, "title") : string.Empty,
                                Season = sNum,
                                Episode = eNum,
                                WatchedAtMs = ts
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                NuvioDiagnosticsLog.Write("MDBLIST", $"parse watched erro: {ex.Message}");
            }
        }

        // 2. Playback progress
        var pbBody = playbackTask.Result;
        if (!string.IsNullOrWhiteSpace(pbBody))
        {
            try
            {
                var node = JsonNode.Parse(pbBody);
                JsonArray? pbArr = node as JsonArray ?? (node as JsonObject)?["items"] as JsonArray;
                if (pbArr is not null)
                {
                    foreach (var item in pbArr.OfType<JsonObject>())
                    {
                        double pct = Double(item, "progress", 0.0);
                        if (pct <= 1.0 || pct >= 95.0) continue;
                        var typeStr = Str(item, "type").ToLowerInvariant();
                        long ts = ParseIsoMs(Str(item, "paused_at") is { Length: > 0 } pa ? pa : Str(item, "updated_at"));

                        if (typeStr == "movie" || item["movie"] is JsonObject)
                        {
                            var movieObj = item["movie"] as JsonObject ?? item;
                            var id = ExtractBestContentId(movieObj);
                            if (string.IsNullOrWhiteSpace(id)) continue;
                            long durMs = 7200_000L;
                            long posMs = (long)(durMs * (pct / 100.0));
                            playbackProgress.Add(new WatchProgressEntry
                            {
                                ContentId = id,
                                ContentType = "movie",
                                VideoId = id,
                                Name = Str(movieObj, "title"),
                                Poster = NormalizePosterUrl(StrNullable(movieObj, "poster"), id),
                                PositionMs = posMs,
                                DurationMs = durMs,
                                LastWatchedMs = ts,
                                ProgressKey = WatchProgressEntry.BuildProgressKey(id, null, null)
                            });
                        }
                        else if (typeStr == "episode" || item["episode"] is JsonObject)
                        {
                            var epObj = item["episode"] as JsonObject ?? item;
                            var showObj = item["show"] as JsonObject ?? epObj["show"] as JsonObject;
                            var showId = showObj is not null ? ExtractBestContentId(showObj) : ExtractShowIdFromEpisode(epObj);
                            int sNum = Int(epObj, "season", 0);
                            int eNum = Int(epObj, "number", 0);
                            if (eNum <= 0) eNum = Int(epObj, "episode", 0);
                            if (string.IsNullOrWhiteSpace(showId) || sNum <= 0 || eNum <= 0) continue;
                            long durMs = 2700_000L;
                            long posMs = (long)(durMs * (pct / 100.0));
                            playbackProgress.Add(new WatchProgressEntry
                            {
                                ContentId = showId,
                                ContentType = "series",
                                VideoId = $"{showId}:{sNum}:{eNum}",
                                Name = showObj is not null ? Str(showObj, "title") : string.Empty,
                                EpisodeTitle = Str(epObj, "title"),
                                Poster = NormalizePosterUrl(showObj is not null ? StrNullable(showObj, "poster") : null, showId),
                                Season = sNum,
                                Episode = eNum,
                                PositionMs = posMs,
                                DurationMs = durMs,
                                LastWatchedMs = ts,
                                ProgressKey = WatchProgressEntry.BuildProgressKey(showId, sNum, eNum)
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                NuvioDiagnosticsLog.Write("MDBLIST", $"parse playback erro: {ex.Message}");
            }
        }

        // 3. Watchlist
        var wlBody = watchlistTask.Result;
        if (!string.IsNullOrWhiteSpace(wlBody))
        {
            try
            {
                var node = JsonNode.Parse(wlBody);
                var items = new List<JsonObject>();
                if (node is JsonArray arr)
                {
                    items.AddRange(arr.OfType<JsonObject>());
                }
                else if (node is JsonObject obj)
                {
                    if (obj["items"] is JsonArray unifiedArr) items.AddRange(unifiedArr.OfType<JsonObject>());
                    if (obj["movies"] is JsonArray movArr) items.AddRange(movArr.OfType<JsonObject>());
                    if (obj["shows"] is JsonArray shArr) items.AddRange(shArr.OfType<JsonObject>());
                }

                foreach (var entry in items)
                {
                    var mediaObj = entry["movie"] as JsonObject ?? entry["show"] as JsonObject ?? entry;
                    var id = ExtractBestContentId(mediaObj);
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    var rawType = Str(entry, "mediatype");
                    if (string.IsNullOrWhiteSpace(rawType)) rawType = Str(entry, "type");
                    if (string.IsNullOrWhiteSpace(rawType)) rawType = entry["show"] is JsonObject ? "show" : "movie";
                    bool isSeries = rawType.Equals("show", StringComparison.OrdinalIgnoreCase) ||
                                    rawType.Equals("series", StringComparison.OrdinalIgnoreCase) ||
                                    rawType.Equals("tv", StringComparison.OrdinalIgnoreCase);

                    watchlistItems.Add(new LibraryItem
                    {
                        Id = id,
                        Type = isSeries ? "series" : "movie",
                        Name = Str(mediaObj, "title"),
                        Poster = NormalizePosterUrl(StrNullable(mediaObj, "poster"), id),
                        AddedAtMs = ParseIsoMs(Str(entry, "listed_at") is { Length: > 0 } la ? la : Str(entry, "added_at"))
                    });
                }
            }
            catch (Exception ex)
            {
                NuvioDiagnosticsLog.Write("MDBLIST", $"parse watchlist erro: {ex.Message}");
            }
        }

        return new TrackingSyncSnapshot
        {
            WatchedItems = watchedItems,
            WatchlistItems = watchlistItems,
            PlaybackProgress = playbackProgress
        };
    }

    public async Task<bool> ScrobbleAsync(
        MdbListAuthSession session,
        string action,
        string contentId,
        string contentType,
        int? season,
        int? episode,
        double progressPercent,
        CancellationToken ct = default)
    {
        if (!session.IsAuthenticated || string.IsNullOrWhiteSpace(contentId)) return false;
        var normAction = action.Trim().ToLowerInvariant();
        if (normAction is not ("start" or "pause" or "stop")) return false;

        double clamped = Math.Clamp(progressPercent, 0.0, 100.0);
        var dedupKey = $"{contentId}:{season ?? 0}:{episode ?? 0}";
        long nowTicks = Environment.TickCount64;
        lock (_scrobbleLock)
        {
            if (string.Equals(_lastScrobbleAction, normAction, StringComparison.Ordinal) &&
                string.Equals(_lastScrobbleKey, dedupKey, StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(_lastScrobbleProgress - clamped) < 1.5 &&
                nowTicks - _lastScrobbleTicks < 8000)
            {
                return true;
            }
            _lastScrobbleAction = normAction;
            _lastScrobbleKey = dedupKey;
            _lastScrobbleProgress = clamped;
            _lastScrobbleTicks = nowTicks;
        }

        var ids = BuildIdsObject(contentId);
        if (ids.Count == 0) return false;

        var payload = new JsonObject
        {
            ["progress"] = Math.Round(clamped, 2),
            ["app_name"] = "NuvioTV",
            ["app_version"] = "1.2.0"
        };

        bool isEpisode = contentType.Equals("series", StringComparison.OrdinalIgnoreCase) && season is > 0 && episode is > 0;
        if (isEpisode)
        {
            payload["show"] = new JsonObject { ["ids"] = ids };
            payload["episode"] = new JsonObject
            {
                ["season"] = season!.Value,
                ["number"] = episode!.Value
            };
        }
        else
        {
            payload["movie"] = new JsonObject { ["ids"] = ids };
        }

        var status = await PostAuthedStatusAsync(session, $"/v2/scrobble/{normAction}?min_progress=80", payload.ToJsonString(), ct).ConfigureAwait(false);
        return status is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent ||
               (normAction == "stop" && status == HttpStatusCode.Conflict);
    }

    /// <summary>Remove progresso do Continue Assistindo no MDBList (POST /scrobble/clear, 404 tratado como sucesso).</summary>
    public async Task<bool> ClearPlaybackAsync(
        MdbListAuthSession session,
        string contentId,
        string contentType,
        int? season = null,
        int? episode = null,
        CancellationToken ct = default)
    {
        if (!session.IsAuthenticated || string.IsNullOrWhiteSpace(contentId)) return false;
        var ids = BuildIdsObject(contentId);
        if (ids.Count == 0) return false;

        var payload = new JsonObject();
        bool isEpisode = contentType.Equals("series", StringComparison.OrdinalIgnoreCase) && season is > 0 && episode is > 0;
        if (isEpisode)
        {
            payload["show"] = new JsonObject { ["ids"] = ids };
            payload["episode"] = new JsonObject { ["season"] = season!.Value, ["number"] = episode!.Value };
        }
        else
        {
            payload["movie"] = new JsonObject { ["ids"] = ids };
        }

        var status = await PostAuthedStatusAsync(session, "/scrobble/clear", payload.ToJsonString(), ct).ConfigureAwait(false);
        return status is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent or HttpStatusCode.NotFound;
    }

    /// <summary>Sincroniza listas pessoais, dinâmicas, externas e curtidas do MDBList (paridade com MdbListLibraryRemote).</summary>
    public async Task<List<MdbListLibraryList>> PullUserListsAsync(
        MdbListAuthSession session,
        IReadOnlySet<string>? hiddenListKeys = null,
        CancellationToken ct = default)
    {
        var result = new List<MdbListLibraryList>();
        if (!session.IsAuthenticated) return result;

        var userListsTask = GetAuthedAsync(session, "/lists/user?unified=false&sort=ranked", ct);
        var externalListsTask = GetAuthedAsync(session, "/external/lists/user", ct);
        var likedListsTask = GetAuthedAsync(session, "/lists/liked?limit=100&offset=0", ct);
        await Task.WhenAll(userListsTask, externalListsTask, likedListsTask).ConfigureAwait(false);

        var descriptors = new List<(string Key, long Id, string Name, string Kind, string? Desc, string ItemsPath)>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Personal & Dynamic lists (/lists/user)
        if (!string.IsNullOrWhiteSpace(userListsTask.Result))
        {
            try
            {
                if (JsonNode.Parse(userListsTask.Result) is JsonArray arr)
                {
                    foreach (var row in arr.OfType<JsonObject>())
                    {
                        long id = Long(row, "id", 0);
                        var name = Str(row, "name").Trim();
                        if (id <= 0 || string.IsNullOrWhiteSpace(name)) continue;
                        bool isDyn = Bool(row, "dynamic") || Str(row, "type").Equals("dynamic", StringComparison.OrdinalIgnoreCase);
                        string kind = isDyn ? "dynamic" : "personal";
                        string key = isDyn ? $"mdblist:dynamic:{id}" : $"mdblist:list:{id}";
                        if (seenKeys.Add(key))
                        {
                            descriptors.Add((key, id, name, kind, StrNullable(row, "description"), $"/lists/{id}/items?limit=1000&unified=true&append_to_response=poster,description,genres"));
                        }
                    }
                }
            }
            catch (Exception ex) { NuvioDiagnosticsLog.Write("MDBLIST", $"parse /lists/user erro: {ex.Message}"); }
        }

        // 2. External lists (/external/lists/user)
        if (!string.IsNullOrWhiteSpace(externalListsTask.Result))
        {
            try
            {
                if (JsonNode.Parse(externalListsTask.Result) is JsonArray arr)
                {
                    foreach (var row in arr.OfType<JsonObject>())
                    {
                        long id = Long(row, "id", 0);
                        var name = Str(row, "name").Trim();
                        if (id <= 0 || string.IsNullOrWhiteSpace(name)) continue;
                        string key = $"mdblist:external:{id}";
                        if (seenKeys.Add(key))
                        {
                            descriptors.Add((key, id, name, "external", StrNullable(row, "source"), $"/external/lists/{id}/items?limit=1000&unified=true&append_to_response=poster,description,genres"));
                        }
                    }
                }
            }
            catch (Exception ex) { NuvioDiagnosticsLog.Write("MDBLIST", $"parse /external/lists/user erro: {ex.Message}"); }
        }

        // 3. Liked lists (/lists/liked)
        if (!string.IsNullOrWhiteSpace(likedListsTask.Result))
        {
            try
            {
                if (JsonNode.Parse(likedListsTask.Result) is JsonObject obj && obj["lists"] is JsonArray arr)
                {
                    foreach (var row in arr.OfType<JsonObject>())
                    {
                        long id = Long(row, "id", 0);
                        var name = Str(row, "name").Trim();
                        if (id <= 0 || string.IsNullOrWhiteSpace(name)) continue;
                        string key = $"mdblist:liked:{id}";
                        if (seenKeys.Add(key))
                        {
                            descriptors.Add((key, id, name, "liked", StrNullable(row, "description"), $"/lists/{id}/items?limit=1000&unified=true&append_to_response=poster,description,genres"));
                        }
                    }
                }
            }
            catch (Exception ex) { NuvioDiagnosticsLog.Write("MDBLIST", $"parse /lists/liked erro: {ex.Message}"); }
        }

        foreach (var d in descriptors.Take(20))
        {
            ct.ThrowIfCancellationRequested();
            var listItems = new List<LibraryItem>();
            if (hiddenListKeys is null || !hiddenListKeys.Contains(d.Key))
            {
                var body = await GetAuthedAsync(session, d.ItemsPath, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(body))
                {
                    listItems = ParseLibraryItemsList(body);
                }
            }
            result.Add(new MdbListLibraryList
            {
                Key = d.Key,
                Id = d.Id,
                Name = d.Name,
                Kind = d.Kind,
                Description = d.Desc,
                Items = listItems
            });
        }

        return result;
    }

    private static List<LibraryItem> ParseLibraryItemsList(string body)
    {
        var list = new List<LibraryItem>();
        try
        {
            var node = JsonNode.Parse(body);
            var entries = new List<JsonObject>();
            if (node is JsonArray arr) entries.AddRange(arr.OfType<JsonObject>());
            else if (node is JsonObject obj)
            {
                if (obj["items"] is JsonArray unifiedArr) entries.AddRange(unifiedArr.OfType<JsonObject>());
                if (obj["movies"] is JsonArray movArr) entries.AddRange(movArr.OfType<JsonObject>());
                if (obj["shows"] is JsonArray shArr) entries.AddRange(shArr.OfType<JsonObject>());
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                var mediaObj = entry["movie"] as JsonObject ?? entry["show"] as JsonObject ?? entry;
                var id = ExtractBestContentId(mediaObj);
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
                var rawType = Str(entry, "mediatype");
                if (string.IsNullOrWhiteSpace(rawType)) rawType = Str(entry, "type");
                if (string.IsNullOrWhiteSpace(rawType)) rawType = entry["show"] is JsonObject ? "show" : "movie";
                bool isSeries = rawType.Equals("show", StringComparison.OrdinalIgnoreCase) ||
                                rawType.Equals("series", StringComparison.OrdinalIgnoreCase) ||
                                rawType.Equals("tv", StringComparison.OrdinalIgnoreCase);
                list.Add(new LibraryItem
                {
                    Id = id,
                    Type = isSeries ? "series" : "movie",
                    Name = Str(mediaObj, "title"),
                    Poster = NormalizePosterUrl(StrNullable(mediaObj, "poster"), id),
                    AddedAtMs = ParseIsoMs(Str(entry, "listed_at") is { Length: > 0 } la ? la : Str(entry, "added_at"))
                });
            }
        }
        catch { }
        return list;
    }

    private static string? NormalizePosterUrl(string? rawPoster, string? contentId)
    {
        if (!string.IsNullOrWhiteSpace(rawPoster))
        {
            var trimmed = rawPoster.Trim();
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                return "https:" + trimmed;
            }
            if (trimmed.StartsWith("/", StringComparison.Ordinal))
            {
                return "https://image.tmdb.org/t/p/w500" + trimmed;
            }
        }

        if (!string.IsNullOrWhiteSpace(contentId) &&
            contentId.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            return $"https://images.metahub.space/poster/medium/{contentId}/img";
        }

        return null;
    }

    public async Task<bool> SetWatchedAsync(
        MdbListAuthSession session,
        bool watched,
        string contentId,
        string contentType,
        int? season = null,
        int? episode = null,
        CancellationToken ct = default)
    {
        if (!session.IsAuthenticated || string.IsNullOrWhiteSpace(contentId)) return false;
        var ids = BuildIdsObject(contentId);
        if (ids.Count == 0) return false;

        var nowIso = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var payload = new JsonObject();
        bool isSeries = contentType.Equals("series", StringComparison.OrdinalIgnoreCase);

        if (isSeries && season is > 0 && episode is > 0)
        {
            var epObj = new JsonObject { ["number"] = episode.Value };
            if (watched) epObj["watched_at"] = nowIso;
            payload["shows"] = new JsonArray
            {
                new JsonObject
                {
                    ["ids"] = ids,
                    ["seasons"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["number"] = season.Value,
                            ["episodes"] = new JsonArray { epObj }
                        }
                    }
                }
            };
        }
        else if (isSeries)
        {
            var showObj = new JsonObject { ["ids"] = ids };
            if (watched) showObj["watched_at"] = nowIso;
            payload["shows"] = new JsonArray { showObj };
        }
        else
        {
            var movObj = new JsonObject { ["ids"] = ids };
            if (watched) movObj["watched_at"] = nowIso;
            payload["movies"] = new JsonArray { movObj };
        }

        var path = watched ? "/sync/watched?report_added=true" : "/sync/watched/remove";
        var status = await PostAuthedStatusAsync(session, path, payload.ToJsonString(), ct).ConfigureAwait(false);
        return status is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent;
    }

    public async Task<bool> SetWatchlistAsync(
        MdbListAuthSession session,
        bool add,
        string contentId,
        string contentType,
        CancellationToken ct = default)
    {
        if (!session.IsAuthenticated || string.IsNullOrWhiteSpace(contentId)) return false;
        var ids = BuildIdsObject(contentId);
        if (ids.Count == 0) return false;

        bool isSeries = contentType.Equals("series", StringComparison.OrdinalIgnoreCase);
        var payload = new JsonObject
        {
            [isSeries ? "shows" : "movies"] = new JsonArray
            {
                new JsonObject { ["ids"] = ids }
            }
        };

        var path = add ? "/watchlist/items/add" : "/watchlist/items/remove";
        var status = await PostAuthedStatusAsync(session, path, payload.ToJsonString(), ct).ConfigureAwait(false);
        return status is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent;
    }

    private async Task<string?> GetAuthedAsync(MdbListAuthSession session, string path, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}{path}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private async Task<HttpStatusCode> PostAuthedStatusAsync(MdbListAuthSession session, string path, string jsonBody, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long elapsed = Environment.TickCount64 - _lastWriteTicks;
            if (elapsed >= 0 && elapsed < MinWriteIntervalMs)
            {
                await Task.Delay((int)(MinWriteIntervalMs - elapsed), ct).ConfigureAwait(false);
            }
            _lastWriteTicks = Environment.TickCount64;

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}{path}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.StatusCode;
        }
        catch
        {
            return HttpStatusCode.ServiceUnavailable;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static bool TryResolveRatingTarget(
        string mediaId,
        string mediaType,
        out string provider,
        out string resolvedType,
        out string normalizedId)
    {
        provider = string.Empty;
        resolvedType = mediaType.Equals("movie", StringComparison.OrdinalIgnoreCase) ||
                       mediaType.Equals("film", StringComparison.OrdinalIgnoreCase)
            ? "movie"
            : "show";
        normalizedId = string.Empty;

        var raw = (mediaId ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw)) return false;

        // Strip episode suffix if present (e.g. tt1234567:1:2)
        if (raw.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            var imdb = raw.Split(':')[0];
            if (imdb.Length > 2)
            {
                provider = "imdb";
                normalizedId = imdb;
                return true;
            }
        }

        if (raw.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = raw.Split(':');
            if (parts.Length >= 2 && int.TryParse(parts[1], out int tmdbNum) && tmdbNum > 0)
            {
                provider = "tmdb";
                normalizedId = tmdbNum.ToString(CultureInfo.InvariantCulture);
                return true;
            }
        }

        if (raw.StartsWith("mal:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = raw.Split(':');
            if (parts.Length >= 2 && int.TryParse(parts[1], out int malNum) && malNum > 0)
            {
                provider = "mal";
                resolvedType = "any";
                normalizedId = malNum.ToString(CultureInfo.InvariantCulture);
                return true;
            }
        }

        if (raw.StartsWith("tvdb:", StringComparison.OrdinalIgnoreCase))
        {
            var parts = raw.Split(':');
            if (parts.Length >= 2 && int.TryParse(parts[1], out int tvdbNum) && tvdbNum > 0)
            {
                provider = "tvdb";
                normalizedId = tvdbNum.ToString(CultureInfo.InvariantCulture);
                return true;
            }
        }

        if (int.TryParse(raw, out int bareNum) && bareNum > 0)
        {
            provider = "tmdb";
            normalizedId = bareNum.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    private static MdbListRatings? ParseRatingsResponse(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        if (JsonNode.Parse(body) is not JsonObject root) return null;
        return ParseRatingsObject(root);
    }

    private static MdbListRatings? ParseRatingsObject(JsonObject root)
    {
        double? imdb = null;
        int? trakt = null;
        int? tmdb = null;
        int? tomatoes = null;
        int? audience = null;
        double? letterboxd = null;
        int? metacritic = null;
        double? mal = null;

        if (root["ratings"] is JsonArray ratingsArr)
        {
            foreach (var r in ratingsArr.OfType<JsonObject>())
            {
                var src = Str(r, "source").Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(src)) continue;

                double? val = DoubleNullable(r, "value");
                double? score = DoubleNullable(r, "score");

                switch (src)
                {
                    case "imdb":
                        if (val is > 0) imdb = Math.Round(val.Value, 1);
                        break;
                    case "trakt":
                        if (val is > 0) trakt = (int)Math.Round(val.Value);
                        else if (score is > 0) trakt = (int)Math.Round(score.Value);
                        break;
                    case "tmdb":
                        if (val is > 0) tmdb = (int)Math.Round(val.Value);
                        else if (score is > 0) tmdb = (int)Math.Round(score.Value);
                        break;
                    case "tomatoes":
                        if (val is > 0) tomatoes = (int)Math.Round(val.Value);
                        else if (score is > 0) tomatoes = (int)Math.Round(score.Value);
                        break;
                    case "popcorn":
                    case "audience":
                    case "tomatoesaudience":
                        if (val is > 0) audience = (int)Math.Round(val.Value);
                        else if (score is > 0) audience = (int)Math.Round(score.Value);
                        break;
                    case "letterboxd":
                        if (score is > 0) letterboxd = Math.Round(score.Value / 20.0, 1);
                        else if (val is > 0) letterboxd = Math.Round(val.Value, 1);
                        break;
                    case "metacritic":
                        if (val is > 0) metacritic = (int)Math.Round(val.Value);
                        else if (score is > 0) metacritic = (int)Math.Round(score.Value);
                        break;
                    case "myanimelist":
                    case "mal":
                        if (val is > 0) mal = Math.Round(val.Value, 1);
                        break;
                }
            }
        }

        bool tomatoesCertified = false;
        bool audienceCertified = false;
        if (root["keywords"] is JsonArray kwArr)
        {
            foreach (var kw in kwArr)
            {
                string rawKw = kw is JsonObject kwObj
                    ? (Str(kwObj, "slug") is { Length: > 0 } slug ? slug : Str(kwObj, "name"))
                    : (kw?.GetValue<string?>() ?? string.Empty);
                if (string.IsNullOrWhiteSpace(rawKw)) continue;
                int dot = rawKw.LastIndexOf('.');
                var norm = (dot >= 0 ? rawKw[(dot + 1)..] : rawKw).Trim().ToLowerInvariant();
                if (norm == "certified-fresh") tomatoesCertified = true;
                else if (norm == "certified-hot") audienceCertified = true;
            }
        }

        return new MdbListRatings
        {
            Imdb = imdb,
            Trakt = trakt,
            Tmdb = tmdb,
            Tomatoes = tomatoes,
            Audience = audience,
            Letterboxd = letterboxd,
            Metacritic = metacritic,
            Mal = mal,
            TomatoesCertified = tomatoesCertified,
            AudienceCertified = audienceCertified
        };
    }

    private static JsonObject BuildIdsObject(string contentId)
    {
        var ids = new JsonObject();
        var raw = (contentId ?? string.Empty).Trim();
        if (raw.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            ids["imdb"] = raw.Split(':')[0];
        }
        else if (raw.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase) &&
                 int.TryParse(raw.Split(':')[1], out int tmdbNum) && tmdbNum > 0)
        {
            ids["tmdb"] = tmdbNum;
        }
        else if (raw.StartsWith("tvdb:", StringComparison.OrdinalIgnoreCase) &&
                 int.TryParse(raw.Split(':')[1], out int tvdbNum) && tvdbNum > 0)
        {
            ids["tvdb"] = tvdbNum;
        }
        else if (int.TryParse(raw, out int bareTmdb) && bareTmdb > 0)
        {
            ids["tmdb"] = bareTmdb;
        }
        return ids;
    }

    private static string ExtractBestContentId(JsonObject obj)
    {
        var ids = obj["ids"] as JsonObject ?? obj;
        var imdb = Str(ids, "imdb");
        if (string.IsNullOrWhiteSpace(imdb)) imdb = Str(ids, "imdb_id");
        if (!string.IsNullOrWhiteSpace(imdb) && imdb.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            return imdb;
        }
        int tmdb = Int(ids, "tmdb", 0);
        if (tmdb <= 0) tmdb = Int(ids, "tmdb_id", 0);
        if (tmdb > 0) return $"tmdb:{tmdb}";
        int tvdb = Int(ids, "tvdb", 0);
        if (tvdb <= 0) tvdb = Int(ids, "tvdb_id", 0);
        if (tvdb > 0) return $"tvdb:{tvdb}";
        return string.Empty;
    }

    private static string ExtractShowIdFromEpisode(JsonObject epObj)
    {
        var imdb = Str(epObj, "show_imdb_id");
        if (!string.IsNullOrWhiteSpace(imdb) && imdb.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
        {
            return imdb;
        }
        int tmdb = Int(epObj, "show_tmdb_id", 0);
        if (tmdb > 0) return $"tmdb:{tmdb}";
        return string.Empty;
    }

    private static long ParseIsoMs(string iso)
    {
        if (!string.IsNullOrWhiteSpace(iso) &&
            DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            return dto.ToUnixTimeMilliseconds();
        }
        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    private static string Str(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return string.Empty;
        try { return node.GetValue<string?>() ?? string.Empty; }
        catch { return node.ToJsonString().Trim('"'); }
    }

    private static string? StrNullable(JsonObject? obj, string key)
    {
        var s = Str(obj, key);
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static int Int(JsonObject? obj, string key, int fallback)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return fallback;
        try { return node.GetValue<int>(); }
        catch
        {
            return int.TryParse(Str(obj, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : fallback;
        }
    }

    private static long Long(JsonObject? obj, string key, long fallback)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return fallback;
        try { return node.GetValue<long>(); }
        catch
        {
            return long.TryParse(Str(obj, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : fallback;
        }
    }

    private static long? LongNullable(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        try { return node.GetValue<long>(); }
        catch
        {
            return long.TryParse(Str(obj, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }
    }

    private static double Double(JsonObject? obj, string key, double fallback)
    {
        return DoubleNullable(obj, key) ?? fallback;
    }

    private static double? DoubleNullable(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return null;
        try { return node.GetValue<double>(); }
        catch
        {
            return double.TryParse(Str(obj, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }
    }

    private static bool Bool(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null) return false;
        try { return node.GetValue<bool>(); }
        catch { return Str(obj, key).Equals("true", StringComparison.OrdinalIgnoreCase); }
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max];
}
