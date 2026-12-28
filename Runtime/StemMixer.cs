using System;
using System.IO;
using System.Runtime.InteropServices;
using FMOD;
using FmodSystem = FMOD.System;

namespace StageTourCustomSongs;

internal static unsafe class StemMixer
{
    internal const int MaxSources = 8;
    private const int MaxMixedFrames = 32_000_000;
    private const int MaxSourceBytes = 192 * 1024 * 1024;
    private const int MaxOutputRate = 48_000;
    private const int FramesPerCancellationCheck = 16_384;

    // FMOD reads OPENMEMORY streams throughout playback, including after seeks.
    // The song session owns this buffer until it has released the sound.
    private sealed class MixBuffer : IDisposable
    {
        internal float* Samples { get; private set; }

        internal MixBuffer(int frames)
            => Samples = (float*)NativeMemory.AllocZeroed(checked((nuint)frames * 2), sizeof(float));

        public void Dispose()
        {
            NativeMemory.Free(Samples);
            Samples = null;
        }
    }

    internal static bool TryCreateInMemory(FmodSystem core, string[] paths, Func<bool> cancelled,
        out Sound combined, out int outputRate, out IDisposable lifetime, bool splitDrums = false)
    {
        if (paths.Length is < 2 or > MaxSources)
            throw new ArgumentException("The mixer needs two to eight separate audio sources.", nameof(paths));

        var descriptions = new SourceFormat[paths.Length];
        outputRate = 0;
        combined = default;
        lifetime = null;
        for (var index = 0; index < paths.Length; index++)
        {
            CheckCancellation(cancelled);
            if (OpusAudio.IsOpus(paths[index]))
            {
                using var stream = OpusAudio.OpenStream(paths[index]);
                if (stream.Frames is <= 0 or > uint.MaxValue)
                    throw new InvalidDataException("Unsupported Opus stem length.");
                descriptions[index] = new SourceFormat(SOUND_FORMAT.PCM16, 2, OpusAudio.SampleRate, (uint)stream.Frames, Opus: true);
            }
            else
            {
                var probe = OpenSource(core, paths[index], MODE.OPENONLY, out var probeLifetime);
                try { descriptions[index] = ReadFormat(probe); }
                finally { probe.release(); probeLifetime?.Dispose(); }
            }
            outputRate = Math.Max(outputRate, Math.Min(descriptions[index].Rate, MaxOutputRate));
        }

        long frames = 0;
        foreach (var source in descriptions)
        {
            if (!FitsMemory(source))
                return false;
            frames = Math.Max(frames, ResampledFrames(source, outputRate));
        }
        if (frames > MaxMixedFrames)
            return false;
        var frameCount = checked((int)frames);

        var buffer = new MixBuffer(frameCount);
        try
        {
            var samples = new Span<float>(buffer.Samples, frameCount * 2);
            for (var index = 0; index < paths.Length; index++)
            {
                CheckCancellation(cancelled);
                if (descriptions[index].Opus)
                    MixOpus(paths[index], samples, descriptions[index].Frames, cancelled);
                else
                    MixSource(core, paths[index], samples, outputRate, cancelled);
            }
            if (splitDrums)
                new DrumMixLevel(outputRate).Apply(samples, samples.Length, cancelled);
            else
                PreventClipping(samples, cancelled);
            CheckCancellation(cancelled);
            combined = PreviewAudioSource.OpenStereoFloat(core, buffer.Samples, frameCount, outputRate);
            lifetime = buffer;
            return true;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static Sound OpenSource(FmodSystem core, string path, MODE mode, out IDisposable lifetime)
    {
        lifetime = null;
        if (OpusAudio.TryOpenMp3(path) is { } mp3)
            return PreviewAudioSource.OpenStereoPcm16(core, mp3.Rate, mp3.Frames, mp3.Read, mp3.Seek, mp3, out lifetime, mode);
        if (SngPackage.Container(path) != null)
            return PreviewAudioSource.OpenPackage(core, path, mode | MODE.ACCURATETIME, out lifetime);
        var extra = new CREATESOUNDEXINFO { cbsize = sizeof(CREATESOUNDEXINFO), ignoresetfilesystem = 1 };
        CustomSongs.CheckFmod(core.createSound(path, mode | MODE.ACCURATETIME, ref extra, out var sound),
            $"opening audio source {Path.GetFileName(path)}");
        return sound;
    }

    internal static SourceFormat ReadFormat(Sound sound)
    {
        CustomSongs.CheckFmod(sound.getFormat(out _, out var format, out var channels, out _), "reading audio source format");
        CustomSongs.CheckFmod(sound.getDefaults(out var rate, out _), "reading audio source sample rate");
        CustomSongs.CheckFmod(sound.getLength(out var frames, TIMEUNIT.PCM), "reading audio source length");
        if (channels is < 1 or > 8 || !float.IsFinite(rate) || rate is < 8_000 or > 192_000 || frames == 0)
            throw new InvalidDataException("A split audio source has an unsupported channel count, sample rate, or playback length.");
        return new SourceFormat(format, channels, (int)Math.Round(rate), frames);
    }

    private static bool FitsMemory(SourceFormat source) => (long)source.Frames * source.Channels * sizeof(float) <= MaxSourceBytes;

    internal static long ResampledFrames(SourceFormat source, int targetRate)
        => ((long)source.Frames * targetRate + source.Rate - 1) / source.Rate;

    // Loose and packaged Opus sources use the same stereo decoder. Its 48 kHz
    // output always fixes this group's mix rate at the output ceiling.
    private static void MixOpus(string path, Span<float> mixed, uint frames, Func<bool> cancelled)
    {
        using var stream = OpusAudio.OpenStream(path);
        if (stream.Frames != frames || frames > mixed.Length / 2)
            throw new InvalidDataException("The Opus source changed while preparing the song.");
        short* block = stackalloc short[4096];
        int remaining = (int)frames, offset = 0;
        while (remaining > 0)
        {
            CheckCancellation(cancelled);
            int count = Math.Min(2048, remaining);
            int read = stream.Read(block, count);
            if (read <= 0 || read > count) throw new InvalidDataException("Invalid or truncated Opus stem.");
            MixStereoPcm16(block, mixed.Slice(offset, read * 2), cancelled);
            offset += read * 2;
            remaining -= read;
        }
    }

    private static void MixSource(FmodSystem core, string path, Span<float> mixed, int outputRate, Func<bool> cancelled)
    {
        var sound = OpenSource(core, path, MODE.CREATESAMPLE, out var lifetime);
        try
        {
            var source = ReadFormat(sound);
            var sampleWidth = SampleWidth(source.Format);
            var frames = ResampledFrames(source, outputRate);
            if (!FitsMemory(source) || frames > mixed.Length / 2)
                throw new InvalidDataException("A audio source became longer while preparing to play the song.");
            var outputFrames = (int)frames;

            using var pcm = new LockedPcm(sound, (uint)(source.Frames * source.Channels * sampleWidth));
            var input = (byte*)pcm.Pointer;
            if (source.Rate == outputRate && source.Format == SOUND_FORMAT.PCM16 && source.Channels is 1 or 2)
            {
                var output = mixed[..(outputFrames * 2)];
                if (source.Channels == 1)
                    MixMonoPcm16((short*)input, output, cancelled);
                else
                    MixStereoPcm16((short*)input, output, cancelled);
                return;
            }

            var step = (double)source.Rate / outputRate;
            for (var frame = 0; frame < outputFrames; frame++)
            {
                if (frame % FramesPerCancellationCheck == 0)
                    CheckCancellation(cancelled);
                var position = frame * step;
                var (left, right) = step <= 1
                    ? Interpolate(input, source, sampleWidth, position)
                    : Average(input, source, sampleWidth, position, Math.Min(position + step, source.Frames));
                mixed[frame * 2] += left;
                mixed[frame * 2 + 1] += right;
            }
        }
        finally
        {
            sound.release();
            lifetime?.Dispose();
        }
    }

    private static void MixMonoPcm16(short* input, Span<float> mixed, Func<bool> cancelled)
    {
        for (var frame = 0; frame < mixed.Length / 2; frame++)
        {
            if (frame % FramesPerCancellationCheck == 0)
                CheckCancellation(cancelled);
            var sample = input[frame] * (1f / 32_768);
            mixed[frame * 2] += sample;
            mixed[frame * 2 + 1] += sample;
        }
    }

    private static void MixStereoPcm16(short* input, Span<float> mixed, Func<bool> cancelled)
    {
        for (var index = 0; index < mixed.Length; index++)
        {
            if (index % (2 * FramesPerCancellationCheck) == 0)
                CheckCancellation(cancelled);
            mixed[index] += input[index] * (1f / 32_768);
        }
    }

    private static (float Left, float Right) Interpolate(byte* input, SourceFormat source, int width, double position)
    {
        var index = Math.Min((int)position, (int)source.Frames - 1);
        var first = ReadFrame(input, source, width, index);
        if (index + 1 >= source.Frames)
            return first;
        var next = ReadFrame(input, source, width, index + 1);
        var fraction = (float)(position - index);
        return (first.Left + (next.Left - first.Left) * fraction, first.Right + (next.Right - first.Right) * fraction);
    }

    private static (float Left, float Right) Average(byte* input, SourceFormat source, int width, double start, double end)
    {
        if (start >= end)
            return ReadFrame(input, source, width, (int)source.Frames - 1);
        var left = 0f;
        var right = 0f;
        for (var index = (int)start; index < end; index++)
        {
            var weight = (float)((Math.Min(index + 1, end) - Math.Max(index, start)) / (end - start));
            var frame = ReadFrame(input, source, width, index);
            left += frame.Left * weight;
            right += frame.Right * weight;
        }
        return (left, right);
    }

    private static (float Left, float Right) ReadFrame(byte* input, SourceFormat source, int width, int index)
    {
        var frame = input + index * source.Channels * width;
        var left = ReadSample(frame, source.Format);
        if (source.Channels == 1)
            return (left, left);
        var right = ReadSample(frame + width, source.Format);
        if (source.Channels == 2)
            return (left, right);

        // Keep the first stereo pair and fold remaining channels equally into both sides.
        var other = 0f;
        for (var channel = 2; channel < source.Channels; channel++)
            other += ReadSample(frame + channel * width, source.Format);
        other *= 0.5f / (source.Channels - 2);
        return (left + other, right + other);
    }

    private static int SampleWidth(SOUND_FORMAT format) => format switch
    {
        SOUND_FORMAT.PCM8 => 1,
        SOUND_FORMAT.PCM16 => 2,
        SOUND_FORMAT.PCM24 => 3,
        SOUND_FORMAT.PCM32 or SOUND_FORMAT.PCMFLOAT => 4,
        _ => throw new InvalidDataException($"FMOD returned an unsupported decoded source format ({format})."),
    };

    private static float ReadSample(byte* sample, SOUND_FORMAT format) => format switch
    {
        SOUND_FORMAT.PCM8 => *(sbyte*)sample * (1f / 128),
        SOUND_FORMAT.PCM16 => *(short*)sample * (1f / 32_768),
        SOUND_FORMAT.PCM24 => ((sample[0] << 8) | (sample[1] << 16) | (sample[2] << 24)) * (1f / 2_147_483_648),
        SOUND_FORMAT.PCM32 => *(int*)sample * (1f / 2_147_483_648),
        SOUND_FORMAT.PCMFLOAT => ReadFloat(*(float*)sample),
        _ => throw new InvalidDataException("Unexpected decoded sample format."),
    };

    private static float ReadFloat(float value) => float.IsFinite(value) ? Math.Clamp(value, -8f, 8f) : 0f;

    private static void PreventClipping(Span<float> mixed, Func<bool> cancelled)
    {
        var peak = 1f;
        for (var index = 0; index < mixed.Length; index++)
        {
            if (index % (2 * FramesPerCancellationCheck) == 0)
                CheckCancellation(cancelled);
            peak = Math.Max(peak, Math.Abs(mixed[index]));
        }
        if (peak <= 1)
            return;
        var gain = 1 / peak;
        for (var index = 0; index < mixed.Length; index++)
        {
            if (index % (2 * FramesPerCancellationCheck) == 0)
                CheckCancellation(cancelled);
            mixed[index] *= gain;
        }
    }

    internal static void CheckCancellation(Func<bool> cancelled)
    {
        if (cancelled())
            throw new OperationCanceledException();
    }

    internal readonly record struct SourceFormat(SOUND_FORMAT Format, int Channels, int Rate, uint Frames, bool Opus = false);

    private readonly ref struct LockedPcm
    {
        private readonly Sound sound;
        private readonly IntPtr rest;
        private readonly uint size;
        private readonly uint restSize;

        internal LockedPcm(Sound sound, uint bytes)
        {
            this.sound = sound;
            CustomSongs.CheckFmod(sound.@lock(0, bytes, out var first, out rest, out size, out restSize), "locking audio samples");
            Pointer = first;
            if (Pointer != IntPtr.Zero && size == bytes && restSize == 0)
                return;
            Dispose();
            throw new InvalidDataException("FMOD returned an incomplete audio sample buffer.");
        }

        internal IntPtr Pointer { get; }

        public void Dispose()
            => CustomSongs.CheckFmod(sound.unlock(Pointer, rest, size, restSize), "unlocking audio samples");
    }
}
