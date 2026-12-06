using System.Diagnostics;
using System.Text.Json;
using CuepointDeck.Core.Logging;

namespace CuepointDeck.Core.Resolume;

public enum ConnectionState { Disconnected, Connecting, Connected }

public sealed class PositionUpdate
{
    public required ClipInfo Clip { get; init; }
    public double PositionMs { get; init; }
    public double Raw { get; init; }
    /// <summary>Stopwatch timestamp when the message was received. Feed this to the playhead estimator.</summary>
    public long Timestamp { get; init; }
}

/// <summary>Owns the link to one Resolume instance: connects, retries every 2 s forever, parses the composition,
/// keeps clip connected states current, streams the watched clip's position, and sends seeks and triggers.
/// All events fire on background threads; the UI marshals to its dispatcher.</summary>
public sealed class ResolumeConnection : IResolumeLink, IAsyncDisposable
{
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private ResolumeSocket? _socket;
    private ResolumeRest? _rest;
    private readonly HashSet<long> _subscribed = new();
    private TaskCompletionSource<Composition>? _compositionArrived;
    private long _watchedClipId;
    private int _sessionCount;

    // ---- the followed clip's transport subscription (position, speed, play direction)
    /// <summary>One change of subscription at a time, so a burst of events (a column launch) can't interleave its
    /// subscribe and unsubscribe messages and leave Resolume unsubscribed from the clip being followed.</summary>
    private readonly SemaphoreSlim _watchGate = new(1, 1);
    /// <summary>The parameter ids Resolume is actually streaming to us for the followed clip. Changed only under
    /// <see cref="_watchGate"/>, after the messages went out on the current session's socket.</summary>
    private long[] _transportParams = Array.Empty<long>();
    private long _lastPositionStamp;
    private long _watchSinceStamp;

    // ---- feedback watchdog
    /// <summary>How long the followed clip may play without a playhead before the app asks Resolume again.</summary>
    public TimeSpan SilenceLimit { get; init; } = TimeSpan.FromSeconds(3);
    private Timer? _watchdog;
    private int _silentStrikes;
    private long _lastRecoveryStamp;
    private double? _positionAtRecovery;

    public string Host { get; }
    public int Port { get; }
    /// <summary>"localhost" is rewritten to 127.0.0.1: Arena listens on IPv4 only and the IPv6 attempt costs 2 s.</summary>
    public string EffectiveHost => Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? "127.0.0.1" : Host;

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;
    public string? ProductInfo { get; private set; }
    public Composition? Composition { get; private set; }
    public ClipInfo? WatchedClip => Composition?.ClipById(Interlocked.Read(ref _watchedClipId));
    public string? LastError { get; private set; }

    public event Action<ConnectionState>? StateChanged;
    public event Action<Composition>? CompositionChanged;
    /// <summary>A clip's connected state changed (launched, cleared, previewing…).</summary>
    public event Action<ClipInfo>? ClipStateChanged;
    public event Action<PositionUpdate>? PositionUpdated;
    /// <summary>Speed or play direction of the watched clip changed.</summary>
    public event Action<ClipInfo>? TransportChanged;

    public ResolumeConnection(string host, int port)
    {
        Host = host;
        Port = port;
    }

    public void Start()
    {
        if (_loop is not null) return;
        _loop = Task.Run(RunAsync);
        var tick = TimeSpan.FromMilliseconds(Math.Clamp(SilenceLimit.TotalMilliseconds / 3, 50, 1000));
        _watchdog = new Timer(_ => CheckFeedback(), null, tick, tick);
    }

    public async Task StopAsync()
    {
        _stop.Cancel();
        _watchdog?.Dispose();
        _socket?.Dispose();
        if (_loop is not null) { try { await _loop.ConfigureAwait(false); } catch { } }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _rest?.Dispose();
        _stop.Dispose();
    }

    // ------------------------------------------------------------------ connect / retry loop

    private async Task RunAsync()
    {
        var ct = _stop.Token;
        bool quiet = false; // after the first failure, keep retrying without spamming the log
        while (!ct.IsCancellationRequested)
        {
            SetState(ConnectionState.Connecting);
            ResolumeSocket? socket = null;
            try
            {
                // One HTTP client for the life of this connection: a new one every 2 s retry would leave a trail of
                // sockets in TIME_WAIT through a long outage.
                _rest ??= new ResolumeRest(EffectiveHost, Port);
                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(5));

                ProductInfo = await _rest.GetProductAsync(connectTimeout.Token).ConfigureAwait(false);

                socket = new ResolumeSocket();
                _compositionArrived = new TaskCompletionSource<Composition>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_subscribed) _subscribed.Clear();
                _transportParams = Array.Empty<long>();   // a new session starts with no subscriptions at all
                socket.RawMessage += OnRawMessage;
                // Known before the handshake completes: Resolume sends the composition straight away, and the
                // subscriptions made in response go out on this socket.
                _socket = socket;
                await socket.ConnectAsync(EffectiveHost, Port, connectTimeout.Token).ConfigureAwait(false);

                var arrived = await Task.WhenAny(_compositionArrived.Task, Task.Delay(10_000, ct)).ConfigureAwait(false);
                if (arrived != _compositionArrived.Task) throw new TimeoutException("Resolume did not send the composition within 10 s");

                _sessionCount++;
                quiet = false;
                LastError = null;
                Log.Info($"Connected to {ProductInfo} at {EffectiveHost}:{Port} (session {_sessionCount})");
                SetState(ConnectionState.Connected);

                var reason = await socket.Closed.ConfigureAwait(false);
                if (!ct.IsCancellationRequested) Log.Warn($"Connection to Resolume lost: {reason}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                LastError = ex.Message;
                if (!quiet) Log.Warn($"Cannot reach Resolume at {EffectiveHost}:{Port}: {ex.Message}. Retrying every {RetryDelay.TotalSeconds:0} s.");
                quiet = true;
            }
            finally
            {
                if (socket is not null) { socket.RawMessage -= OnRawMessage; socket.Dispose(); }
                _socket = null;
                SetState(ConnectionState.Disconnected);
            }

            if (ct.IsCancellationRequested) break;
            try { await Task.Delay(RetryDelay, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        SetState(ConnectionState.Disconnected);
    }

    private void SetState(ConnectionState state)
    {
        if (State == state) return;
        State = state;
        try { StateChanged?.Invoke(state); } catch (Exception ex) { Log.Error("StateChanged handler", ex); }
    }

    // ------------------------------------------------------------------ inbound

    private void OnRawMessage(ReadOnlyMemory<byte> utf8, long stamp)
    {
        // Parsed straight from the socket's buffer and handled before it returns, so nothing here outlives the document
        // and no copy of it is needed. Handlers read the values they need into their own objects.
        JsonDocument doc;
        ParameterMessage msg;
        try
        {
            doc = JsonDocument.Parse(utf8);
            msg = ParameterMessage.Parse(doc.RootElement);
        }
        catch (Exception ex) { Log.Warn($"Unreadable message from Resolume ({utf8.Length} bytes): {ex.Message}"); return; }
        using var _ = doc;

        try
        {
            switch (msg.Type)
            {
                case "composition": HandleComposition(msg.Root); break;
                case "parameter_update":
                case "parameter_subscribed":
                case "parameter_get":
                case "parameter_set": HandleParameter(msg, stamp); break;
                case "error": Log.Warn($"Resolume rejected a request: {msg.Error} ({msg.Path})"); break;
                case "sources_update":
                case "effects_update":
                case "thumbnail_update":
                case "parameter_unsubscribed": break;
                default: Log.Info($"Unhandled message type '{msg.Type}' ({utf8.Length} bytes)"); break;
            }
        }
        catch (Exception ex) { Log.Error($"Handling '{msg.Type}' message", ex); }
    }

    private void HandleComposition(JsonElement root)
    {
        var comp = Composition.Parse(root);
        var previous = Composition;
        Composition = comp;
        Log.Info($"Composition \"{comp.Name}\": {comp.Layers.Count} layers, {comp.Clips.Count(c => !c.IsEmpty)} clips with content" +
                 (previous is null ? "" : " (re-sent after a structural change)"));

        _ = SubscribeConnectedStatesAsync(comp);
        _compositionArrived?.TrySetResult(comp);

        // Keep watching the same clip across the reload (and on a new session, subscribe to it again).
        var watchedId = Interlocked.Read(ref _watchedClipId);
        if (watchedId != 0 && comp.ClipById(watchedId) is null)
        {
            Interlocked.Exchange(ref _watchedClipId, 0);
            Log.Warn("The watched clip is no longer in the composition");
        }
        _ = ApplyWatchAsync(force: false);

        try { CompositionChanged?.Invoke(comp); } catch (Exception ex) { Log.Error("CompositionChanged handler", ex); }
    }

    private async Task SubscribeConnectedStatesAsync(Composition comp)
    {
        var socket = _socket;
        if (socket is null) return;
        int count = 0;
        foreach (var clip in comp.Clips)
        {
            if (clip.IsEmpty || clip.ConnectedParamId == 0) continue;
            if (!MarkSubscribed(clip.ConnectedParamId)) continue;
            try { await socket.SubscribeAsync(ById(clip.ConnectedParamId)).ConfigureAwait(false); count++; }
            catch (Exception ex) { Log.Warn($"Subscribe failed: {ex.Message}"); return; }
        }
        if (count > 0) Log.Info($"Subscribed to {count} clip connected states");
    }

    private bool MarkSubscribed(long id)
    {
        lock (_subscribed) return _subscribed.Add(id);
    }

    private void HandleParameter(ParameterMessage msg, long stamp)
    {
        var comp = Composition;
        if (comp is null || msg.Id == 0) return;

        var clip = comp.ByPositionParam(msg.Id);
        if (clip is not null)
        {
            if (msg.Number is not double raw) return;
            var ms = clip.RawToMs(raw);
            clip.PositionMs = ms;
            clip.PositionTimestamp = stamp;
            if (clip.ClipId == Interlocked.Read(ref _watchedClipId))
            {
                Volatile.Write(ref _lastPositionStamp, stamp);
                if (Volatile.Read(ref _silentStrikes) > 0)
                {
                    Interlocked.Exchange(ref _silentStrikes, 0);
                    Log.Info($"Resolume is answering for {clip.Display} again");
                }
                try { PositionUpdated?.Invoke(new PositionUpdate { Clip = clip, PositionMs = ms, Raw = raw, Timestamp = stamp }); }
                catch (Exception ex) { Log.Error("PositionUpdated handler", ex); }
            }
            return;
        }

        clip = comp.ByConnectedParam(msg.Id);
        if (clip is not null)
        {
            var state = msg.ValueString;
            if (state == clip.ConnectedState) return;
            var before = clip.ConnectedState;
            clip.ConnectedState = state;
            Log.Info($"Clip {clip.Display}: {before} -> {state}");
            try { ClipStateChanged?.Invoke(clip); } catch (Exception ex) { Log.Error("ClipStateChanged handler", ex); }
            return;
        }

        clip = comp.BySpeedParam(msg.Id);
        if (clip is not null)
        {
            if (msg.Number is double s && Math.Abs(s - clip.Speed) > 1e-9)
            {
                clip.Speed = s;
                Log.Info($"Clip {clip.Display} speed -> {s:0.###}");
                try { TransportChanged?.Invoke(clip); } catch (Exception ex) { Log.Error("TransportChanged handler", ex); }
            }
            return;
        }

        clip = comp.ByPlayDirectionParam(msg.Id);
        if (clip is not null)
        {
            var dir = msg.ValueString;
            if (dir != clip.PlayDirection)
            {
                clip.PlayDirection = dir;
                Log.Info($"Clip {clip.Display} play direction -> {dir}");
                try { TransportChanged?.Invoke(clip); } catch (Exception ex) { Log.Error("TransportChanged handler", ex); }
            }
        }
    }

    // ------------------------------------------------------------------ watching

    /// <summary>Streams position, speed and play direction for one clip (the live song). Pass null to stop.
    /// The newest request wins: requests made while an earlier one is still being sent are folded into it.</summary>
    public Task WatchClipAsync(ClipInfo? clip)
    {
        Interlocked.Exchange(ref _watchedClipId, clip?.ClipId ?? 0);
        return ApplyWatchAsync(force: false);
    }

    /// <summary>Makes Resolume's transport subscription match the clip to follow: unsubscribes what is no longer
    /// wanted, subscribes what is missing. With <paramref name="force"/>, subscribes the followed clip's parameters
    /// again even if they should already be streaming (the watchdog's first remedy).</summary>
    private async Task ApplyWatchAsync(bool force)
    {
        await _watchGate.WaitAsync().ConfigureAwait(false);
        var socket = _socket;
        try
        {
            if (socket is null || !socket.IsOpen) return;
            var clip = WatchedClip;
            var want = clip is null ? Array.Empty<long>()
                     : new[] { clip.PositionParamId, clip.SpeedParamId, clip.PlayDirectionParamId }.Where(id => id != 0).Distinct().ToArray();
            var have = _transportParams;
            if (!force && want.SequenceEqual(have)) return;

            foreach (var id in have.Except(want))
                await socket.UnsubscribeAsync(ById(id)).ConfigureAwait(false);
            foreach (var id in force ? want : want.Except(have))
                await socket.SubscribeAsync(ById(id)).ConfigureAwait(false);

            // Only record it if this is still the session the messages went out on.
            if (ReferenceEquals(_socket, socket)) _transportParams = want;
            Volatile.Write(ref _watchSinceStamp, Stopwatch.GetTimestamp());
            if (clip is not null && !force)
                Log.Info($"Watching {clip.Display} (position id {clip.PositionParamId}, range {clip.PosMin}..{clip.PosMax}, duration {clip.DurationMs:0} ms)");
        }
        catch (Exception ex)
        {
            // State unknown: start from nothing, so the next attempt subscribes everything again.
            if (ReferenceEquals(_socket, socket)) _transportParams = Array.Empty<long>();
            Log.Warn($"Watch failed: {ex.Message}");
        }
        finally { _watchGate.Release(); }
    }

    /// <summary>
    /// About once a second: if the followed clip is live and playing but no playhead has arrived for
    /// <see cref="SilenceLimit"/>, subscribe to it again; if that twice brings nothing, reconnect. Reconnecting only
    /// renews this app's link: Resolume's output is never touched. A paused clip is silent by design and is skipped.
    /// </summary>
    private void CheckFeedback()
    {
        try
        {
            if (State != ConnectionState.Connected || _socket is not { IsOpen: true } socket) return;
            var clip = WatchedClip;
            if (clip is null || !clip.IsConnected || clip.IsPaused || Math.Abs(clip.Speed) < 1e-6 || clip.PositionParamId == 0) return;

            var now = Stopwatch.GetTimestamp();
            var last = Math.Max(Volatile.Read(ref _lastPositionStamp), Volatile.Read(ref _watchSinceStamp));
            var silentMs = Playback.PlayheadEstimator.TicksToMs(now - last);
            if (silentMs < SilenceLimit.TotalMilliseconds) return;
            var lastRecovery = Volatile.Read(ref _lastRecoveryStamp);
            if (Playback.PlayheadEstimator.TicksToMs(now - lastRecovery) < SilenceLimit.TotalMilliseconds) return;
            // Resolume answered the last check, with the playhead where it was: the clip is holding still (stopped at
            // its end, say), not lost. Nothing to fix until it moves again.
            if (lastRecovery != 0 && Volatile.Read(ref _lastPositionStamp) > lastRecovery
                && clip.PositionMs is double p && _positionAtRecovery is double held && Math.Abs(p - held) < 1)
                return;
            Volatile.Write(ref _lastRecoveryStamp, now);
            _positionAtRecovery = clip.PositionMs;

            var strikes = Interlocked.Increment(ref _silentStrikes);
            if (strikes <= 2)
            {
                Log.Warn($"No playhead from {clip.Display} for {silentMs / 1000:0.0} s while it plays; subscribing to it again");
                _ = ApplyWatchAsync(force: true);
            }
            else
            {
                Log.Warn($"Still no playhead from {clip.Display}; reconnecting to Resolume (output is not affected)");
                Interlocked.Exchange(ref _silentStrikes, 0);
                socket.Dispose();   // the connect loop notices, waits 2 s and starts a fresh session
            }
        }
        catch (Exception ex) { Log.Error("Feedback check", ex); }
    }

    // ------------------------------------------------------------------ outbound

    public bool CanSend => State == ConnectionState.Connected && _socket?.IsOpen == true;

    /// <summary>Seek: writes the clip's position parameter. Sub-millisecond locally, see docs/RESOLUME_NOTES.md §5.</summary>
    public async Task SetPositionMsAsync(ClipInfo clip, double ms)
    {
        var socket = _socket ?? throw new InvalidOperationException("Not connected to Resolume");
        var raw = clip.MsToRaw(Math.Clamp(ms, 0, Math.Max(0, clip.DurationMs)));
        await socket.SetAsync(ById(clip.PositionParamId), raw).ConfigureAwait(false);
    }

    /// <summary>Connect (launch) a clip: the same as clicking it in Resolume.</summary>
    public async Task ConnectClipAsync(ClipInfo clip)
    {
        var socket = _socket ?? throw new InvalidOperationException("Not connected to Resolume");
        await socket.TriggerAsync(clip.ConnectPath).ConfigureAwait(false);
    }

    public async Task ConnectColumnAsync(int column)
    {
        var socket = _socket ?? throw new InvalidOperationException("Not connected to Resolume");
        await socket.TriggerAsync($"/composition/columns/{column}/connect").ConfigureAwait(false);
    }

    /// <summary>Sets the clip's position in-point (REST; the WebSocket only writes values). Used by the flash-free launch order.</summary>
    public async Task<int> SetInPointMsAsync(ClipInfo clip, double ms)
    {
        var rest = _rest ?? throw new InvalidOperationException("Not connected to Resolume");
        return await rest.SetParameterFieldsAsync(clip.PositionParamId, new { @in = clip.MsToRaw(ms) }).ConfigureAwait(false);
    }

    public async Task SetParameterAsync(long parameterId, object value)
    {
        var socket = _socket ?? throw new InvalidOperationException("Not connected to Resolume");
        await socket.SetAsync(ById(parameterId), value).ConfigureAwait(false);
    }

    public static string ById(long id) => $"/parameter/by-id/{id}";
}
