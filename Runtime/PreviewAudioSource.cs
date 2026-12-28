using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BepInEx;
using FMOD;

namespace StageTourCustomSongs;

internal static unsafe class PreviewAudioSource
{
    private const int StereoFrameBytes = 2 * sizeof(short);
    private const MODE StreamMode = MODE._2D | MODE.LOOP_OFF | MODE.CREATESTREAM;
    private static readonly Lazy<NativeStreams> Native = new(() => new NativeStreams());
    private static readonly ConcurrentDictionary<IntPtr, PcmStream> Streams = new();
    private static readonly OpenCallback OpenFile = OpenPcm;
    private static readonly CloseCallback CloseFile = ClosePcm;
    private static readonly ReadCallback Read = ReadPcm;
    private static readonly SeekCallback Seek = SeekPcm;
    private static long nextToken;

    internal delegate int PcmRead(short* destination, int frames);
    internal delegate bool PcmSeek(long frame);

    // FMOD's default MP3 estimate can be too short to seek or longer than the recording.
    internal static bool IsMp3(string path) =>
        string.Equals(Path.GetExtension(path), ".mp3", StringComparison.OrdinalIgnoreCase);

    internal static MODE TimingMode(string path) => IsMp3(path) ? MODE.ACCURATETIME : MODE.DEFAULT;

    // The caller releases the FMOD Sound before disposing its optional source lifetime.
    internal static Sound Open(FMOD.System core, string path, out IDisposable lifetime)
    {
        lifetime = null;
        if (OpusAudio.IsOpus(path))
            return OpenOpus(core, path, out lifetime);

        if (OpusAudio.TryOpenMp3(path) is { } mp3)
            return OpenStereoPcm16(core, mp3.Rate, mp3.Frames, mp3.Read, mp3.Seek, mp3, out lifetime);

        return OpenEncoded(core, path, out lifetime);
    }

    internal static Sound OpenEncoded(FMOD.System core, string path, out IDisposable lifetime)
    {
        lifetime = null;
        var mode = StreamMode | TimingMode(path);
        if (SngPackage.Container(path) != null)
            return OpenPackage(core, path, mode, out lifetime);
        var encodedPath = Encoding.UTF8.GetBytes(Path.GetFullPath(path) + '\0');
        var info = new CREATESOUNDEXINFO { cbsize = sizeof(CREATESOUNDEXINFO), ignoresetfilesystem = 1 };
        fixed (byte* filename = encodedPath)
            return Create(core, filename, mode, &info);
    }

    internal static Sound OpenPackage(FMOD.System core, string path, MODE mode, out IDisposable lifetime)
    {
        var source = new SngAudio(path, true);
        try
        {
            var callbacks = source.Callbacks();
            if (sizeof(CREATESOUNDEXINFO) != callbacks.Size)
                throw new InvalidDataException("Unsupported FMOD stream layout.");
            var info = (CREATESOUNDEXINFO*)(&callbacks);
            lifetime = source;
            if ((mode & MODE.CREATESTREAM) != 0)
            {
                fixed (byte* name = Encoding.UTF8.GetBytes(Path.GetFileName(path) + '\0'))
                    return Create(core, name, mode, info);
            }
            CustomSongs.CheckFmod(core.createSound(Path.GetFileName(path), mode, ref *info, out var sound),
                "opening a packaged audio source");
            return sound;
        }
        catch { source.Dispose(); throw; }
    }

    // Use the same stream timing as file-backed stems for the completed gameplay mix.
    internal static Sound OpenStereoFloat(FMOD.System core, float* samples, int frames, int sampleRate)
    {
        var info = new CREATESOUNDEXINFO
        {
            cbsize = sizeof(CREATESOUNDEXINFO),
            length = checked((uint)frames * 2 * sizeof(float)),
            numchannels = 2,
            defaultfrequency = sampleRate,
            format = SOUND_FORMAT.PCMFLOAT,
            ignoresetfilesystem = 1,
        };
        return Create(core, (byte*)samples, StreamMode | MODE.OPENMEMORY | MODE.OPENRAW, &info);
    }

    // Both gameplay and previews keep the decoder alive until FMOD releases the sound.
    internal static Sound OpenOpus(FMOD.System core, string path, out IDisposable lifetime)
    {
        var source = OpusAudio.OpenStream(path);
        return OpenStereoPcm16(core, OpusAudio.SampleRate, source.Frames, source.Read, source.Seek, source, out lifetime);
    }

    // The reader owns a cursor on the complete song timeline. A windowed source can return silence outside its window.
    // Ownership of source transfers on entry, including when the FMOD stream cannot be created.
    internal static Sound OpenStereoPcm16(FMOD.System core, int sampleRate, long frameCount,
        PcmRead read, PcmSeek seek, IDisposable source, out IDisposable lifetime, MODE mode = StreamMode)
    {
        lifetime = null;
        PcmStream stream = null;
        try
        {
            if (sampleRate <= 0 || frameCount <= 0 || frameCount > uint.MaxValue / StereoFrameBytes)
                throw new InvalidDataException("The PCM stream has an unsupported sample rate or length.");
            ArgumentNullException.ThrowIfNull(read);
            ArgumentNullException.ThrowIfNull(seek);

            var token = new IntPtr(Interlocked.Increment(ref nextToken));
            stream = new PcmStream(token, frameCount, read, seek, source);
            if (!Streams.TryAdd(token, stream))
                throw new InvalidOperationException("The audio stream could not register its PCM callbacks.");
            var info = new CREATESOUNDEXINFO
            {
                cbsize = sizeof(CREATESOUNDEXINFO),
                length = checked((uint)(frameCount * StereoFrameBytes)),
                numchannels = 2,
                defaultfrequency = sampleRate,
                format = SOUND_FORMAT.PCM16,
                fileuseropen_internal = Marshal.GetFunctionPointerForDelegate(OpenFile),
                fileuserclose_internal = Marshal.GetFunctionPointerForDelegate(CloseFile),
                fileuserread_internal = Marshal.GetFunctionPointerForDelegate(Read),
                fileuserseek_internal = Marshal.GetFunctionPointerForDelegate(Seek),
                fileuserdata = token,
            };
            // OPENUSER can leave a mixed preview behind file-backed stems after a seek.
            // Expose the same window as a raw file so FMOD handles buffering and seeking.
            fixed (byte* name = "custom.pcm\0"u8)
            {
                Sound sound;
                if ((mode & MODE.CREATESTREAM) != 0)
                    sound = Create(core, name, mode | MODE.OPENRAW, &info);
                else
                    CustomSongs.CheckFmod(core.createSound("custom.pcm", mode | MODE.OPENRAW, ref info, out sound),
                        "opening a gapless split audio source");
                lifetime = stream;
                return sound;
            }
        }
        catch
        {
            if (stream == null)
                source?.Dispose();
            else
                stream.Dispose();
            throw;
        }
    }

    private static Sound Create(FMOD.System core, byte* filename, MODE mode, CREATESOUNDEXINFO* info)
    {
        var native = Native.Value;
        var result = native.CreateStream(core.handle, filename, mode, info, out var sound);
        if (result == RESULT.OK && sound != IntPtr.Zero)
            return new Sound { handle = sound };
        if (sound != IntPtr.Zero)
            native.Release(sound);
        throw new IOException($"FMOD could not open the audio stream ({result}).");
    }

    private static RESULT OpenPcm(IntPtr name, out uint size, out IntPtr handle, IntPtr token)
    {
        size = 0;
        handle = IntPtr.Zero;
        if (!Streams.TryGetValue(token, out var stream))
            return RESULT.ERR_INVALID_HANDLE;
        var result = SeekPcm(token, 0, token);
        if (result != RESULT.OK)
            return result;
        size = stream.Length;
        handle = token;
        return RESULT.OK;
    }

    // The song session releases the decoder after FMOD releases the sound.
    private static RESULT ClosePcm(IntPtr handle, IntPtr token) => RESULT.OK;

    private static RESULT ReadPcm(IntPtr handle, IntPtr output, uint bytes, out uint bytesRead, IntPtr token)
    {
        bytesRead = 0;
        if (output == IntPtr.Zero || bytes > int.MaxValue || bytes % StereoFrameBytes != 0)
            return RESULT.ERR_INVALID_PARAM;

        var buffer = new Span<byte>((void*)output, (int)bytes);
        try
        {
            if (Streams.TryGetValue(handle, out var stream))
                return stream.Fill(buffer, out bytesRead);
            buffer.Clear();
            return RESULT.ERR_INVALID_HANDLE;
        }
        catch (Exception)
        {
            bytesRead = 0;
            buffer.Clear();
            return RESULT.ERR_INTERNAL;
        }
    }

    private static RESULT SeekPcm(IntPtr handle, uint position, IntPtr token)
    {
        try
        {
            return Streams.TryGetValue(handle, out var stream)
                ? stream.SetPosition(position)
                : RESULT.ERR_INVALID_HANDLE;
        }
        catch (Exception)
        {
            return RESULT.ERR_INTERNAL;
        }
    }

    private sealed class PcmStream : IDisposable
    {
        private readonly object gate = new();
        private readonly IntPtr token;
        private readonly long frames;
        private readonly PcmRead read;
        private readonly PcmSeek seek;
        private readonly IDisposable source;
        private long position;
        private bool disposed;

        internal uint Length => (uint)(frames * StereoFrameBytes);

        internal PcmStream(IntPtr token, long frames, PcmRead read, PcmSeek seek, IDisposable source)
        {
            this.token = token;
            this.frames = frames;
            this.read = read;
            this.seek = seek;
            this.source = source;
        }

        internal RESULT Fill(Span<byte> output, out uint bytesRead)
        {
            bytesRead = 0;
            lock (gate)
            {
                if (disposed)
                {
                    output.Clear();
                    return RESULT.ERR_INVALID_HANDLE;
                }

                var remaining = (int)Math.Min(output.Length / StereoFrameBytes, frames - position);
                while (remaining > 0)
                {
                    int count;
                    fixed (byte* destination = output)
                        count = read((short*)destination, remaining);
                    if (count <= 0 || count > remaining)
                    {
                        output.Clear();
                        return RESULT.ERR_FILE_BAD;
                    }
                    bytesRead += (uint)(count * StereoFrameBytes);
                    remaining -= count;
                    position += count;
                    output = output[(count * StereoFrameBytes)..];
                }
                return output.IsEmpty ? RESULT.OK : RESULT.ERR_FILE_EOF;
            }
        }

        internal RESULT SetPosition(uint value)
        {
            if (value % StereoFrameBytes != 0 || value > Length)
                return RESULT.ERR_INVALID_PARAM;
            var frame = value / StereoFrameBytes;

            lock (gate)
            {
                if (disposed)
                    return RESULT.ERR_INVALID_HANDLE;
                if (frame != position && frame < frames && !seek(frame))
                    return RESULT.ERR_FILE_BAD;
                position = frame;
                return RESULT.OK;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                    return;
                disposed = true;
                Streams.TryRemove(token, out _);
                source?.Dispose();
            }
        }
    }

    // Call the Core C API directly so PCM callbacks on FMOD's stream threads do not enter IL2CPP.
    private sealed class NativeStreams
    {
        internal NativeStreams()
        {
            var path = Path.Combine(Paths.GameRootPath, "StageTour_Data", "Plugins", "x86_64", "fmodstudio.dll");
            var module = NativeLibrary.Load(path);
            try
            {
                CreateStream = Export<CreateStreamCall>(module, "FMOD_System_CreateStream");
                Release = Export<ReleaseCall>(module, "FMOD_Sound_Release");
            }
            catch
            {
                NativeLibrary.Free(module);
                throw;
            }
        }

        internal CreateStreamCall CreateStream { get; }
        internal ReleaseCall Release { get; }

        private static T Export<T>(IntPtr module, string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT CreateStreamCall(IntPtr core, byte* filename, MODE mode, CREATESOUNDEXINFO* info, out IntPtr sound);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT ReleaseCall(IntPtr sound);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT OpenCallback(IntPtr name, out uint size, out IntPtr handle, IntPtr token);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT CloseCallback(IntPtr handle, IntPtr token);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT ReadCallback(IntPtr handle, IntPtr output, uint bytes, out uint bytesRead, IntPtr token);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT SeekCallback(IntPtr handle, uint position, IntPtr token);
}
