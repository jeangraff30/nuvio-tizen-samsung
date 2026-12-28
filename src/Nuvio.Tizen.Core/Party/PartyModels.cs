using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Nuvio.Tizen.Core.Party;

public sealed record PartySource
{
    [JsonPropertyName("info_hash")]
    public string? InfoHash { get; init; }

    [JsonPropertyName("file_idx")]
    public int? FileIdx { get; init; }

    [JsonPropertyName("filename")]
    public string? Filename { get; init; }

    [JsonPropertyName("video_size")]
    public long? VideoSize { get; init; }

    [JsonPropertyName("binge_group")]
    public string? BingeGroup { get; init; }

    [JsonPropertyName("addon_id")]
    public string? AddonId { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }
}

public sealed record PartyMedia
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = string.Empty;

    [JsonPropertyName("meta_id")]
    public string MetaId { get; init; } = string.Empty;

    [JsonPropertyName("meta_type")]
    public string MetaType { get; init; } = string.Empty;

    [JsonPropertyName("video_id")]
    public string? VideoId { get; init; }

    [JsonPropertyName("season")]
    public int? Season { get; init; }

    [JsonPropertyName("episode")]
    public int? Episode { get; init; }

    [JsonPropertyName("title")]
    public string Title { get; init; } = string.Empty;

    [JsonPropertyName("episode_title")]
    public string? EpisodeTitle { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("poster")]
    public string? Poster { get; init; }

    [JsonPropertyName("background")]
    public string? Background { get; init; }

    [JsonPropertyName("logo")]
    public string? Logo { get; init; }

    [JsonPropertyName("source")]
    public PartySource? Source { get; init; }

    [JsonIgnore]
    public string Key => PartyCodeHelper.BuildMediaKey(MetaType, MetaId, Season, Episode);
}

public sealed record PartyStream
{
    [JsonPropertyName("media_key")]
    public string MediaKey { get; init; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; init; } = string.Empty;

    [JsonPropertyName("headers")]
    public Dictionary<string, string> Headers { get; init; } = new();

    [JsonPropertyName("response_headers")]
    public Dictionary<string, string> ResponseHeaders { get; init; } = new();

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("addon_name")]
    public string AddonName { get; init; } = string.Empty;

    [JsonPropertyName("addon_id")]
    public string AddonId { get; init; } = string.Empty;

    [JsonPropertyName("addon_logo")]
    public string? AddonLogo { get; init; }

    [JsonPropertyName("filename")]
    public string? Filename { get; init; }

    [JsonPropertyName("video_size")]
    public long? VideoSize { get; init; }

    [JsonPropertyName("binge_group")]
    public string? BingeGroup { get; init; }

    [JsonPropertyName("stream_type")]
    public string? StreamType { get; init; }

    [JsonPropertyName("clear_keys")]
    public string? ClearKeys { get; init; }

    public bool Equals(PartyStream? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return string.Equals(MediaKey, other.MediaKey, StringComparison.Ordinal) &&
               string.Equals(Url, other.Url, StringComparison.Ordinal) &&
               string.Equals(Name, other.Name, StringComparison.Ordinal) &&
               string.Equals(Description, other.Description, StringComparison.Ordinal) &&
               string.Equals(AddonName, other.AddonName, StringComparison.Ordinal) &&
               string.Equals(AddonId, other.AddonId, StringComparison.Ordinal) &&
               string.Equals(AddonLogo, other.AddonLogo, StringComparison.Ordinal) &&
               string.Equals(Filename, other.Filename, StringComparison.Ordinal) &&
               VideoSize == other.VideoSize &&
               string.Equals(BingeGroup, other.BingeGroup, StringComparison.Ordinal) &&
               string.Equals(StreamType, other.StreamType, StringComparison.Ordinal) &&
               string.Equals(ClearKeys, other.ClearKeys, StringComparison.Ordinal) &&
               DictionaryEquals(Headers, other.Headers) &&
               DictionaryEquals(ResponseHeaders, other.ResponseHeaders);
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(MediaKey, StringComparer.Ordinal);
        hc.Add(Url, StringComparer.Ordinal);
        hc.Add(Name, StringComparer.Ordinal);
        hc.Add(AddonName, StringComparer.Ordinal);
        hc.Add(VideoSize);
        hc.Add(Headers.Count);
        hc.Add(ResponseHeaders.Count);
        return hc.ToHashCode();
    }

    private static bool DictionaryEquals(Dictionary<string, string>? a, Dictionary<string, string>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;
        foreach (var kv in a!)
        {
            if (!b!.TryGetValue(kv.Key, out var val) || !string.Equals(kv.Value, val, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }
}

public sealed record PartyPlayback
{
    [JsonPropertyName("seq")]
    public long Seq { get; init; }

    [JsonPropertyName("member_id")]
    public string? MemberId { get; init; }

    [JsonPropertyName("paused")]
    public bool Paused { get; init; }

    [JsonPropertyName("position_ms")]
    public long PositionMs { get; init; }

    [JsonPropertyName("rate")]
    public float Rate { get; init; } = 1f;

    [JsonPropertyName("at")]
    public long At { get; init; }

    [JsonPropertyName("media_key")]
    public string? MediaKey { get; init; }

    [JsonPropertyName("waiting")]
    public bool Waiting { get; init; }
}

public sealed record PartyMember
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("display_name")]
    public string DisplayName { get; init; } = string.Empty;

    [JsonPropertyName("avatar_url")]
    public string? AvatarUrl { get; init; }

    [JsonPropertyName("avatar_color")]
    public string? AvatarColor { get; init; }
}

public sealed record PartyPreview
{
    [JsonPropertyName("media")]
    public PartyMedia? Media { get; init; }

    [JsonPropertyName("host")]
    public PartyMember? Host { get; init; }

    [JsonPropertyName("members")]
    public int Members { get; init; }

    [JsonPropertyName("max_members")]
    public int MaxMembers { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonIgnore]
    public bool IsFull => MaxMembers > 0 && Members >= MaxMembers;
}

public enum PartyMemberStatus
{
    Browsing,
    Loading,
    Buffering,
    Ready,
    Behind
}

public sealed record PartyPresence
{
    [JsonPropertyName("member_id")]
    public string MemberId { get; init; } = string.Empty;

    [JsonPropertyName("status")]
    public string StatusRaw { get; init; } = "browsing";

    [JsonPropertyName("media_key")]
    public string? MediaKey { get; init; }

    [JsonPropertyName("behind_ms")]
    public long? BehindMs { get; init; }

    [JsonIgnore]
    public PartyMemberStatus Status => ParseStatus(StatusRaw);

    public static PartyMemberStatus ParseStatus(string? raw) => (raw ?? string.Empty).ToLowerInvariant() switch
    {
        "loading" => PartyMemberStatus.Loading,
        "buffering" => PartyMemberStatus.Buffering,
        "ready" => PartyMemberStatus.Ready,
        "behind" => PartyMemberStatus.Behind,
        _ => PartyMemberStatus.Browsing
    };

    public static string SerializeStatus(PartyMemberStatus status) => status switch
    {
        PartyMemberStatus.Loading => "loading",
        PartyMemberStatus.Buffering => "buffering",
        PartyMemberStatus.Ready => "ready",
        PartyMemberStatus.Behind => "behind",
        _ => "browsing"
    };
}

internal sealed record PartyInfo
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("code")]
    public string Code { get; init; } = string.Empty;

    [JsonPropertyName("host_member_id")]
    public string? HostMemberId { get; init; }

    [JsonPropertyName("host_only")]
    public bool HostOnly { get; init; }

    [JsonPropertyName("media")]
    public PartyMedia Media { get; init; } = new();

    [JsonPropertyName("playback")]
    public PartyPlayback? Playback { get; init; }

    [JsonPropertyName("max_members")]
    public int MaxMembers { get; init; } = 3;
}

internal sealed record PartySnapshot
{
    [JsonPropertyName("party")]
    public PartyInfo? Party { get; init; }

    [JsonPropertyName("members")]
    public List<PartyMember> Members { get; init; } = new();

    [JsonPropertyName("member_id")]
    public string? MemberId { get; init; }

    [JsonPropertyName("server_time_ms")]
    public long? ServerTimeMs { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("ok")]
    public bool? Ok { get; init; }
}

public sealed record PartyIdentity(
    string DeviceId,
    string DisplayName,
    string? AvatarUrl,
    string? AvatarColor,
    int? ProfileIndex);

public enum PartyError
{
    NotFound,
    Full,
    Removed,
    Ended,
    RateLimited,
    SignInRequired,
    Unavailable,
    Network
}

public sealed record ActiveParty
{
    public string Id { get; init; } = string.Empty;
    public string Code { get; init; } = string.Empty;
    public string MemberId { get; init; } = string.Empty;
    public string? HostMemberId { get; init; }
    public IReadOnlyList<PartyMember> Members { get; init; } = Array.Empty<PartyMember>();
    public IReadOnlyDictionary<string, PartyPresence> Presence { get; init; } = new Dictionary<string, PartyPresence>();
    public PartyMedia Media { get; init; } = new();
    public int MaxMembers { get; init; } = 3;
    public bool Connected { get; init; }
    public bool HostOnly { get; init; }
    public bool Sharing { get; init; }
    public string InviteLink { get; init; } = string.Empty;

    public bool IsHost => !string.IsNullOrEmpty(MemberId) && string.Equals(MemberId, HostMemberId, StringComparison.Ordinal);
    public bool CanControl => !HostOnly || IsHost;

    public PartyMember? FindMember(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        for (int i = 0; i < Members.Count; i++)
        {
            if (string.Equals(Members[i].Id, id, StringComparison.Ordinal)) return Members[i];
        }
        return null;
    }
}

public sealed record PartyUiState(ActiveParty? Party = null, bool Busy = false);

public abstract record PartyEvent
{
    public sealed record MemberJoined(string Name) : PartyEvent;
    public sealed record MemberLeft(string Name) : PartyEvent;
    public sealed record Removed : PartyEvent;
    public sealed record Ended : PartyEvent;
    public sealed record MediaChanged(PartyMedia Media) : PartyEvent;
    public sealed record ControlChanged(bool HostOnly) : PartyEvent;
}

public enum PartyAction
{
    Paused,
    Resumed,
    Seeked,
    Speed
}

public sealed record PartyNotice(string Name, PartyAction Action, long PositionMs, float Rate);

public static class PartyCodeHelper
{
    public const int CodeLength = 6;
    public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private static readonly Regex ShareableUrlRegex = new(
        @"^https?://(?!localhost|127\.|0\.0\.0\.0|\[::1])[^\s/]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var upper = input.Trim().ToUpperInvariant();
        var chars = new List<char>(CodeLength);
        for (int i = 0; i < upper.Length && chars.Count < CodeLength; i++)
        {
            if (Alphabet.IndexOf(upper[i]) >= 0) chars.Add(upper[i]);
        }
        return new string(chars.ToArray());
    }

    public static bool IsValid(string? input) => Normalize(input).Length == CodeLength;

    public static string Format(string? code)
    {
        var norm = Normalize(code);
        return norm.Length == CodeLength ? $"{norm[..3]} {norm[3..]}" : norm;
    }

    public static string BuildMediaKey(string? metaType, string? metaId, int? season, int? episode) =>
        $"{(metaType ?? string.Empty).ToLowerInvariant()}|{metaId ?? string.Empty}|{season?.ToString() ?? string.Empty}|{episode?.ToString() ?? string.Empty}";

    public static bool IsShareableStreamUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) && ShareableUrlRegex.IsMatch(url.Trim());

    public static PartyError? ParseError(string? code) => code switch
    {
        null or "" => null,
        "party_not_found" => PartyError.NotFound,
        "party_full" => PartyError.Full,
        "removed" or "not_member" => PartyError.Removed,
        "party_ended" => PartyError.Ended,
        "rate_limited" => PartyError.RateLimited,
        "unavailable" => PartyError.Unavailable,
        _ => PartyError.Network
    };
}
