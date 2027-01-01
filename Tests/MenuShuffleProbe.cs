using System;
using System.Collections.Generic;
using System.Linq;
using StageTourCustomSongs;

internal static class MenuShuffleProbe
{
    private static void Require(bool result)
    {
        if (!result) throw new Exception("Unexpected menu rotation.");
    }

    public static void Main()
    {
        var rotation = new MenuShuffle();
        Require(!rotation.TryPick(out _));
        foreach (int size in new[] { 1, 2, 3, 20, 8988 })
        {
            var entries = Enumerable.Range(0, size).Select(i => $"song_{i}").ToArray();
            rotation.Reset(entries);
            string previous = null;
            for (int cycle = 0; cycle < 5; cycle++)
            {
                var pending = new HashSet<string>(entries);
                for (int i = 0; i < size; i++)
                {
                    Require(rotation.TryPick(out var song) && pending.Remove(song));
                    Require(size == 1 || song != previous);
                    rotation.Played(song);
                    previous = song;
                }
            }
        }

        rotation.Reset(new[] { "a", "b", "c" });
        Require(rotation.TryPick(out var first));
        rotation.Played(first);
        Require(rotation.TryPick(out var failed));
        rotation.Reject();
        for (int i = 0; i < 20; i++)
        {
            Require(rotation.TryPick(out var id) && id != failed);
            rotation.Played(id);
        }
        rotation.Reset(new[] { "unavailable", "missing" });
        for (int i = 0; i < 2; i++)
        {
            Require(rotation.TryPick(out _));
            rotation.Reject();
        }
        Require(!rotation.TryPick(out _));
        rotation.Reset(new[] { "restored" });
        Require(rotation.TryPick(out var restored) && restored == "restored");
    }
}
