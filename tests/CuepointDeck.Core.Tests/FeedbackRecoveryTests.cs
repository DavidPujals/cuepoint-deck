using System.Diagnostics;
using CuepointDeck.Core.Resolume;
using Xunit;

namespace CuepointDeck.Core.Tests;

/// <summary>The link to Resolume against <see cref="FakeResolume"/>: subscriptions settle on the clip that was asked
/// for last however fast the requests come, and a playhead that stops arriving is recovered without a restart.</summary>
public class FeedbackRecoveryTests
{
    private static async Task Until(Func<bool> condition, double seconds, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed.TotalSeconds > seconds) throw new Xunit.Sdk.XunitException($"Timed out after {seconds} s waiting for {what}");
            await Task.Delay(20);
        }
    }

    private static async Task<ResolumeConnection> Connect(FakeResolume fake)
    {
        var conn = new ResolumeConnection("127.0.0.1", fake.Port) { SilenceLimit = TimeSpan.FromMilliseconds(600) };
        conn.Start();
        await Until(() => conn.State == ConnectionState.Connected && conn.Composition is not null, 10, "the connection");
        return conn;
    }

    private static ClipInfo Clip(ResolumeConnection conn, int layer, int column) => conn.Composition!.Clips.Single(c => c.Layer == layer && c.Column == column);

    [Fact]
    public async Task A_burst_of_watch_requests_ends_subscribed_to_the_last_clip_only()
    {
        await using var fake = new FakeResolume();
        var conn = await Connect(fake);
        try
        {
            var l3 = Clip(conn, 3, 1); var l4 = Clip(conn, 4, 1); var l5 = Clip(conn, 5, 1); var other = Clip(conn, 4, 2);
            // The order a column launch produced in the field, fired without waiting, several times over.
            for (int round = 0; round < 5; round++)
                await Task.WhenAll(conn.WatchClipAsync(l3), conn.WatchClipAsync(l4), conn.WatchClipAsync(l5), conn.WatchClipAsync(other), conn.WatchClipAsync(l4));

            var wanted = new[] { l4.PositionParamId, l4.SpeedParamId, l4.PlayDirectionParamId };
            await Until(() => wanted.All(fake.IsSubscribed), 3, "the song clip's subscriptions");
            await Task.Delay(200);   // anything still in flight lands
            var transportIds = fake.Clips.SelectMany(c => new[] { c.PositionId, c.SpeedId, c.DirectionId }).Where(id => id != 0).ToHashSet();
            Assert.Equal(wanted.OrderBy(x => x), fake.Subscriptions.Where(transportIds.Contains).OrderBy(x => x));
        }
        finally { await conn.DisposeAsync(); }
    }

    [Fact]
    public async Task A_playhead_that_stops_arriving_is_subscribed_again()
    {
        await using var fake = new FakeResolume();
        var conn = await Connect(fake);
        try
        {
            var song = fake.At(4, 1);
            await fake.SetConnected(song, "Connected");
            await Until(() => Clip(conn, 4, 1).IsConnected, 3, "the clip to read as connected");
            int updates = 0;
            conn.PositionUpdated += _ => Interlocked.Increment(ref updates);
            await conn.WatchClipAsync(Clip(conn, 4, 1));
            await Until(() => Volatile.Read(ref updates) > 20, 3, "the playhead");

            fake.Drop(song.PositionId);                        // Resolume quietly stops sending it
            await Until(() => fake.IsSubscribed(song.PositionId), 4, "the app to subscribe again");
            var before = Volatile.Read(ref updates);
            await Until(() => Volatile.Read(ref updates) > before + 20, 3, "the playhead to come back");
            Assert.Equal(1, fake.Connections);                 // fixed without reconnecting
        }
        finally { await conn.DisposeAsync(); }
    }

    [Fact]
    public async Task When_subscribing_again_does_not_help_the_app_reconnects_and_the_playhead_returns()
    {
        await using var fake = new FakeResolume();
        var conn = await Connect(fake);
        try
        {
            var song = fake.At(4, 1);
            await fake.SetConnected(song, "Connected");
            await Until(() => Clip(conn, 4, 1).IsConnected, 3, "the clip to read as connected");
            await conn.WatchClipAsync(Clip(conn, 4, 1));
            await Until(() => fake.IsSubscribed(song.PositionId), 3, "the subscription");

            fake.IgnoreSubscribes = true;                      // a stuck server-side session: only a new one helps
            fake.Drop(song.PositionId);
            await Until(() => fake.Connections == 2, 12, "a reconnect");
            await Until(() => fake.IsSubscribed(song.PositionId), 5, "the subscription on the new session");
        }
        finally { await conn.DisposeAsync(); }
    }

    [Fact]
    public async Task A_clip_holding_still_is_not_mistaken_for_lost_feedback()
    {
        await using var fake = new FakeResolume();
        var conn = await Connect(fake);
        try
        {
            var song = fake.At(4, 1);
            await fake.SetConnected(song, "Connected");
            await Until(() => Clip(conn, 4, 1).IsConnected, 3, "the clip to read as connected");
            await conn.WatchClipAsync(Clip(conn, 4, 1));
            await Until(() => fake.IsSubscribed(song.PositionId), 3, "the subscription");
            await Task.Delay(200);

            song.Playing = false;                               // stopped at its end: silent, but not paused
            await Task.Delay(4000);
            Assert.Equal(1, fake.Connections);
            var resubscribes = fake.Received.Count(m => m.Contains("\"subscribe\"") && m.Contains(song.PositionId.ToString()));
            Assert.InRange(resubscribes, 1, 2);                // one check that Resolume answers, then quiet
        }
        finally { await conn.DisposeAsync(); }
    }
}
