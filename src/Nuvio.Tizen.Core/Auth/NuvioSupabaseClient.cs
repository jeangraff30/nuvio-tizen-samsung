using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nuvio.Tizen.Core.Addons;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Auth;

/// <summary>
/// Direct HTTP client implementing NuvioTV's Supabase REST/RPC/Edge auth and sync protocol
/// (TV/Device QR code login, email/password, token refresh, /.well-known/nuvio discovery,
/// profiles, addons, and provider credentials sync).
/// </summary>
public sealed class NuvioSupabaseClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private string? _lastRefreshedFromToken;
    private NuvioAuthSession? _lastRefreshedSession;
    private readonly ConcurrentDictionary<int, string> _cachedHomeCatalogBlobs = new();
    private readonly ConcurrentDictionary<int, string> _cachedProfileSettingsBlobs = new();

    public NuvioSupabaseClient(HttpClient? httpClient = null)
    {
        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                PooledConnectionLifetime = TimeSpan.FromMinutes(4),
                ConnectTimeout = TimeSpan.FromSeconds(8),
                ConnectCallback = ConnectIpv4FirstAsync
            };
            _http = new HttpClient(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(15) };
            _ownsHttp = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttp = false;
        }
    }

    private static async ValueTask<Stream> ConnectIpv4FirstAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        Array.Sort(addresses, static (a, b) =>
        {
            int rankA = a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;
            int rankB = b.AddressFamily == AddressFamily.InterNetwork ? 0 : 1;
            return rankA.CompareTo(rankB);
        });

        Exception? lastEx = null;
        foreach (var ip in addresses)
        {
            var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                using var ipCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ipCts.CancelAfter(TimeSpan.FromSeconds(5));
                await socket.ConnectAsync(ip, context.DnsEndPoint.Port, ipCts.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastEx = ex;
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw lastEx ?? new SocketException((int)SocketError.HostUnreachable);
    }

    private async Task<NuvioAuthSession> RefreshSessionCoalescedAsync(
        NuvioServerConfig server,
        NuvioAuthSession staleSession,
        CancellationToken ct)
    {
        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_lastRefreshedSession is not null &&
                string.Equals(_lastRefreshedFromToken, staleSession.RefreshToken, StringComparison.Ordinal))
            {
                return _lastRefreshedSession with { EffectiveOwnerId = staleSession.EffectiveOwnerId };
            }

            var refreshed = await RefreshSessionAsync(server, staleSession.RefreshToken, staleSession.Email, ct).ConfigureAwait(false);
            refreshed = refreshed with { EffectiveOwnerId = staleSession.EffectiveOwnerId };
            _lastRefreshedFromToken = staleSession.RefreshToken;
            _lastRefreshedSession = refreshed;
            return refreshed;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public async Task<NuvioServerConfig> DiscoverCustomServerAsync(string inputUrl, CancellationToken ct = default)
    {
        var trimmed = (inputUrl ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("URL do servidor inválida.", nameof(inputUrl));
        }

        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "https://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("URL do servidor deve ser http ou https.", nameof(inputUrl));
        }

        const string suffix = "/.well-known/nuvio";
        var basePath = uri.AbsolutePath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? uri.AbsolutePath[..^suffix.Length].TrimEnd('/')
            : uri.AbsolutePath.TrimEnd('/');
        var discoveryUri = new UriBuilder(uri)
        {
            Path = string.IsNullOrEmpty(basePath) ? suffix : basePath + suffix,
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;

        using var req = new HttpRequestMessage(HttpMethod.Get, discoveryUri);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Discovery falhou (HTTP {(int)resp.StatusCode}): {body}");
        }

        var node = JsonNode.Parse(body)?.AsObject()
            ?? throw new InvalidDataException("Documento /.well-known/nuvio inválido.");

        var service = node["service"]?.GetValue<string>();
        var selfHosted = node["self_hosted"]?.GetValue<bool>() ?? false;
        var backendUrl = (node["backend_url"]?.GetValue<string>() ?? string.Empty).Trim().TrimEnd('/');
        var publishableKey = (node["publishable_key"]?.GetValue<string>() ?? string.Empty).Trim();

        if (!string.Equals(service, "nuvio", StringComparison.OrdinalIgnoreCase) || !selfHosted)
        {
            throw new InvalidDataException("Servidor não é uma instância Nuvio self-hosted válida.");
        }
        if (string.IsNullOrWhiteSpace(backendUrl) || string.IsNullOrWhiteSpace(publishableKey))
        {
            throw new InvalidDataException("Discovery sem backend_url ou publishable_key.");
        }

        return new NuvioServerConfig
        {
            BackendUrl = backendUrl,
            PublishableKey = publishableKey,
            TvLoginWebBaseUrl = $"{backendUrl}/tv-login",
            DeviceLoginWebBaseUrl = $"{backendUrl}/link",
            IsCustom = true
        };
    }

    public async Task<DeviceLoginSession> StartDeviceLoginAsync(
        NuvioServerConfig server,
        string deviceName = "Samsung Tizen 9 TV",
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        var nonce = GenerateNonce();

        var v2Payload = new JsonObject
        {
            ["p_device_nonce"] = nonce,
            ["p_redirect_base_url"] = string.IsNullOrWhiteSpace(server.DeviceLoginWebBaseUrl)
                ? "https://nuvio.tv/link"
                : server.DeviceLoginWebBaseUrl,
            ["p_device_type"] = "tv",
            ["p_device_name"] = deviceName
        };

        try
        {
            var body = await SendJsonAsync(
                server,
                HttpMethod.Post,
                "/rest/v1/rpc/start_device_login_session",
                v2Payload.ToJsonString(),
                accessToken: null,
                ct).ConfigureAwait(false);

            var obj = FirstObject(body);
            var deviceCode = GetString(obj, "device_code");
            var userCode = GetString(obj, "user_code");
            var verificationUri = GetString(obj, "verification_uri");
            var verificationUriComplete = GetString(obj, "verification_uri_complete");

            if (!string.IsNullOrWhiteSpace(deviceCode) && !string.IsNullOrWhiteSpace(userCode))
            {
                return new DeviceLoginSession
                {
                    DeviceCode = deviceCode,
                    UserCode = userCode,
                    VerificationUri = string.IsNullOrWhiteSpace(verificationUri) ? server.DeviceLoginWebBaseUrl : verificationUri,
                    VerificationUriComplete = string.IsNullOrWhiteSpace(verificationUriComplete) ? server.DeviceLoginWebBaseUrl : verificationUriComplete,
                    DeviceNonce = nonce,
                    ExpiresAt = GetString(obj, "expires_at"),
                    PollIntervalSeconds = Math.Clamp(GetInt(obj, "poll_interval_seconds", 3), 2, 15),
                    Legacy = false
                };
            }
        }
        catch (SupabaseHttpException ex) when (ex.Body.Contains("start_device_login_session", StringComparison.OrdinalIgnoreCase) &&
                                               ex.Body.Contains("could not find the function", StringComparison.OrdinalIgnoreCase))
        {
            // Fall through to legacy start_tv_login_session RPC.
        }

        var legacyPayload = new JsonObject
        {
            ["p_device_nonce"] = nonce,
            ["p_redirect_base_url"] = string.IsNullOrWhiteSpace(server.TvLoginWebBaseUrl)
                ? "https://nuvio.tv/tv-login"
                : server.TvLoginWebBaseUrl,
            ["p_device_name"] = deviceName
        };

        var legacyBody = await SendJsonAsync(
            server,
            HttpMethod.Post,
            "/rest/v1/rpc/start_tv_login_session",
            legacyPayload.ToJsonString(),
            accessToken: null,
            ct).ConfigureAwait(false);

        var legacyObj = FirstObject(legacyBody);
        var code = GetString(legacyObj, "code");
        var webUrl = GetString(legacyObj, "web_url");
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(webUrl))
        {
            throw new InvalidDataException("Resposta vazia de start_tv_login_session.");
        }

        return new DeviceLoginSession
        {
            DeviceCode = code,
            UserCode = code,
            VerificationUri = server.TvLoginWebBaseUrl,
            VerificationUriComplete = webUrl,
            DeviceNonce = nonce,
            ExpiresAt = GetString(legacyObj, "expires_at"),
            PollIntervalSeconds = Math.Clamp(GetInt(legacyObj, "poll_interval_seconds", 3), 2, 15),
            Legacy = true
        };
    }

    public async Task<(string Status, int? PollIntervalSeconds)> PollTvLoginAsync(
        NuvioServerConfig server,
        string code,
        string deviceNonce,
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        var payload = new JsonObject
        {
            ["p_code"] = code,
            ["p_device_nonce"] = deviceNonce
        };

        var body = await SendJsonAsync(
            server,
            HttpMethod.Post,
            "/rest/v1/rpc/poll_tv_login_session",
            payload.ToJsonString(),
            accessToken: null,
            ct).ConfigureAwait(false);

        var obj = FirstObject(body);
        var status = GetString(obj, "status").Trim().ToLowerInvariant();
        int? poll = obj?["poll_interval_seconds"]?.GetValue<int>();
        return (string.IsNullOrEmpty(status) ? "pending" : status, poll);
    }

    public async Task<NuvioAuthSession> ExchangeTvLoginAsync(
        NuvioServerConfig server,
        string code,
        string deviceNonce,
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        var payload = new JsonObject
        {
            ["code"] = code,
            ["device_nonce"] = deviceNonce
        };

        var body = await SendJsonAsync(
            server,
            HttpMethod.Post,
            "/functions/v1/tv-logins-exchange",
            payload.ToJsonString(),
            accessToken: null,
            ct).ConfigureAwait(false);

        return ParseAuthTokenResponse(body);
    }

    public async Task<NuvioAuthSession> SignInWithEmailAsync(
        NuvioServerConfig server,
        string email,
        string password,
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        var payload = new JsonObject
        {
            ["email"] = email.Trim(),
            ["password"] = password
        };

        var body = await SendJsonAsync(
            server,
            HttpMethod.Post,
            "/auth/v1/token?grant_type=password",
            payload.ToJsonString(),
            accessToken: null,
            ct).ConfigureAwait(false);

        return ParseAuthTokenResponse(body, fallbackEmail: email.Trim());
    }

    public async Task<NuvioAuthSession> RefreshSessionAsync(
        NuvioServerConfig server,
        string refreshToken,
        string? existingEmail = null,
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        var payload = new JsonObject
        {
            ["refresh_token"] = refreshToken
        };

        var body = await SendJsonAsync(
            server,
            HttpMethod.Post,
            "/auth/v1/token?grant_type=refresh_token",
            payload.ToJsonString(),
            accessToken: null,
            ct).ConfigureAwait(false);

        return ParseAuthTokenResponse(body, fallbackEmail: existingEmail);
    }

    public async Task<SyncPullResult> PullFullSyncAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int requestedProfileId = 1,
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        if (!session.IsAuthenticated)
        {
            throw new InvalidOperationException("Sessão Nuvio não autenticada.");
        }

        var activeSession = session;

        async Task<string> ExecuteAuthed(HttpMethod method, string endpoint, string? jsonBody)
        {
            var current = activeSession;
            try
            {
                return await SendJsonAsync(server, method, endpoint, jsonBody, current.AccessToken, ct).ConfigureAwait(false);
            }
            catch (SupabaseHttpException ex) when (IsJwtExpired(ex) && !string.IsNullOrWhiteSpace(current.RefreshToken))
            {
                activeSession = await RefreshSessionCoalescedAsync(server, current, ct).ConfigureAwait(false);
                return await SendJsonAsync(server, method, endpoint, jsonBody, activeSession.AccessToken, ct).ConfigureAwait(false);
            }
        }

        // 1 & 2. Resolve sync owner ID and pull profiles concurrently
        string ownerId = activeSession.UserId;
        var ownerTask = Task.Run(async () =>
        {
            try
            {
                var ownerBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/get_sync_owner", "{}").ConfigureAwait(false);
                var parsedOwner = JsonSerializer.Deserialize<string>(ownerBody);
                if (!string.IsNullOrWhiteSpace(parsedOwner))
                {
                    ownerId = parsedOwner.Trim();
                }
            }
            catch
            {
                // Fall back to own UserId if get_sync_owner fails.
            }
        }, ct);

        var profiles = new List<NuvioProfile>();
        var profilesTask = Task.Run(async () =>
        {
        try
        {
            var profilesBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_profiles", "{}").ConfigureAwait(false);
            if (JsonNode.Parse(profilesBody) is JsonArray arr)
            {
                var rawProfiles = new List<NuvioProfile>();
                foreach (var item in arr.OfType<JsonObject>())
                {
                    int idx = GetInt(item, "profile_index", 1);
                    var rawAvatarId = GetString(item, "avatar_id");
                    var rawAvatarUrl = GetString(item, "avatar_url");
                    rawProfiles.Add(new NuvioProfile
                    {
                        Id = idx,
                        Name = string.IsNullOrWhiteSpace(GetString(item, "name")) ? $"Perfil {idx}" : GetString(item, "name"),
                        AvatarColorHex = string.IsNullOrWhiteSpace(GetString(item, "avatar_color_hex")) ? "#38BDF8" : GetString(item, "avatar_color_hex"),
                        AvatarId = string.IsNullOrWhiteSpace(rawAvatarId) ? null : rawAvatarId.Trim(),
                        AvatarUrl = string.IsNullOrWhiteSpace(rawAvatarUrl) ? null : rawAvatarUrl.Trim(),
                        UsesPrimaryAddons = GetBool(item, "uses_primary_addons", false)
                    });
                }

                // Resolve avatar_id via get_avatar_catalog (and member catalog fallback) when avatar_url is absent
                if (rawProfiles.Any(p => string.IsNullOrWhiteSpace(p.AvatarUrl) && !string.IsNullOrWhiteSpace(p.AvatarId)))
                {
                    var baseAvatarUrl = $"{server.BackendUrl.TrimEnd('/')}/storage/v1/object/public/avatars";
                    var avatarMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    async Task TryMergeCatalogAsync(string rpcPath)
                    {
                        try
                        {
                            var catalogBody = await ExecuteAuthed(HttpMethod.Post, rpcPath, "{}").ConfigureAwait(false);
                            if (JsonNode.Parse(catalogBody) is JsonArray catArr)
                            {
                                foreach (var catItem in catArr.OfType<JsonObject>())
                                {
                                    var cid = GetString(catItem, "id");
                                    var path = GetString(catItem, "storage_path");
                                    if (string.IsNullOrWhiteSpace(path)) path = GetString(catItem, "image_url");
                                    if (string.IsNullOrWhiteSpace(path)) path = GetString(catItem, "url");
                                    path = path.Trim().TrimStart('/');
                                    if (!string.IsNullOrWhiteSpace(cid) && !string.IsNullOrWhiteSpace(path))
                                    {
                                        avatarMap[cid] = path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                                         path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                                            ? path
                                            : $"{baseAvatarUrl}/{path}";
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // Catalog RPC is optional; keep initials fallback safely.
                        }
                    }

                    await TryMergeCatalogAsync("/rest/v1/rpc/get_avatar_catalog").ConfigureAwait(false);
                    if (rawProfiles.Any(p => string.IsNullOrWhiteSpace(p.AvatarUrl) &&
                                             !string.IsNullOrWhiteSpace(p.AvatarId) &&
                                             !avatarMap.ContainsKey(p.AvatarId)))
                    {
                        await TryMergeCatalogAsync("/rest/v1/rpc/get_member_profile_avatar_catalog").ConfigureAwait(false);
                    }

                    for (int i = 0; i < rawProfiles.Count; i++)
                    {
                        var p = rawProfiles[i];
                        if (string.IsNullOrWhiteSpace(p.AvatarUrl) &&
                            !string.IsNullOrWhiteSpace(p.AvatarId) &&
                            avatarMap.TryGetValue(p.AvatarId, out var resolvedUrl))
                        {
                            rawProfiles[i] = p with { AvatarUrl = resolvedUrl };
                        }
                    }
                }

                profiles.AddRange(rawProfiles);
            }
        }
        catch
        {
            // Keep default profile if profiles RPC fails.
        }
        }, ct);

        await Task.WhenAll(ownerTask, profilesTask).ConfigureAwait(false);

        if (profiles.Count == 0)
        {
            profiles.Add(new NuvioProfile { Id = 1, Name = "Principal" });
        }

        int targetProfileId = requestedProfileId <= 0 ? 1 : requestedProfileId;
        var activeProfile = profiles.FirstOrDefault(p => p.Id == targetProfileId) ?? profiles[0];
        int effectiveAddonProfileId = (activeProfile.Id != 1 && activeProfile.UsesPrimaryAddons) ? 1 : activeProfile.Id;

        // 3..9. Pull addons, credentials, catalog order, progress, library, watched, and collections in parallel!
        var addonUrls = new List<string>();
        var addonNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var addonsTask = Task.Run(async () =>
        {
        var addonsBody = await ExecuteAuthed(
            HttpMethod.Get,
            $"/rest/v1/addons?user_id=eq.{Uri.EscapeDataString(ownerId)}&profile_id=eq.{effectiveAddonProfileId}&select=*&order=sort_order.asc",
            null).ConfigureAwait(false);

        if (JsonNode.Parse(addonsBody) is JsonArray addonsArr)
        {
            var sorted = addonsArr
                .OfType<JsonObject>()
                .OrderBy(o => GetInt(o, "sort_order", 0));

            foreach (var row in sorted)
            {
                bool enabled = GetBool(row, "enabled", true);
                var rawUrl = GetString(row, "url");
                if (string.IsNullOrWhiteSpace(rawUrl))
                {
                    continue;
                }

                var canonical = StremioAddonClient.CanonicalizeAddonUrl(rawUrl);
                var customName = GetString(row, "name");
                if (!string.IsNullOrWhiteSpace(customName))
                {
                    addonNames[canonical] = customName;
                }

                if (enabled && !addonUrls.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                {
                    addonUrls.Add(canonical);
                }
            }
        }
        }, ct);

        // 4. Pull provider credentials (Debrid + MDBList + AnimeSkip API keys)
        var credPayload = new JsonObject { ["p_profile_id"] = activeProfile.Id }.ToJsonString();
        string torbox = string.Empty;
        string premiumize = string.Empty;
        string realDebrid = string.Empty;
        string mdbListApiKey = string.Empty;
        string animeSkipClientId = string.Empty;
        var pulledCredentialProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var credsTask = Task.Run(async () =>
        {
        try
        {
            var credBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_provider_credentials", credPayload).ConfigureAwait(false);
            if (JsonNode.Parse(credBody) is JsonArray credArr)
            {
                foreach (var row in credArr.OfType<JsonObject>())
                {
                    var provider = GetString(row, "provider").Trim().ToLowerInvariant();
                    if (!string.IsNullOrWhiteSpace(provider))
                    {
                        pulledCredentialProviders.Add(provider);
                    }
                    var credJson = row["credential_json"] as JsonObject;
                    var apiKey = credJson is null ? string.Empty : GetString(credJson, "api_key").Trim();
                    switch (provider)
                    {
                        case "debrid:torbox":
                            torbox = apiKey;
                            break;
                        case "debrid:premiumize":
                            premiumize = apiKey;
                            break;
                        case "debrid:realdebrid":
                            realDebrid = apiKey;
                            break;
                        case "mdblist":
                            mdbListApiKey = apiKey;
                            break;
                        case "animeskip":
                            animeSkipClientId = credJson is null ? string.Empty : GetString(credJson, "client_id").Trim();
                            if (string.IsNullOrWhiteSpace(animeSkipClientId)) animeSkipClientId = apiKey;
                            break;
                    }
                }
            }
        }
        catch
        {
            // Continue with synced addons even if provider credentials RPC isn't present.
        }
        }, ct);

        // 5. Pull Home catalog order/settings
        var homeCatalogOrder = new List<HomeCatalogOrderEntry>();
        var homeOrderTask = Task.Run(async () =>
        {
        try
        {
            var hcPayload = new JsonObject
            {
                ["p_profile_id"] = activeProfile.Id,
                ["p_platform"] = "home_catalog_shared"
            }.ToJsonString();
            var hcBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_home_catalog_settings", hcPayload).ConfigureAwait(false);
            var hcObj = FirstObject(hcBody);
            if (hcObj?["settings_json"] is JsonObject hcSettingsObj)
            {
                _cachedHomeCatalogBlobs[activeProfile.Id] = hcSettingsObj.ToJsonString();
            }
            if (hcObj?["settings_json"]?["items"] is JsonArray hcItems)
            {
                foreach (var item in hcItems.OfType<JsonObject>())
                {
                    if (GetBool(item, "is_collection", false)) continue;
                    var addonId = GetString(item, "addon_id");
                    var cType = GetString(item, "type");
                    var cId = GetString(item, "catalog_id");
                    if (string.IsNullOrWhiteSpace(addonId) || string.IsNullOrWhiteSpace(cId)) continue;
                    homeCatalogOrder.Add(new HomeCatalogOrderEntry
                    {
                        AddonId = addonId,
                        Type = cType,
                        CatalogId = cId,
                        Enabled = GetBool(item, "enabled", true),
                        Order = GetInt(item, "order", 0),
                        CustomTitle = GetString(item, "custom_title")
                    });
                }
            }
        }
        catch
        {
            // Optional RPC.
        }
        }, ct);

        // 6. Pull Watch Progress (Continue Watching) — sem limite 100 (paridade Android WatchProgressSyncService)
        var watchProgress = new List<WatchProgressEntry>();
        var watchProgressTask = Task.Run(async () =>
        {
        try
        {
            var wpPayload = new JsonObject
            {
                ["p_profile_id"] = activeProfile.Id
            }.ToJsonString();
            var wpBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_watch_progress", wpPayload).ConfigureAwait(false);
            if (JsonNode.Parse(wpBody) is JsonArray wpArr)
            {
                foreach (var row in wpArr.OfType<JsonObject>())
                {
                    var contentId = GetString(row, "content_id");
                    var contentType = GetString(row, "content_type");
                    var key = GetString(row, "progress_key");
                    if (string.IsNullOrWhiteSpace(contentId)) continue;
                    int? season = row["season"]?.GetValue<int?>();
                    int? episode = row["episode"]?.GetValue<int?>();
                    watchProgress.Add(new WatchProgressEntry
                    {
                        ProgressKey = string.IsNullOrWhiteSpace(key)
                            ? WatchProgressEntry.BuildProgressKey(contentId, season, episode)
                            : key,
                        ContentId = contentId,
                        ContentType = string.IsNullOrWhiteSpace(contentType) ? "movie" : contentType,
                        VideoId = GetString(row, "video_id"),
                        Name = GetString(row, "content_id"),
                        Season = season,
                        Episode = episode,
                        PositionMs = row["position"]?.GetValue<long?>() ?? 0,
                        DurationMs = row["duration"]?.GetValue<long?>() ?? 0,
                        LastWatchedMs = row["last_watched"]?.GetValue<long?>() ?? 0
                    });
                }
            }
        }
        catch
        {
            // Optional RPC.
        }
        }, ct);

        // 7. Pull Library items
        var libraryItems = new List<LibraryItem>();
        var libraryTask = Task.Run(async () =>
        {
        try
        {
            var libPayload = new JsonObject
            {
                ["p_profile_id"] = activeProfile.Id,
                ["p_limit"] = 200,
                ["p_offset"] = 0
            }.ToJsonString();
            var libBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_library", libPayload).ConfigureAwait(false);
            libraryItems.AddRange(ParseLibraryItemsJson(libBody));
        }
        catch
        {
            // Optional RPC.
        }
        }, ct);

        // 8. Pull Watched items (paginado em blocos de 900, paridade Android WatchedItemsSyncService)
        var watchedItems = new List<WatchedItemEntry>();
        var watchedTask = Task.Run(async () =>
        {
        try
        {
            const int watchedPageSize = 900;
            const int maxWatchedPages = 15;
            for (int page = 1; page <= maxWatchedPages; page++)
            {
                var wiPayload = new JsonObject
                {
                    ["p_profile_id"] = activeProfile.Id,
                    ["p_page"] = page,
                    ["p_page_size"] = watchedPageSize
                }.ToJsonString();
                var wiBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_watched_items", wiPayload).ConfigureAwait(false);
                if (JsonNode.Parse(wiBody) is not JsonArray wiArr || wiArr.Count == 0)
                {
                    break;
                }

                foreach (var row in wiArr.OfType<JsonObject>())
                {
                    var contentId = GetString(row, "content_id");
                    if (string.IsNullOrWhiteSpace(contentId)) continue;
                    watchedItems.Add(new WatchedItemEntry
                    {
                        ContentId = contentId,
                        ContentType = string.IsNullOrWhiteSpace(GetString(row, "content_type")) ? "movie" : GetString(row, "content_type"),
                        Title = GetString(row, "title"),
                        Season = row["season"]?.GetValue<int?>(),
                        Episode = row["episode"]?.GetValue<int?>(),
                        WatchedAtMs = row["watched_at"]?.GetValue<long?>() ?? 0
                    });
                }

                if (wiArr.Count < watchedPageSize)
                {
                    break;
                }
            }
        }
        catch
        {
            // Optional RPC.
        }
        }, ct);

        // 9. Pull Synced Collections
        var collections = new List<SyncedCollectionSummary>();
        var collectionsTask = Task.Run(async () =>
        {
        try
        {
            var colPayload = new JsonObject { ["p_profile_id"] = activeProfile.Id }.ToJsonString();
            var colBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_collections", colPayload).ConfigureAwait(false);
            var colBlob = FirstObject(colBody);
            if (colBlob?["collections_json"] is JsonArray colArr)
            {
                foreach (var cObj in colArr.OfType<JsonObject>())
                {
                    var cId = GetString(cObj, "id");
                    var title = GetString(cObj, "title");
                    if (string.IsNullOrWhiteSpace(title)) title = GetString(cObj, "name");
                    if (string.IsNullOrWhiteSpace(title)) continue;

                    var colItems = new List<CatalogItem>();
                    if (cObj["items"] is JsonArray itemArr)
                    {
                        foreach (var it in itemArr.OfType<JsonObject>())
                        {
                            var iid = GetString(it, "id");
                            var iName = GetString(it, "name");
                            if (string.IsNullOrWhiteSpace(iid) || string.IsNullOrWhiteSpace(iName)) continue;
                            colItems.Add(new CatalogItem
                            {
                                Id = iid,
                                Type = string.IsNullOrWhiteSpace(GetString(it, "type")) ? "movie" : GetString(it, "type"),
                                Name = iName,
                                Poster = it["poster"]?.GetValue<string?>(),
                                Background = it["background"]?.GetValue<string?>(),
                                ReleaseInfo = it["releaseInfo"]?.GetValue<string?>() ?? it["release_info"]?.GetValue<string?>()
                            });
                        }
                    }

                    collections.Add(new SyncedCollectionSummary
                    {
                        Id = string.IsNullOrWhiteSpace(cId) ? title : cId,
                        Title = title,
                        Backdrop = cObj["backdropImageUrl"]?.GetValue<string?>() ?? cObj["backdrop"]?.GetValue<string?>(),
                        Items = colItems
                    });
                }
            }
        }
        catch
        {
            // Optional RPC.
        }
        }, ct);

        // 10. Pull Profile Settings Blob (tv platform)
        string? profileSettingsBlobJson = null;
        var settingsBlobTask = Task.Run(async () =>
        {
        try
        {
            var sbPayload = new JsonObject
            {
                ["p_profile_id"] = activeProfile.Id,
                ["p_platform"] = "tv"
            }.ToJsonString();
            var sbBody = await ExecuteAuthed(HttpMethod.Post, "/rest/v1/rpc/sync_pull_profile_settings_blob", sbPayload).ConfigureAwait(false);
            var sbObj = FirstObject(sbBody);
            if (sbObj?["settings_json"] is JsonObject settingsObj)
            {
                profileSettingsBlobJson = settingsObj.ToJsonString();
                _cachedProfileSettingsBlobs[activeProfile.Id] = profileSettingsBlobJson;
            }
        }
        catch
        {
            // Optional RPC.
        }
        }, ct);

        await Task.WhenAll(addonsTask, credsTask, homeOrderTask, watchProgressTask, libraryTask, watchedTask, collectionsTask, settingsBlobTask).ConfigureAwait(false);

        activeSession = activeSession with { EffectiveOwnerId = ownerId };

        return new SyncPullResult
        {
            Session = activeSession,
            EffectiveOwnerId = ownerId,
            EffectiveProfileId = activeProfile.Id,
            Profiles = profiles,
            AddonUrls = addonUrls,
            AddonNames = addonNames,
            DebridKeys = new DebridKeys
            {
                TorboxApiKey = torbox,
                PremiumizeApiKey = premiumize,
                RealDebridApiKey = realDebrid
            },
            MdbListApiKey = mdbListApiKey,
            AnimeSkipClientId = animeSkipClientId,
            PulledCredentialProviders = pulledCredentialProviders,
            ProfileSettingsBlobJson = profileSettingsBlobJson,
            HomeCatalogOrder = homeCatalogOrder,
            WatchProgress = watchProgress.OrderByDescending(w => w.LastWatchedMs).ToList(),
            LibraryItems = libraryItems.OrderByDescending(l => l.AddedAtMs).ToList(),
            WatchedItems = watchedItems,
            Collections = collections
        };
    }

    public async Task<(NuvioAuthSession Session, List<LibraryItem> Items)> PullLibraryItemsAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        CancellationToken ct = default)
    {
        EnsureServerConfigured(server);
        if (!session.IsAuthenticated)
        {
            return (session, new List<LibraryItem>());
        }

        var activeSession = session;
        const int pageSize = 200;
        const int maxPages = 10;
        var allItems = new List<LibraryItem>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int page = 0; page < maxPages; page++)
        {
            var payload = new JsonObject
            {
                ["p_profile_id"] = profileId <= 0 ? 1 : profileId,
                ["p_limit"] = pageSize,
                ["p_offset"] = page * pageSize
            }.ToJsonString();

            var (body, updated) = await ExecuteAuthedWithRefreshAsync(
                server,
                activeSession,
                HttpMethod.Post,
                "/rest/v1/rpc/sync_pull_library",
                payload,
                ct).ConfigureAwait(false);
            activeSession = updated;

            var pageItems = ParseLibraryItemsJson(body);
            foreach (var item in pageItems)
            {
                var dedupKey = $"{item.Type}:{item.ContentId}";
                if (seenKeys.Add(dedupKey))
                {
                    allItems.Add(item);
                }
            }

            if (pageItems.Count < pageSize)
            {
                break;
            }
        }

        var items = allItems
            .OrderByDescending(l => l.AddedAtMs)
            .ToList();
        return (activeSession, items);
    }

    private static List<LibraryItem> ParseLibraryItemsJson(string? libBody)
    {
        var list = new List<LibraryItem>();
        if (string.IsNullOrWhiteSpace(libBody)) return list;
        if (JsonNode.Parse(libBody) is not JsonArray libArr) return list;

        foreach (var row in libArr.OfType<JsonObject>())
        {
            var contentId = GetString(row, "content_id");
            var name = GetString(row, "name");
            if (string.IsNullOrWhiteSpace(contentId)) continue;
            var genres = new List<string>();
            if (row["genres"] is JsonArray ga)
            {
                foreach (var g in ga)
                {
                    var gs = g is JsonValue gv && gv.TryGetValue<string>(out var s) ? s : g?.ToString();
                    if (!string.IsNullOrWhiteSpace(gs)) genres.Add(gs!);
                }
            }

            var ratingVal = row["imdb_rating"]?.GetValue<double?>();
            list.Add(new LibraryItem
            {
                Id = contentId,
                Type = string.IsNullOrWhiteSpace(GetString(row, "content_type")) ? "movie" : GetString(row, "content_type"),
                Name = string.IsNullOrWhiteSpace(name) ? contentId : name,
                Poster = row["poster"]?.GetValue<string?>(),
                Background = row["background"]?.GetValue<string?>(),
                Description = row["description"]?.GetValue<string?>(),
                ReleaseInfo = row["release_info"]?.GetValue<string?>(),
                ImdbRating = ratingVal is > 0 ? ratingVal.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : null,
                Genres = genres,
                AddonBaseUrl = row["addon_base_url"]?.GetValue<string?>() ?? string.Empty,
                AddedAtMs = row["added_at"]?.GetValue<long?>() ?? 0
            });
        }
        return list;
    }

    public async Task<NuvioAuthSession> PushWatchProgressAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        WatchProgressEntry entry,
        CancellationToken ct = default)
    {
        var itemObj = new JsonObject
        {
            ["content_id"] = entry.ContentId,
            ["content_type"] = entry.ContentType,
            ["video_id"] = string.IsNullOrWhiteSpace(entry.VideoId) ? entry.ContentId : entry.VideoId,
            ["position"] = entry.PositionMs,
            ["duration"] = entry.DurationMs,
            ["last_watched"] = entry.LastWatchedMs,
            ["progress_key"] = string.IsNullOrWhiteSpace(entry.ProgressKey)
                ? WatchProgressEntry.BuildProgressKey(entry.ContentId, entry.Season, entry.Episode)
                : entry.ProgressKey
        };
        if (entry.Season is > 0) itemObj["season"] = entry.Season.Value;
        if (entry.Episode is > 0) itemObj["episode"] = entry.Episode.Value;

        var payload = new JsonObject
        {
            ["p_entries"] = new JsonArray { itemObj },
            ["p_profile_id"] = profileId
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_push_watch_progress", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    public async Task<NuvioAuthSession> DeleteWatchProgressAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        string progressKey,
        CancellationToken ct = default)
    {
        var payload = new JsonObject
        {
            ["p_keys"] = new JsonArray { JsonValue.Create(progressKey) },
            ["p_profile_id"] = profileId
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_delete_watch_progress", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    public async Task<NuvioAuthSession> PushWatchedItemAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        WatchedItemEntry item,
        CancellationToken ct = default)
    {
        var obj = new JsonObject
        {
            ["content_id"] = item.ContentId,
            ["content_type"] = item.ContentType,
            ["title"] = item.Title,
            ["season"] = item.Season is > 0 ? JsonValue.Create(item.Season.Value) : null,
            ["episode"] = item.Episode is > 0 ? JsonValue.Create(item.Episode.Value) : null,
            ["watched_at"] = item.WatchedAtMs
        };

        var payload = new JsonObject
        {
            ["p_items"] = new JsonArray { obj },
            ["p_profile_id"] = profileId
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_push_watched_items", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    public async Task<NuvioAuthSession> DeleteWatchedItemsAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        IEnumerable<(string ContentId, int? Season, int? Episode)> keys,
        CancellationToken ct = default)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keysArray = new JsonArray();
        foreach (var (cid, season, episode) in keys)
        {
            if (string.IsNullOrWhiteSpace(cid)) continue;
            var cleanId = cid.Trim();
            int? s = season is > 0 ? season : null;
            int? e = episode is > 0 ? episode : null;
            var dedup = $"{cleanId}|{s?.ToString() ?? ""}|{e?.ToString() ?? ""}";
            if (!seen.Add(dedup)) continue;

            var obj = new JsonObject { ["content_id"] = cleanId };
            if (s.HasValue) obj["season"] = s.Value;
            if (e.HasValue) obj["episode"] = e.Value;
            keysArray.Add(obj);
        }

        if (keysArray.Count == 0) return session;

        var payload = new JsonObject
        {
            ["p_profile_id"] = profileId,
            ["p_keys"] = keysArray
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_delete_watched_items", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    public async Task<NuvioAuthSession> PushLibraryItemAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        LibraryItem item,
        CancellationToken ct = default)
    {
        float? parsedRating = float.TryParse(
            item.ImdbRating,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out var r)
            ? r
            : null;

        var genresArr = new JsonArray();
        foreach (var g in item.Genres)
        {
            genresArr.Add(JsonValue.Create(g));
        }

        var obj = new JsonObject
        {
            ["content_id"] = item.Id,
            ["content_type"] = item.Type,
            ["name"] = item.Name,
            ["poster"] = item.Poster,
            ["poster_shape"] = "POSTER",
            ["background"] = item.Background,
            ["description"] = item.Description,
            ["release_info"] = item.ReleaseInfo,
            ["imdb_rating"] = parsedRating.HasValue ? JsonValue.Create(parsedRating.Value) : null,
            ["genres"] = genresArr,
            ["addon_base_url"] = item.AddonBaseUrl,
            ["added_at"] = item.AddedAtMs,
            ["status"] = null,
            ["status_updated_at"] = null
        };

        var payload = new JsonObject
        {
            ["p_items"] = new JsonArray { obj },
            ["p_profile_id"] = profileId
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_push_library_items", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    public async Task<NuvioAuthSession> DeleteLibraryItemAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        string contentId,
        string contentType,
        CancellationToken ct = default)
    {
        var keyObj = new JsonObject
        {
            ["content_id"] = contentId,
            ["content_type"] = contentType
        };

        var payload = new JsonObject
        {
            ["p_keys"] = new JsonArray { keyObj },
            ["p_profile_id"] = profileId
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_delete_library_items", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    /// <summary>
    /// Push de credenciais de provedores (TorBox, Premiumize, Real-Debrid, MDBList, AnimeSkip) — paridade Android ProviderCredentialSyncService.
    /// Sempre envia todos os 5 provedores (com string vazia quando desconectado) para limpar chaves removidas no Supabase.
    /// </summary>
    public async Task<NuvioAuthSession> PushProviderCredentialsAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        DebridKeys debridKeys,
        string? mdbListApiKey = null,
        string? animeSkipClientId = null,
        CancellationToken ct = default)
    {
        var creds = new JsonArray();
        void AddCredential(string provider, string field, string? val)
        {
            creds.Add(new JsonObject
            {
                ["provider"] = provider,
                ["credential_json"] = new JsonObject { [field] = (val ?? string.Empty).Trim() }
            });
        }

        AddCredential("debrid:torbox", "api_key", debridKeys.TorboxApiKey);
        AddCredential("debrid:premiumize", "api_key", debridKeys.PremiumizeApiKey);
        AddCredential("debrid:realdebrid", "api_key", debridKeys.RealDebridApiKey);
        AddCredential("mdblist", "api_key", mdbListApiKey);
        AddCredential("animeskip", "client_id", animeSkipClientId);

        var payload = new JsonObject
        {
            ["p_profile_id"] = profileId <= 0 ? 1 : profileId,
            ["p_credentials"] = creds
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_push_provider_credentials", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    /// <summary>
    /// Push de addons instalados e ordem de prioridade — paridade Android AddonSyncService.
    /// </summary>
    public async Task<NuvioAuthSession> PushAddonsAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        IReadOnlyList<string> addonUrls,
        IReadOnlyDictionary<string, string>? addonNames = null,
        CancellationToken ct = default)
    {
        var arr = new JsonArray();
        int order = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in addonUrls)
        {
            var canonical = StremioAddonClient.CanonicalizeAddonUrl(raw);
            if (string.IsNullOrWhiteSpace(canonical) || !seen.Add(canonical)) continue;
            var obj = new JsonObject
            {
                ["url"] = canonical,
                ["sort_order"] = order++,
                ["enabled"] = true
            };
            if (addonNames is not null && addonNames.TryGetValue(canonical, out var name) && !string.IsNullOrWhiteSpace(name))
            {
                obj["name"] = name.Trim();
            }
            arr.Add(obj);
        }

        var payload = new JsonObject
        {
            ["p_profile_id"] = profileId <= 0 ? 1 : profileId,
            ["p_addons"] = arr
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_push_addons", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    /// <summary>
    /// Push de ordem/visibilidade de catálogos da Home — paridade Android HomeCatalogSettingsSyncService.
    /// Faz merge sobre o settings_json remoto para preservar chaves desconhecidas (ex: hide_unreleased_content) e itens is_collection=true.
    /// </summary>
    public async Task<NuvioAuthSession> PushHomeCatalogSettingsAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        IReadOnlyList<HomeCatalogOrderEntry> entries,
        CancellationToken ct = default)
    {
        int effectiveProfileId = profileId <= 0 ? 1 : profileId;
        var activeSession = session;

        if (!_cachedHomeCatalogBlobs.TryGetValue(effectiveProfileId, out var cachedJson))
        {
            try
            {
                var pullPayload = new JsonObject
                {
                    ["p_profile_id"] = effectiveProfileId,
                    ["p_platform"] = "home_catalog_shared"
                }.ToJsonString();
                var (pullBody, refreshed) = await ExecuteAuthedWithRefreshAsync(
                    server, activeSession, HttpMethod.Post, "/rest/v1/rpc/sync_pull_home_catalog_settings", pullPayload, ct).ConfigureAwait(false);
                activeSession = refreshed;
                var hcObj = FirstObject(pullBody);
                if (hcObj?["settings_json"] is JsonObject remoteObj)
                {
                    cachedJson = remoteObj.ToJsonString();
                    _cachedHomeCatalogBlobs[effectiveProfileId] = cachedJson;
                }
            }
            catch { /* continua com objeto novo se o pull falhar */ }
        }

        var mergedSettings = !string.IsNullOrWhiteSpace(cachedJson) && JsonNode.Parse(cachedJson) is JsonObject parsedRemote
            ? parsedRemote
            : new JsonObject();

        var preservedCollections = new List<JsonObject>();
        if (mergedSettings["items"] is JsonArray existingItems)
        {
            foreach (var it in existingItems.OfType<JsonObject>())
            {
                if (GetBool(it, "is_collection", false) && JsonNode.Parse(it.ToJsonString()) is JsonObject cloned)
                {
                    preservedCollections.Add(cloned);
                }
            }
        }

        var items = new JsonArray();
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (string.IsNullOrWhiteSpace(e.AddonId) || string.IsNullOrWhiteSpace(e.CatalogId)) continue;
            items.Add(new JsonObject
            {
                ["addon_id"] = e.AddonId,
                ["type"] = e.Type,
                ["catalog_id"] = e.CatalogId,
                ["enabled"] = e.Enabled,
                ["order"] = e.Order > 0 ? e.Order : i,
                ["custom_title"] = e.CustomTitle ?? string.Empty,
                ["is_collection"] = false
            });
        }
        foreach (var colItem in preservedCollections)
        {
            items.Add(colItem);
        }

        mergedSettings["items"] = items;

        var payload = new JsonObject
        {
            ["p_profile_id"] = effectiveProfileId,
            ["p_platform"] = "home_catalog_shared",
            ["p_settings_json"] = mergedSettings
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, activeSession, HttpMethod.Post, "/rest/v1/rpc/sync_push_home_catalog_settings", payload, ct).ConfigureAwait(false);
        _cachedHomeCatalogBlobs[effectiveProfileId] = mergedSettings.ToJsonString();
        return nextSession;
    }

    /// <summary>
    /// Push de coleções personalizadas do perfil — paridade Android CollectionSyncService.
    /// </summary>
    public async Task<NuvioAuthSession> PushCollectionsAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        IReadOnlyList<SyncedCollectionSummary> collections,
        CancellationToken ct = default)
    {
        var arr = new JsonArray();
        foreach (var col in collections)
        {
            if (string.IsNullOrWhiteSpace(col.Title)) continue;
            var itemArr = new JsonArray();
            foreach (var it in col.Items)
            {
                if (string.IsNullOrWhiteSpace(it.Id) || string.IsNullOrWhiteSpace(it.Name)) continue;
                itemArr.Add(new JsonObject
                {
                    ["id"] = it.Id,
                    ["type"] = string.IsNullOrWhiteSpace(it.Type) ? "movie" : it.Type,
                    ["name"] = it.Name,
                    ["poster"] = it.Poster,
                    ["background"] = it.Background,
                    ["releaseInfo"] = it.ReleaseInfo
                });
            }
            arr.Add(new JsonObject
            {
                ["id"] = string.IsNullOrWhiteSpace(col.Id) ? col.Title : col.Id,
                ["title"] = col.Title,
                ["backdropImageUrl"] = col.Backdrop,
                ["items"] = itemArr
            });
        }

        var payload = new JsonObject
        {
            ["p_profile_id"] = profileId <= 0 ? 1 : profileId,
            ["p_collections_json"] = arr
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_push_collections", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    /// <summary>
    /// Push da lista de perfis da conta — paridade Android ProfileSyncService.
    /// </summary>
    public async Task<NuvioAuthSession> PushProfilesAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        IReadOnlyList<NuvioProfile> profiles,
        CancellationToken ct = default)
    {
        var arr = new JsonArray();
        foreach (var p in profiles)
        {
            arr.Add(new JsonObject
            {
                ["profile_index"] = p.Id <= 0 ? 1 : p.Id,
                ["name"] = string.IsNullOrWhiteSpace(p.Name) ? "Principal" : p.Name.Trim(),
                ["avatar_color_hex"] = string.IsNullOrWhiteSpace(p.AvatarColorHex) ? "#38BDF8" : p.AvatarColorHex.Trim(),
                ["uses_primary_addons"] = p.Id > 1 && p.UsesPrimaryAddons,
                ["uses_primary_plugins"] = false,
                ["avatar_id"] = p.AvatarId,
                ["avatar_url"] = p.AvatarUrl
            });
        }

        var payload = new JsonObject
        {
            ["p_client_max_profiles"] = Math.Max(4, arr.Count),
            ["p_profiles"] = arr
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, session, HttpMethod.Post, "/rest/v1/rpc/sync_push_profiles", payload, ct).ConfigureAwait(false);
        return nextSession;
    }

    private static JsonObject EncodeTypedPref(string type, JsonNode? value) => new()
    {
        ["type"] = type,
        ["value"] = value
    };

    private static JsonObject EncodeStringSetPref(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values.Where(s => !string.IsNullOrWhiteSpace(s)).OrderBy(s => s, StringComparer.Ordinal))
        {
            arr.Add(JsonValue.Create(v));
        }
        return EncodeTypedPref("string_set", arr);
    }

    private static JsonObject EnsureFeatureObject(JsonObject features, string featureName)
    {
        if (features[featureName] is JsonObject existing) return existing;
        var created = new JsonObject();
        features[featureName] = created;
        return created;
    }

    /// <summary>
    /// Push de configurações portáveis do perfil no schema oficial Android { version: 1, features: { ... } }.
    /// Faz merge sobre o blob remoto em cache (puxando antes se necessário) para nunca sobrescrever chaves exclusivas do Android TV.
    /// </summary>
    public async Task<NuvioAuthSession> PushProfileSettingsBlobAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        int profileId,
        AppUserSettings settings,
        CancellationToken ct = default)
    {
        int effectiveProfileId = profileId <= 0 ? 1 : profileId;
        var activeSession = session;

        if (!_cachedProfileSettingsBlobs.TryGetValue(effectiveProfileId, out var cachedJson))
        {
            try
            {
                var pullPayload = new JsonObject
                {
                    ["p_profile_id"] = effectiveProfileId,
                    ["p_platform"] = "tv"
                }.ToJsonString();
                var (pullBody, refreshed) = await ExecuteAuthedWithRefreshAsync(
                    server, activeSession, HttpMethod.Post, "/rest/v1/rpc/sync_pull_profile_settings_blob", pullPayload, ct).ConfigureAwait(false);
                activeSession = refreshed;
                var sbObj = FirstObject(pullBody);
                if (sbObj?["settings_json"] is JsonObject remoteObj)
                {
                    cachedJson = remoteObj.ToJsonString();
                    _cachedProfileSettingsBlobs[effectiveProfileId] = cachedJson;
                }
            }
            catch { /* continua com blob novo se o pull falhar */ }
        }

        JsonObject root;
        if (!string.IsNullOrWhiteSpace(cachedJson) && JsonNode.Parse(cachedJson) is JsonObject parsedRemote && parsedRemote["features"] is JsonObject)
        {
            root = parsedRemote;
        }
        else
        {
            root = new JsonObject
            {
                ["version"] = 1,
                ["features"] = new JsonObject()
            };
        }

        root["version"] = 1;
        var features = root["features"] as JsonObject ?? new JsonObject();
        root["features"] = features;

        // Features compatíveis com Android (merge preservando demais chaves do Android)
        var debridFeat = EnsureFeatureObject(features, "debrid_settings");
        debridFeat["debrid_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.DebridEnabled));
        debridFeat["preferred_resolver_provider_id"] = EncodeTypedPref("string", JsonValue.Create(
            string.Equals(settings.PreferredDebridProvider, "auto", StringComparison.OrdinalIgnoreCase) ? string.Empty : settings.PreferredDebridProvider));
        debridFeat["instant_playback_preparation_limit"] = EncodeTypedPref("int", JsonValue.Create(settings.DebridPreResolveLimit));

        var mdbFeat = EnsureFeatureObject(features, "mdblist_settings");
        mdbFeat["mdblist_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.MdbListEnabled));
        mdbFeat["mdblist_show_trakt"] = EncodeTypedPref("boolean", JsonValue.Create(settings.MdbListShowTrakt));
        mdbFeat["mdblist_show_imdb"] = EncodeTypedPref("boolean", JsonValue.Create(settings.MdbListShowImdb));
        mdbFeat["mdblist_show_tmdb"] = EncodeTypedPref("boolean", JsonValue.Create(settings.MdbListShowTmdb));
        mdbFeat["mdblist_show_letterboxd"] = EncodeTypedPref("boolean", JsonValue.Create(settings.MdbListShowLetterboxd));
        mdbFeat["mdblist_show_tomatoes"] = EncodeTypedPref("boolean", JsonValue.Create(settings.MdbListShowTomatoes));
        mdbFeat["mdblist_show_audience"] = EncodeTypedPref("boolean", JsonValue.Create(settings.MdbListShowAudience));
        mdbFeat["mdblist_show_metacritic"] = EncodeTypedPref("boolean", JsonValue.Create(settings.MdbListShowMetacritic));
        mdbFeat["mdblist_show_mal"] = EncodeTypedPref("boolean", JsonValue.Create(settings.MdbListShowMal));

        var animeSkipFeat = EnsureFeatureObject(features, "animeskip_settings");
        animeSkipFeat["animeskip_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.AnimeSkipEnabled));

        var ambientFeat = EnsureFeatureObject(features, "ambient_mode_settings");
        ambientFeat["ambient_mode_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.AmbientModeEnabled));
        ambientFeat["ambient_mode_timeout_minutes"] = EncodeTypedPref("int", JsonValue.Create(settings.AmbientModeTimeoutMinutes));
        ambientFeat["ambient_mode_catalog_keys"] = EncodeStringSetPref(settings.AmbientModeCatalogKeys);

        var tmdbFeat = EnsureFeatureObject(features, "tmdb_settings");
        tmdbFeat["tmdb_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.EnrichMetadataWithTmdbPtBr));

        // Bloco dedicado ao Tizen dentro de features (ignorado com segurança pelo Android, preserva 100% das preferências Tizen)
        var tizenFeat = EnsureFeatureObject(features, "tizen_settings");
        tizenFeat["app_language"] = EncodeTypedPref("string", JsonValue.Create(settings.AppLanguage));
        tizenFeat["accent_theme"] = EncodeTypedPref("string", JsonValue.Create(settings.AccentTheme));
        tizenFeat["preferred_audio_language"] = EncodeTypedPref("string", JsonValue.Create(settings.PreferredAudioLanguage));
        tizenFeat["preferred_subtitle_language"] = EncodeTypedPref("string", JsonValue.Create(settings.PreferredSubtitleLanguage));
        tizenFeat["subtitle_font_size"] = EncodeTypedPref("int", JsonValue.Create(settings.SubtitleFontSize));
        tizenFeat["subtitle_color_hex"] = EncodeTypedPref("string", JsonValue.Create(settings.SubtitleColorHex));
        tizenFeat["subtitle_background_alpha"] = EncodeTypedPref("float", JsonValue.Create(settings.SubtitleBackgroundAlpha));
        tizenFeat["subtitle_bold"] = EncodeTypedPref("boolean", JsonValue.Create(settings.SubtitleBold));
        tizenFeat["subtitle_outline_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.SubtitleOutlineEnabled));
        tizenFeat["subtitle_outline_color_hex"] = EncodeTypedPref("string", JsonValue.Create(settings.SubtitleOutlineColorHex));
        tizenFeat["subtitle_text_opacity"] = EncodeTypedPref("float", JsonValue.Create(settings.SubtitleTextOpacity));
        tizenFeat["subtitle_bottom_offset"] = EncodeTypedPref("int", JsonValue.Create(settings.SubtitleBottomOffset));
        tizenFeat["subtitle_sdh_filter"] = EncodeTypedPref("boolean", JsonValue.Create(settings.SubtitleSdhFilter));
        tizenFeat["subtitle_auto_sync_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.SubtitleAutoSyncEnabled));
        tizenFeat["default_playback_speed"] = EncodeTypedPref("float", JsonValue.Create(settings.DefaultPlaybackSpeed));
        tizenFeat["osd_clock_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.OsdClockEnabled));
        tizenFeat["pause_overlay_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.PauseOverlayEnabled));
        tizenFeat["auto_next_episode"] = EncodeTypedPref("boolean", JsonValue.Create(settings.AutoNextEpisode));
        tizenFeat["auto_play_best_source"] = EncodeTypedPref("boolean", JsonValue.Create(settings.AutoPlayBestSource));
        tizenFeat["animeskip_auto_skip_intro"] = EncodeTypedPref("boolean", JsonValue.Create(settings.AnimeSkipAutoSkipIntro));
        tizenFeat["still_watching_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.StillWatchingEnabled));
        tizenFeat["still_watching_threshold"] = EncodeTypedPref("int", JsonValue.Create(settings.StillWatchingThreshold));
        tizenFeat["still_watching_minutes"] = EncodeTypedPref("int", JsonValue.Create(settings.StillWatchingMinutes));
        tizenFeat["trakt_scrobble_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.TraktScrobbleEnabled));
        tizenFeat["simkl_scrobble_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.SimklScrobbleEnabled));
        tizenFeat["mdblist_scrobble_enabled"] = EncodeTypedPref("boolean", JsonValue.Create(settings.MdbListScrobbleEnabled));
        tizenFeat["mdblist_show_on_hero"] = EncodeTypedPref("boolean", JsonValue.Create(settings.MdbListShowOnHero));
        tizenFeat["mdblist_rating_order"] = EncodeTypedPref("string", JsonValue.Create(string.Join(",", settings.GetEffectiveMdbListRatingOrder())));
        tizenFeat["mdblist_hidden_list_keys"] = EncodeStringSetPref(settings.MdbListHiddenListKeys);

        var payload = new JsonObject
        {
            ["p_profile_id"] = effectiveProfileId,
            ["p_platform"] = "tv",
            ["p_settings_json"] = root
        }.ToJsonString();

        var (_, nextSession) = await ExecuteAuthedWithRefreshAsync(
            server, activeSession, HttpMethod.Post, "/rest/v1/rpc/sync_push_profile_settings_blob", payload, ct).ConfigureAwait(false);
        _cachedProfileSettingsBlobs[effectiveProfileId] = root.ToJsonString();
        return nextSession;
    }

    public static AppUserSettings ApplyProfileSettingsBlob(AppUserSettings current, string? blobJson)
    {
        if (string.IsNullOrWhiteSpace(blobJson)) return current;
        try
        {
            if (JsonNode.Parse(blobJson) is not JsonObject root) return current;

            static JsonNode? Unwrap(JsonObject? o, string k)
            {
                if (o is null) return null;
                var node = o[k];
                if (node is JsonObject typed && typed["value"] is not null && typed["type"] is not null)
                {
                    return typed["value"];
                }
                return node;
            }
            static string Str(JsonObject? o, string k, string fb) =>
                Unwrap(o, k)?.GetValue<string?>() is { Length: > 0 } v ? v : fb;
            static bool Bool(JsonObject? o, string k, bool fb) =>
                Unwrap(o, k) is JsonValue jv && jv.TryGetValue<bool>(out var b) ? b : fb;
            static int Int(JsonObject? o, string k, int fb) =>
                Unwrap(o, k) is JsonValue jv && jv.TryGetValue<int>(out var n) ? n : fb;
            static float Flt(JsonObject? o, string k, float fb) =>
                Unwrap(o, k) is JsonValue jv && jv.TryGetValue<float>(out var f) ? f : fb;
            static List<string> StrList(JsonObject? o, string k, List<string> fb)
            {
                var node = Unwrap(o, k);
                if (node is JsonArray arr)
                {
                    return arr.Select(x => x?.GetValue<string?>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList();
                }
                if (node is JsonValue jv && jv.TryGetValue<string>(out var csv) && !string.IsNullOrWhiteSpace(csv))
                {
                    return csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                }
                return fb;
            }

            // Schema oficial Android { version: 1, features: { ... } }
            if (root["features"] is JsonObject features)
            {
                var tizen = features["tizen_settings"] as JsonObject;
                var debrid = features["debrid_settings"] as JsonObject;
                var mdb = features["mdblist_settings"] as JsonObject;
                var animeSkip = features["animeskip_settings"] as JsonObject;
                var ambient = features["ambient_mode_settings"] as JsonObject;
                var tmdb = features["tmdb_settings"] as JsonObject;

                var preferredDebridRaw = Unwrap(debrid, "preferred_resolver_provider_id")?.GetValue<string?>();
                var preferredDebrid = preferredDebridRaw is null
                    ? current.PreferredDebridProvider
                    : (string.IsNullOrWhiteSpace(preferredDebridRaw) ? "auto" : preferredDebridRaw.Trim().ToLowerInvariant());

                return current with
                {
                    AppLanguage = Str(tizen, "app_language", current.AppLanguage),
                    AccentTheme = Str(tizen, "accent_theme", current.AccentTheme),
                    PreferredAudioLanguage = Str(tizen, "preferred_audio_language", current.PreferredAudioLanguage),
                    PreferredSubtitleLanguage = Str(tizen, "preferred_subtitle_language", current.PreferredSubtitleLanguage),
                    SubtitleFontSize = Int(tizen, "subtitle_font_size", current.SubtitleFontSize),
                    SubtitleColorHex = Str(tizen, "subtitle_color_hex", current.SubtitleColorHex),
                    SubtitleBackgroundAlpha = Flt(tizen, "subtitle_background_alpha", current.SubtitleBackgroundAlpha),
                    SubtitleBold = Bool(tizen, "subtitle_bold", current.SubtitleBold),
                    SubtitleOutlineEnabled = Bool(tizen, "subtitle_outline_enabled", current.SubtitleOutlineEnabled),
                    SubtitleOutlineColorHex = Str(tizen, "subtitle_outline_color_hex", current.SubtitleOutlineColorHex),
                    SubtitleTextOpacity = Flt(tizen, "subtitle_text_opacity", current.SubtitleTextOpacity),
                    SubtitleBottomOffset = Int(tizen, "subtitle_bottom_offset", current.SubtitleBottomOffset),
                    SubtitleSdhFilter = Bool(tizen, "subtitle_sdh_filter", current.SubtitleSdhFilter),
                    SubtitleAutoSyncEnabled = Bool(tizen, "subtitle_auto_sync_enabled", current.SubtitleAutoSyncEnabled),
                    DefaultPlaybackSpeed = Flt(tizen, "default_playback_speed", current.DefaultPlaybackSpeed),
                    OsdClockEnabled = Bool(tizen, "osd_clock_enabled", current.OsdClockEnabled),
                    PauseOverlayEnabled = Bool(tizen, "pause_overlay_enabled", current.PauseOverlayEnabled),
                    AutoNextEpisode = Bool(tizen, "auto_next_episode", current.AutoNextEpisode),
                    AutoPlayBestSource = Bool(tizen, "auto_play_best_source", current.AutoPlayBestSource),
                    EnrichMetadataWithTmdbPtBr = Bool(tmdb, "tmdb_enabled", current.EnrichMetadataWithTmdbPtBr),
                    AnimeSkipEnabled = Bool(animeSkip, "animeskip_enabled", current.AnimeSkipEnabled),
                    AnimeSkipAutoSkipIntro = Bool(tizen, "animeskip_auto_skip_intro", current.AnimeSkipAutoSkipIntro),
                    StillWatchingEnabled = Bool(tizen, "still_watching_enabled", current.StillWatchingEnabled),
                    StillWatchingThreshold = Int(tizen, "still_watching_threshold", current.StillWatchingThreshold),
                    StillWatchingMinutes = Int(tizen, "still_watching_minutes", current.StillWatchingMinutes),
                    TraktScrobbleEnabled = Bool(tizen, "trakt_scrobble_enabled", current.TraktScrobbleEnabled),
                    SimklScrobbleEnabled = Bool(tizen, "simkl_scrobble_enabled", current.SimklScrobbleEnabled),
                    MdbListEnabled = Bool(mdb, "mdblist_enabled", current.MdbListEnabled),
                    MdbListScrobbleEnabled = Bool(tizen, "mdblist_scrobble_enabled", current.MdbListScrobbleEnabled),
                    MdbListShowOnHero = Bool(tizen, "mdblist_show_on_hero", current.MdbListShowOnHero),
                    MdbListShowImdb = Bool(mdb, "mdblist_show_imdb", current.MdbListShowImdb),
                    MdbListShowTrakt = Bool(mdb, "mdblist_show_trakt", current.MdbListShowTrakt),
                    MdbListShowTmdb = Bool(mdb, "mdblist_show_tmdb", current.MdbListShowTmdb),
                    MdbListShowTomatoes = Bool(mdb, "mdblist_show_tomatoes", current.MdbListShowTomatoes),
                    MdbListShowAudience = Bool(mdb, "mdblist_show_audience", current.MdbListShowAudience),
                    MdbListShowLetterboxd = Bool(mdb, "mdblist_show_letterboxd", current.MdbListShowLetterboxd),
                    MdbListShowMetacritic = Bool(mdb, "mdblist_show_metacritic", current.MdbListShowMetacritic),
                    MdbListShowMal = Bool(mdb, "mdblist_show_mal", current.MdbListShowMal),
                    MdbListRatingOrder = StrList(tizen, "mdblist_rating_order", current.MdbListRatingOrder),
                    MdbListHiddenListKeys = StrList(tizen, "mdblist_hidden_list_keys", current.MdbListHiddenListKeys),
                    AmbientModeEnabled = Bool(ambient, "ambient_mode_enabled", current.AmbientModeEnabled),
                    AmbientModeTimeoutMinutes = Int(ambient, "ambient_mode_timeout_minutes", current.AmbientModeTimeoutMinutes),
                    AmbientModeCatalogKeys = StrList(ambient, "ambient_mode_catalog_keys", current.AmbientModeCatalogKeys),
                    DebridEnabled = Bool(debrid, "debrid_enabled", current.DebridEnabled),
                    PreferredDebridProvider = preferredDebrid,
                    DebridPreResolveLimit = Int(debrid, "instant_playback_preparation_limit", current.DebridPreResolveLimit)
                };
            }

            // Fallback para blobs flat legados
            return current with
            {
                AppLanguage = Str(root, "app_language", current.AppLanguage),
                AccentTheme = Str(root, "accent_theme", current.AccentTheme),
                PreferredAudioLanguage = Str(root, "preferred_audio_language", current.PreferredAudioLanguage),
                PreferredSubtitleLanguage = Str(root, "preferred_subtitle_language", current.PreferredSubtitleLanguage),
                SubtitleFontSize = Int(root, "subtitle_font_size", current.SubtitleFontSize),
                SubtitleColorHex = Str(root, "subtitle_color_hex", current.SubtitleColorHex),
                SubtitleBackgroundAlpha = Flt(root, "subtitle_background_alpha", current.SubtitleBackgroundAlpha),
                SubtitleBold = Bool(root, "subtitle_bold", current.SubtitleBold),
                SubtitleOutlineEnabled = Bool(root, "subtitle_outline_enabled", current.SubtitleOutlineEnabled),
                SubtitleOutlineColorHex = Str(root, "subtitle_outline_color_hex", current.SubtitleOutlineColorHex),
                SubtitleTextOpacity = Flt(root, "subtitle_text_opacity", current.SubtitleTextOpacity),
                SubtitleBottomOffset = Int(root, "subtitle_bottom_offset", current.SubtitleBottomOffset),
                SubtitleSdhFilter = Bool(root, "subtitle_sdh_filter", current.SubtitleSdhFilter),
                SubtitleAutoSyncEnabled = Bool(root, "subtitle_auto_sync_enabled", current.SubtitleAutoSyncEnabled),
                DefaultPlaybackSpeed = Flt(root, "default_playback_speed", current.DefaultPlaybackSpeed),
                OsdClockEnabled = Bool(root, "osd_clock_enabled", current.OsdClockEnabled),
                PauseOverlayEnabled = Bool(root, "pause_overlay_enabled", current.PauseOverlayEnabled),
                AutoNextEpisode = Bool(root, "auto_next_episode", current.AutoNextEpisode),
                AutoPlayBestSource = Bool(root, "auto_play_best_source", current.AutoPlayBestSource),
                EnrichMetadataWithTmdbPtBr = Bool(root, "enrich_metadata_tmdb_ptbr", current.EnrichMetadataWithTmdbPtBr),
                AnimeSkipEnabled = Bool(root, "animeskip_enabled", current.AnimeSkipEnabled),
                AnimeSkipAutoSkipIntro = Bool(root, "animeskip_auto_skip_intro", current.AnimeSkipAutoSkipIntro),
                StillWatchingEnabled = Bool(root, "still_watching_enabled", current.StillWatchingEnabled),
                StillWatchingThreshold = Int(root, "still_watching_threshold", current.StillWatchingThreshold),
                StillWatchingMinutes = Int(root, "still_watching_minutes", current.StillWatchingMinutes),
                TraktScrobbleEnabled = Bool(root, "trakt_scrobble_enabled", current.TraktScrobbleEnabled),
                SimklScrobbleEnabled = Bool(root, "simkl_scrobble_enabled", current.SimklScrobbleEnabled),
                MdbListEnabled = Bool(root, "mdblist_enabled", current.MdbListEnabled),
                MdbListScrobbleEnabled = Bool(root, "mdblist_scrobble_enabled", current.MdbListScrobbleEnabled),
                MdbListShowOnHero = Bool(root, "mdblist_show_on_hero", current.MdbListShowOnHero),
                MdbListShowImdb = Bool(root, "mdblist_show_imdb", current.MdbListShowImdb),
                MdbListShowTrakt = Bool(root, "mdblist_show_trakt", current.MdbListShowTrakt),
                MdbListShowTmdb = Bool(root, "mdblist_show_tmdb", current.MdbListShowTmdb),
                MdbListShowTomatoes = Bool(root, "mdblist_show_tomatoes", current.MdbListShowTomatoes),
                MdbListShowAudience = Bool(root, "mdblist_show_audience", current.MdbListShowAudience),
                MdbListShowLetterboxd = Bool(root, "mdblist_show_letterboxd", current.MdbListShowLetterboxd),
                MdbListShowMetacritic = Bool(root, "mdblist_show_metacritic", current.MdbListShowMetacritic),
                MdbListShowMal = Bool(root, "mdblist_show_mal", current.MdbListShowMal),
                MdbListRatingOrder = StrList(root, "mdblist_rating_order", current.MdbListRatingOrder),
                MdbListHiddenListKeys = StrList(root, "mdblist_hidden_list_keys", current.MdbListHiddenListKeys),
                AmbientModeEnabled = Bool(root, "ambient_mode_enabled", current.AmbientModeEnabled),
                AmbientModeTimeoutMinutes = Int(root, "ambient_mode_timeout_minutes", current.AmbientModeTimeoutMinutes),
                AmbientModeCatalogKeys = StrList(root, "ambient_mode_catalog_keys", current.AmbientModeCatalogKeys),
                DebridEnabled = Bool(root, "debrid_enabled", current.DebridEnabled),
                PreferredDebridProvider = Str(root, "preferred_debrid_provider", current.PreferredDebridProvider),
                DebridPreResolveLimit = Int(root, "debrid_pre_resolve_limit", current.DebridPreResolveLimit)
            };
        }
        catch
        {
            return current;
        }
    }

    public Task<(string Body, NuvioAuthSession Session)> CallRpcAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        string rpcName,
        string jsonBody,
        CancellationToken ct = default)
    {
        return ExecuteAuthedWithRefreshAsync(
            server,
            session,
            HttpMethod.Post,
            $"/rest/v1/rpc/{rpcName}",
            jsonBody,
            ct);
    }

    private async Task<(string Body, NuvioAuthSession Session)> ExecuteAuthedWithRefreshAsync(
        NuvioServerConfig server,
        NuvioAuthSession session,
        HttpMethod method,
        string endpoint,
        string? jsonBody,
        CancellationToken ct)
    {
        EnsureServerConfigured(server);
        try
        {
            var body = await SendJsonAsync(server, method, endpoint, jsonBody, session.AccessToken, ct).ConfigureAwait(false);
            return (body, session);
        }
        catch (SupabaseHttpException ex) when (IsJwtExpired(ex) && !string.IsNullOrWhiteSpace(session.RefreshToken))
        {
            var refreshed = await RefreshSessionCoalescedAsync(server, session, ct).ConfigureAwait(false);
            var body = await SendJsonAsync(server, method, endpoint, jsonBody, refreshed.AccessToken, ct).ConfigureAwait(false);
            return (body, refreshed);
        }
    }

    private async Task<string> SendJsonAsync(
        NuvioServerConfig server,
        HttpMethod method,
        string endpoint,
        string? jsonBody,
        string? accessToken,
        CancellationToken ct)
    {
        var url = server.BackendUrl.TrimEnd('/') + endpoint;
        using var req = new HttpRequestMessage(method, url);
        req.Headers.TryAddWithoutValidation("apikey", server.PublishableKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(accessToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            throw new SupabaseHttpException(endpoint, resp.StatusCode, body);
        }
        return body;
    }

    private static NuvioAuthSession ParseAuthTokenResponse(string jsonBody, string? fallbackEmail = null)
    {
        var obj = JsonNode.Parse(jsonBody)?.AsObject()
            ?? throw new InvalidDataException("Resposta de token inválida.");

        var accessToken = GetString(obj, "access_token");
        var refreshToken = GetString(obj, "refresh_token");
        var expiresIn = obj["expires_in"]?.GetValue<long?>();
        var userObj = obj["user"] as JsonObject;
        var userId = userObj is not null ? GetString(userObj, "id") : string.Empty;
        var email = userObj is not null ? GetString(userObj, "email") : string.Empty;

        if (string.IsNullOrWhiteSpace(userId) && !string.IsNullOrWhiteSpace(accessToken))
        {
            userId = TryExtractClaimFromJwt(accessToken, "sub") ?? string.Empty;
        }
        if (string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(accessToken))
        {
            email = TryExtractClaimFromJwt(accessToken, "email") ?? string.Empty;
        }
        if (string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(fallbackEmail))
        {
            email = fallbackEmail;
        }

        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(userId))
        {
            throw new InvalidDataException("Token de acesso ou ID do usuário ausente na resposta.");
        }

        return new NuvioAuthSession
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            UserId = userId,
            Email = email,
            ExpiresAtUtc = expiresIn is > 0 ? DateTimeOffset.UtcNow.AddSeconds(expiresIn.Value) : null
        };
    }

    private static string? TryExtractClaimFromJwt(string jwt, string claim)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            switch (payload.Length % 4)
            {
                case 2: payload += "=="; break;
                case 3: payload += "="; break;
            }
            var bytes = Convert.FromBase64String(payload);
            var obj = JsonNode.Parse(bytes)?.AsObject();
            if (obj is null) return null;
            var val = GetString(obj, claim);
            return string.IsNullOrWhiteSpace(val) ? null : val;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsJwtExpired(SupabaseHttpException ex)
    {
        if (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            return true;
        }
        var lower = ex.Body.ToLowerInvariant();
        return lower.Contains("jwt expired", StringComparison.Ordinal) ||
               lower.Contains("token is expired", StringComparison.Ordinal) ||
               lower.Contains("invalid jwt", StringComparison.Ordinal);
    }

    private static void EnsureServerConfigured(NuvioServerConfig server)
    {
        if (string.IsNullOrWhiteSpace(server.BackendUrl) || string.IsNullOrWhiteSpace(server.PublishableKey))
        {
            throw new InvalidOperationException("URL ou Publishable Key do Supabase Nuvio não configurada.");
        }
    }

    private static string GenerateNonce()
    {
        var bytes = new byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static JsonObject? FirstObject(string body)
    {
        var node = JsonNode.Parse(body);
        if (node is JsonArray arr)
        {
            return arr.FirstOrDefault() as JsonObject;
        }
        return node as JsonObject;
    }

    private static string GetString(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var val) || val is null)
        {
            return string.Empty;
        }
        return val is JsonValue jv && jv.TryGetValue<string>(out var s) ? s ?? string.Empty : val.ToString();
    }

    private static int GetInt(JsonObject? obj, string key, int fallback)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var val) || val is null)
        {
            return fallback;
        }
        if (val is JsonValue jv)
        {
            if (jv.TryGetValue<int>(out var i)) return i;
            if (int.TryParse(jv.ToString(), out var parsed)) return parsed;
        }
        return fallback;
    }

    private static bool GetBool(JsonObject? obj, string key, bool fallback)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var val) || val is null)
        {
            return fallback;
        }
        if (val is JsonValue jv)
        {
            if (jv.TryGetValue<bool>(out var b)) return b;
            if (bool.TryParse(jv.ToString(), out var parsed)) return parsed;
        }
        return fallback;
    }

    public void Dispose()
    {
        _refreshGate.Dispose();
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}

public sealed class SupabaseHttpException : HttpRequestException
{
    public string Endpoint { get; }
    public new HttpStatusCode StatusCode { get; }
    public string Body { get; }

    public SupabaseHttpException(string endpoint, HttpStatusCode statusCode, string body)
        : base($"Supabase request failed ({endpoint}) HTTP {(int)statusCode}: {body}")
    {
        Endpoint = endpoint;
        StatusCode = statusCode;
        Body = body;
    }
}
