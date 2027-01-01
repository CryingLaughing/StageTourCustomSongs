using System;
using System.Collections.Generic;

namespace StageTourCustomSongs;

// Draw without replacement. Failed entries stay outside the next rotation until
// the library is refreshed or the player switches custom music back on.
internal sealed class MenuShuffle
{
    private readonly List<string> songs = new();
    private readonly Random random = new();
    private int remaining;
    private string previous;

    internal void Reset(IEnumerable<string> ids)
    {
        songs.Clear();
        songs.AddRange(ids);
        remaining = songs.Count;
    }

    internal bool TryPick(out string id)
    {
        id = null;
        if (songs.Count == 0) return false;
        if (remaining == 0) remaining = songs.Count;
        int index = random.Next(remaining);
        if (remaining > 1 && remaining == songs.Count && songs[index] == previous)
            index = (index + 1 + random.Next(remaining - 1)) % remaining;
        id = songs[index];
        songs[index] = songs[--remaining];
        songs[remaining] = id;
        return true;
    }

    internal void Played(string id) => previous = id;

    internal void Reject()
    {
        songs[remaining] = songs[^1];
        songs.RemoveAt(songs.Count - 1);
    }
}

