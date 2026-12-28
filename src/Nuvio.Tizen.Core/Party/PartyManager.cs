using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Nuvio.Tizen.Core.Diagnostics;
using Nuvio.Tizen.Core.Models;

namespace Nuvio.Tizen.Core.Party;

/// <summary>
/// Full Watch Party session state machine with exact parity to NuvioTV Android PartyRepository.kt:
/// session creation/join/preview/leave/end, Realtime broadcast + presence, clock sync,
/// debounced persistence, host-only control, stream sharing, and coordinator auto-pause/wait loop.
/// </summary>
public sealed class PartyManager : IAsyncDisposable
{
    private const string DefaultDisplayName = "Nuvio";
    private static readonly Regex HexColorRegex = new(@"^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PersistDelay = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan CoordinatorTick = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ResumeGrace = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ClockSampleGap = TimeSpan.FromMilliseconds(400);
    private const int ClockSamples = 4;

    private readonly PartyApi _api;
    private readonly Func<(NuvioServerConfig Server, NuvioAuthSession? Session)> _authProvider;
    private readonly Func<PartyIdentity> _identityProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly PartyClock _clock = new();

    private PartyUiState _state = new();
    private PartyPlayback? _playback;
    private PartyStream? _sharedStream;
    private bool _available = true;

    private PartyRealtimeChannel? _channel;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _persistCts;
    private CancellationTokenSource? _presenceCts;
    private PartyPresence? _localPresence;
    private long? _waitStartedTicks;
    private long? _resumedAtTicks;
    private readonly HashSet<string> _ignoredWaiting = new(StringComparer.Ordinal);
    private int _rejoining;

    public PartyUiState State => _state;
    public ActiveParty? CurrentParty => _state.Party;
    public PartyPlayback? CurrentPlayback => _playback;
    public PartyStream? SharedStream => _sharedStream;
    public bool IsAvailable => _available;
    public bool CanUse
    {
        get
        {
            var (_, session) = _authProvider();
            return _available && session is not null && !string.IsNullOrWhiteSpace(session.AccessToken);
        }
    }

    public event Action<PartyUiState>? StateChanged;
    public event Action<PartyPlayback?>? PlaybackChanged;
    public event Action<PartyEvent>? EventReceived;
    public event Action<PartyNotice>? NoticeReceived;
    public event Action<PartyStream?>? SharedStreamChanged;
    public event Action<bool>? AvailabilityChanged;

    public PartyManager(
        PartyApi api,
        Func<(NuvioServerConfig Server, NuvioAuthSession? Session)> authProvider,
        Func<PartyIdentity> identityProvider)
    {
        _api = api;
        _authProvider = authProvider;
        _identityProvider = identityProvider;
    }

    public long NowMs() => _clock.NowMs();

    public async Task RefreshAvailabilityAsync(CancellationToken ct = default)
    {
        try
        {
            var (_, session) = _authProvider();
            if (session is null || string.IsNullOrWhiteSpace(session.AccessToken)) return;
            var enabled = await _api.EnabledAsync(ct).ConfigureAwait(false);
            if (_available != enabled)
            {
                _available = enabled;
                AvailabilityChanged?.Invoke(enabled);
            }
            if (!enabled)
            {
                await FinishAsync(new PartyEvent.Ended()).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("PARTY", $"Falha ao verificar disponibilidade: {ex.Message}");
        }
    }

    public Task<PartyError?> CreateAsync(PartyMedia media, CancellationToken ct = default) =>
        StartAsync((identity, token) => _api.CreateAsync(identity, media, null, token), ct);

    public Task<PartyError?> JoinAsync(string code, CancellationToken ct = default)
    {
        var normalized = PartyCodeHelper.Normalize(code);
        return StartAsync((identity, token) => _api.JoinAsync(normalized, identity, token), ct);
    }

    public async Task<PartyPreview> PreviewAsync(string code, CancellationToken ct = default)
    {
        try
        {
            return await _api.PreviewAsync(PartyCodeHelper.Normalize(code), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("PARTY", $"Preview falhou: {ex.Message}");
            return new PartyPreview { Error = "network" };
        }
    }

    public async Task LeaveAsync()
    {
        string? partyId = null;
        string deviceId = _identityProvider().DeviceId;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            partyId = _state.Party?.Id;
            if (string.IsNullOrEmpty(partyId)) return;
            await StopSessionInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (!string.IsNullOrEmpty(partyId))
        {
            try { await _api.LeaveAsync(partyId, deviceId, CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    public async Task StopForSignOutAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state.Party is null) return;
            await StopSessionInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EndAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var party = _state.Party;
            if (party is null) return;
            var result = await RunRemoteAsync(ct => _api.EndAsync(party.Id, _identityProvider().DeviceId, ct)).ConfigureAwait(false);
            if (result is not null && string.IsNullOrEmpty(result.Error))
            {
                await StopSessionInternalAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveMemberAsync(string memberId)
    {
        var party = _state.Party;
        if (party is null || string.IsNullOrWhiteSpace(memberId)) return;
        var snapshot = await RunRemoteAsync(ct => _api.RemoveMemberAsync(party.Id, _identityProvider().DeviceId, memberId, ct)).ConfigureAwait(false);
        if (snapshot is not null) ApplySnapshot(snapshot);
    }

    public async Task SetHostOnlyAsync(bool enabled)
    {
        var party = _state.Party;
        if (party is null || !party.IsHost || party.HostOnly == enabled) return;
        bool prev = party.HostOnly;
        UpdateParty(p => p with { HostOnly = enabled });
        var snapshot = await RunRemoteAsync(ct => _api.SetHostOnlyAsync(party.Id, _identityProvider().DeviceId, enabled, ct)).ConfigureAwait(false);
        if (snapshot?.Party is null)
        {
            UpdateParty(p => p with { HostOnly = prev });
            return;
        }
        ApplySnapshot(snapshot);
    }

    public async Task SetSharingAsync(bool enabled)
    {
        var party = _state.Party;
        if (party is null || !party.IsHost || party.Sharing == enabled) return;
        UpdateParty(p => p with { Sharing = enabled });
        if (!enabled)
        {
            await SendStreamAsync(null).ConfigureAwait(false);
        }
    }

    public async Task ShareStreamAsync(PartyStream? stream)
    {
        var party = _state.Party;
        if (party is null || !party.IsHost || !party.Sharing) return;
        if (Equals(stream, _sharedStream)) return;
        await SendStreamAsync(stream).ConfigureAwait(false);
    }

    public void PublishPlayback(bool paused, long positionMs, float rate)
    {
        var at = _clock.NowMs();
        _ = Task.Run(() => PublishInternalAsync(paused, positionMs, rate, waiting: false, at));
    }

    public async Task PublishMediaAsync(PartyMedia media, long positionMs)
    {
        var party = _state.Party;
        if (party is null || !party.IsHost || Equals(media, party.Media)) return;
        bool sameContent = string.Equals(media.Key, party.Media.Key, StringComparison.Ordinal);
        UpdateParty(p => p with { Media = media });

        PartyPlayback? next = sameContent
            ? _playback
            : NextPlayback(party, paused: false, positionMs: positionMs, rate: 1f, waiting: false, mediaKey: media.Key, at: _clock.NowMs());
        if (!sameContent)
        {
            SetPlayback(next);
        }

        CancelPersist();
        var snapshot = await RunRemoteAsync(ct => _api.UpdateAsync(party.Id, _identityProvider().DeviceId, media, next, ct)).ConfigureAwait(false);
        if (snapshot is not null) ApplySnapshot(snapshot);
    }

    public void SetLocalStatus(PartyMemberStatus status, string? mediaKey, long? behindMs = null)
    {
        ActiveParty? party;
        PartyPresence next;
        CancellationTokenSource cts;
        lock (_stateLock)
        {
            party = _state.Party;
            if (party is null) return;
            next = new PartyPresence
            {
                MemberId = party.MemberId,
                StatusRaw = PartyPresence.SerializeStatus(status),
                MediaKey = mediaKey,
                BehindMs = behindMs
            };
            if (Equals(next, _localPresence)) return;
            _localPresence = next;
            if (status == PartyMemberStatus.Ready) _ignoredWaiting.Remove(party.MemberId);
            try { _presenceCts?.Cancel(); _presenceCts?.Dispose(); } catch { }
            cts = new CancellationTokenSource();
            _presenceCts = cts;
        }

        UpdateParty(p =>
        {
            var dict = new Dictionary<string, PartyPresence>(p.Presence, StringComparer.Ordinal)
            {
                [party.MemberId] = next
            };
            return p with { Presence = dict };
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, cts.Token).ConfigureAwait(false);
                var ch = _channel;
                if (ch is not null)
                {
                    await ch.SendBroadcastAsync("status", EncodeObject(next), cts.Token).ConfigureAwait(false);
                }
            }
            catch { }
        });
    }

    private async Task<PartyError?> StartAsync(Func<PartyIdentity, CancellationToken, Task<PartySnapshot>> request, CancellationToken ct)
    {
        if (!_available) return PartyError.Unavailable;
        var (_, session) = _authProvider();
        if (session is null || string.IsNullOrWhiteSpace(session.AccessToken)) return PartyError.SignInRequired;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            SetState(_state with { Busy = true });
            var sentMark = _clock.Mark();
            var identity = SanitizeIdentity(_identityProvider());
            var snapshot = await request(identity, ct).ConfigureAwait(false);
            var err = PartyCodeHelper.ParseError(snapshot.Error);
            if (err.HasValue)
            {
                if (err == PartyError.Unavailable)
                {
                    _available = false;
                    AvailabilityChanged?.Invoke(false);
                }
                return err.Value;
            }

            var party = ToActiveParty(snapshot);
            if (party is null) return PartyError.Network;

            await StopSessionInternalAsync().ConfigureAwait(false);
            _clock.Reset();
            if (snapshot.ServerTimeMs.HasValue)
            {
                _clock.AddSample(snapshot.ServerTimeMs.Value, sentMark);
            }
            StartSessionInternal(party, snapshot.Party?.Playback);
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("PARTY", $"Requisição Watch Party falhou: {ex.Message}");
            return PartyError.Network;
        }
        finally
        {
            SetState(_state with { Busy = false });
            _gate.Release();
        }
    }

    private void StartSessionInternal(ActiveParty party, PartyPlayback? playback)
    {
        var cts = new CancellationTokenSource();
        _sessionCts = cts;
        _localPresence = null;
        _ignoredWaiting.Clear();
        _waitStartedTicks = null;
        _resumedAtTicks = null;

        var validPlayback = playback is not null && (playback.MediaKey is null || string.Equals(playback.MediaKey, party.Media.Key, StringComparison.Ordinal))
            ? playback
            : null;
        SetPlayback(validPlayback);
        SetSharedStream(null);
        SetState(new PartyUiState(party, Busy: false));

        var ch = new PartyRealtimeChannel(() =>
        {
            var (srv, ses) = _authProvider();
            return (srv.BackendUrl, srv.PublishableKey, ses?.AccessToken ?? string.Empty);
        }, party.Id, party.MemberId);

        ch.BroadcastReceived += (ev, payload) => _ = Task.Run(() => OnBroadcastAsync(ev, payload));
        ch.PresenceChanged += OnPresenceChanged;
        ch.ConnectionChanged += connected => _ = Task.Run(() => OnConnectionChangedAsync(connected));
        _channel = ch;
        ch.Start();

        _ = Task.Run(() => HeartbeatLoopAsync(cts.Token), cts.Token);
        _ = Task.Run(() => RefineClockLoopAsync(cts.Token), cts.Token);
        _ = Task.Run(() => CoordinatorLoopAsync(cts.Token), cts.Token);
    }

    private async Task StopSessionInternalAsync()
    {
        var cts = _sessionCts;
        _sessionCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); cts.Dispose(); } catch { }
        }
        CancelPersist();
        try { _presenceCts?.Cancel(); _presenceCts?.Dispose(); } catch { }
        _presenceCts = null;

        var ch = _channel;
        _channel = null;
        if (ch is not null)
        {
            try { await ch.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        _localPresence = null;
        _ignoredWaiting.Clear();
        _waitStartedTicks = null;
        _resumedAtTicks = null;
        SetPlayback(null);
        SetSharedStream(null);
        SetState(new PartyUiState(null, Busy: false));
    }

    private async Task FinishAsync(PartyEvent ev)
    {
        var partyId = _state.Party?.Id;
        if (string.IsNullOrEmpty(partyId)) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!string.Equals(_state.Party?.Id, partyId, StringComparison.Ordinal)) return;
            await StopSessionInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        EventReceived?.Invoke(ev);
    }

    private async Task OnConnectionChangedAsync(bool connected)
    {
        if (!connected)
        {
            UpdateParty(p =>
            {
                var own = new Dictionary<string, PartyPresence>(StringComparer.Ordinal);
                if (p.Presence.TryGetValue(p.MemberId, out var selfP)) own[p.MemberId] = selfP;
                return p with { Connected = false, Presence = own };
            });
            return;
        }

        UpdateParty(p => p with { Connected = true });
        var party = _state.Party;
        var ch = _channel;
        if (party is null || ch is null) return;

        var ownPresence = _localPresence ?? new PartyPresence { MemberId = party.MemberId, StatusRaw = "browsing" };
        var encodedPresence = EncodeObject(ownPresence);
        try { await ch.TrackPresenceAsync(encodedPresence).ConfigureAwait(false); } catch { }
        try { await ch.SendBroadcastAsync("status", encodedPresence).ConfigureAwait(false); } catch { }
        if (_playback is not null)
        {
            try { await ch.SendBroadcastAsync("state", EncodeObject(_playback)).ConfigureAwait(false); } catch { }
        }
        if (party.IsHost && party.Sharing && _sharedStream is not null)
        {
            await SendStreamAsync(_sharedStream).ConfigureAwait(false);
        }
        await RequestStateAsync(party).ConfigureAwait(false);
    }

    private async Task OnBroadcastAsync(string eventName, JsonObject payload)
    {
        var party = _state.Party;
        if (party is null) return;

        switch (eventName)
        {
            case "state":
                var candidate = Decode<PartyPlayback>(payload);
                if (candidate is not null) AcceptPlayback(candidate);
                break;

            case "state_request":
                if (string.Equals(GetString(payload, "member_id"), party.MemberId, StringComparison.Ordinal)) return;
                if (_channel is not null)
                {
                    var own = _localPresence ?? new PartyPresence { MemberId = party.MemberId, StatusRaw = "browsing" };
                    try { await _channel.SendBroadcastAsync("status", EncodeObject(own)).ConfigureAwait(false); } catch { }
                    if (party.IsHost && party.Sharing && _sharedStream is not null)
                    {
                        await SendStreamAsync(_sharedStream).ConfigureAwait(false);
                    }
                    if (_playback is not null)
                    {
                        try { await _channel.SendBroadcastAsync("state", EncodeObject(_playback)).ConfigureAwait(false); } catch { }
                    }
                }
                break;

            case "status":
                var statusObj = Decode<PartyPresence>(payload);
                if (statusObj is not null && !string.Equals(statusObj.MemberId, party.MemberId, StringComparison.Ordinal))
                {
                    if (statusObj.Status == PartyMemberStatus.Ready)
                    {
                        lock (_stateLock) { _ignoredWaiting.Remove(statusObj.MemberId); }
                    }
                    UpdateParty(p =>
                    {
                        var dict = new Dictionary<string, PartyPresence>(p.Presence, StringComparer.Ordinal)
                        {
                            [statusObj.MemberId] = statusObj
                        };
                        return p with { Presence = dict };
                    });
                }
                break;

            case "control":
                if (payload["host_only"]?.GetValue<bool?>() is bool hostOnly && party.HostOnly != hostOnly)
                {
                    UpdateParty(p => p with { HostOnly = hostOnly });
                    if (!party.IsHost) EventReceived?.Invoke(new PartyEvent.ControlChanged(hostOnly));
                }
                break;

            case "member_joined":
                await RefreshMembersAsync(GetString(payload, "member_id")).ConfigureAwait(false);
                break;

            case "member_left":
                OnMemberLeft(
                    GetString(payload, "member_id"),
                    GetString(payload, "reason"),
                    GetString(payload, "host_member_id"));
                break;

            case "ended":
                if (string.Equals(GetString(payload, "reason"), "disabled", StringComparison.OrdinalIgnoreCase))
                {
                    _available = false;
                    AvailabilityChanged?.Invoke(false);
                }
                await FinishAsync(new PartyEvent.Ended()).ConfigureAwait(false);
                break;

            case "media":
                var mediaNode = payload["media"];
                if (mediaNode is null) return;
                var newMedia = Decode<PartyMedia>(mediaNode);
                if (newMedia is null) return;
                var pbNode = payload["playback"];
                var newPb = pbNode is JsonObject ? Decode<PartyPlayback>(pbNode) : null;
                ApplyMedia(newMedia, newPb);
                break;

            case "stream":
                if (party.IsHost || !string.Equals(GetString(payload, "member_id"), party.HostMemberId, StringComparison.Ordinal)) return;
                var streamNode = payload["stream"];
                var shared = streamNode is not null ? Decode<PartyStream>(streamNode) : null;
                SetSharedStream(shared is not null && PartyCodeHelper.IsShareableStreamUrl(shared.Url) ? shared : null);
                break;
        }
    }

    private void OnPresenceChanged(Dictionary<string, JsonObject> joins, HashSet<string> leaves)
    {
        var party = _state.Party;
        if (party is null) return;

        bool anyLeft = false;
        var readyIds = new List<string>();
        UpdateParty(p =>
        {
            var dict = new Dictionary<string, PartyPresence>(p.Presence, StringComparer.Ordinal);
            foreach (var key in leaves)
            {
                if (string.Equals(key, p.MemberId, StringComparison.Ordinal) || joins.ContainsKey(key)) continue;
                if (dict.Remove(key)) anyLeft = true;
            }

            foreach (var kv in joins)
            {
                if (string.Equals(kv.Key, p.MemberId, StringComparison.Ordinal) || dict.ContainsKey(kv.Key)) continue;
                var decoded = Decode<PartyPresence>(kv.Value) ?? new PartyPresence { MemberId = kv.Key };
                var normalized = decoded with { MemberId = kv.Key };
                dict[kv.Key] = normalized;
                if (normalized.Status == PartyMemberStatus.Ready) readyIds.Add(kv.Key);
            }
            return p with { Presence = dict };
        });

        if (readyIds.Count > 0)
        {
            lock (_stateLock)
            {
                foreach (var id in readyIds) _ignoredWaiting.Remove(id);
            }
        }
        if (anyLeft)
        {
            _ = Task.Run(() => RequestStateAsync(party));
        }
    }

    private void OnMemberLeft(string? memberId, string? reason, string? hostMemberId)
    {
        var party = _state.Party;
        if (party is null || string.IsNullOrEmpty(memberId)) return;

        if (string.Equals(memberId, party.MemberId, StringComparison.Ordinal))
        {
            if (string.Equals(reason, "removed", StringComparison.OrdinalIgnoreCase))
            {
                _ = Task.Run(() => FinishAsync(new PartyEvent.Removed()));
            }
            else
            {
                TriggerRejoinOrFinish();
            }
            return;
        }

        var name = party.FindMember(memberId)?.DisplayName;
        if (string.Equals(memberId, party.HostMemberId, StringComparison.Ordinal))
        {
            SetSharedStream(null);
        }
        UpdateParty(p =>
        {
            var members = p.Members.Where(m => !string.Equals(m.Id, memberId, StringComparison.Ordinal)).ToList();
            var presence = new Dictionary<string, PartyPresence>(p.Presence, StringComparer.Ordinal);
            presence.Remove(memberId);
            return p with
            {
                Members = members,
                Presence = presence,
                HostMemberId = !string.IsNullOrEmpty(hostMemberId) ? hostMemberId : p.HostMemberId
            };
        });
        lock (_stateLock) { _ignoredWaiting.Remove(memberId); }
        if (!string.IsNullOrEmpty(name))
        {
            EventReceived?.Invoke(new PartyEvent.MemberLeft(name));
        }
    }

    private async Task RefreshMembersAsync(string? announceMemberId)
    {
        var party = _state.Party;
        if (party is null) return;
        var snapshot = await RunRemoteAsync(ct => _api.HeartbeatAsync(party.Id, _identityProvider().DeviceId, ct)).ConfigureAwait(false);
        if (snapshot is null) return;
        ApplySnapshot(snapshot);
        var updatedParty = _state.Party;
        var name = updatedParty?.FindMember(announceMemberId)?.DisplayName;
        if (!string.IsNullOrEmpty(announceMemberId) &&
            !string.Equals(announceMemberId, party.MemberId, StringComparison.Ordinal) &&
            !string.IsNullOrEmpty(name))
        {
            EventReceived?.Invoke(new PartyEvent.MemberJoined(name));
        }
    }

    private void ApplySnapshot(PartySnapshot snapshot)
    {
        if (!string.IsNullOrEmpty(snapshot.Error))
        {
            if (string.Equals(snapshot.Error, "not_member", StringComparison.OrdinalIgnoreCase))
            {
                TriggerRejoinOrFinish();
            }
            else if (string.Equals(snapshot.Error, "party_ended", StringComparison.OrdinalIgnoreCase))
            {
                _ = Task.Run(() => FinishAsync(new PartyEvent.Ended()));
            }
            return;
        }

        var info = snapshot.Party;
        if (info is null) return;

        var members = SanitizeMembers(snapshot.Members);
        var memberIds = new HashSet<string>(members.Select(m => m.Id), StringComparer.Ordinal);
        UpdateParty(p =>
        {
            var filteredPresence = p.Presence
                .Where(kv => memberIds.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            return p with
            {
                Members = members,
                HostMemberId = info.HostMemberId,
                MaxMembers = info.MaxMembers,
                HostOnly = info.HostOnly,
                Presence = filteredPresence
            };
        });

        if (!string.Equals(info.Media.Key, _state.Party?.Media.Key, StringComparison.Ordinal))
        {
            ApplyMedia(info.Media, info.Playback);
        }
        else if (info.Playback is not null)
        {
            AcceptPlayback(info.Playback);
        }
    }

    private void ApplyMedia(PartyMedia media, PartyPlayback? playback)
    {
        var party = _state.Party;
        if (party is null) return;
        bool changed = !string.Equals(media.Key, party.Media.Key, StringComparison.Ordinal);
        UpdateParty(p => p with { Media = media });
        if (changed)
        {
            var validPb = playback is not null && (playback.MediaKey is null || string.Equals(playback.MediaKey, media.Key, StringComparison.Ordinal))
                ? playback
                : null;
            SetPlayback(validPb);
            if (!string.Equals(_sharedStream?.MediaKey, media.Key, StringComparison.Ordinal))
            {
                SetSharedStream(null);
            }
            lock (_stateLock)
            {
                _ignoredWaiting.Clear();
                _waitStartedTicks = null;
            }
            EventReceived?.Invoke(new PartyEvent.MediaChanged(media));
        }
        else if (playback is not null)
        {
            AcceptPlayback(playback);
        }
    }

    private void AcceptPlayback(PartyPlayback candidate)
    {
        ActiveParty? party;
        PartyPlayback? current;
        lock (_stateLock)
        {
            party = _state.Party;
            if (party is null) return;
            if (candidate.MediaKey is not null && !string.Equals(candidate.MediaKey, party.Media.Key, StringComparison.Ordinal)) return;
            if (party.HostOnly && !string.Equals(candidate.MemberId, party.HostMemberId, StringComparison.Ordinal)) return;
            current = _playback;
            if (!PartySync.IsNewer(candidate, current)) return;

            if (current is not null && current.Paused && !candidate.Paused)
            {
                _resumedAtTicks = Stopwatch.GetTimestamp();
                if (current.Waiting)
                {
                    foreach (var id in PartySync.WaitingMemberIds(party, new HashSet<string>())) _ignoredWaiting.Add(id);
                }
            }
            _playback = candidate;
        }

        PlaybackChanged?.Invoke(candidate);
        if (string.Equals(candidate.MemberId, party.MemberId, StringComparison.Ordinal)) return;
        var action = PartySync.ActionOf(current, candidate);
        if (!action.HasValue) return;
        var name = party.FindMember(candidate.MemberId)?.DisplayName;
        if (string.IsNullOrEmpty(name)) return;
        NoticeReceived?.Invoke(new PartyNotice(name, action.Value, candidate.PositionMs, candidate.Rate));
    }

    private async Task PublishInternalAsync(bool paused, long positionMs, float rate, bool waiting, long at)
    {
        PartyPlayback next;
        lock (_stateLock)
        {
            var party = _state.Party;
            if (party is null || !party.CanControl) return;
            var current = _playback;
            next = NextPlayback(party, paused, positionMs, rate, waiting, party.Media.Key, at);
            if (current is not null && current.Paused && !paused)
            {
                _resumedAtTicks = Stopwatch.GetTimestamp();
                if (current.Waiting && !waiting)
                {
                    foreach (var id in PartySync.WaitingMemberIds(party, new HashSet<string>())) _ignoredWaiting.Add(id);
                }
            }
            if (!waiting) _waitStartedTicks = null;
            _playback = next;
        }

        PlaybackChanged?.Invoke(next);
        var ch = _channel;
        if (ch is not null)
        {
            try { await ch.SendBroadcastAsync("state", EncodeObject(next)).ConfigureAwait(false); } catch { }
        }
        SchedulePersist();
    }

    private PartyPlayback NextPlayback(ActiveParty party, bool paused, long positionMs, float rate, bool waiting, string mediaKey, long at) =>
        new()
        {
            Seq = (_playback?.Seq ?? 0L) + 1L,
            MemberId = party.MemberId,
            Paused = paused,
            PositionMs = Math.Max(0L, positionMs),
            Rate = Math.Clamp(rate, 0.25f, 4f),
            At = at,
            MediaKey = mediaKey,
            Waiting = waiting
        };

    private void SchedulePersist()
    {
        CancelPersist();
        var cts = new CancellationTokenSource();
        _persistCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(PersistDelay, cts.Token).ConfigureAwait(false);
                var party = _state.Party;
                var playback = _playback;
                if (party is null || playback is null) return;
                var snapshot = await RunRemoteAsync(ct => _api.UpdateAsync(party.Id, _identityProvider().DeviceId, null, playback, ct)).ConfigureAwait(false);
                if (snapshot is not null) ApplySnapshot(snapshot);
            }
            catch { }
        });
    }

    private void CancelPersist()
    {
        try { _persistCts?.Cancel(); _persistCts?.Dispose(); } catch { }
        _persistCts = null;
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(HeartbeatInterval, ct).ConfigureAwait(false);
                var party = _state.Party;
                if (party is null) return;
                var snapshot = await RunRemoteAsync(token => _api.HeartbeatAsync(party.Id, _identityProvider().DeviceId, token)).ConfigureAwait(false);
                if (snapshot is not null) ApplySnapshot(snapshot);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private async Task RefineClockLoopAsync(CancellationToken ct)
    {
        for (int i = 0; i < ClockSamples && !ct.IsCancellationRequested; i++)
        {
            try
            {
                await Task.Delay(ClockSampleGap, ct).ConfigureAwait(false);
                var sent = _clock.Mark();
                var serverMs = await _api.ClockAsync(ct).ConfigureAwait(false);
                _clock.AddSample(serverMs, sent);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private async Task CoordinatorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(CoordinatorTick, ct).ConfigureAwait(false);
                var party = _state.Party;
                if (party is null) return;
                if (!party.Connected) continue;
                if (!string.Equals(PartySync.CoordinatorId(party), party.MemberId, StringComparison.Ordinal))
                {
                    _waitStartedTicks = null;
                    continue;
                }
                PartyPlayback? playback;
                List<string> waiting;
                bool shouldPauseForWait = false;
                bool shouldResumeFromWait = false;
                lock (_stateLock)
                {
                    playback = _playback;
                    if (playback is null) continue;
                    if (playback.MediaKey is not null && !string.Equals(playback.MediaKey, party.Media.Key, StringComparison.Ordinal)) continue;

                    waiting = PartySync.WaitingMemberIds(party, _ignoredWaiting);
                    if (!playback.Paused)
                    {
                        bool graceOver = !_resumedAtTicks.HasValue || ElapsedSince(_resumedAtTicks.Value) > ResumeGrace;
                        if (waiting.Count > 0 && graceOver)
                        {
                            shouldPauseForWait = true;
                            _waitStartedTicks = Stopwatch.GetTimestamp();
                        }
                    }
                    else if (playback.Waiting)
                    {
                        _waitStartedTicks ??= Stopwatch.GetTimestamp();
                        if (waiting.Count == 0 || ElapsedSince(_waitStartedTicks.Value) > WaitLimit)
                        {
                            foreach (var id in waiting) _ignoredWaiting.Add(id);
                            shouldResumeFromWait = true;
                        }
                    }
                }

                if (shouldPauseForWait)
                {
                    var pos = PartySync.ExpectedPositionMs(playback, _clock.NowMs());
                    await PublishInternalAsync(paused: true, positionMs: pos, rate: playback.Rate, waiting: true, at: _clock.NowMs()).ConfigureAwait(false);
                }
                else if (shouldResumeFromWait)
                {
                    await PublishInternalAsync(paused: false, positionMs: playback.PositionMs, rate: playback.Rate, waiting: false, at: _clock.NowMs()).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private void TriggerRejoinOrFinish()
    {
        var party = _state.Party;
        if (party is null) return;
        if (Interlocked.CompareExchange(ref _rejoining, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!string.Equals(_state.Party?.Id, party.Id, StringComparison.Ordinal)) return;
                    var snapshot = await RunRemoteAsync(ct => _api.JoinAsync(party.Code, SanitizeIdentity(_identityProvider()), ct)).ConfigureAwait(false);
                    var rejoined = snapshot is not null && string.IsNullOrEmpty(snapshot.Error) ? ToActiveParty(snapshot) : null;
                    if (rejoined is null)
                    {
                        await StopSessionInternalAsync().ConfigureAwait(false);
                        EventReceived?.Invoke(string.Equals(snapshot?.Error, "removed", StringComparison.OrdinalIgnoreCase)
                            ? new PartyEvent.Removed()
                            : new PartyEvent.Ended());
                        return;
                    }
                    if (string.Equals(rejoined.MemberId, party.MemberId, StringComparison.Ordinal))
                    {
                        UpdateParty(p => p with { Members = rejoined.Members, HostMemberId = rejoined.HostMemberId });
                        return;
                    }
                    var pb = _playback;
                    await StopSessionInternalAsync().ConfigureAwait(false);
                    StartSessionInternal(rejoined, pb);
                }
                finally
                {
                    _gate.Release();
                }
            }
            finally
            {
                Interlocked.Exchange(ref _rejoining, 0);
            }
        });
    }

    private async Task SendStreamAsync(PartyStream? stream)
    {
        var party = _state.Party;
        if (party is null) return;
        SetSharedStream(stream);
        if (_channel is null) return;
        var payload = new JsonObject
        {
            ["member_id"] = party.MemberId,
            ["stream"] = stream is not null ? JsonSerializer.SerializeToNode(stream, PartyApi.JsonOptions) : null
        };
        try { await _channel.SendBroadcastAsync("stream", payload).ConfigureAwait(false); } catch { }
    }

    private async Task RequestStateAsync(ActiveParty party)
    {
        if (_channel is null) return;
        var payload = new JsonObject { ["member_id"] = party.MemberId };
        try { await _channel.SendBroadcastAsync("state_request", payload).ConfigureAwait(false); } catch { }
    }

    private async Task<T?> RunRemoteAsync<T>(Func<CancellationToken, Task<T>> action) where T : class
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            return await action(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("PARTY", $"Chamada remota Watch Party falhou: {ex.Message}");
            return null;
        }
    }

    private ActiveParty? ToActiveParty(PartySnapshot snapshot)
    {
        var info = snapshot.Party;
        if (info is null || string.IsNullOrWhiteSpace(snapshot.MemberId)) return null;
        var (server, _) = _authProvider();
        var inviteLink = server.IsCustom
            ? $"nuvio://party/{info.Code}"
            : $"https://nuvio.tv/party/{info.Code}";
        return new ActiveParty
        {
            Id = info.Id,
            Code = info.Code,
            MemberId = snapshot.MemberId,
            HostMemberId = info.HostMemberId,
            Members = SanitizeMembers(snapshot.Members),
            Presence = new Dictionary<string, PartyPresence>(StringComparer.Ordinal),
            Media = info.Media,
            MaxMembers = info.MaxMembers,
            Connected = false,
            HostOnly = info.HostOnly,
            Sharing = false,
            InviteLink = inviteLink
        };
    }

    private List<PartyMember> SanitizeMembers(List<PartyMember> raw)
    {
        var (server, _) = _authProvider();
        var storagePrefix = $"{server.BackendUrl.TrimEnd('/')}/storage/v1/object/";
        return raw.Select(m => m with
        {
            AvatarUrl = !string.IsNullOrWhiteSpace(m.AvatarUrl) && m.AvatarUrl.StartsWith(storagePrefix, StringComparison.OrdinalIgnoreCase)
                ? m.AvatarUrl
                : null
        }).ToList();
    }

    private static PartyIdentity SanitizeIdentity(PartyIdentity raw)
    {
        var name = string.IsNullOrWhiteSpace(raw.DisplayName) ? DefaultDisplayName : raw.DisplayName.Trim();
        if (name.Length > 40) name = name[..40];
        var avatarUrl = !string.IsNullOrWhiteSpace(raw.AvatarUrl) &&
                        raw.AvatarUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                        raw.AvatarUrl.Length <= 512
            ? raw.AvatarUrl
            : null;
        var color = !string.IsNullOrWhiteSpace(raw.AvatarColor) && HexColorRegex.IsMatch(raw.AvatarColor)
            ? raw.AvatarColor
            : null;
        return new PartyIdentity(raw.DeviceId, name, avatarUrl, color, raw.ProfileIndex);
    }

    private void UpdateParty(Func<ActiveParty, ActiveParty> transform)
    {
        PartyUiState next;
        lock (_stateLock)
        {
            var current = _state.Party;
            if (current is null) return;
            next = _state with { Party = transform(current) };
            _state = next;
        }
        StateChanged?.Invoke(next);
    }

    private void SetState(PartyUiState next)
    {
        lock (_stateLock) { _state = next; }
        StateChanged?.Invoke(next);
    }

    private void SetPlayback(PartyPlayback? next)
    {
        lock (_stateLock) { _playback = next; }
        PlaybackChanged?.Invoke(next);
    }

    private void SetSharedStream(PartyStream? next)
    {
        lock (_stateLock) { _sharedStream = next; }
        SharedStreamChanged?.Invoke(next);
    }

    private static TimeSpan ElapsedSince(long startTicks) =>
        TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - startTicks) / (double)Stopwatch.Frequency);

    private static JsonObject EncodeObject<T>(T obj) =>
        JsonSerializer.SerializeToNode(obj, PartyApi.JsonOptions)?.AsObject() ?? new JsonObject();

    private static T? Decode<T>(JsonNode node)
    {
        try { return node.Deserialize<T>(PartyApi.JsonOptions); }
        catch { return default; }
    }

    private static string? GetString(JsonObject obj, string key) =>
        obj[key]?.GetValue<string?>();

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopSessionInternalAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }
    }
}
