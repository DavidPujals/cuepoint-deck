using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CuepointDeck.Core.Tests;

/// <summary>
/// A stand-in for Arena's web server on 127.0.0.1: answers GET /api/v1/product, accepts the WebSocket at /api/v1,
/// sends a small composition, honours subscribe/unsubscribe by id and streams position updates at 100 Hz for
/// subscribed, playing clips. It can also lose subscriptions or ignore subscribes, the faults the app must survive.
/// </summary>
public sealed class FakeResolume : IAsyncDisposable
{
    public sealed record FakeClip(int Layer, int Column, long ClipId, long ConnectId, long PositionId, long SpeedId, long DirectionId, string Name)
    {
        public double PositionMs;
        public bool Playing = true;
    }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _tasks = new();
    private readonly ConcurrentDictionary<long, byte> _subscribed = new();
    private WebSocket? _ws;
    private readonly SemaphoreSlim _send = new(1, 1);
    private int _connections;

    public List<FakeClip> Clips { get; } = new();
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int Connections => Volatile.Read(ref _connections);
    /// <summary>When set, subscribe requests are acknowledged by nothing and change nothing.</summary>
    public volatile bool IgnoreSubscribes;
    public ConcurrentQueue<string> Received { get; } = new();

    public FakeResolume()
    {
        long id = 1_000_000;
        foreach (var layer in new[] { 1, 3, 4, 5 })
            foreach (var column in new[] { 1, 2 })
                Clips.Add(new FakeClip(layer, column, ++id, ++id, layer == 5 ? 0 : ++id, ++id, ++id, $"L{layer}C{column}"));
        _listener.Start();
        _tasks.Add(Task.Run(AcceptLoop));
        _tasks.Add(Task.Run(StreamLoop));
    }

    public FakeClip At(int layer, int column) => Clips.Single(c => c.Layer == layer && c.Column == column);
    public bool IsSubscribed(long id) => _subscribed.ContainsKey(id);
    public IReadOnlyCollection<long> Subscriptions => _subscribed.Keys.ToList();

    /// <summary>Resolume quietly stops sending this parameter (what the app saw in the field).</summary>
    public void Drop(long id) => _subscribed.TryRemove(id, out _);

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
            catch { return; }
            _tasks.Add(Task.Run(() => Serve(client)));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using var tcp = client;
        var stream = client.GetStream();
        var header = await ReadHeader(stream);
        if (header is null) return;
        var lines = header.Split("\r\n");
        if (lines[0].StartsWith("GET /api/v1/product"))
        {
            var body = """{"name":"Arena","major":7,"minor":29,"micro":0,"revision":1}""";
            var bytes = Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
            await stream.WriteAsync(bytes);
            return;
        }
        var key = lines.FirstOrDefault(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))?.Split(':', 2)[1].Trim();
        if (key is null) return;
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));

        var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
        _subscribed.Clear();      // a new session starts with nothing subscribed, as in Arena
        IgnoreSubscribes = false; // and whatever was stuck in the old session is gone
        _ws = ws;
        Interlocked.Increment(ref _connections);
        await Send(ws, CompositionJson());

        var buffer = new byte[16 * 1024];
        try
        {
            while (ws.State == WebSocketState.Open && !_stop.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(buffer, _stop.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                var text = Encoding.UTF8.GetString(buffer, 0, r.Count);
                Received.Enqueue(text);
                using var doc = JsonDocument.Parse(text);
                var action = doc.RootElement.GetProperty("action").GetString();
                var param = doc.RootElement.GetProperty("parameter").GetString() ?? "";
                if (!param.StartsWith("/parameter/by-id/")) continue;
                var id = long.Parse(param["/parameter/by-id/".Length..]);
                if (action == "subscribe" && !IgnoreSubscribes)
                {
                    _subscribed[id] = 0;
                    var clip = Clips.FirstOrDefault(c => c.PositionId == id);
                    if (clip is not null) await Send(ws, Update("parameter_subscribed", id, clip.PositionMs));
                }
                else if (action == "unsubscribe") _subscribed.TryRemove(id, out _);
            }
        }
        catch { }
    }

    /// <summary>100 Hz: every playing clip advances; subscribed positions are sent.</summary>
    private async Task StreamLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await Task.Delay(10, _stop.Token); } catch { return; }
            foreach (var c in Clips.Where(c => c.Playing)) c.PositionMs += 10;
            var ws = _ws;
            if (ws is not { State: WebSocketState.Open }) continue;
            foreach (var c in Clips)
                if (c.PositionId != 0 && c.Playing && _subscribed.ContainsKey(c.PositionId))
                    try { await Send(ws, Update("parameter_update", c.PositionId, c.PositionMs)); } catch { }
        }
    }

    private static string Update(string type, long id, double value)
        => JsonSerializer.Serialize(new { type, id, value, min = 0.0, max = 300_000.0, path = "/composition/layers/x/clips/y/transport/position" });

    private string CompositionJson()
    {
        object P(long id, object value) => new { id, value };
        var layers = new[] { 1, 2, 3, 4, 5 }.Select(l => new
        {
            id = 10 + l,
            name = P(20 + l, $"Layer {l}"),
            clips = new[] { 1, 2 }.Select(col =>
            {
                var c = Clips.FirstOrDefault(x => x.Layer == l && x.Column == col);
                if (c is null) return (object)new { id = 30 + l * 10 + col, name = P(0, ""), connected = P(0, "Empty") };
                return new
                {
                    id = c.ClipId,
                    name = P(0, c.Name),
                    connected = P(c.ConnectId, "Disconnected"),
                    video = new { fileinfo = new { path = $@"D:\Media\{c.Name}.mov", duration_ms = 300_000.0, framerate = new { num = 25, denom = 1 }, exists = true } },
                    transport = new
                    {
                        position = c.PositionId == 0 ? null : new { id = c.PositionId, min = 0.0, max = 300_000.0, value = c.PositionMs },
                        controls = new { speed = P(c.SpeedId, 1.0), playdirection = P(c.DirectionId, ">"), playmodeaway = P(0, "Restart") },
                    },
                };
            }).ToArray(),
        }).ToArray();
        return JsonSerializer.Serialize(new { name = P(1, "Fake"), layers, columns = new[] { new { id = 91, name = P(92, "Song A") }, new { id = 93, name = P(94, "Song B") } } });
    }

    /// <summary>Tells the app a clip's connected state changed, as Arena does.</summary>
    public Task SetConnected(FakeClip clip, string state)
        => _ws is { } ws ? Send(ws, JsonSerializer.Serialize(new { type = "parameter_update", id = clip.ConnectId, value = state, path = "/connect" })) : Task.CompletedTask;

    private async Task Send(WebSocket ws, string json)
    {
        await _send.WaitAsync();
        try { await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { _send.Release(); }
    }

    private static async Task<string?> ReadHeader(NetworkStream stream)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (!sb.ToString().EndsWith("\r\n\r\n"))
        {
            if (await stream.ReadAsync(one) == 0) return null;
            sb.Append((char)one[0]);
            if (sb.Length > 16_384) return null;
        }
        return sb.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try { _ws?.Abort(); } catch { }
        try { await Task.WhenAll(_tasks.ToArray()).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }
}
