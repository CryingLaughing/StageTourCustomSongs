using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Unity.IL2CPP.Hook;
using FMOD;
using FMOD.Studio;
using FMODUnity;
using RebirthClient.Common.Audio;
using RebirthClient.Common.Song;
using RebirthCommon.Info;
using RebirthCommon.Song;

namespace StageTourCustomSongs;

public sealed unsafe partial class CustomSongs
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr BankEventFactory(IntPtr data, IntPtr callback, IntPtr method);
    private static BankEventFactory originalFactory;
    private static readonly BankEventFactory PreviewFactory = CreateBankPreview;
    private static INativeDetour factoryHook;

    private sealed class BankPreview
    {
        internal PreviewMix Mix = PreviewMix.Bank;
        internal string Id;
        internal IntPtr Source;
        internal int Epoch;
        internal EventInstance Event;
        internal EVENT_CALLBACK Callback;
    }

    private static RebirthClient.Menu.MusicPlayer menuMusic;
    private static BankPreview pendingBank;
    [ThreadStatic] private static BankPreview openingBank;

    private static void InstallBankPreviews()
    {
        try
        {
            factoryHook = INativeDetour.CreateAndApply(NativeAddress<SongAudio>("CreateEventInstance", 2),
                PreviewFactory, out originalFactory);
        }
        catch (Exception error)
        {
            log.LogWarning($"Using the default bank preview loader: {error.Message}");
        }
    }

    // The shared factory is also used outside the library. Only intercept the synchronous
    // call for a known Quickplay preview or its menu player's own song request.
    private static IntPtr LoadGameBank(IntPtr song, float speed, IntPtr source, IntPtr excluded, IntPtr method)
    {
        var request = Volatile.Read(ref pendingBank);
        if (request is null || request.Source != source || song == IntPtr.Zero || speed != 1f
            || new SongEntry(song).Id != request.Id
            || Interlocked.CompareExchange(ref pendingBank, null, request) != request)
        {
            // The menu player loads on a worker. Match its exact request and stem array
            // without querying Unity scene state there. Other bank loads stay native.
            int epoch = Volatile.Read(ref previewEpoch);
            var player = Volatile.Read(ref menuMusic);
            if (player is null || source == IntPtr.Zero || player._cancellation?.Pointer != source
                || song == IntPtr.Zero || player._previouslyPlayedSong?.Pointer != song || speed != 1f
                || excluded == IntPtr.Zero || excluded != RebirthClient.Menu.MusicPlayer._songPlayerExcludedStems?.Pointer)
                return originalBank(song, speed, source, excluded, method);
            request = new BankPreview { Mix = PreviewMix.Menu, Epoch = epoch };
        }

        var previous = openingBank;
        openingBank = request;
        try
        {
            var result = originalBank(song, speed, source, excluded, method);
            if (result != IntPtr.Zero && request.Event.handle != IntPtr.Zero)
            {
                var owner = new SongAudio(result);
                if (owner._eventInstance.handle == request.Event.handle &&
                    KeepPreview(request.Mix, request.Epoch, request.Event, owner, request.Callback))
                    request.Event = default;
            }
            return result;
        }
        finally
        {
            openingBank = previous;
            if (request.Event.handle != IntPtr.Zero) request.Event.release();
        }
    }

    private static IntPtr CreateBankPreview(IntPtr data, IntPtr callback, IntPtr method)
    {
        var request = openingBank;
        if (request is null || callback == IntPtr.Zero || data == IntPtr.Zero || request.Event.handle != IntPtr.Zero)
            return originalFactory(data, callback, method);

        var instance = default(EventInstance);
        bool attached = false;
        try
        {
            var handler = new EVENT_CALLBACK(callback);
            if (handler.Method?.Name != "LoadBankStemCallback")
                return originalFactory(data, callback, method);
            instance = TakePreview(request.Mix, request.Epoch);
            if (instance.handle == IntPtr.Zero)
                instance = RuntimeManager.CreateInstance("event:/Music/SongInstance");
            CheckFmod(instance.setUserData(data), "binding the bank");
            CheckFmod(instance.setPaused(true), "pausing the bank preview");
            CheckFmod(instance.setCallback(handler, SongCallbacks), "attaching the bank streams");
            attached = true;
            var info = (BankSongAudio.BankLoadInfo*)data;
            try
            {
                info->ExcludedStems |= MissingPreviewStems((BankSongAudio.StreamInterop*)info->StreamPtr);
            }
            catch (Exception error)
            {
                log.LogDebug($"Using the original bank selection: {error.Message}");
            }
            CheckFmod(instance.start(), "starting the bank preview");
            CheckFmod(RuntimeManager.StudioSystem.flushCommands(), "loading the bank preview");
            request.Event = instance;
            request.Callback = handler;
            return instance.handle;
        }
        catch (Exception error)
        {
            log.LogWarning($"Could not reuse a bank preview: {error.Message}");
            if (instance.handle != IntPtr.Zero)
            {
                instance.stop(FMOD.Studio.STOP_MODE.IMMEDIATE);
                instance.release();
            }
            // Once attached, the bank will be closed by its callback. Never retry with that pointer.
            return attached ? IntPtr.Zero : originalFactory(data, callback, method);
        }
    }

    // Each failed bank lookup allocates a decoder that the game never registers for
    // cleanup. Use its normal exclusions only when the entire name table is unambiguous.
    // This is the same stream the game opened, read with a private cursor before start.
    private static SongStemMask MissingPreviewStems(BankSongAudio.StreamInterop* stream)
    {
        const SongStemMask requested = SongStemMask.BackingTrack | SongStemMask.Guitar | SongStemMask.Bass
            | SongStemMask.Rhythm | SongStemMask.Keys | SongStemMask.Drums | SongStemMask.Vocals | SongStemMask.CountIn;
        if (stream == null || stream->Length < 60) return 0;
        byte* buffer = stackalloc byte[512];
        int position = 0;
        if (AssetLoading.ReadReencryption(stream, &position, buffer, 24) != 24) return 0;
        var header = new ReadOnlySpan<byte>(buffer, 24);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
        int dataSize = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
        if (size is < 5 or > 512 || dataSize <= 0 || stream->Length - dataSize < 60 + size) return 0;
        position = stream->Length - size - dataSize;
        if (AssetLoading.ReadReencryption(stream, &position, buffer, size) != size) return 0;
        var table = new ReadOnlySpan<byte>(buffer, size);
        int start = BinaryPrimitives.ReadInt32LittleEndian(table);
        if (start is < 4 or > 36 || start >= size || start % 4 != 0) return 0;
        SongStemMask present = 0;
        int next = start;
        for (int i = 0; i < start; i += 4)
        {
            int offset = BinaryPrimitives.ReadInt32LittleEndian(table[i..]);
            if (offset != next || offset >= size) return 0;
            var tail = table[offset..];
            int end = tail.IndexOf((byte)0);
            if (end <= 0) return 0;
            var name = tail[..end];
            var stem = name.SequenceEqual("song"u8) ? SongStemMask.BackingTrack
                : name.SequenceEqual("guitar"u8) ? SongStemMask.Guitar
                : name.SequenceEqual("bass"u8) ? SongStemMask.Bass
                : name.SequenceEqual("rhythm"u8) ? SongStemMask.Rhythm
                : name.SequenceEqual("keys"u8) ? SongStemMask.Keys
                : name.SequenceEqual("drums"u8) ? SongStemMask.Drums
                : name.SequenceEqual("vocals"u8) ? SongStemMask.Vocals
                : name.SequenceEqual("count-in"u8) ? SongStemMask.CountIn
                : name.SequenceEqual("crowd"u8) ? SongStemMask.Crowd : 0;
            if (stem == 0 || (present & stem) != 0) return 0;
            present |= stem;
            next = offset + end + 1;
        }
        for (int i = next; i < size; i++)
            if (table[i] != 0) return 0;
        return requested & ~present;
    }

    private static void RetireBank(PreviewVoice voice)
    {
        // Keep all stem ownership in the game's loader. Its original callback must see
        // DESTROYED exactly once, with its original user data, before rebinding the event.
        var instance = voice.Event;
        var callback = voice.BankCallback;
        voice.BankCallback = null;
        CheckFmod(callback.Invoke(EVENT_CALLBACK_TYPE.DESTROYED, instance.handle, IntPtr.Zero), "closing the bank");
        CheckFmod(instance.setUserData(IntPtr.Zero), "clearing the bank preview");
    }
}
