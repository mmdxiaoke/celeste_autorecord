using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CelesteAutoRecord.Core;

public interface IObsClient : IAsyncDisposable
{
    event Action<Exception>? Disconnected;
    Task ConnectAsync(RecorderConfig config, CancellationToken token);
    Task<JsonElement> RequestAsync(string type, object? data = null, CancellationToken token = default);
}

public interface IObsStopClock
{
    double? StoppingObservedAt { get; }
}

public sealed class ObsClient : IObsClient, IObsStopClock
{
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim sending = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> pending = new();
    private readonly CancellationTokenSource lifetime = new();
    private Task? reader;
    private double stoppingObservedAt;
    public double? StoppingObservedAt => Volatile.Read(ref stoppingObservedAt) is > 0 and var time ? time : null;
    public event Action<Exception>? Disconnected;
    public async Task ConnectAsync(RecorderConfig config, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var host = config.ObsHost == "::1" ? "[::1]" : config.ObsHost;
        await socket.ConnectAsync(new Uri($"ws://{host}:{config.ObsPort}"), timeout.Token);
        var hello = await ReceiveAsync(timeout.Token);
        if (hello.GetProperty("op").GetInt32() != 0) throw new InvalidDataException("OBS did not send Hello.");
        string? authentication = null;
        if (hello.GetProperty("d").TryGetProperty("authentication", out var auth)) {
            var secret = Hash(config.ObsPassword + auth.GetProperty("salt").GetString());
            authentication = Hash(secret + auth.GetProperty("challenge").GetString());
        }
        await SendAsync(new { op = 1, d = new { rpcVersion = 1, authentication, eventSubscriptions = 64 } }, timeout.Token);
        var identified = await ReceiveAsync(timeout.Token);
        if (identified.GetProperty("op").GetInt32() != 2) throw new InvalidDataException("OBS authentication failed.");
        reader = ReadLoopAsync();
    }
    public async Task<JsonElement> RequestAsync(string type, object? data = null, CancellationToken token = default)
    {
        if (type == "StartRecord") Volatile.Write(ref stoppingObservedAt, 0);
        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!pending.TryAdd(id, completion)) throw new InvalidOperationException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try {
            await SendAsync(new { op = 6, d = new { requestType = type, requestId = id, requestData = data ?? new { } } }, timeout.Token);
            var response = await completion.Task.WaitAsync(timeout.Token);
            var status = response.GetProperty("requestStatus");
            if (!status.GetProperty("result").GetBoolean()) {
                var comment = status.TryGetProperty("comment", out var c) ? c.GetString() : "Request failed";
                throw new InvalidOperationException($"OBS {type}: {comment} ({status.GetProperty("code")})");
            }
            return response.TryGetProperty("responseData", out var result) ? result.Clone() : JsonSerializer.SerializeToElement(new { });
        } finally { pending.TryRemove(id, out _); }
    }
    private static string Hash(string value) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private async Task SendAsync(object value, CancellationToken token)
    {
        await sending.WaitAsync(token);
        try { await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(), WebSocketMessageType.Text, true, token); }
        finally { sending.Release(); }
    }
    private async Task<JsonElement> ReceiveAsync(CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var bytes = new byte[8192];
        ValueWebSocketReceiveResult part;
        do {
            part = await socket.ReceiveAsync(bytes.AsMemory(), token);
            if (part.MessageType == WebSocketMessageType.Close) throw new IOException("OBS disconnected; check the WebSocket password and OBS status.");
            if (part.MessageType != WebSocketMessageType.Text) throw new InvalidDataException("Unexpected OBS binary message.");
            buffer.Write(bytes, 0, part.Count);
            if (buffer.Length > 2 * 1024 * 1024) throw new InvalidDataException("OBS message too large.");
        } while (!part.EndOfMessage);
        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }
    private async Task ReadLoopAsync()
    {
        try {
            while (!lifetime.IsCancellationRequested) {
                var message = await ReceiveAsync(lifetime.Token);
                if (message.GetProperty("op").GetInt32() == 7) {
                    var data = message.GetProperty("d");
                    if (pending.TryGetValue(data.GetProperty("requestId").GetString()!, out var result)) result.TrySetResult(data.Clone());
                } else if (message.GetProperty("op").GetInt32() == 5) {
                    var data = message.GetProperty("d");
                    if (data.TryGetProperty("eventType", out var kind) && kind.GetString() == "RecordStateChanged" &&
                        data.TryGetProperty("eventData", out var payload) && payload.TryGetProperty("outputState", out var state) &&
                        state.GetString() == "OBS_WEBSOCKET_OUTPUT_STOPPING")
                        Volatile.Write(ref stoppingObservedAt, RecordClock.Now);
                }
            }
        } catch (Exception ex) {
            foreach (var completion in pending.Values) completion.TrySetException(ex);
            if (!lifetime.IsCancellationRequested) Disconnected?.Invoke(ex);
        }
    }
    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        socket.Abort();
        if (reader != null) await reader;
        socket.Dispose();
        lifetime.Dispose();
    }
}
