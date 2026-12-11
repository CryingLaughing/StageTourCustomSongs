using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using FMOD;

namespace StageTourCustomSongs;

internal static unsafe class LongDrumStemMixer
{
    private const int FrameBytes = sizeof(short) * 2;
    private const int ChunkBytes = 256 * 1024;
    private const int WriterPaddingBlocks = 3;
    private const int HeaderAllowance = 1024;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total, out ulong free);

    internal static string Render(string[] paths, int outputRate, Func<bool> cancelled)
    {
        DrumStemMixer.CheckCancellation(cancelled);
        var path = CreateWave();
        var completed = false;
        try
        {
            // The streams already have their authored balance. Record with headroom, then restore a
            // common gain up to the peak limit after trimming the offline mixer's padding.
            var renderGain = 0.4f / paths.Length;
            var (frames, padding, _) = RenderWave(paths, outputRate, path, renderGain, cancelled);
            TrimAndNormalize(path, outputRate, frames, padding, renderGain, cancelled);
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
        Func<bool> cancelled)
    {
        DrumStemMixer.CheckCancellation(cancelled);
        var path = CreateWave();
        try
        {
            var gain = 0.4f / paths.Length;
            var (frames, padding, totalFrames) = RenderWave(paths, outputRate, path, gain, cancelled, (startMs, endMs));
            TrimAndNormalize(path, outputRate, frames, padding, gain, cancelled);
            using var wave = File.OpenRead(path);
            var (offset, bytes) = ReadWaveData(wave, outputRate);
            var pcm = new byte[checked((int)bytes)];
            wave.Position = offset;
            ReadExactly(wave, pcm);
            DrumStemMixer.CheckCancellation(cancelled);
            return (pcm, totalFrames);
        }
        finally { Delete(path); }
    }

    private static string CreateWave()
    {
        var path = Path.Combine(Path.GetTempPath(), $"stagetour-custom-drums-{Guid.NewGuid():N}.wav");
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        return path;
    }

    private static (long Frames, long Padding, long TotalFrames) RenderWave(string[] paths, int outputRate, string path,
        float gain, Func<bool> cancelled, (int StartMs, int EndMs)? preview = null)
    {
        var lifetimes = preview.HasValue ? new IDisposable[paths.Length] : null;
        var players = new List<Channel>(paths.Length);
        CustomSongs.CheckFmod(Factory.System_Create(out var system), "creating the offline drum mixer");
        var filename = IntPtr.Zero;
        var rendered = false;
        try
        {
            CustomSongs.CheckFmod(system.setOutput(OUTPUTTYPE.WAVWRITER_NRT), "selecting offline drum output");
            CustomSongs.CheckFmod(system.setSoftwareFormat(outputRate, SPEAKERMODE.STEREO, 0), "setting the offline drum output format");
            filename = Marshal.StringToCoTaskMemUTF8(path);
            CustomSongs.CheckFmod(system.init(16, INITFLAGS.STREAM_FROM_UPDATE | INITFLAGS.CLIP_OUTPUT, filename),
                "initializing the offline drum mixer");
            CustomSongs.CheckFmod(system.getDSPBufferSize(out var block, out _), "reading the offline drum block size");
            if (block == 0)
                throw new InvalidDataException("FMOD returned an empty offline mixer block.");

            long frames = 0, totalFrames = 0;
            for (var index = 0; index < paths.Length; index++)
            {
                DrumStemMixer.CheckCancellation(cancelled);
                Sound sound;
                if (lifetimes is not null)
                    sound = PreviewAudioSource.Open(system, paths[index], out lifetimes[index]);
                else
                {
                    var extra = new CREATESOUNDEXINFO { cbsize = sizeof(CREATESOUNDEXINFO), ignoresetfilesystem = 1 };
                    CustomSongs.CheckFmod(system.createStream(paths[index], MODE.ACCURATETIME | MODE._2D | MODE.LOOP_OFF, ref extra, out sound),
                        $"opening split drum source {Path.GetFileName(paths[index])}");
                }
                var source = DrumStemMixer.ReadFormat(sound);
                totalFrames = Math.Max(totalFrames, DrumStemMixer.ResampledFrames(source, outputRate));
                var start = preview.HasValue ? ((long)preview.Value.StartMs * source.Rate + 500) / 1000 : 0;
                if (start >= source.Frames)
                    continue;
                var remaining = ((source.Frames - start) * outputRate + source.Rate - 1) / source.Rate;
                frames = Math.Max(frames, remaining);
                CustomSongs.CheckFmod(system.playSound(sound, default, true, out var player), "preparing an offline drum channel");
                if (start > 0)
                    CustomSongs.CheckFmod(player.setPosition(checked((uint)start), TIMEUNIT.PCM), "seeking a preview drum channel");
                CustomSongs.CheckFmod(player.setMixMatrix(StereoMatrix(source.Channels), 2, source.Channels, source.Channels),
                    "routing an offline drum channel to stereo");
                CustomSongs.CheckFmod(player.setVolumeRamp(false), "setting the initial drum volume without a ramp");
                CustomSongs.CheckFmod(player.setVolume(gain), "setting offline drum headroom");
                players.Add(player);
            }

            if (preview is { } range)
            {
                if (frames == 0)
                    throw new InvalidDataException("All split drum sources end before the preview starts.");
                frames = Math.Min(frames, (long)(range.EndMs - range.StartMs) * outputRate / 1000);
            }
            var updates = (frames + block - 1) / block;
            var padding = (long)WriterPaddingBlocks * block;
            CheckDiskCapacity(path, (updates * block + padding) * FrameBytes);
            foreach (var player in players)
                CustomSongs.CheckFmod(player.setPaused(false), "starting an offline drum channel");
            for (long index = 0; index < updates; index++)
            {
                DrumStemMixer.CheckCancellation(cancelled);
                CustomSongs.CheckFmod(system.update(), "rendering the offline drum mix");
            }

            rendered = true;
            return (frames, padding, totalFrames);
        }
        finally
        {
            // The offline system owns its channels and source streams and closes the WAV on release.
            try
            {
                var result = system.release();
                if (rendered)
                    CustomSongs.CheckFmod(result, "finalizing the offline drum WAV");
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
            throw new InvalidDataException("The split drum mix exceeds the RIFF WAV size limit.");

        // The writer still reports disk errors if the volume does not report capacity or free space changes.
        if (GetDiskFreeSpaceExW(Path.GetDirectoryName(path), out var available, out _, out _) && available < (ulong)physicalBytes)
            throw new IOException("There is not enough space in the temporary directory to prepare the split drum mix.");
    }

    private static void TrimAndNormalize(string path, int outputRate, long frames, long padding,
        float gain, Func<bool> cancelled)
    {
        var audioBytes = checked(frames * FrameBytes);
        using var wave = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, ChunkBytes);
        var (offset, savedBytes) = ReadWaveData(wave, outputRate);
        if (savedBytes < audioBytes || savedBytes > (frames + padding) * FrameBytes || savedBytes % FrameBytes != 0)
            throw new InvalidDataException("The offline drum mix has an unexpected length.");

        var buffer = new byte[ChunkBytes];
        var peak = 0;
        wave.Position = offset;
        for (var remaining = audioBytes; remaining > 0;)
        {
            DrumStemMixer.CheckCancellation(cancelled);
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
                DrumStemMixer.CheckCancellation(cancelled);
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

        DrumStemMixer.CheckCancellation(cancelled);
        var size = offset + audioBytes;
        wave.SetLength(size);
        WriteUInt32(wave, 4, checked((uint)(size - 8)));
        WriteUInt32(wave, offset - 4, checked((uint)audioBytes));
    }

    private static (long Offset, uint Bytes) ReadWaveData(FileStream wave, int outputRate)
    {
        Span<byte> header = stackalloc byte[12];
        ReadExactly(wave, header);
        if (!header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WAVE"u8)
            || (long)BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) + 8 != wave.Length)
            throw new InvalidDataException("FMOD did not return a complete RIFF WAV for the drum mix.");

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
                throw new EndOfStreamException("The offline drum WAV ended during a read.");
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
