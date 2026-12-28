using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace StageTourCustomSongs;

// FMOD and the native decoders read the same bounded stream. A token remains valid through
// native release. Late calls on a cancelled preview cannot reach a reused handle.
internal sealed unsafe class SngAudio : IDisposable
{
    private static long sequence;
    private static readonly ConcurrentDictionary<IntPtr, Stream> Streams = new();
    private readonly IntPtr token;

    internal SngAudio(string path, bool playback)
    {
        token = new IntPtr(Interlocked.Increment(ref sequence));
        var stream = SngPackage.Open(path, playback);
        if (Streams.TryAdd(token, stream)) return;
        stream.Dispose();
        throw new IOException("Cannot register .sng stream.");
    }

    public void Dispose()
    {
        if (Streams.TryRemove(token, out var stream))
            lock (stream) stream.Dispose();
    }

    // FMOD_CREATESOUNDEXINFO for the same x64 FMOD ABI as the game's interop.
    [StructLayout(LayoutKind.Explicit, Size = 224)]
    internal struct Info
    {
        [FieldOffset(0)] internal int Size;
        [FieldOffset(120)] internal IntPtr Open;
        [FieldOffset(128)] internal IntPtr Close;
        [FieldOffset(136)] internal IntPtr Read;
        [FieldOffset(144)] internal IntPtr Seek;
        [FieldOffset(168)] internal IntPtr User;
    }

    internal Info Callbacks()
    {
        if (Streams[token].Length > uint.MaxValue)
            throw new InvalidDataException("This audio entry exceeds FMOD's 4 GiB stream limit.");
        var info = FileCallbacks;
        info.User = token;
        return info;
    }

    private delegate int OpenCallback(IntPtr name, uint* size, IntPtr* handle, IntPtr user);
    private static readonly OpenCallback OnOpen = Open;
    private delegate int CloseCallback(IntPtr handle, IntPtr user);
    private static readonly CloseCallback OnClose = Close;
    private delegate int ReadCallback(IntPtr handle, byte* buffer, uint count, uint* used, IntPtr user);
    private static readonly ReadCallback OnRead = Read;
    private delegate int SeekCallback(IntPtr handle, uint offset, IntPtr user);
    private static readonly SeekCallback OnSeek = Seek;
    private delegate int OpusReadCallback(IntPtr handle, byte* buffer, int count);
    private static readonly OpusReadCallback OnOpusRead = OpusRead;
    private delegate int OpusSeekCallback(IntPtr handle, long offset, int origin);
    private static readonly OpusSeekCallback OnOpusSeek = OpusSeek;
    private delegate long OpusTellCallback(IntPtr handle);
    private static readonly OpusTellCallback OnOpusTell = OpusTell;

    // Only the token varies by stream. Keep the delegates rooted and resolve their
    // native addresses once, even when multiple stems are opened in succession.
    private static readonly Info FileCallbacks = new()
    {
        Size = sizeof(Info),
        Open = Marshal.GetFunctionPointerForDelegate(OnOpen),
        Close = Marshal.GetFunctionPointerForDelegate(OnClose),
        Read = Marshal.GetFunctionPointerForDelegate(OnRead),
        Seek = Marshal.GetFunctionPointerForDelegate(OnSeek)
    };
    private static readonly IntPtr DecoderRead = Marshal.GetFunctionPointerForDelegate(OnOpusRead);
    private static readonly IntPtr DecoderSeek = Marshal.GetFunctionPointerForDelegate(OnOpusSeek);
    private static readonly IntPtr DecoderTell = Marshal.GetFunctionPointerForDelegate(OnOpusTell);

    private const int FileBad = 13, FileEof = 16;
    private static int Open(IntPtr name, uint* size, IntPtr* handle, IntPtr user)
    {
        try
        {
            *size = checked((uint)Streams[user].Length);
            *handle = user;
            return Move(user, 0, 0) == 0 ? 0 : FileBad;
        }
        catch { return FileBad; }
    }
    private static int Close(IntPtr handle, IntPtr user) => 0;
    private static int Read(IntPtr handle, byte* buffer, uint count, uint* used, IntPtr user)
    {
        *used = 0;
        if (count > int.MaxValue) return FileBad;
        int read = Fill(handle, buffer, (int)count);
        if (read < 0) return FileBad;
        *used = (uint)read;
        return *used == count ? 0 : FileEof;
    }
    private static int Seek(IntPtr handle, uint offset, IntPtr user) => Move(handle, offset, 0) == 0 ? 0 : FileBad;

    private static int Fill(IntPtr handle, byte* buffer, int count)
    {
        try
        {
            var stream = Streams[handle];
            lock (stream) return stream.Read(new Span<byte>(buffer, count));
        }
        catch { return -1; }
    }
    private static int Move(IntPtr handle, long offset, int origin)
    {
        try
        {
            var stream = Streams[handle];
            lock (stream) stream.Seek(offset, (SeekOrigin)origin);
            return 0;
        }
        catch { return -1; }
    }

    private static int OpusRead(IntPtr handle, byte* buffer, int count) => Fill(handle, buffer, count);
    private static int OpusSeek(IntPtr handle, long offset, int origin) => Move(handle, offset, origin);
    private static long OpusTell(IntPtr handle)
    {
        try { return Streams[handle].Position; }
        catch { return -1; }
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr StreamOpen(IntPtr handle, IntPtr callbacks, out long frames, out int result);

    internal IntPtr OpenDecoder(StreamOpen open, out long frames, out int result)
    {
        IntPtr* callbacks = stackalloc IntPtr[4] { DecoderRead, DecoderSeek, DecoderTell, IntPtr.Zero };
        return open(token, (IntPtr)callbacks, out frames, out result);
    }
}
