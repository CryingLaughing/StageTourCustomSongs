using System;
using System.IO;
using FMOD;
using FmodSystem = FMOD.System;

namespace StageTourCustomSongs;

internal static unsafe class PreviewStemMixer
{
    private const int SampleRate = 48_000;
    private const int FrameBytes = 2 * sizeof(short);
    internal const int MaxLengthMs = SongImporter.MaxPreviewLengthMs;

    internal static Sound Open(FmodSystem core, string[] paths, int startMs, int endMs, Func<bool> cancelled,
        out IDisposable lifetime, bool splitDrums = false)
    {
        lifetime = null;
        if (paths.Length is < 2 or > StemMixer.MaxSources)
            throw new ArgumentException("A split audio preview needs two to eight source files.", nameof(paths));
        var endFrame = ToFrames(endMs);
        if (startMs < 0 || endMs <= startMs || endMs - startMs > MaxLengthMs || endFrame > uint.MaxValue / FrameBytes)
            throw new InvalidDataException("The split audio preview window is outside the supported length.");

        var (pcm, totalFrames) = LongStemMixer.RenderPreview(paths, SampleRate, startMs, endMs, cancelled, splitDrums);
        var length = Math.Max(endFrame, Math.Min(totalFrames, uint.MaxValue / FrameBytes));
        var excerpt = new Excerpt(pcm, ToFrames(startMs), length);
        StemMixer.CheckCancellation(cancelled);
        return PreviewAudioSource.OpenStereoPcm16(core, SampleRate, length, excerpt.Read, excerpt.Seek, null, out lifetime);
    }

    private static long ToFrames(int milliseconds) => (long)milliseconds * SampleRate / 1000;

    private sealed class Excerpt
    {
        private readonly byte[] pcm;
        private readonly long firstFrame;
        private readonly long endFrame;
        private readonly long length;
        private long position;

        internal Excerpt(byte[] pcm, long firstFrame, long length)
        {
            this.pcm = pcm;
            this.firstFrame = firstFrame;
            endFrame = firstFrame + pcm.Length / FrameBytes;
            this.length = length;
        }

        internal int Read(short* output, int frames)
        {
            var count = (int)Math.Min(frames, length - position);
            var window = new Span<byte>(output, checked(count * FrameBytes));
            window.Clear();
            var next = position + count;
            var start = Math.Max(position, firstFrame);
            var end = Math.Min(next, endFrame);
            if (start < end)
            {
                var source = (int)(start - firstFrame) * FrameBytes;
                var destination = (int)(start - position) * FrameBytes;
                pcm.AsSpan(source, (int)(end - start) * FrameBytes).CopyTo(window[destination..]);
            }
            position = next;
            return count;
        }

        internal bool Seek(long frame)
        {
            if (frame < 0 || frame > length)
                return false;
            position = frame;
            return true;
        }
    }
}
