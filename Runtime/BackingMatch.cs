using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using RebirthCommon.Info;

namespace StageTourCustomSongs;

// Compare exactly the files selected for playback. The optional MP3 decoder
// belongs to the caller, which rewinds it before giving the stream to FMOD.
internal static unsafe class BackingMatch
{
    private const int Windows = 8;
    private const int Frames = 512;
    private const int Samples = Frames * 2;
    private const int Capacity = 128;
    private static readonly Dictionary<string, bool> Results = new(StringComparer.Ordinal);
    private static readonly Queue<string> Order = new();

    internal static bool Check(Dictionary<SongStem, string[]> sources, OpusAudio.SeekablePcm mp3,
        Func<bool> cancelled)
    {
        if (sources.Count < 2 || !sources.TryGetValue(SongStem.BackingTrack, out var backing)) return false;
        foreach (var (role, files) in sources)
        {
            string extension = role == SongStem.BackingTrack && mp3 != null ? ".mp3" : ".wav";
            if (role == SongStem.CountIn || files.Length != 1 ||
                !string.Equals(Path.GetExtension(files[0]), extension, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        try
        {
            string key = Identity(sources, cancelled);
            lock (Results)
                if (Results.TryGetValue(key, out bool cached)) return cached;

            bool match = Compare(sources, backing[0], mp3, cancelled);
            // A loose file could have changed while the other stems were read.
            if (Identity(sources, cancelled) != key) return false;
            lock (Results)
            {
                if (Results.TryAdd(key, match))
                {
                    Order.Enqueue(key);
                    if (Order.Count > Capacity) Results.Remove(Order.Dequeue());
                }
            }
            return match;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // An optional comparison must never block normal playback.
            return false;
        }
    }

    private static string Identity(Dictionary<SongStem, string[]> sources, Func<bool> cancelled)
    {
        var key = new StringBuilder();
        FileInfo info = null;
        string previous = null;
        foreach (var (role, files) in sources)
        {
            if (cancelled()) throw new OperationCanceledException();
            // Preserve the logical entry name as well as its physical container's stamp.
            string path = files[0], file = SngPackage.Container(path) ?? path;
            if (previous != file) info = new FileInfo(file);
            previous = file;
            key.Append((int)role).Append('\0').Append(path).Append('\0')
                .Append(info.Length).Append(':').Append(info.LastWriteTimeUtc.Ticks).Append('\0');
        }
        return key.ToString();
    }

    private static bool Compare(Dictionary<SongStem, string[]> sources, string backing,
        OpusAudio.SeekablePcm mp3, Func<bool> cancelled)
    {
        using var wave = mp3 == null ? SngPackage.Open(backing, true) : null;
        uint rate;
        long frames;
        if (mp3 != null)
        {
            rate = (uint)mp3.Rate;
            frames = mp3.Frames;
        }
        else if (!SongImporter.ReadStereoWave(wave, out rate, out frames)) return false;
        if (frames < 3L * rate || frames < (Windows + 1) * Frames) return false;

        Span<long> starts = stackalloc long[Windows];
        for (int i = 0; i < Windows; ++i) starts[i] = frames * (i + 1) / (Windows + 1);
        Span<int> mix = stackalloc int[Windows * Samples];
        mix.Clear();
        Span<short> pcm = stackalloc short[Samples];
        foreach (var (role, files) in sources)
        {
            if (role == SongStem.BackingTrack) continue;
            if (cancelled()) throw new OperationCanceledException();
            using var stream = SngPackage.Open(files[0], true);
            if (!SongImporter.ReadStereoWave(stream, out uint stemRate, out long stemFrames) ||
                stemRate != rate || stemFrames != frames) return false;
            long start = stream.Position;
            for (int i = 0; i < Windows; ++i)
            {
                if (cancelled()) throw new OperationCanceledException();
                stream.Position = start + starts[i] * 4;
                if (!SongImporter.ReadSamples(stream, pcm)) return false;
                for (int j = 0; j < Samples; ++j) mix[i * Samples + j] += pcm[j];
            }
        }

        long offset = wave?.Position ?? 0;
        int matches = 0;
        Energy left = default, right = default;
        for (int i = 0; i < Windows; ++i)
        {
            if (cancelled()) throw new OperationCanceledException();
            if (mp3 != null)
            {
                fixed (short* buffer = pcm)
                    if (!mp3.Seek(starts[i]) || mp3.Read(buffer, Frames) != Frames) return false;
            }
            else
            {
                wave.Position = offset + starts[i] * 4;
                if (!SongImporter.ReadSamples(wave, pcm)) return false;
            }
            // Accumulate even failed or quiet windows. A loud matching side must
            // never conceal a different instrument in the other channel.
            var sum = mix.Slice(i * Samples, Samples);
            bool l = left.Measure(pcm, sum, 0);
            bool r = right.Measure(pcm, sum, 1);
            if (l && r) ++matches;
        }
        return matches >= 6 && left.Similar && right.Similar;
    }

    private struct Energy
    {
        private long backing, stems, error;

        internal bool Measure(ReadOnlySpan<short> pcm, ReadOnlySpan<int> mix, int channel)
        {
            long power = 0, difference = 0;
            for (int j = channel; j < Samples; j += 2)
            {
                long sample = pcm[j], sum = mix[j], residual = sample - sum;
                power += sample * sample;
                difference += residual * residual;
                stems += sum * sum;
            }
            backing += power;
            error += difference;
            return power >= Frames * 328L * 328 && difference * 10 <= power;
        }

        // Require a close match across the whole sample, with at most 3% residual
        // energy and less than half a decibel of level difference per channel.
        internal bool Similar => error * 100 <= backing * 3 &&
            stems * 10 >= backing * 9 && stems * 10 <= backing * 11;
    }
}
