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
    private static readonly ReadCallback Read = ReadPcm;
    private static readonly SeekCallback Seek = SeekPcm;
    private static long nextToken;

    internal delegate int PcmRead(short* destination, int frames);
    internal delegate bool PcmSeek(long frame);

    // The caller releases the FMOD Sound before disposing its optional source lifetime.
    internal static Sound Open(FMOD.System core, string path, out IDisposable lifetime)
    {
        lifetime = null;
        if (OpusAudio.IsOpus(path))
            return OpenOpus(core, path, out lifetime);

        var encodedPath = Encoding.UTF8.GetBytes(Path.GetFullPath(path) + '\0');
        var info = new CREATESOUNDEXINFO { cbsize = sizeof(CREATESOUNDEXINFO), ignoresetfilesystem = 1 };
        fixed (byte* filename = encodedPath)
            return Create(core, filename, StreamMode, &info);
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
        PcmRead read, PcmSeek seek, IDisposable source, out IDisposable lifetime)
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
            stream = new PcmStream(token, sampleRate, frameCount, read, seek, source);
            if (!Streams.TryAdd(token, stream))
                throw new InvalidOperationException("The audio stream could not register its PCM callbacks.");
            var info = new CREATESOUNDEXINFO
            {
                cbsize = sizeof(CREATESOUNDEXINFO),
                length = checked((uint)(frameCount * StereoFrameBytes)),
                numchannels = 2,
                defaultfrequency = sampleRate,
                format = SOUND_FORMAT.PCM16,
                decodebuffersize = 4096,
                pcmreadcallback_internal = Marshal.GetFunctionPointerForDelegate(Read),
                pcmsetposcallback_internal = Marshal.GetFunctionPointerForDelegate(Seek),
                userdata = token,
            };
            var sound = Create(core, null, StreamMode | MODE.OPENUSER, &info);
            lifetime = stream;
            return sound;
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

    private static bool FindStream(IntPtr sound, out PcmStream stream)
    {
        stream = null;
        return Native.Value.GetUserData(sound, out var token) == RESULT.OK && Streams.TryGetValue(token, out stream);
    }

    private static RESULT ReadPcm(IntPtr sound, IntPtr output, uint bytes)
    {
        if (output == IntPtr.Zero || bytes > int.MaxValue || bytes % StereoFrameBytes != 0)
            return RESULT.ERR_INVALID_PARAM;

        var buffer = new Span<byte>((void*)output, (int)bytes);
        try
        {
            if (FindStream(sound, out var stream))
                return stream.Fill(buffer);
            buffer.Clear();
            return RESULT.ERR_INVALID_HANDLE;
        }
        catch (Exception)
        {
            buffer.Clear();
            return RESULT.ERR_INTERNAL;
        }
    }

    private static RESULT SeekPcm(IntPtr sound, int subsound, uint position, TIMEUNIT unit)
    {
        try
        {
            return FindStream(sound, out var stream)
                ? stream.SetPosition(position, unit)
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
        private readonly int sampleRate;
        private readonly long frames;
        private readonly PcmRead read;
        private readonly PcmSeek seek;
        private readonly IDisposable source;
        private long position;
        private bool disposed;

        internal PcmStream(IntPtr token, int sampleRate, long frames, PcmRead read, PcmSeek seek, IDisposable source)
        {
            this.token = token;
            this.sampleRate = sampleRate;
            this.frames = frames;
            this.read = read;
            this.seek = seek;
            this.source = source;
        }

        internal RESULT Fill(Span<byte> output)
        {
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
                    remaining -= count;
                    position += count;
                    output = output[(count * StereoFrameBytes)..];
                }
                output.Clear();
                return RESULT.OK;
            }
        }

        internal RESULT SetPosition(uint value, TIMEUNIT unit)
        {
            var frame = unit switch
            {
                TIMEUNIT.PCM => (long)value,
                TIMEUNIT.PCMBYTES when value % StereoFrameBytes == 0 => value / StereoFrameBytes,
                TIMEUNIT.MS => (long)value * sampleRate / 1000,
                _ => -1,
            };
            if (frame < 0 || frame > frames)
                return RESULT.ERR_INVALID_PARAM;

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
                GetUserData = Export<GetUserDataCall>(module, "FMOD_Sound_GetUserData");
                Release = Export<ReleaseCall>(module, "FMOD_Sound_Release");
            }
            catch
            {
                NativeLibrary.Free(module);
                throw;
            }
        }

        internal CreateStreamCall CreateStream { get; }
        internal GetUserDataCall GetUserData { get; }
        internal ReleaseCall Release { get; }

        private static T Export<T>(IntPtr module, string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT CreateStreamCall(IntPtr core, byte* filename, MODE mode, CREATESOUNDEXINFO* info, out IntPtr sound);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT GetUserDataCall(IntPtr sound, out IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT ReleaseCall(IntPtr sound);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT ReadCallback(IntPtr sound, IntPtr output, uint bytes);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate RESULT SeekCallback(IntPtr sound, int subsound, uint position, TIMEUNIT unit);
}
