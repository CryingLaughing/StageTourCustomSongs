using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using FMOD;

namespace StageTourCustomSongs;

internal static unsafe class LongStemMixer
{
    private const int FrameBytes = sizeof(short) * 2;
    private const int ChunkBytes = 256 * 1024;
    private const int WriterPaddingBlocks = 3;
    private const int HeaderAllowance = 1024;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total, out ulong free);

    internal static string Render(string[] paths, int outputRate, Func<bool> cancelled, bool splitDrums = false)
    {
        StemMixer.CheckCancellation(cancelled);
        var path = CreateWave();
        var completed = false;
        try
        {
            // Leave headroom for the offline WAV writer. Restore the authored
            // balance and limit peaks only after the sources have been summed.
            var renderGain = 0.4f / paths.Length;
            var (frames, padding, _) = RenderWave(paths, outputRate, path, renderGain, cancelled);
            TrimAndNormalize(path, outputRate, frames, padding, renderGain, cancelled, splitDrums);
            completed = true;
            return path;
        }
        finally
        {
            if (!completed)
                Delete(path);
        }
    }

    internal static (byte[] Pcm, long TotalFrames) RenderPreview(string[] paths, int outputRate, int startMs, int endMs,
        Func<bool> cancelled, bool splitDrums = false)
    {
        StemMixer.CheckCancellation(cancelled);
        var path = CreateWave();
        try
        {
            var gain = 0.4f / paths.Length;
            var window = splitDrums ? DrumMixLevel.PreviewWindow(startMs, endMs) : (Start: startMs, End: endMs);
            var (frames, padding, totalFrames) = RenderWave(paths, outputRate, path, gain, cancelled, window);
            var skip = (long)(startMs - window.Start) * outputRate / 1000;
            if (skip >= frames)
                throw new InvalidDataException("All split audio sources end before the preview starts.");
            TrimAndNormalize(path, outputRate, frames, padding, gain, cancelled, splitDrums);
            using var wave = File.OpenRead(path);
            var (offset, _) = ReadWaveData(wave, outputRate);
            var length = Math.Min(frames - skip, (long)(endMs - startMs) * outputRate / 1000);
            var pcm = new byte[checked((int)length * FrameBytes)];
            wave.Position = offset + skip * FrameBytes;
            ReadExactly(wave, pcm);
            StemMixer.CheckCancellation(cancelled);
            return (pcm, totalFrames);
        }
        finally { Delete(path); }
    }

    private static string CreateWave()
    {
        var path = Path.Combine(Path.GetTempPath(), $"stagetour-custom-mix-{Guid.NewGuid():N}.wav");
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        return path;
    }

    private static (long Frames, long Padding, long TotalFrames) RenderWave(string[] paths, int outputRate, string path,
        float gain, Func<bool> cancelled, (int StartMs, int EndMs)? preview = null)
    {
        var lifetimes = preview.HasValue || Array.Exists(paths, path => SngPackage.Container(path) != null
            || PreviewAudioSource.IsMp3(path) || OpusAudio.IsOpus(path)) ? new IDisposable[paths.Length] : null;
        var streams = new Sound[paths.Length];
        var players = new List<Channel>(paths.Length);
        CustomSongs.CheckFmod(Factory.System_Create(out var system), "creating the offline audio mixer");
        var filename = IntPtr.Zero;
        var rendered = false;
        try
        {
            CustomSongs.CheckFmod(system.setOutput(OUTPUTTYPE.WAVWRITER_NRT), "selecting offline audio output");
            CustomSongs.CheckFmod(system.setSoftwareFormat(outputRate, SPEAKERMODE.STEREO, 0), "setting the offline audio output format");
            filename = Marshal.StringToCoTaskMemUTF8(path);
            CustomSongs.CheckFmod(system.init(16, INITFLAGS.STREAM_FROM_UPDATE | INITFLAGS.CLIP_OUTPUT, filename),
                "initializing the offline audio mixer");
            CustomSongs.CheckFmod(system.getDSPBufferSize(out var block, out _), "reading the offline audio block size");
            if (block == 0)
                throw new InvalidDataException("FMOD returned an empty offline mixer block.");

            long frames = 0, totalFrames = 0;
            for (var index = 0; index < paths.Length; index++)
            {
                StemMixer.CheckCancellation(cancelled);
                Sound sound;
                if (lifetimes is not null)
                    sound = PreviewAudioSource.Open(system, paths[index], out lifetimes[index]);
                else
                {
                    var extra = new CREATESOUNDEXINFO { cbsize = sizeof(CREATESOUNDEXINFO), ignoresetfilesystem = 1 };
                    CustomSongs.CheckFmod(system.createStream(paths[index], MODE.ACCURATETIME | MODE._2D | MODE.LOOP_OFF, ref extra, out sound),
                        $"opening split audio source {Path.GetFileName(paths[index])}");
                }
                streams[index] = sound;
                var source = StemMixer.ReadFormat(sound);
                totalFrames = Math.Max(totalFrames, StemMixer.ResampledFrames(source, outputRate));
                var start = preview.HasValue ? ((long)preview.Value.StartMs * source.Rate + 500) / 1000 : 0;
                if (start >= source.Frames)
                    continue;
                var remaining = ((source.Frames - start) * outputRate + source.Rate - 1) / source.Rate;
                frames = Math.Max(frames, remaining);
                CustomSongs.CheckFmod(system.playSound(sound, default, true, out var player), "preparing an offline audio channel");
                if (start > 0)
                    CustomSongs.CheckFmod(player.setPosition(checked((uint)start), TIMEUNIT.PCM), "seeking a preview audio channel");
                CustomSongs.CheckFmod(player.setMixMatrix(StereoMatrix(source.Channels), 2, source.Channels, source.Channels),
                    "routing an offline audio channel to stereo");
                CustomSongs.CheckFmod(player.setVolumeRamp(false), "setting the initial audio volume without a ramp");
                CustomSongs.CheckFmod(player.setVolume(gain), "setting offline audio headroom");
                players.Add(player);
            }

            if (preview is { } range)
            {
                if (frames == 0)
                    throw new InvalidDataException("All split audio sources end before the preview starts.");
                frames = Math.Min(frames, (long)(range.EndMs - range.StartMs) * outputRate / 1000);
            }
            var updates = (frames + block - 1) / block;
            var padding = (long)WriterPaddingBlocks * block;
            CheckDiskCapacity(path, (updates * block + padding) * FrameBytes);
            foreach (var player in players)
                CustomSongs.CheckFmod(player.setPaused(false), "starting an offline audio channel");
            for (long index = 0; index < updates; index++)
            {
                StemMixer.CheckCancellation(cancelled);
                CustomSongs.CheckFmod(system.update(), "rendering the offline audio mix");
            }

            rendered = true;
            return (frames, padding, totalFrames);
        }
        finally
        {
            // Releasing only the offline system can leave streamed source files locked.
            // Retain callback storage through both stream and system teardown, even on cancellation.
            try
            {
                var streamResult = RESULT.OK;
                try
                {
                    foreach (var stream in streams)
                    {
                        if (stream.handle == IntPtr.Zero) continue;
                        var released = stream.release();
                        if (released != RESULT.OK) streamResult = released;
                    }
                }
                finally
                {
                    var result = system.release();
                    if (rendered) CustomSongs.CheckFmod(result, "finalizing the offline audio WAV");
                }
                if (rendered) CustomSongs.CheckFmod(streamResult, "closing an offline audio source");
            }
            finally
            {
                Marshal.FreeCoTaskMem(filename);
                if (lifetimes is not null)
                    foreach (var lifetime in lifetimes)
                        lifetime?.Dispose();
            }
        }
    }

    private static float[] StereoMatrix(int channels)
    {
        if (channels == 1)
            return new[] { 1f, 1f };
        var matrix = new float[channels * 2];
        matrix[0] = 1;
        matrix[channels + 1] = 1;
        for (var index = 2; index < channels; index++)
            matrix[index] = matrix[channels + index] = 0.5f / (channels - 2);
        return matrix;
    }

    private static void CheckDiskCapacity(string path, long bytes)
    {
        var physicalBytes = bytes + HeaderAllowance;
        if (physicalBytes - 8 > uint.MaxValue)
            throw new InvalidDataException("The split audio mix exceeds the RIFF WAV size limit.");

        // The writer still reports disk errors if the volume does not report capacity or free space changes.
        if (GetDiskFreeSpaceExW(Path.GetDirectoryName(path), out var available, out _, out _) && available < (ulong)physicalBytes)
            throw new IOException("There is not enough space in the temporary directory to prepare the split audio mix.");
    }

    private static void TrimAndNormalize(string path, int outputRate, long frames, long padding,
        float gain, Func<bool> cancelled, bool splitDrums)
    {
        var audioBytes = checked(frames * FrameBytes);
        using var wave = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, ChunkBytes);
        var (offset, savedBytes) = ReadWaveData(wave, outputRate);
        if (savedBytes < audioBytes || savedBytes > (frames + padding) * FrameBytes || savedBytes % FrameBytes != 0)
            throw new InvalidDataException("The offline audio mix has an unexpected length.");

        if (splitDrums)
            LimitDrums(wave, offset, audioBytes, outputRate, gain, cancelled);
        else
            RestoreMix(wave, offset, audioBytes, gain, cancelled);

        StemMixer.CheckCancellation(cancelled);
        var size = offset + audioBytes;
        wave.SetLength(size);
        WriteUInt32(wave, 4, checked((uint)(size - 8)));
        WriteUInt32(wave, offset - 4, checked((uint)audioBytes));
    }

    private static void LimitDrums(FileStream wave, long offset, long audioBytes, int rate, float gain, Func<bool> cancelled)
    {
        var level = new DrumMixLevel(rate);
        var blockBytes = level.BlockSamples * sizeof(short);
        var chunk = (ChunkBytes / blockBytes - 1) * blockBytes;
        var buffer = new byte[ChunkBytes];
        var mixed = new float[ChunkBytes / sizeof(short)];
        var restore = 1f / (32768f * gain);
        wave.Position = offset;
        for (var remaining = audioBytes; remaining > 0; remaining -= chunk)
        {
            StemMixer.CheckCancellation(cancelled);
            var position = wave.Position;
            var bytes = (int)Math.Min(remaining, chunk);
            // Read one block ahead but leave it untouched for the next chunk.
            var data = buffer.AsSpan(0, (int)Math.Min(remaining, chunk + blockBytes));
            ReadExactly(wave, data);
            var pcm = MemoryMarshal.Cast<byte, short>(data);
            for (var i = 0; i < pcm.Length; i++)
                mixed[i] = pcm[i] * restore;
            var count = bytes / sizeof(short);
            level.Apply(mixed.AsSpan(0, pcm.Length), count, cancelled);
            for (var i = 0; i < count; i++)
                pcm[i] = (short)Math.Clamp(MathF.Round(mixed[i] * 32768f), short.MinValue, short.MaxValue);
            wave.Position = position;
            wave.Write(data[..bytes]);
        }
    }

    private static void RestoreMix(FileStream wave, long offset, long audioBytes, float gain, Func<bool> cancelled)
    {
        var buffer = new byte[ChunkBytes];
        var peak = 0;
        wave.Position = offset;
        for (var remaining = audioBytes; remaining > 0;)
        {
            StemMixer.CheckCancellation(cancelled);
            var bytes = (int)Math.Min(remaining, buffer.Length);
            var block = buffer.AsSpan(0, bytes);
            ReadExactly(wave, block);
            foreach (var sample in MemoryMarshal.Cast<byte, short>(block))
                peak = Math.Max(peak, Math.Abs((int)sample));
            remaining -= bytes;
        }

        var restore = peak == 0 ? 1.0 : Math.Min(1.0 / gain, (double)short.MaxValue / peak);
        if (restore != 1)
        {
            wave.Position = offset;
            for (var remaining = audioBytes; remaining > 0;)
            {
                StemMixer.CheckCancellation(cancelled);
                var position = wave.Position;
                var bytes = (int)Math.Min(remaining, buffer.Length);
                var block = buffer.AsSpan(0, bytes);
                ReadExactly(wave, block);
                var samples = MemoryMarshal.Cast<byte, short>(block);
                for (var index = 0; index < samples.Length; index++)
                    samples[index] = (short)Math.Round(samples[index] * restore);
                wave.Position = position;
                wave.Write(block);
                remaining -= bytes;
            }
        }
    }

    private static (long Offset, uint Bytes) ReadWaveData(FileStream wave, int outputRate)
    {
        Span<byte> header = stackalloc byte[12];
        ReadExactly(wave, header);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WAVE"u8)
            || (long)BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) + 8 != wave.Length)
            throw new InvalidDataException("FMOD did not return a complete RIFF WAV for the audio mix.");

        Span<byte> chunk = stackalloc byte[8];
        Span<byte> format = stackalloc byte[16];
        var validFormat = false;
        while (wave.Length - wave.Position >= chunk.Length)
        {
            ReadExactly(wave, chunk);
            var bytes = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var body = wave.Position;
            var end = body + bytes + (bytes & 1);
            if (end > wave.Length)
                break;
            if (chunk[..4].SequenceEqual("fmt "u8) && bytes >= format.Length)
            {
                ReadExactly(wave, format);
                validFormat = BinaryPrimitives.ReadUInt16LittleEndian(format) == 1
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[2..]) == 2
                    && BinaryPrimitives.ReadInt32LittleEndian(format[4..]) == outputRate
                    && BinaryPrimitives.ReadInt32LittleEndian(format[8..]) == outputRate * FrameBytes
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[12..]) == FrameBytes
                    && BinaryPrimitives.ReadUInt16LittleEndian(format[14..]) == 16;
            }
            else if (chunk[..4].SequenceEqual("data"u8) && validFormat)
                return (body, bytes);
            wave.Position = end;
        }
        throw new InvalidDataException("The offline output is missing the expected stereo PCM16 audio.");
    }

    private static void ReadExactly(Stream stream, Span<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var count = stream.Read(bytes);
            if (count == 0)
                throw new EndOfStreamException("The offline audio WAV ended during a read.");
            bytes = bytes[count..];
        }
    }

    private static void WriteUInt32(Stream stream, long position, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Position = position;
        stream.Write(bytes);
    }

    internal static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
