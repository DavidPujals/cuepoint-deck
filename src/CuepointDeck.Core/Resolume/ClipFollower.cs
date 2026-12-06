namespace CuepointDeck.Core.Resolume;

/// <summary>
/// Decides which connected clip the app follows (streams the playhead of). The song layer always wins: a column
/// launch also connects copies of the song on other layers, and an operator previewing one of those copies must not
/// pull the deck away from the clip that is actually playing the song. A clip without a position parameter (some
/// copies have none) can't report a playhead, so it is only ever followed when there is nothing else.
/// </summary>
public static class ClipFollower
{
    /// <param name="clips">Every clip in the composition, with current connected states.</param>
    /// <param name="watched">The clip followed now, if any.</param>
    /// <param name="justConnected">The clip whose state just changed to connected, if that is what prompted this.</param>
    /// <param name="belongsToSong">True when the clip plays a library song (on any layer).</param>
    public static ClipInfo? Choose(IReadOnlyList<ClipInfo> clips, ClipInfo? watched, ClipInfo? justConnected, int songLayer, Func<ClipInfo, bool> belongsToSong)
    {
        static bool HasPlayhead(ClipInfo c) => c.PositionParamId != 0;

        // The followed clip as it is now (the composition may have been re-sent since).
        var current = watched is null ? null : clips.FirstOrDefault(c => c.ClipId == watched.ClipId);
        var currentLive = current is { IsConnected: true } && HasPlayhead(current);

        // 1. Whatever is live on the song layer is the song. During a launch the old and new clips can both read as
        //    connected for a moment: the one that just connected is the new song, else stay where we are.
        var onSongLayer = justConnected is { IsConnected: true } && justConnected.Layer == songLayer ? justConnected
                        : currentLive && current!.Layer == songLayer ? current
                        : clips.FirstOrDefault(c => c.Layer == songLayer && c.IsConnected);
        if (onSongLayer is not null && HasPlayhead(onSongLayer)) return onSongLayer;

        // 2. Nothing on the song layer: stay with the followed clip while it is live and plays a song,
        //    else take the lowest live layer whose clip plays a song.
        if (currentLive && belongsToSong(current!)) return current;
        var songClip = clips.Where(c => c.IsConnected && HasPlayhead(c) && belongsToSong(c)).OrderBy(c => c.Layer).ThenBy(c => c.Column).FirstOrDefault();
        if (songClip is not null) return songClip;

        // 3. No song anywhere: keep the followed clip while it is live, else the clip that just connected.
        if (currentLive) return current;
        if (justConnected is { IsConnected: true } && HasPlayhead(justConnected)) return justConnected;
        return onSongLayer;
    }
}
