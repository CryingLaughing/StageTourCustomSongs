using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Runtime;
using RebirthClient.Common.Helpers;
using RebirthCommon.Song;
using UnityEngine;
using MusicLibrary = RebirthClient.Menu.MusicLibrary.MusicLibrary;

namespace StageTourCustomSongs;

internal static unsafe class QuickplayArtwork
{
    private static readonly long QuickplayDelayTicks = Stopwatch.Frequency * 33 / 1000;
    private const long MaxFileSize = 12 * 1024 * 1024;
    private const uint MaxImageSize = 8192;
    private const uint MaxImagePixels = 16 * 1024 * 1024;
    private const uint MaxTextureSize = 1024;
    private const int ComApartmentAlreadySet = unchecked((int)0x80010106);
    private static readonly string[] CoverNames = { "album", "cover", "folder" };
    private static readonly string[] CoverExtensions = { ".png", ".jpg", ".jpeg" };
    private static readonly Guid WicImagingFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid WicImagingFactoryInterface = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
    private static readonly Guid WicMicrosoftBuiltIn = new("257a30fd-6b6b-462b-aea4-63f70b86e533");
    private static readonly Guid WicRgba32 = new("f5c7ad2d-6a8d-43dd-a7a8-a29935261ae9");
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Custom Songs Artwork");
    private static readonly LoadAlbumArtHandler LocalArtwork = LoadAlbumArt;
    private static INativeDetour detour;
    private static LoadAlbumArtHandler original;
    private static int mainThread;
    private static Texture2D defaultArtwork;

    private sealed record Pixels(byte[] Bytes, int Width, int Height);
    private sealed class Request
    {
        internal readonly string Id;
        internal readonly UniTaskCompletionSource<Texture2D> Completion = new();
        internal Texture2D Cover;
        internal bool Done;
        internal Request(string id) => Id = id;
    }

    // Only one worker reads images. Quickplay retains just the current song,
    // while Tour shares one request across the two views of each card.
    private static readonly Dictionary<string, Request> Cards = new(StringComparer.Ordinal);
    private static Request selected;
    private static long selectedAt;
    private static Request running;
    private static Task<Pixels> worker;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr LoadAlbumArtHandler(IntPtr result, IntPtr song, IntPtr cancellation, IntPtr method);

    [StructLayout(LayoutKind.Sequential)]
    private struct ArtworkTask
    {
        internal IntPtr Source;
        internal IntPtr Result;
        internal long TokenAndPadding;
    }

    internal static void Install(Harmony patches)
    {
        if (detour is not null)
            return;

        var view = AccessTools.DeclaredMethod(typeof(MusicLibrary), "OpenCurrentSongView");
        var classPointer = IL2CPP.GetIl2CppClass("RebirthClient.Common.dll", "RebirthClient.Common.Helpers", nameof(SongEntryExtensions));
        if (classPointer == IntPtr.Zero)
            throw new TypeLoadException(typeof(SongEntryExtensions).FullName);
        var loader = IL2CPP.il2cpp_class_get_method_from_name(classPointer, nameof(SongEntryExtensions.LoadAlbumArt), 2);
        if (view is null || loader == IntPtr.Zero || Marshal.ReadIntPtr(loader) == IntPtr.Zero)
            throw new MissingMethodException("The native Quickplay artwork loader was not found.");

        mainThread = Environment.CurrentManagedThreadId;
        patches.Patch(view, prefix: new HarmonyMethod(typeof(QuickplayArtwork), nameof(RememberDefaultArtwork)));
        detour = INativeDetour.CreateAndApply(Marshal.ReadIntPtr(loader), LocalArtwork, out original);
    }

    internal static void Uninstall()
    {
        ClearTourCovers();
        detour?.Dispose();
        detour = null;
        original = null;
        defaultArtwork = null;
        ClearSelection();
    }

    private static void RememberDefaultArtwork(MusicLibrary __instance) =>
        defaultArtwork = __instance._defaultAlbumCover;

    private static IntPtr LoadAlbumArt(IntPtr result, IntPtr song, IntPtr cancellation, IntPtr method)
    {
        string id;
        bool custom;
        try
        {
            id = song == IntPtr.Zero ? null : new SongEntry(song).Id;
            custom = CustomSongs.IsCustomSong(id);
        }
        catch (Exception error)
        {
            Log.LogDebug($"Could not identify a song for artwork ({error.GetType().Name}).");
            return original(result, song, cancellation, method);
        }
        if (!custom)
        {
            if (Environment.CurrentManagedThreadId == mainThread && !TourSongs.Active)
                ClearSelection();
            return original(result, song, cancellation, method);
        }

        try
        {
            if (Environment.CurrentManagedThreadId == mainThread)
            {
                Request request;
                if (TourSongs.Active)
                {
                    if (!Cards.TryGetValue(id, out request))
                        Cards[id] = request = new Request(id);
                }
                else
                {
                    if (selected?.Id != id)
                    {
                        ClearSelection();
                        selected = new Request(id);
                        selectedAt = Stopwatch.GetTimestamp();
                    }
                    request = selected;
                }

                if (!request.Done)
                {
                    // The Win64 return buffer contains source, result and token.
                    // A fresh, non-pooled completion source has token zero.
                    *(ArtworkTask*)result = new ArtworkTask { Source = request.Completion.Pointer };
                    return result;
                }
                return Completed(result, request.Cover ? request.Cover : defaultArtwork);
            }
        }
        catch (Exception error)
        {
            Log.LogDebug("Cannot request cover. " + error.Message);
        }
        return Completed(result, null);
    }

    private static IntPtr Completed(IntPtr result, Texture2D texture)
    {
        *(ArtworkTask*)result = new ArtworkTask { Result = texture ? texture.Pointer : IntPtr.Zero };
        return result;
    }

    private static void Retire(Request request)
    {
        if (request == null) return;
        try
        {
            if (!request.Done)
                request.Completion.TrySetCanceled(Il2CppSystem.Threading.CancellationToken.None);
            if (request.Cover) UnityEngine.Object.Destroy(request.Cover);
        }
        catch (Exception error)
        {
            Log.LogDebug("Cannot release cover. " + error.Message);
        }
    }

    private static void ClearSelection()
    {
        var old = selected;
        selected = null;
        Retire(old);
    }

    internal static void ClearTourCovers()
    {
        foreach (var request in Cards.Values) Retire(request);
        Cards.Clear();
    }

    internal static void Update()
    {
        if (worker != null)
        {
            if (!worker.IsCompleted) return;
            var job = running;
            var result = worker;
            worker = null;
            running = null;
            // The player may have scrolled away and back to the same title
            // during the read. Only the original request may receive the result.
            if (job == selected || (Cards.TryGetValue(job.Id, out var card) && card == job))
            {
                try
                {
                    if (result.GetAwaiter().GetResult() is { } pixels)
                        job.Cover = Upload(pixels);
                }
                catch (Exception error) { Log.LogDebug("Cannot load cover. " + error.Message); }
                job.Done = true;
                try { job.Completion.TrySetResult(job.Cover ? job.Cover : defaultArtwork); }
                catch (Exception error) { Log.LogDebug("Cannot display cover. " + error.Message); }
            }
            else _ = result.Exception;
        }
        // Skip fleeting Quickplay selections without holding up any Tour cards.
        if (selected is { Done: false } && Stopwatch.GetTimestamp() - selectedAt >= QuickplayDelayTicks)
            running = selected;
        else
        {
            foreach (var card in Cards.Values)
            {
                if (card.Done) continue;
                running = card;
                break;
            }
        }
        if (running == null) return;
        // Only managed file paths and WIC operations cross the thread boundary.
        // Complete the game's task and upload the texture on the next menu tick.
        var paths = CustomSongs.GetCustomAudioPaths(running.Id);
        worker = Task.Run(() => ReadCover(paths));
    }

    private static Texture2D Upload(Pixels pixels)
    {
        var texture = new Texture2D(pixels.Width, pixels.Height, TextureFormat.RGBA32, false);
        try
        {
            fixed (byte* data = pixels.Bytes)
                texture.LoadRawTextureData((IntPtr)data, pixels.Bytes.Length);
            texture.Apply(false, true);
            texture.hideFlags = HideFlags.DontSave;
            return texture;
        }
        catch
        {
            UnityEngine.Object.Destroy(texture);
            throw;
        }
    }

    internal static IEnumerable<string> FindCovers(IEnumerable<string> audioPaths)
    {
        var checkedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var audioPath in audioPaths)
        {
            if (string.IsNullOrEmpty(audioPath) || !Path.IsPathFullyQualified(audioPath))
                continue;
            var folder = Path.GetDirectoryName(audioPath);
            if (string.IsNullOrEmpty(folder) || !checkedFolders.Add(folder))
                continue;

            if (SngPackage.IsPackage(folder))
            {
                using var package = SngPackage.Acquire(folder);
                foreach (var cover in CoverNames)
                foreach (var ext in CoverExtensions)
                    if (package.Source.Names.Contains(cover + ext, StringComparer.OrdinalIgnoreCase))
                        yield return Path.Combine(folder, cover + ext);
                continue;
            }
            foreach (var name in CoverNames)
            foreach (var extension in CoverExtensions)
            {
                var path = Path.Combine(folder, name + extension);
                if (File.Exists(path))
                    yield return path;
            }
        }
    }

    private static Pixels ReadCover(IEnumerable<string> audioPaths)
    {
        foreach (var path in FindCovers(audioPaths))
        {
            try
            {
                if (SngPackage.Container(path) == null)
                {
                    var info = new FileInfo(path);
                    if (info.Length <= 0 || info.Length > MaxFileSize || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                var pixels = DecodeCover(path, out var width, out var height);
                if (pixels != null) return new Pixels(pixels, width, height);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException)
            {
                // A higher-priority cover can be unreadable while another is usable.
            }
        }
        return null;
    }

    internal static byte[] DecodeCover(string path, out int width, out int height)
    {
        width = height = 0;
        var initialized = CoInitializeEx(IntPtr.Zero, 2);
        if (initialized < 0 && initialized != ComApartmentAlreadySet)
            return null;

        void* factory = null;
        void* decoder = null;
        void* memory = null;
        void* frame = null;
        void* scaler = null;
        void* converter = null;
        try
        {
            if (CoCreateInstance(in WicImagingFactory, IntPtr.Zero, 1, in WicImagingFactoryInterface, &factory) < 0)
                return null;

            var preferredVendor = WicMicrosoftBuiltIn;
            if (SngPackage.Container(path) != null)
            {
                using var cover = SngPackage.Open(path);
                if (cover.Length <= 0 || cover.Length > MaxFileSize) return null;
                using var reader = new BinaryReader(cover);
                var bytes = reader.ReadBytes((int)cover.Length);
                fixed (byte* data = bytes)
                    memory = SHCreateMemStream(data, (uint)bytes.Length);
                var fromStream = (delegate* unmanaged[Stdcall]<void*, void*, Guid*, uint, void**, int>)Method(factory, 4);
                if (memory == null || fromStream(factory, memory, &preferredVendor, 0, &decoder) < 0) return null;
            }
            else
            {
                var createDecoder = (delegate* unmanaged[Stdcall]<void*, char*, Guid*, uint, int, void**, int>)Method(factory, 3);
                fixed (char* fileName = path)
                    if (createDecoder(factory, fileName, &preferredVendor, 0x80000000, 0, &decoder) < 0)
                        return null;
            }

            var getFrame = (delegate* unmanaged[Stdcall]<void*, uint, void**, int>)Method(decoder, 13);
            if (getFrame(decoder, 0, &frame) < 0)
                return null;

            uint sourceWidth, sourceHeight;
            var getSize = (delegate* unmanaged[Stdcall]<void*, uint*, uint*, int>)Method(frame, 3);
            if (getSize(frame, &sourceWidth, &sourceHeight) < 0 || sourceWidth == 0 || sourceHeight == 0
                || sourceWidth > MaxImageSize || sourceHeight > MaxImageSize || sourceWidth * sourceHeight > MaxImagePixels)
                return null;

            var source = frame;
            var longestSide = Math.Max(sourceWidth, sourceHeight);
            width = (int)sourceWidth;
            height = (int)sourceHeight;
            if (longestSide > MaxTextureSize)
            {
                width = (int)Math.Max(1, sourceWidth * MaxTextureSize / longestSide);
                height = (int)Math.Max(1, sourceHeight * MaxTextureSize / longestSide);
                var createScaler = (delegate* unmanaged[Stdcall]<void*, void**, int>)Method(factory, 11);
                if (createScaler(factory, &scaler) < 0)
                    return null;
                var initializeScaler = (delegate* unmanaged[Stdcall]<void*, void*, uint, uint, int, int>)Method(scaler, 8);
                if (initializeScaler(scaler, source, (uint)width, (uint)height, 3) < 0)
                    return null;
                source = scaler;
            }

            var createConverter = (delegate* unmanaged[Stdcall]<void*, void**, int>)Method(factory, 10);
            if (createConverter(factory, &converter) < 0)
                return null;
            var rgba = WicRgba32;
            var initializeConverter = (delegate* unmanaged[Stdcall]<void*, void*, Guid*, int, void*, double, int, int>)Method(converter, 8);
            if (initializeConverter(converter, source, &rgba, 0, null, 0, 0) < 0)
                return null;

            var stride = width * 4;
            var pixels = new byte[stride * height];
            var copyPixels = (delegate* unmanaged[Stdcall]<void*, void*, uint, uint, byte*, int>)Method(converter, 7);
            fixed (byte* output = pixels)
                if (copyPixels(converter, null, (uint)stride, (uint)pixels.Length, output) < 0)
                    return null;

            // WIC orders the first row at the top. Unity's raw texture data starts at the bottom.
            Span<byte> scratch = stackalloc byte[stride];
            for (var top = 0; top < height / 2; top++)
            {
                var topRow = pixels.AsSpan(top * stride, stride);
                var bottomRow = pixels.AsSpan((height - top - 1) * stride, stride);
                topRow.CopyTo(scratch);
                bottomRow.CopyTo(topRow);
                scratch.CopyTo(bottomRow);
            }
            return pixels;
        }
        finally
        {
            Release(converter);
            Release(scaler);
            Release(frame);
            Release(decoder);
            Release(memory);
            Release(factory);
            if (initialized >= 0)
                CoUninitialize();
        }
    }

    [DllImport("shlwapi.dll", ExactSpelling = true)]
    private static extern void* SHCreateMemStream(byte* data, uint length);

    private static void* Method(void* instance, int slot) => (*(void***)instance)[slot];

    private static void Release(void* instance)
    {
        if (instance != null)
            ((delegate* unmanaged[Stdcall]<void*, uint>)Method(instance, 2))(instance);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint apartment);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, void** instance);
}
