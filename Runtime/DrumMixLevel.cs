using System;

namespace StageTourCustomSongs;

// The gain at each block boundary must be safe on both sides of that boundary.
// One block of lookahead protects the attack. A short, finite release lets a
// preview reconstruct the same gain without analysing the rest of the song.
internal sealed class DrumMixLevel
{
    private const int BlockMs = 10;
    private const int ReleaseBlocks = 8;
    private readonly float[] history = new float[ReleaseBlocks];
    internal int BlockSamples { get; }

    internal DrumMixLevel(int rate) => BlockSamples = 2 * (rate * BlockMs / 1000);

    internal static (int Start, int End) PreviewWindow(int startMs, int endMs) =>
        (Math.Max(0, startMs / BlockMs - ReleaseBlocks) * BlockMs,
            ((endMs + BlockMs - 1) / BlockMs + 1) * BlockMs);

    // samples includes one extra block when more PCM follows this chunk.
    internal void Apply(Span<float> samples, int count, Func<bool> cancelled)
    {
        var current = PeakReduction(samples);
        var start = Reduction(current);
        for (var offset = 0; offset < count; offset += BlockSamples)
        {
            if (offset % (32 * BlockSamples) == 0 && cancelled())
                throw new OperationCanceledException();
            var length = Math.Min(BlockSamples, count - offset);
            var next = PeakReduction(samples[(offset + length)..]);
            Array.Copy(history, 0, history, 1, ReleaseBlocks - 1);
            history[0] = current;
            var end = Reduction(next);
            if (start > 0 || end > 0)
            {
                for (var i = 0; i < length; i += 2)
                {
                    var gain = 1f - (start + (end - start) * ((float)i / length));
                    samples[offset + i] *= gain;
                    samples[offset + i + 1] *= gain;
                }
            }
            start = end;
            current = next;
        }
    }

    private float PeakReduction(ReadOnlySpan<float> samples)
    {
        var peak = 1f;
        foreach (var sample in samples[..Math.Min(samples.Length, BlockSamples)])
            peak = Math.Max(peak, Math.Abs(sample));
        return peak <= 1f ? 0 : 1f - (32767f / 32768f) / peak;
    }

    private float Reduction(float incoming)
    {
        for (var i = 0; i < ReleaseBlocks; i++)
        {
            // Smoothstep keeps successive drum hits from restarting a sharp gain ramp.
            var t = (float)i / ReleaseBlocks;
            incoming = Math.Max(incoming, history[i] * (1 - t * t * (3 - 2 * t)));
        }
        return incoming;
    }
}
