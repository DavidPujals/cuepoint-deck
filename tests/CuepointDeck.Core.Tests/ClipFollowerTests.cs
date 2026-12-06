using CuepointDeck.Core.Resolume;
using Xunit;

namespace CuepointDeck.Core.Tests;

/// <summary>Replays the column launches and previews from the Carrington log of 2026-12-06, where previewing the
/// layer 5 copy of a song (a clip with no position parameter) took the deck off the song layer and the playhead
/// stopped arriving.</summary>
public class ClipFollowerTests
{
    private const int SongLayer = 4;
    private long _nextId = 1;
    private readonly HashSet<long> _songClips = new();

    private ClipInfo Clip(int layer, int column, string name, bool song, bool hasPlayhead = true)
    {
        var id = _nextId++;
        var c = new ClipInfo { ClipId = id, Layer = layer, Column = column, Name = name, PositionParamId = hasPlayhead ? 1000 + id : 0, DurationMs = 300_000 };
        c.ConnectedState = "Disconnected";
        if (song) _songClips.Add(id);
        return c;
    }

    private ClipInfo? Choose(List<ClipInfo> clips, ClipInfo? watched, ClipInfo? justConnected)
        => ClipFollower.Choose(clips, watched, justConnected, SongLayer, c => _songClips.Contains(c.ClipId));

    /// <summary>Column 168 as it is laid out at Carrington: background, ProPresenter copy, the song, a copy with no
    /// playhead, lyrics.</summary>
    private (List<ClipInfo> All, ClipInfo L1, ClipInfo L3, ClipInfo L4, ClipInfo L5, ClipInfo L6) Column(int column, List<ClipInfo>? into = null)
    {
        var all = into ?? new List<ClipInfo>();
        var l1 = Clip(1, column, "PILLARS", song: false);
        var l3 = Clip(3, column, "Seated On The Throne REFRESH CITY", song: true);
        var l4 = Clip(4, column, "Seated On The Throne REFRESH CITY", song: true);
        var l5 = Clip(5, column, "Seated On The Throne REFRESH CITY", song: true, hasPlayhead: false);
        var l6 = Clip(6, column, "Lyrics (Top 75%", song: false);
        all.AddRange(new[] { l1, l3, l4, l5, l6 });
        return (all, l1, l3, l4, l5, l6);
    }

    [Fact]
    public void Previewing_a_copy_on_another_layer_never_leaves_the_song_layer()
    {
        var (all, l1, l3, l4, l5, l6) = Column(168);
        foreach (var c in new[] { l1, l3, l4, l5, l6 }) c.ConnectedState = "Connected";
        var watched = l4;

        l5.ConnectedState = "Connected & previewing";      // 09:46:29 in the log
        Assert.Same(l4, Choose(all, watched, l5));
        l3.ConnectedState = "Connected & previewing";
        Assert.Same(l4, Choose(all, watched, l3));
        l4.ConnectedState = "Connected & previewing";      // previewing the song clip itself: still the one to follow
        Assert.Same(l4, Choose(all, watched, l4));
    }

    [Fact]
    public void A_column_launch_settles_on_the_song_layer_whatever_order_the_states_arrive_in()
    {
        var all = new List<ClipInfo>();
        var old = Column(130, all);
        var @new = Column(168, all);
        foreach (var c in new[] { old.L1, old.L3, old.L4, old.L5, old.L6 }) c.ConnectedState = "Connected";
        ClipInfo? watched = old.L4;

        // New column's clips connect one by one while the old column still reads as connected.
        foreach (var c in new[] { @new.L1, @new.L3, @new.L4, @new.L5, @new.L6 })
        {
            c.ConnectedState = "Connected";
            watched = Choose(all, watched, c);
            Assert.NotSame(@new.L5, watched);                // never the copy without a playhead
        }
        Assert.Same(@new.L4, watched);                       // and not back to the old song (the 09:45:39.659 flip)

        foreach (var c in new[] { old.L1, old.L4, old.L5, old.L3, old.L6 })
        {
            c.ConnectedState = "Disconnected";
            watched = Choose(all, watched, null);
            Assert.Same(@new.L4, watched);
        }
    }

    [Fact]
    public void Without_the_song_layer_it_follows_a_song_copy_that_has_a_playhead_and_stays_on_it()
    {
        var (all, l1, l3, _, l5, _) = Column(12);
        l1.ConnectedState = "Connected";
        Assert.Same(l1, Choose(all, null, l1));             // nothing else live: the unknown background will do

        l5.ConnectedState = "Connected";
        Assert.Same(l1, Choose(all, l1, l5));               // the copy has no playhead, so it is no better
        l3.ConnectedState = "Connected";
        Assert.Same(l3, Choose(all, l1, l3));               // a song copy that can report its playhead
        l5.ConnectedState = "Connected & previewing";
        Assert.Same(l3, Choose(all, l3, l5));
    }

    [Fact]
    public void An_unknown_clip_on_the_song_layer_is_still_the_one_followed()
    {
        var (all, l1, _, l4, _, _) = Column(2);
        _songClips.Remove(l4.ClipId);                        // a column not in the library yet
        l1.ConnectedState = "Connected";
        l4.ConnectedState = "Connected";
        Assert.Same(l4, Choose(all, l1, l4));
        Assert.Same(l4, Choose(all, l4, null));
    }
}
