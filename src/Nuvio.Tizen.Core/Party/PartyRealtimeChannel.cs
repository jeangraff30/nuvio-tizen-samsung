using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nuvio.Tizen.Core.Diagnostics;

namespace Nuvio.Tizen.Core.Party;

/// <summary>
/// Pure .NET WebSocket client for Supabase Realtime Phoenix Channels v1
/// matching NuvioTV Android PartyChannel.kt (private topic, broadcast, presence).
/// </summary>
internal sealed class PartyRealtimeChannel : IAsyncDisposable
{
    private readonly Func<(string BackendUrl, string PublishableKey, string AccessToken)> _credentialsProvider;
    private readonly string _topic;
    private readonly string _memberId;

    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private int _refCounter;
    private volatile bool _subscribed;
    private string? _lastAccessToken;

    public bool IsConnected => _subscribed && _ws?.State == WebSocketState.Open;

    public event Action<string, JsonObject>? BroadcastReceived;
    public event Action<Dictionary<string, JsonObject>, HashSet<string>>? PresenceChanged;
    public event Action<bool>? ConnectionChanged;

    public PartyRealtimeChannel(
        Func<(string BackendUrl, string PublishableKey, string AccessToken)> credentialsProvider,
        string partyId,
        string memberId)
    {
        _credentialsProvider = credentialsProvider;
        _topic = $"realtime:watch-party:{partyId}";
        _memberId = memberId;
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        _runTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    public async Task SendBroadcastAsync(string eventName, JsonObject payload, CancellationToken ct = default)
    {
        if (!IsConnected) return;
        var msg = new JsonObject
        {
            ["topic"] = _topic,
            ["event"] = "broadcast",
            ["payload"] = new JsonObject
            {
                ["type"] = "broadcast",
                ["event"] = eventName,
                ["payload"] = CloneJsonObject(payload)
            },
            ["ref"] = NextRef()
        };
        await SendRawAsync(msg.ToJsonString(), ct).ConfigureAwait(false);
    }

    public async Task TrackPresenceAsync(JsonObject payload, CancellationToken ct = default)
    {
        if (!IsConnected) return;
        var msg = new JsonObject
        {
            ["topic"] = _topic,
            ["event"] = "presence",
            ["payload"] = new JsonObject
            {
                ["type"] = "presence",
                ["event"] = "track",
                ["payload"] = CloneJsonObject(payload)
            },
            ["ref"] = NextRef()
        };
        await SendRawAsync(msg.ToJsonString(), ct).ConfigureAwait(false);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        int backoffMs = 1000;
        while (!ct.IsCancellationRequested)
        {
            ClientWebSocket? ws = null;
            CancellationTokenSource? hbCts = null;
            try
            {
                var (backendUrl, publishableKey, accessToken) = _credentialsProvider();
                if (string.IsNullOrWhiteSpace(backendUrl) || string.IsNullOrWhiteSpace(publishableKey) || string.IsNullOrWhiteSpace(accessToken))
                {
                    await Task.Delay(2500, ct).ConfigureAwait(false);
                    continue;
                }

                var wsUrl = BuildRealtimeWebSocketUrl(backendUrl, publishableKey);
                ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                try { ws.Options.SetRequestHeader("User-Agent", "NuvioTV/Tizen"); } catch { }
                _ws = ws;

                await ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);
                backoffMs = 1000;

                _lastAccessToken = accessToken;
                await SendJoinAsync(accessToken, ct).ConfigureAwait(false);

                hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _ = Task.Run(() => HeartbeatLoopAsync(hbCts.Token), hbCts.Token);

                await ReceiveLoopAsync(ws, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                NuvioDiagnosticsLog.Write("PARTY_WS", $"Realtime desconectado: {ex.Message}");
            }
            finally
            {
                if (_subscribed)
                {
                    _subscribed = false;
                    try { ConnectionChanged?.Invoke(false); } catch { }
                }
                if (hbCts is not null)
                {
                    try { hbCts.Cancel(); hbCts.Dispose(); } catch { }
                }
                if (ws is not null)
                {
                    try { ws.Dispose(); } catch { }
                    if (ReferenceEquals(_ws, ws)) _ws = null;
                }
            }

            if (ct.IsCancellationRequested) break;
            try
            {
                await Task.Delay(backoffMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            backoffMs = Math.Min(backoffMs * 2, 8000);
        }
    }

    private async Task SendJoinAsync(string accessToken, CancellationToken ct)
    {
        var joinMsg = new JsonObject
        {
            ["topic"] = _topic,
            ["event"] = "phx_join",
            ["payload"] = new JsonObject
            {
                ["config"] = new JsonObject
                {
                    ["broadcast"] = new JsonObject
                    {
                        ["ack"] = false,
                        ["self"] = false
                    },
                    ["presence"] = new JsonObject
                    {
                        ["key"] = _memberId
                    },
                    ["private"] = true
                },
                ["access_token"] = accessToken
            },
            ["ref"] = NextRef()
        };
        await SendRawAsync(joinMsg.ToJsonString(), ct).ConfigureAwait(false);
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(25_000, ct).ConfigureAwait(false);
                var hb = new JsonObject
                {
                    ["topic"] = "phoenix",
                    ["event"] = "heartbeat",
                    ["payload"] = new JsonObject(),
                    ["ref"] = NextRef()
                };
                await SendRawAsync(hb.ToJsonString(), ct).ConfigureAwait(false);

                if (_subscribed)
                {
                    var (_, _, latestToken) = _credentialsProvider();
                    if (!string.IsNullOrWhiteSpace(latestToken) && !string.Equals(latestToken, _lastAccessToken, StringComparison.Ordinal))
                    {
                        _lastAccessToken = latestToken;
                        var tokenMsg = new JsonObject
                        {
                            ["topic"] = _topic,
                            ["event"] = "access_token",
                            ["payload"] = new JsonObject { ["access_token"] = latestToken },
                            ["ref"] = NextRef()
                        };
                        await SendRawAsync(tokenMsg.ToJsonString(), ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch { break; }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return;
                if (result.Count > 0) ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0) continue;
            var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            HandleMessage(text);
        }
    }

    private void HandleMessage(string rawJson)
    {
        try
        {
            var root = JsonNode.Parse(rawJson)?.AsObject();
            if (root is null) return;

            var topic = root["topic"]?.GetValue<string>();
            var ev = root["event"]?.GetValue<string>();
            if (!string.Equals(topic, _topic, StringComparison.Ordinal)) return;

            var payload = root["payload"] as JsonObject;
            if (string.Equals(ev, "phx_reply", StringComparison.Ordinal))
            {
                var status = payload?["status"]?.GetValue<string>();
                if (string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    if (!_subscribed)
                    {
                        _subscribed = true;
                        NuvioDiagnosticsLog.Write("PARTY_WS", $"Realtime conectado e inscrito em {_topic}");
                        ConnectionChanged?.Invoke(true);
                    }
                }
                else if (string.Equals(status, "error", StringComparison.OrdinalIgnoreCase))
                {
                    NuvioDiagnosticsLog.Write("PARTY_WS", $"phx_reply error: {payload?.ToJsonString()}");
                    if (!_subscribed)
                    {
                        try { _ws?.Abort(); } catch { }
                    }
                }
                return;
            }

            if (string.Equals(ev, "phx_close", StringComparison.Ordinal) ||
                string.Equals(ev, "phx_error", StringComparison.Ordinal))
            {
                if (_subscribed)
                {
                    _subscribed = false;
                    ConnectionChanged?.Invoke(false);
                }
                return;
            }

            if (string.Equals(ev, "broadcast", StringComparison.Ordinal) && payload is not null)
            {
                var innerEvent = payload["event"]?.GetValue<string>();
                var innerPayload = payload["payload"] as JsonObject;
                if (!string.IsNullOrWhiteSpace(innerEvent) && innerPayload is not null)
                {
                    BroadcastReceived?.Invoke(innerEvent, innerPayload);
                }
                return;
            }

            if (string.Equals(ev, "presence_state", StringComparison.Ordinal) && payload is not null)
            {
                var joins = ExtractPresenceEntries(payload);
                PresenceChanged?.Invoke(joins, new HashSet<string>(StringComparer.Ordinal));
                return;
            }

            if (string.Equals(ev, "presence_diff", StringComparison.Ordinal) && payload is not null)
            {
                var joins = payload["joins"] is JsonObject jObj
                    ? ExtractPresenceEntries(jObj)
                    : new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                var leaves = new HashSet<string>(StringComparer.Ordinal);
                if (payload["leaves"] is JsonObject lObj)
                {
                    foreach (var kv in lObj)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key)) leaves.Add(kv.Key);
                    }
                }
                PresenceChanged?.Invoke(joins, leaves);
            }
        }
        catch (Exception ex)
        {
            NuvioDiagnosticsLog.Write("PARTY_WS", $"Erro ao processar mensagem Realtime: {ex.Message}");
        }
    }

    private static Dictionary<string, JsonObject> ExtractPresenceEntries(JsonObject map)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var kv in map)
        {
            if (string.IsNullOrWhiteSpace(kv.Key)) continue;
            if (kv.Value is JsonObject entryObj &&
                entryObj["metas"] is JsonArray metas &&
                metas.Count > 0 &&
                metas[0] is JsonObject firstMeta)
            {
                result[kv.Key] = CloneJsonObject(firstMeta);
            }
            else
            {
                result[kv.Key] = new JsonObject();
            }
        }
        return result;
    }

    private static JsonObject CloneJsonObject(JsonObject obj) =>
        obj.Parent is null ? obj : (JsonNode.Parse(obj.ToJsonString())?.AsObject() ?? new JsonObject());

    private async Task SendRawAsync(string text, CancellationToken ct)
    {
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        await _sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private string NextRef() => Interlocked.Increment(ref _refCounter).ToString();

    private static string BuildRealtimeWebSocketUrl(string backendUrl, string publishableKey)
    {
        var trimmed = backendUrl.Trim().TrimEnd('/');
        var wsBase = trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? "wss://" + trimmed["https://".Length..]
            : trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "ws://" + trimmed["http://".Length..]
                : "wss://" + trimmed;
        // Match NuvioTV Android RealtimeUrl.kt: ?nuvio_realtime=1 is required by the gateway (otherwise HTTP 410)
        return $"{wsBase}/realtime/v1/websocket?nuvio_realtime=1&apikey={Uri.EscapeDataString(publishableKey)}&vsn=1.0.0";
    }

    public async ValueTask DisposeAsync()
    {
        var cts = _cts;
        _cts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try
            {
                var ws = _ws;
                if (ws is not null && ws.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "leave", closeCts.Token).ConfigureAwait(false);
                }
            }
            catch { }
            if (_runTask is not null)
            {
                try { await Task.WhenAny(_runTask, Task.Delay(600)).ConfigureAwait(false); } catch { }
            }
            cts.Dispose();
        }
        _sendGate.Dispose();
    }
}
