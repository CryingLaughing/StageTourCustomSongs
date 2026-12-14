using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace StageTourCustomSongs;

// The caller only fills an empty Lead or Groove hand list on the playback copy.
// Five-fret colours only give a relative direction along the neck.
internal static class PerformanceHands
{
    private const byte Frets = 0x3e; // The lowest bit represents an open note.

    internal static byte[] Generate(List<PerformanceReader.Note> notes)
    {
        if (notes is not { Count: > 0 }) return null;

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0); // Backfill the count after removing consecutive repeats.
        int count = 0, previous = -1;
        long last = 0, heldUntil = 0;
        for (int i = 0; i < notes.Count;)
        {
            var note = notes[i];
            if ((note.Lanes & Frets) == 0 || note.Start < heldUntil)
            {
                if ((note.Lanes & Frets) != 0) heldUntil = Math.Max(heldUntil, note.End);
                ++i;
                continue;
            }

            // Give a fast run one grip instead of sliding at every note. Centre
            // chords on the fretted lanes, using positions 1..9 of the native 0..11.
            int sum = 0, fingers = 0;
            while (i < notes.Count && notes[i].Start - note.Start < 500_000)
            {
                var hit = notes[i++];
                if ((hit.Lanes & Frets) == 0) continue;
                heldUntil = Math.Max(heldUntil, hit.End);
                for (int lane = 0; lane < 5; ++lane)
                {
                    if ((hit.Lanes & (2 << lane)) == 0) continue;
                    sum += 1 + 2 * lane;
                    ++fingers;
                }
            }
            int position = (sum + fingers / 2) / fingers;
            if (position == previous) continue;
            long delta = note.Start - last;
            if (delta > int.MaxValue) break; // Same delta limit as authored hand cues.
            writer.Write7BitEncodedInt((int)delta);
            writer.Write((byte)position);
            ++count;
            previous = position;
            last = note.Start;
        }
        if (count == 0) return null;
        var result = stream.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(result, count);
        return result;
    }
}
