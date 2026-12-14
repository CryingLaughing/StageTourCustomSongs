using System.Collections.Generic;
using RebirthCommon.Info;

namespace StageTourCustomSongs;

internal static class StemRouting
{
    // The loader has already dropped crowd audio and assigned backing vocals.
    internal static void Apply(Dictionary<SongStem, string[]> files, bool hasGroove)
    {
        // Some legacy charts store the whole mix as guitar. A count-in ends
        // before gameplay and cannot keep the music going on a Lead miss.
        if ((files.Count == 1 || (files.Count == 2 && files.ContainsKey(SongStem.CountIn)))
            && files.Remove(SongStem.Guitar, out var mix))
            files.Add(SongStem.BackingTrack, mix);

        // The native Groove controller mutes Bass. Clone Hero uses rhythm
        // as bass only if the chart has no dedicated bass recording.
        if (hasGroove && !files.ContainsKey(SongStem.Bass) && files.Remove(SongStem.Rhythm, out var rhythm))
            files.Add(SongStem.Bass, rhythm);
    }
}
