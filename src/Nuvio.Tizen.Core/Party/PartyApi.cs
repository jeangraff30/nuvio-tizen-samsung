using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Nuvio.Tizen.Core.Auth;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Party;

/// <summary>
/// Supabase PostgREST RPC client for NuvioTV Watch Party endpoints.
/// Uses the exact RPC function names and payloads from Android PartyApi.kt.
/// </summary>
public sealed class PartyApi
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly NuvioSupabaseClient _supabase;
    private readonly Func<(NuvioServerConfig Server, NuvioAuthSession? Session)> _authProvider;
    private readonly Action<NuvioAuthSession>? _onSessionRefreshed;

    public PartyApi(
        NuvioSupabaseClient supabase,
        Func<(NuvioServerConfig Server, NuvioAuthSession? Session)> authProvider,
        Action<NuvioAuthSession>? onSessionRefreshed = null)
    {
        _supabase = supabase;
        _authProvider = authProvider;
        _onSessionRefreshed = onSessionRefreshed;
    }

    internal Task<PartySnapshot> CreateAsync(PartyIdentity identity, PartyMedia media, PartyPlayback? playback, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["p_device_id"] = identity.DeviceId,
            ["p_display_name"] = identity.DisplayName,
            ["p_avatar_url"] = identity.AvatarUrl,
            ["p_avatar_color"] = identity.AvatarColor,
            ["p_media"] = JsonSerializer.SerializeToNode(media, JsonOptions),
            ["p_playback"] = playback is not null ? JsonSerializer.SerializeToNode(playback, JsonOptions) : null
        };
        return CallWithProfileAsync("watch_party_create", identity.ProfileIndex, payload, ct);
    }

    internal Task<PartySnapshot> JoinAsync(string code, PartyIdentity identity, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["p_code"] = code,
            ["p_device_id"] = identity.DeviceId,
            ["p_display_name"] = identity.DisplayName,
            ["p_avatar_url"] = identity.AvatarUrl,
            ["p_avatar_color"] = identity.AvatarColor
        };
        return CallWithProfileAsync("watch_party_join", identity.ProfileIndex, payload, ct);
    }

    public async Task<PartyPreview> PreviewAsync(string code, CancellationToken ct)
    {
        var payload = new JsonObject { ["p_code"] = code };
        var body = await CallRawAsync("watch_party_preview", payload, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<PartyPreview>(body, JsonOptions) ?? new PartyPreview { Error = "network" };
    }

    internal Task<PartySnapshot> HeartbeatAsync(string partyId, string deviceId, CancellationToken ct) =>
        CallSnapshotAsync("watch_party_heartbeat", new JsonObject
        {
            ["p_party_id"] = partyId,
            ["p_device_id"] = deviceId
        }, ct);

    internal Task<PartySnapshot> UpdateAsync(string partyId, string deviceId, PartyMedia? media, PartyPlayback? playback, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["p_party_id"] = partyId,
            ["p_device_id"] = deviceId
        };
        if (media is not null) payload["p_media"] = JsonSerializer.SerializeToNode(media, JsonOptions);
        if (playback is not null) payload["p_playback"] = JsonSerializer.SerializeToNode(playback, JsonOptions);
        return CallSnapshotAsync("watch_party_update", payload, ct);
    }

    internal Task<PartySnapshot> LeaveAsync(string partyId, string deviceId, CancellationToken ct) =>
        CallSnapshotAsync("watch_party_leave", new JsonObject
        {
            ["p_party_id"] = partyId,
            ["p_device_id"] = deviceId
        }, ct);

    internal Task<PartySnapshot> EndAsync(string partyId, string deviceId, CancellationToken ct) =>
        CallSnapshotAsync("watch_party_end", new JsonObject
        {
            ["p_party_id"] = partyId,
            ["p_device_id"] = deviceId
        }, ct);

    internal Task<PartySnapshot> SetHostOnlyAsync(string partyId, string deviceId, bool hostOnly, CancellationToken ct) =>
        CallSnapshotAsync("watch_party_set_host_only", new JsonObject
        {
            ["p_party_id"] = partyId,
            ["p_device_id"] = deviceId,
            ["p_host_only"] = hostOnly
        }, ct);

    internal Task<PartySnapshot> RemoveMemberAsync(string partyId, string deviceId, string memberId, CancellationToken ct) =>
        CallSnapshotAsync("watch_party_remove_member", new JsonObject
        {
            ["p_party_id"] = partyId,
            ["p_device_id"] = deviceId,
            ["p_member_id"] = memberId
        }, ct);

    internal async Task<long> ClockAsync(CancellationToken ct)
    {
        var body = await CallRawAsync("watch_party_clock", new JsonObject(), ct).ConfigureAwait(false);
        return long.Parse(body.Trim(), CultureInfo.InvariantCulture);
    }

    internal async Task<bool> EnabledAsync(CancellationToken ct)
    {
        var body = await CallRawAsync("watch_party_enabled", new JsonObject(), ct).ConfigureAwait(false);
        return bool.TryParse(body.Trim(), out var ok) && ok;
    }

    private async Task<PartySnapshot> CallWithProfileAsync(string function, int? profileIndex, JsonObject payload, CancellationToken ct)
    {
        if (!profileIndex.HasValue)
        {
            return await CallSnapshotAsync(function, payload, ct).ConfigureAwait(false);
        }

        var withProfile = JsonNode.Parse(payload.ToJsonString())?.AsObject() ?? new JsonObject();
        withProfile["p_profile_index"] = profileIndex.Value;
        try
        {
            return await CallSnapshotAsync(function, withProfile, ct).ConfigureAwait(false);
        }
        catch (SupabaseHttpException ex) when (ex.Body.Contains("PGRST202", StringComparison.OrdinalIgnoreCase))
        {
            return await CallSnapshotAsync(function, payload, ct).ConfigureAwait(false);
        }
    }

    private async Task<PartySnapshot> CallSnapshotAsync(string function, JsonObject payload, CancellationToken ct)
    {
        var body = await CallRawAsync(function, payload, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<PartySnapshot>(body, JsonOptions) ?? new PartySnapshot { Error = "network" };
    }

    private async Task<string> CallRawAsync(string function, JsonObject payload, CancellationToken ct)
    {
        var (server, session) = _authProvider();
        if (session is null || string.IsNullOrWhiteSpace(session.AccessToken))
        {
            throw new InvalidOperationException("sign_in_required");
        }
        var (body, updated) = await _supabase.CallRpcAsync(server, session, function, payload.ToJsonString(), ct).ConfigureAwait(false);
        if (!ReferenceEquals(updated, session) && !string.Equals(updated.AccessToken, session.AccessToken, StringComparison.Ordinal))
        {
            _onSessionRefreshed?.Invoke(updated);
        }
        return body;
    }
}
