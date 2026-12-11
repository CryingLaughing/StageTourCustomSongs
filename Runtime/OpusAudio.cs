using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace StageTourCustomSongs;

internal static unsafe class OpusAudio
{
    internal const int SampleRate = 48000;
    private const int Channels = 2;
    private const int BitsPerSample = 16;
    private const int FrameBytes = Channels * BitsPerSample / 8;
    private const int FramesPerRead = 8192;
    private const int MaxWaveData = 512 * 1024 * 1024;
    private static Lazy<Decoder> decoder;

    private sealed class Decoder
    {
        internal Decoder(string path)
        {
            var module = NativeLibrary.Load(path);
            try
            {
                Open = Marshal.GetDelegateForFunctionPointer<OpenOpus>(NativeLibrary.GetExport(module, "stage_opus_open"));
                Read = Marshal.GetDelegateForFunctionPointer<ReadOpus>(NativeLibrary.GetExport(module, "stage_opus_read_stereo"));
                Seek = Marshal.GetDelegateForFunctionPointer<SeekOpus>(NativeLibrary.GetExport(module, "stage_opus_seek"));
                Close = Marshal.GetDelegateForFunctionPointer<CloseOpus>(NativeLibrary.GetExport(module, "stage_opus_close"));
            }
            catch
            {
                NativeLibrary.Free(module);
                throw;
            }
        }

        internal OpenOpus Open { get; }
        internal ReadOpus Read { get; }
        internal SeekOpus Seek { get; }
        internal CloseOpus Close { get; }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr OpenOpus([MarshalAs(UnmanagedType.LPWStr)] string path, out long frames, out int error);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReadOpus(IntPtr sound, short* destination, int frames);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SeekOpus(IntPtr sound, long frame);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void CloseOpus(IntPtr sound);

    internal static void Configure(string pluginDirectory)
    {
        var path = Path.GetFullPath(Path.Combine(pluginDirectory, "Native", "StageTourOpusDecoder.dll"));
        Volatile.Write(ref decoder, new Lazy<Decoder>(() => new Decoder(path)));
    }

    internal static bool IsOpus(string path)
    {
        var extension = Path.GetExtension(path);
        if (!string.Equals(extension, ".opus", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(extension, ".ogg", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> page = stackalloc byte[27];
            Span<byte> lacing = stackalloc byte[255];
            Span<byte> signature = stackalloc byte[8];

            // Ogg collects the beginning-of-stream pages before the remaining packets.
            for (var index = 0; index < 16 && ReadHeader(file, page); index++)
            {
                if (!page[..4].SequenceEqual("OggS"u8) || page[4] != 0 || (page[5] & 2) == 0)
                    break;

                var table = lacing[..page[26]];
                if (table.IsEmpty || !ReadHeader(file, table))
                    break;

                var pageBytes = 0;
                foreach (var length in table)
                    pageBytes += length;

                if (table[0] >= signature.Length)
                {
                    if (!ReadHeader(file, signature))
                        break;
                    if (signature.SequenceEqual("OpusHead"u8))
                        return true;
                    pageBytes -= signature.Length;
                }
                file.Seek(pageBytes, SeekOrigin.Current);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Unreadable input can be handled by the normal audio loader.
        }
        return false;
    }

    internal static string DecodeToTemporaryWave(string original, Func<bool> cancelled = null)
    {
        ThrowIfCancelled(cancelled);
        var api = GetDecoder();
        var source = api.Open(Path.GetFullPath(original), out var frames, out var error);
        if (source == IntPtr.Zero)
            throw new InvalidDataException($"The Opus decoder could not open this stream (result {error}).");

        string temporary = null;
        var created = false;
        var complete = false;
        try
        {
            if (frames <= 0 || frames > MaxWaveData / FrameBytes)
                throw new InvalidDataException("The decoded Opus audio exceeds the supported WAV size.");

            temporary = Path.Combine(Path.GetTempPath(), $"stagetour-custom-opus-{Guid.NewGuid():N}.wav");
            using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       64 * 1024, FileOptions.SequentialScan))
            {
                created = true;
                using var header = new BinaryWriter(destination, System.Text.Encoding.UTF8, leaveOpen: true);
                WriteWaveHeader(header, checked((uint)(frames * FrameBytes)));
                var buffer = new byte[FramesPerRead * FrameBytes];
                fixed (byte* pcm = buffer)
                {
                    while (frames > 0)
                    {
                        ThrowIfCancelled(cancelled);
                        var requested = (int)Math.Min(frames, FramesPerRead);
                        var read = api.Read(source, (short*)pcm, requested);
                        if (read <= 0 || read > requested)
                            throw new InvalidDataException($"Opus decoding ended before the expected audio length (result {read}).");
                        destination.Write(buffer, 0, read * FrameBytes);
                        frames -= read;
                    }
                }
                ThrowIfCancelled(cancelled);
            }
            complete = true;
            return temporary;
        }
        finally
        {
            api.Close(source);
            if (created && !complete)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal static SeekablePcm OpenStream(string path) => new(path);

    internal sealed class SeekablePcm : IDisposable
    {
        private readonly Decoder api;
        private IntPtr handle;

        internal SeekablePcm(string path)
        {
            api = GetDecoder();
            handle = api.Open(Path.GetFullPath(path), out var frames, out var error);
            if (handle == IntPtr.Zero)
                throw new InvalidDataException($"The Opus decoder could not open this stream (result {error}).");
            Frames = frames;
        }

        internal long Frames { get; }

        internal int Read(short* destination, int frames) => api.Read(handle, destination, frames);

        internal bool Seek(long frame) => api.Seek(handle, frame) == 0;

        public void Dispose()
        {
            var source = Interlocked.Exchange(ref handle, IntPtr.Zero);
            if (source != IntPtr.Zero)
                api.Close(source);
        }
    }

    private static Decoder GetDecoder() => Volatile.Read(ref decoder)?.Value
        ?? throw new InvalidOperationException("The Opus decoder has not been configured.");

    private static bool ReadHeader(Stream stream, Span<byte> data)
    {
        while (!data.IsEmpty)
        {
            var read = stream.Read(data);
            if (read == 0)
                return false;
            data = data[read..];
        }
        return true;
    }

    private static void ThrowIfCancelled(Func<bool> cancelled)
    {
        if (cancelled?.Invoke() == true)
            throw new OperationCanceledException("Opus decoding was cancelled.");
    }

    private static void WriteWaveHeader(BinaryWriter writer, uint bytes)
    {
        writer.Write("RIFF"u8);
        writer.Write(36u + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16u);
        writer.Write((ushort)1);
        writer.Write((ushort)Channels);
        writer.Write((uint)SampleRate);
        writer.Write((uint)(SampleRate * FrameBytes));
        writer.Write((ushort)FrameBytes);
        writer.Write((ushort)BitsPerSample);
        writer.Write("data"u8);
        writer.Write(bytes);
    }
}
