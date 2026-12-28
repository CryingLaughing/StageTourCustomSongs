using System;
using System.Collections.Generic;

namespace StageTourCustomSongs;

internal static class CatalogRecovery
{
    // A single bad entry among 9,000 songs needs at most 28 half-loads.
    // Bound retries for widespread damage or a failure unrelated to song data.
    internal static TResult Recover<T, TResult>(T[] songs, Func<ArraySegment<T>, TResult> load,
        out List<T> rejected) where TResult : class
    {
        var remaining = 64;
        var good = new List<T>(songs.Length);
        var bad = new List<T>();
        rejected = null;

        bool Check(ArraySegment<T> group)
        {
            if (remaining-- <= 0)
                return false;
            if (load(group) is not null)
            {
                good.AddRange(group);
                return true;
            }
            if (group.Count == 1)
            {
                bad.Add(group[0]);
                return bad.Count <= 4;
            }
            return Split(group);
        }

        bool Split(ArraySegment<T> group)
        {
            var half = group.Count / 2;
            return Check(group.Slice(0, half)) && Check(group.Slice(half));
        }

        // A conflict between two individually valid groups gives no basis for
        // dropping either one. Only publish a verified, complete survivor set.
        if (songs.Length < 2 || !Split(songs) || good.Count == 0 || bad.Count == 0)
            return null;
        var result = load(good.ToArray());
        if (result is not null)
            rejected = bad;
        return result;
    }
}
