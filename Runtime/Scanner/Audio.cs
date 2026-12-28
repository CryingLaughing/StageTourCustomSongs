using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace StageTourCustomSongs;

internal static partial class SongImporter
{
    internal static readonly string[] BackingOrder = { ".flac", ".wav", ".aiff", ".aif", ".opus", ".ogg", ".mp3" };

    private static readonly (string Role, string Field)[] AudioRoles =
    {
        ("song", "musicstream"), ("guitar", "guitarstream"), ("bass", "bassstream"),
        ("rhythm", "rhythmstream"), ("keys", "keysstream"), ("drums", "drumstream"),
        ("vocals", "vocalstream"), ("crowd", "crowdstream"), ("count-in", "countinstream"),
    };

    private static int AudioRank(string path) => Array.IndexOf(BackingOrder, Path.GetExtension(path).ToLowerInvariant());

    internal static bool ValidBackingChoice(string value) =>
        !string.IsNullOrEmpty(value) && value.Equals(Path.GetFileName(value), StringComparison.Ordinal)
        && Path.GetFileNameWithoutExtension(value).Equals("song", StringComparison.OrdinalIgnoreCase)
        && AudioRank(value) >= 0;

    // A stream declaration can name a local file, never a path from the chart.
    private static string LocalStreamName(string value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        while (value.StartsWith("./", StringComparison.Ordinal) || value.StartsWith(@".\", StringComparison.Ordinal))
            value = value[2..];
        return value.IndexOfAny(new[] { '/', '\\', ':', '\0' }) < 0 ? value : null;
    }

    private static (string Family, string Part) AudioSlot(string path)
    {
        if (path is null) return default;
        string name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        int offset;
        if (name.StartsWith("drums", StringComparison.Ordinal)) offset = 5;
        else if (name.StartsWith("vocals", StringComparison.Ordinal)) offset = 6;
        else return (name, null);
        int start = offset;
        if (start < name.Length && name[start] == '_') start++;
        if (start == name.Length) return (name, null);
        for (int i = start; i < name.Length; i++)
            if (name[i] < '0' || name[i] > '9') return (name, null);
        // Numeric aliases such as drums_01 and drums1 occupy the same slot.
        while (start + 1 < name.Length && name[start] == '0') start++;
        return (name[..offset], name[start..]);
    }

    internal static bool IsSplit(string stem, string[] paths) =>
        stem == "drums" && (paths.Length > 1 || AudioSlot(paths[0]) is ("drums", not null));

    private static IOrderedEnumerable<string> RankedAudio(IEnumerable<string> files, string declared = null) =>
        files.OrderBy(path => !string.Equals(Path.GetFileName(path), declared, StringComparison.OrdinalIgnoreCase))
            .ThenBy(AudioRank)
            .ThenBy(path => Path.GetFileName(path).ToLowerInvariant(), StringComparer.Ordinal)
            .ThenBy(path => Path.GetFileName(path), StringComparer.Ordinal);

    internal sealed class BackingChoiceException : Exception
    {
        internal string Code { get; }
        internal string[] Choices { get; }

        internal BackingChoiceException(string message, string code, IEnumerable<string> paths) : base(message)
        {
            Code = code;
            Choices = RankedAudio(paths).Select(path => Path.GetFileName(path)).ToArray();
        }
    }

    private static string AudioQuote(string name) =>
        name.Contains('\'') && !name.Contains('"') ? $"\"{name}\"" : $"'{name.Replace("'", "\\'")}'";

    private static bool AudioReadError(Exception error) =>
        error is InvalidDataException or IOException or UnauthorizedAccessException or OverflowException;

    private static string CheckedAudioPath(string folder, string path)
    {
        if (SngPackage.Container(path) is string package && package == folder && AudioRank(path) >= 0)
            return path;
        var file = new FileInfo(path);
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
            path = file.ResolveLinkTarget(true)?.FullName ?? throw new InvalidDataException($"Cannot resolve audio file: {path}");
        if (!string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase) || AudioRank(path) < 0)
            throw new InvalidDataException($"Audio file resolves outside its song folder: {path}");
        return path;
    }

    private static string ChooseBacking(string folder, List<string> files, string declared, AudioInspector inspector)
    {
        var playable = new List<(long Duration, string Path)>();
        foreach (var path in files)
        {
            try
            {
                var duration = inspector.Duration(CheckedAudioPath(folder, path), compare: true);
                if (duration <= 0) continue;
                if (string.Equals(Path.GetFileName(path), declared, StringComparison.OrdinalIgnoreCase)) return path;
                playable.Add((duration, path));
            }
            catch (Exception error) when (AudioReadError(error)) { }
        }
        if (playable.Count == 0)
            throw new BackingChoiceException("None of the song backing files could be read.", "unreadable_backing", files);
        // Prefer the highest-ranked full recording, allowing for encoder padding.
        long minimum = playable.Max(item => item.Duration) - 1_000_000;
        return RankedAudio(playable.Where(item => item.Duration >= minimum).Select(item => item.Path)).First();
    }

    internal static Dictionary<string, string[]> SelectAudioSources(string folder, SourceChart source, string backing, string game)
    {
        using var inspector = new AudioInspector(game);
        return PickStems(folder, source, backing, inspector, null);
    }

    private static Dictionary<string, string[]> PickStems(string folder, SourceChart source, string backing,
        AudioInspector inspector, HashSet<string> rejected)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var slots = new Dictionary<(string Family, string Part), List<string>>();
        using var package = SngPackage.IsPackage(folder) ? SngPackage.Acquire(folder) : null;
        var filesInSong = package == null ? Directory.EnumerateFiles(folder)
            : package.Source.Names.Select(name => Path.Combine(folder, name));
        foreach (var path in filesInSong)
        {
            if (AudioRank(path) < 0 || (package == null && !File.Exists(path))) continue;
            if (rejected != null && rejected.Contains(path)) continue;
            var slot = AudioSlot(path);
            if (!slots.TryGetValue(slot, out var files)) slots.Add(slot, files = new List<string>());
            files.Add(path);
        }

        // Reserve declared streams first. A combined stream covers all numbered
        // parts, while distinct numbered parts can supply different roles.
        var owners = new Dictionary<(string Family, string Part), string>();
        var requests = new Dictionary<string, string>();
        bool Available((string Family, string Part) slot, string role)
        {
            foreach (var (taken, owner) in owners)
                if (owner != role && taken.Family == slot.Family &&
                    (taken.Part == null || slot.Part == null || taken.Part == slot.Part)) return false;
            return true;
        }
        IEnumerable<(string Number, string Path)> Numbered(string role, string declared)
        {
            foreach (var (slot, files) in slots)
                if (slot.Family == role && slot.Part != null && Available(slot, role))
                    yield return (slot.Part, RankedAudio(files, LocalStreamName(declared)).First());
        }
        foreach (var (role, field) in AudioRoles)
        {
            var request = LocalStreamName(role == "song" && backing != null ? backing : source.Metadata.GetValueOrDefault(field));
            if (request == null || AudioRank(request) < 0) continue;
            var slot = AudioSlot(request);
            if (!slots.TryGetValue(slot, out var files) || !Available(slot, role)) continue;
            owners[slot] = role;
            requests[role] = RankedAudio(files, request).First();
        }

        var selected = new Dictionary<string, string[]>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string role, string path)
        {
            path = CheckedAudioPath(folder, path);
            if (used.Add(path)) selected.Add(role, new[] { path });
        }
        bool HasMusic() => selected.Keys.Any(key => key is not ("crowd" or "count-in"));

        foreach (var (role, field) in AudioRoles)
        {
            var declared = source.Metadata.GetValueOrDefault(field);
            var candidate = requests.GetValueOrDefault(role);
            var (family, part) = AudioSlot(candidate);
            var slot = (role, (string)null);
            var matches = Available(slot, role) ? slots.GetValueOrDefault(slot) : null;
            if (role == "song" && backing != null)
            {
                candidate = matches?.FirstOrDefault(path => string.Equals(Path.GetFileName(path), backing, StringComparison.OrdinalIgnoreCase));
                if (candidate == null)
                    throw new BackingChoiceException($"The selected backing file {AudioQuote(backing)} is unavailable.",
                        "unavailable_backing_choice", matches ?? Enumerable.Empty<string>());
            }
            else if (role == "song" && family is null or "song" && matches?.Count > 1)
                candidate = ChooseBacking(folder, matches, declared, inspector);
            else if (candidate == null || (role == "drums" && family == "drums" && part != null))
                candidate = matches == null ? null : RankedAudio(matches).First();

            if (role == "vocals")
            {
                bool backingOnly = AudioSlot(LocalStreamName(declared)) == ("vocals", "2");
                if (candidate == null || backingOnly || (family == "vocals" && part is "1" or "2"))
                {
                    foreach (var (number, file) in Numbered(role, declared).Where(item => item.Number is "1" or "2")
                        .OrderBy(item => item.Number, StringComparer.Ordinal))
                    {
                        if (backingOnly && number == "1") continue;
                        string partRole = number == "1" ? "vocals" : "backing-vocals";
                        try { Add(partRole, file); }
                        catch (Exception error) when (AudioReadError(error))
                        { source.Warn($"Ignored optional {partRole} audio: {error.Message}"); }
                    }
                    continue;
                }
            }
            if (candidate != null) Add(role, candidate);
        }
        if (!selected.ContainsKey("drums"))
        {
            try
            {
                var parts = new List<string>();
                foreach (var item in Numbered("drums", source.Metadata.GetValueOrDefault("drumstream"))
                    .OrderBy(item => item.Number.Length).ThenBy(item => item.Number, StringComparer.Ordinal))
                {
                    string file = CheckedAudioPath(folder, item.Path);
                    if (!used.Add(file))
                        throw new InvalidDataException($"{AudioQuote(Path.GetFileName(item.Path))} already supplies another audio stem");
                    parts.Add(file);
                }
                if (parts.Count > 8)
                    throw new InvalidDataException($"Found {parts.Count.ToString(CultureInfo.InvariantCulture)} numbered drum files. The limit is 8");
                if (parts.Count != 0) selected.Add("drums", parts.ToArray());
            }
            catch (Exception error) when (AudioReadError(error) && (rejected != null || HasMusic()))
            { source.Warn("Ignored split drum audio: " + error.Message); }
        }
        if (rejected == null && !HasMusic())
            throw new InvalidDataException("No original song or instrument audio was found. Supported formats are WAV, Ogg Vorbis, Ogg Opus, FLAC, MP3 and AIFF");
        return selected;
    }

    internal static (Dictionary<string, string[]> Playable, Dictionary<string, long> Durations, string SplitError)
        ReadableStems(SourceChart source, string folder, Dictionary<string, string[]> audioSources, string game, string backing)
    {
        using var inspector = new AudioInspector(game);
        var lengths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var rejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string splitError = null;
        while (true)
        {
            string stem = null, path = null;
            string[] paths = null;
            try
            {
                foreach (var pair in audioSources)
                {
                    stem = pair.Key;
                    paths = pair.Value;
                    foreach (string file in paths)
                    {
                        if (lengths.ContainsKey(file)) continue;
                        path = file;
                        long length = inspector.Duration(path);
                        if (length <= 0) throw new InvalidDataException("Empty audio stream");
                        lengths.Add(path, length);
                    }
                }
                break;
            }
            catch (Exception error) when (AudioReadError(error))
            {
                var name = AudioQuote(Path.GetFileName(path));
                var failure = $"Cannot read original {stem} audio {name}: {error.Message}";
                if ((stem == "song" && backing != null) || !rejected.Add(path))
                    throw new InvalidDataException(failure, error);

                // Keep the backing comparison and healthy stems on a retry.
                var song = audioSources.GetValueOrDefault("song")?[0];
                var pinned = song != null && lengths.ContainsKey(song) && ValidBackingChoice(Path.GetFileName(song))
                    ? Path.GetFileName(song) : null;
                var alternatives = PickStems(folder, source, pinned, inspector, rejected);
                bool split = IsSplit(stem, paths);
                if (split && (!alternatives.TryGetValue("drums", out var drums) || !IsSplit("drums", drums) || drums.Length != paths.Length))
                {
                    splitError = $"Cannot read original split drums audio {name}: {error.Message}";
                    source.Warn("Ignored split drum audio: " + splitError);
                }
                if (splitError != null) alternatives.Remove("drums");
                if (alternatives.ContainsKey(stem))
                    source.Warn($"Skipped unreadable {stem} audio {name}.");
                else if (!split)
                {
                    if (stem is "crowd" or "count-in" or "backing-vocals" ||
                        (stem == "vocals" && (alternatives.ContainsKey("backing-vocals") || AudioSlot(path) is ("vocals", not null))))
                        source.Warn($"Ignored unreadable optional {stem} audio {name}: {error.Message}");
                    else throw new InvalidDataException(failure, error);
                }
                audioSources = alternatives;
            }
        }
        var durations = audioSources.ToDictionary(pair => pair.Key, pair => pair.Value.Max(path => lengths[path]));
        return (audioSources, durations, splitError);
    }

    internal static string PluginDirectory { get; set; }

    internal static bool ReadSamples(Stream file, Span<short> samples) =>
        AudioInspector.Fill(file, MemoryMarshal.AsBytes(samples));

    // On success the stream is positioned at the first stereo PCM frame.
    internal static bool ReadStereoWave(Stream file, out uint rate, out long frames)
    {
        long duration = AudioInspector.WaveDuration(file, out var layout);
        rate = layout.Rate;
        frames = layout.Frames;
        return duration > 0 && layout.Stereo16;
    }

    internal static long Mp3DurationUs(string path)
    {
        using var file = SngPackage.Open(path);
        return AudioInspector.Mp3Duration(file, migration: false).Current;
    }

    // For already imported, unchanged files only. Legacy is zero if the old scanner
    // needed the game's decoder instead of returning a header estimate.
    internal static (long Legacy, long Current) Mp3MigrationDurationsUs(string path)
    {
        using var file = SngPackage.Open(path);
        return AudioInspector.Mp3Duration(file, migration: true);
    }

    internal static long ManagedDurationUs(string path)
    {
        using var inspector = new AudioInspector(null);
        return inspector.Duration(path, managedOnly: true);
    }

    private sealed class AudioInspector : IDisposable
    {
        private readonly string game;
        private SilentFmod fmod;

        internal AudioInspector(string game) => this.game = game;
        public void Dispose() => fmod?.Dispose();

        // MP3 has its own frame validation and gapless playback timeline. Comparisons
        // between other competing song.* files use the decoder to check for damage.
        internal long Duration(string path, bool compare = false, bool managedOnly = false)
        {
            bool opus = false;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".mp3") return Mp3DurationUs(path);
            bool quick = !compare || string.IsNullOrEmpty(game);
            if (quick || ext is ".ogg" or ".opus")
            {
                using var file = SngPackage.Open(path);
                long duration = ext switch
                {
                    ".wav" => WaveDuration(file, out _),
                    ".aiff" or ".aif" => AiffDuration(file),
                    ".flac" => FlacDuration(file),
                    ".ogg" or ".opus" => OggDuration(file, quick, out opus),
                    _ => 0
                };
                if (duration > 0) return duration;
            }
            if (managedOnly) return 0;
            if (opus) return OpusDuration(path);
            return (fmod ??= new SilentFmod(game)).Duration(path);
        }

        private static long Micros(double frames, double rate) => frames > 0 && rate > 0
            ? checked((long)Math.Round(frames * 1_000_000 / rate)) : 0;

        internal static bool Fill(Stream file, Span<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                int count = file.Read(bytes);
                if (count == 0) return false;
                bytes = bytes[count..];
            }
            return true;
        }

        internal static long WaveDuration(Stream file, out (bool Stereo16, uint Rate, long Frames) layout)
        {
            layout = default;
            bool stereo16 = false;
            Span<byte> header = stackalloc byte[40];
            if (!Fill(file, header[..12]) || !header.StartsWith("RIFF"u8) || !header[8..].StartsWith("WAVE"u8))
                return 0;
            long end = Math.Min(file.Length, 8L + BinaryPrimitives.ReadUInt32LittleEndian(header[4..]));
            uint rate = 0;
            long frameBytes = 0;
            while (file.Position + 8 <= end && Fill(file, header[..8]))
            {
                long size = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
                long start = file.Position;
                if (header.StartsWith("fmt "u8))
                {
                    if (size < 16 || !Fill(file, header[..16])) return 0;
                    int format = BinaryPrimitives.ReadUInt16LittleEndian(header);
                    int channels = BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
                    rate = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
                    int bits = BinaryPrimitives.ReadUInt16LittleEndian(header[14..]);
                    if (format == 0xfffe)
                    {
                        if (size < 40 || !Fill(file, header[16..]) ||
                            !header[24..].SequenceEqual(new byte[] { 1, 0, 0, 0, 0, 0, 16, 0, 128, 0, 0, 170, 0, 56, 155, 113 }))
                            return 0;
                    }
                    else if (format != 1) return 0;
                    stereo16 = channels == 2 && bits == 16 && BinaryPrimitives.ReadUInt16LittleEndian(header[12..]) == 4;
                    frameBytes = channels * ((bits + 7L) / 8);
                }
                else if (header.StartsWith("data"u8))
                {
                    if (frameBytes == 0 || rate == 0) return 0;
                    long frames = Math.Min(size, file.Length - start) / frameBytes;
                    if (frames <= 0) throw new InvalidDataException("The WAV file contains no complete audio frames");
                    layout = (stereo16 && size % 4 == 0 && size <= end - start, rate, frames);
                    return Micros(frames, rate);
                }
                file.Position = start + size + (size & 1);
            }
            return 0;
        }

        private static long AiffDuration(Stream file)
        {
            Span<byte> header = stackalloc byte[12], common = stackalloc byte[18];
            if (!Fill(file, header) || !header.StartsWith("FORM"u8)) return 0;
            bool pcm = header[8..].SequenceEqual("AIFF"u8);
            if (!pcm && !header[8..].SequenceEqual("AIFC"u8)) return 0;
            long end = Math.Min(file.Length, 8L + BinaryPrimitives.ReadUInt32BigEndian(header[4..]));
            bool haveCommon = false;
            long soundBytes = -1;
            while (file.Position + 8 <= end && Fill(file, header[..8]))
            {
                long size = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
                long start = file.Position;
                long available = Math.Min(size, end - start);
                if (header.StartsWith("COMM"u8) && available >= 18) haveCommon = Fill(file, common);
                else if (header.StartsWith("SSND"u8) && available >= 8 && Fill(file, header[..8]))
                    soundBytes = Math.Max(0, available - 8 - BinaryPrimitives.ReadUInt32BigEndian(header));
                if (haveCommon && soundBytes >= 0) break;
                file.Position = start + size + (size & 1);
            }
            if (!haveCommon) return 0;
            if (soundBytes <= 0) throw new InvalidDataException("The AIFF file contains no audio data in its SSND chunk");
            long samples = BinaryPrimitives.ReadUInt32BigEndian(common[2..]);
            int exponent = BinaryPrimitives.ReadUInt16BigEndian(common[8..]);
            ulong mantissa = BinaryPrimitives.ReadUInt64BigEndian(common[10..]);
            if (exponent is < 16383 or > 16414 || mantissa == 0 || samples == 0) return 0;
            if (pcm)
            {
                int channels = BinaryPrimitives.ReadUInt16BigEndian(common);
                int bits = BinaryPrimitives.ReadUInt16BigEndian(common[6..]);
                long frameBytes = channels * ((bits + 7L) / 8);
                if (frameBytes == 0) return 0;
                samples = Math.Min(samples, soundBytes / frameBytes);
                if (samples == 0) throw new InvalidDataException("The AIFF file contains no complete audio frames");
            }
            return Micros(samples, mantissa * Math.Pow(2, exponent - 16383 - 63));
        }

        private static long FlacDuration(Stream file)
        {
            Span<byte> block = stackalloc byte[42];
            if (!Fill(file, block) || !block.StartsWith("fLaC"u8)
                || (BinaryPrimitives.ReadUInt32BigEndian(block[4..]) & 0x7fffffff) != 34) return 0;
            ulong packed = BinaryPrimitives.ReadUInt64BigEndian(block[18..]);
            const string truncated = "The FLAC file ends before its audio frames";
            for (int i = 0; (block[4] & 128) == 0; i++)
            {
                if (i >= 63) return 0;
                if (!Fill(file, block[4..8])) throw new InvalidDataException(truncated);
                file.Position += BinaryPrimitives.ReadUInt32BigEndian(block[4..]) & 0xffffff;
            }
            if (!Fill(file, block[..2])) throw new InvalidDataException(truncated);
            if (block[0] != 255 || (block[1] & 254) != 248) return 0;
            return Micros(packed & 0xfffffffffUL, packed >> 44);
        }

        private static int PayloadSize(ReadOnlySpan<byte> laces)
        {
            int size = 0;
            foreach (byte value in laces) size += value;
            return size;
        }

        private static long OggDuration(Stream file, bool quick, out bool opus)
        {
            opus = false;
            uint serial = 0, rate = 0;
            Span<byte> page = stackalloc byte[27], laces = stackalloc byte[255], packet = stackalloc byte[16];
            // Multiplexed containers can announce the Opus stream after another stream.
            for (int i = 0; i < 16; i++)
            {
                if (!Fill(file, page) || !page.StartsWith("OggS\0"u8) || (page[5] & 2) == 0 || page[26] == 0) break;
                var segments = laces[..page[26]];
                if (!Fill(file, segments)) break;
                var prefix = packet[..Math.Min(packet.Length, (int)segments[0])];
                if (!Fill(file, prefix)) break;
                if (prefix.StartsWith("OpusHead"u8)) { opus = true; return 0; }
                if (i == 0 && prefix.Length == 16 && prefix.StartsWith("\u0001vorbis"u8))
                {
                    serial = BinaryPrimitives.ReadUInt32LittleEndian(page[14..]);
                    rate = BinaryPrimitives.ReadUInt32LittleEndian(prefix[12..]);
                }
                file.Position += PayloadSize(segments) - prefix.Length;
            }
            if (!quick || rate == 0) return 0;

            // Most final pages fit in 16 KiB. Grow only when necessary and avoid
            // rereading the tail for large pages or unrelated trailing streams.
            long length = file.Length;
            int size = 0;
            byte[] tail = null;
            try
            {
                for (int window = 16384; window <= 262144; window *= 4)
                {
                    int span = (int)Math.Min(length, window);
                    var larger = ArrayPool<byte>.Shared.Rent(span);
                    if (tail != null)
                    {
                        tail.AsSpan(0, size).CopyTo(larger.AsSpan(span - size));
                        ArrayPool<byte>.Shared.Return(tail);
                    }
                    tail = larger;
                    file.Position = length - span;
                    if (!Fill(file, tail.AsSpan(0, span - size))) return 0;
                    size = span;
                    ReadOnlySpan<byte> data = tail.AsSpan(0, size);
                    int position = size;
                    while ((position = data[..position].LastIndexOf("OggS\0"u8)) >= 0)
                    {
                        var candidate = data[position..];
                        if (candidate.Length < 27 || BinaryPrimitives.ReadUInt32LittleEndian(candidate[14..]) != serial) continue;
                        int count = candidate[26];
                        if (candidate.Length < 27 + count) continue;
                        long granule = BinaryPrimitives.ReadInt64LittleEndian(candidate[6..]);
                        if (granule > 0 && 27 + count + PayloadSize(candidate.Slice(27, count)) <= candidate.Length)
                            return Micros(granule, rate);
                    }
                    if (span == length) break;
                }
                return 0;
            }
            finally { if (tail != null) ArrayPool<byte>.Shared.Return(tail); }
        }

        private static (int Size, int Rate, int Samples, int Bitrate, int Xing) Mp3Frame(ReadOnlySpan<byte> head, int offset)
        {
            if (offset + 4 > head.Length) return default;
            uint bits = BinaryPrimitives.ReadUInt32BigEndian(head[offset..]);
            int version = (int)(bits >> 19 & 3), code = (int)(bits >> 12 & 15), frequency = (int)(bits >> 10 & 3);
            if ((bits >> 21) != 0x7ff || version == 1 || (bits >> 17 & 3) != 1 || code is 0 or 15 || frequency == 3)
                return default;
            int rate = (frequency switch { 0 => 44100, 1 => 48000, _ => 32000 }) / (version == 3 ? 1 : version == 2 ? 2 : 4);
            ReadOnlySpan<ushort> normal = new ushort[] { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 };
            ReadOnlySpan<byte> low = new byte[] { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 };
            int bitrate = 1000 * (version == 3 ? normal[code] : low[code]);
            int samples = version == 3 ? 1152 : 576;
            int size = samples / 8 * bitrate / rate + (int)(bits >> 9 & 1);
            bool mono = (bits >> 6 & 3) == 3;
            int side = version == 3 ? (mono ? 17 : 32) : (mono ? 9 : 17);
            return (size, rate, samples, bitrate, 4 + side + ((bits & 0x10000) == 0 ? 2 : 0));
        }

        // Match Native/Mp3Decoder.c. The decoder adds 529 frames to delay and
        // subtracts the same number from padding, so the sum is unchanged.
        private static int Mp3Trim(ReadOnlySpan<byte> tag, uint flags)
        {
            if (flags > 15 || (flags & 1) == 0) return 0;
            int offset = 12 + ((flags & 2) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0);
            if (tag.Length < offset + 24) return 0;
            var encoder = tag[offset..];
            if (!encoder.StartsWith("LAME"u8) && !encoder.StartsWith("Lavc"u8) && !encoder.StartsWith("Lavf"u8))
                return 0;
            int delay = (encoder[21] << 4) | (encoder[22] >> 4);
            int padding = ((encoder[22] & 15) << 8) | encoder[23];
            return delay is > 0 and < 4095 && padding is >= 529 and < 4095 ? delay + padding : 0;
        }

        // Count physical frames, even for CBR. Some encoders never pad their
        // frames, so dividing bytes by bitrate can lose half a second of music.
        private static long CountMp3Frames(Stream file, byte[] buffer, long start, long end, int offset, int rate)
        {
            long count = 0;
            int available = (int)Math.Min(buffer.Length, end - start);
            while (start + offset < end)
            {
                if (offset + 4 > available && start + available < end)
                {
                    start += offset;
                    offset = 0;
                    file.Position = start;
                    available = (int)Math.Min(buffer.Length, end - start);
                    if (!Fill(file, buffer.AsSpan(0, available))) throw new InvalidDataException("Truncated MP3 audio.");
                }
                var block = buffer.AsSpan(0, available);
                var frame = Mp3Frame(block, offset);
                if (frame.Rate != rate || start + offset + frame.Size > end)
                {
                    // A short zero-filled tail is legal encoder padding.
                    while (offset < available && block[offset] == 0) offset++;
                    if (offset == available && start + available == end) break;
                    throw new InvalidDataException("Invalid or truncated MP3 frame.");
                }
                offset += frame.Size;
                count++;
            }
            if (count < 2) throw new InvalidDataException("Incomplete MP3 audio.");
            return count;
        }

        internal static (long Legacy, long Current) Mp3Duration(Stream file, bool migration)
        {
            Span<byte> tag = stackalloc byte[32];
            long start = 0, length = file.Length;
            if (Fill(file, tag[..10]) && tag.StartsWith("ID3"u8))
            {
                if ((tag[6] | tag[7] | tag[8] | tag[9]) >= 128) throw new InvalidDataException("Invalid MP3 ID3 size.");
                start = 10 + (tag[6] << 21) + (tag[7] << 14) + (tag[8] << 7) + tag[9];
                if (tag[3] == 4 && (tag[5] & 16) != 0) start += 10;
            }
            if (length >= 128)
            {
                file.Position = length - 128;
                if (Fill(file, tag[..3]) && tag.StartsWith("TAG"u8)) length -= 128;
            }
            long legacyEnd = length;
            if (length >= 32)
            {
                file.Position = length - 32;
                if (Fill(file, tag) && tag.StartsWith("APETAGEX"u8))
                {
                    uint size = BinaryPrimitives.ReadUInt32LittleEndian(tag[12..]);
                    if (size < 32) throw new InvalidDataException("Invalid MP3 APE tag.");
                    length -= size;
                    if ((tag[23] & 0x80) != 0) length -= 32;
                }
            }
            if (start >= length) throw new InvalidDataException("No MP3 audio frames.");
            var bytes = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                file.Position = start;
                ReadOnlySpan<byte> head = bytes.AsSpan(0, (int)Math.Min(bytes.Length, length - start));
                if (!Fill(file, bytes.AsSpan(0, head.Length))) throw new InvalidDataException("Truncated MP3 audio.");
                for (int i = 0; i < head.Length - 4; i++)
                {
                    if (head[i] != 255) continue;
                    var first = Mp3Frame(head, i);
                    if (first.Size == 0) continue;
                    var second = Mp3Frame(head, i + first.Size);
                    if (first.Rate != second.Rate || first.Samples != second.Samples)
                    {
                        if (i == 0) throw new InvalidDataException("Incomplete or inconsistent MP3 audio.");
                        continue;
                    }
                    var header = head.Slice(i, first.Size);
                    var index = header[first.Xing..];
                    bool xing = index.StartsWith("Xing"u8);
                    bool info = index.StartsWith("Info"u8);
                    uint frames = 0, size = 0;
                    int trim = 0;
                    if ((xing || info) && index.Length >= 12)
                    {
                        uint flags = BinaryPrimitives.ReadUInt32BigEndian(index[4..]);
                        if ((flags & 1) != 0) frames = BinaryPrimitives.ReadUInt32BigEndian(index[8..]);
                        if ((flags & 3) == 3 && index.Length >= 16) size = BinaryPrimitives.ReadUInt32BigEndian(index[12..]);
                        trim = Mp3Trim(index, flags);
                    }
                    else if (header.Length >= 54 && header[36..].StartsWith("VBRI"u8))
                    {
                        size = BinaryPrimitives.ReadUInt32BigEndian(header[46..]);
                        frames = BinaryPrimitives.ReadUInt32BigEndian(header[50..]);
                    }
                    long encodedBytes = length - start - i;
                    long samples = (long)frames * first.Samples;
                    long legacy = frames > 0 ? Micros(samples, first.Rate) :
                        first.Bitrate == second.Bitrate ? Micros(legacyEnd - start - i, first.Bitrate / 8) : 0;
                    if (size > encodedBytes) throw new InvalidDataException("Truncated MP3 recording.");
                    if (trim > 0 && (samples <= trim || samples > uint.MaxValue / 4))
                        throw new InvalidDataException("Invalid gapless MP3 length.");
                    // During migration only, an exact byte count and plausible gapless
                    // metadata avoid a second read of an unchanged recording.
                    if (migration && trim > 0 && size == encodedBytes)
                    {
                        int min = first.Samples / 8 * (first.Samples == 1152 ? 32000 : 8000) / first.Rate;
                        int max = first.Samples / 8 * (first.Samples == 1152 ? 320000 : 160000) / first.Rate + 1;
                        if (encodedBytes - first.Size >= (long)frames * min && encodedBytes - first.Size <= (long)frames * max)
                            return (legacy, Micros(samples - trim, first.Rate));
                    }
                    long physical = CountMp3Frames(file, bytes, start, length, i, first.Rate);
                    long expected = physical - (xing || info ? 1 : 0);
                    if (frames > expected || (trim > 0 && frames != expected))
                        throw new InvalidDataException("MP3 frame count does not match the recording.");
                    if (trim > 0) return (legacy, Micros(samples - trim, first.Rate));
                    // FMOD's accurate-time fallback skips Xing but counts the Info frame.
                    return (legacy, Micros((physical - (xing ? 1 : 0)) * first.Samples, first.Rate));
                }
                throw new InvalidDataException("No complete MP3 frame sequence.");
            }
            finally { ArrayPool<byte>.Shared.Return(bytes); }
        }

        private static T Export<T>(IntPtr module, string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));

        private static IntPtr OpenLibrary(string root, string relative, string error)
        {
            // Both roots come from the running game/plugin, never song metadata.
            if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root))
                throw new InvalidDataException(error);
            string path = Path.Combine(root, relative);
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                || !NativeLibrary.TryLoad(path, out var module)) throw new InvalidDataException(error);
            return module;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr OpenOpus([MarshalAs(UnmanagedType.LPWStr)] string file, out long frames, out int error);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void CloseOpus(IntPtr handle);

        private static long OpusDuration(string path)
        {
            const string missing = "The mod's Opus decoder is missing. Reinstall the complete package.";
            string root = PluginDirectory ?? Path.GetDirectoryName(typeof(SongImporter).Assembly.Location);
            var module = OpenLibrary(root, Path.Combine("Native", "StageTourOpusDecoder.dll"), missing);
            try
            {
                var open = Export<OpenOpus>(module, "stage_opus_open");
                var close = Export<CloseOpus>(module, "stage_opus_close");
                using var source = SngPackage.Container(path) == null ? null : new SngAudio(path, false);
                var handle = source == null ? open(path, out long frames, out int code)
                    : source.OpenDecoder(Export<SngAudio.StreamOpen>(module, "stage_opus_open_stream"), out frames, out code);
                if (handle == IntPtr.Zero)
                    throw new InvalidDataException(FormattableString.Invariant($"Could not read the Ogg Opus stream (decoder error {code})"));
                try
                {
                    if (frames <= 0) throw new InvalidDataException("The Ogg Opus stream has no audio frames");
                    return Micros(frames, 48000);
                }
                finally { close(handle); }
            }
            catch (EntryPointNotFoundException error) { throw new InvalidDataException(missing, error); }
            finally { NativeLibrary.Free(module); }
        }

        // This system has no output device and never touches the gameplay mixer.
        // Each import owns its native handles, even when scanning concurrently.
        private sealed class SilentFmod : IDisposable
        {
            private delegate int Create(out IntPtr system, uint version);
            private delegate int SetOutput(IntPtr system, int output);
            private delegate int Init(IntPtr system, int channels, uint flags, IntPtr extra);
            private delegate int CreateStream(IntPtr system, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
                uint mode, IntPtr info, out IntPtr sound);
            private delegate int GetLength(IntPtr sound, out uint frames, uint unit);
            private delegate int GetDefaults(IntPtr sound, out float frequency, IntPtr priority);
            private delegate int Release(IntPtr handle);
            private readonly CreateStream stream;
            private readonly GetLength length;
            private readonly GetDefaults defaults;
            private readonly Release releaseSound, releaseSystem;
            private IntPtr module, system;

            private static void Check(int result, string operation)
            {
                if (result == 19) throw new InvalidDataException("The bundled FMOD decoder could not read this audio format");
                if (result != 0)
                    throw new InvalidDataException(FormattableString.Invariant($"FMOD_{operation} failed with result {result}"));
            }

            internal SilentFmod(string game)
            {
                if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
                    throw new InvalidDataException("The bundled STAGE TOUR audio inspector requires 64-bit Windows");
                string relative = Path.Combine("StageTour_Data", "Plugins", "x86_64", "fmodstudio.dll");
                string missing = "Could not load the game's FMOD library: " + Path.Combine(game ?? "", relative);
                module = OpenLibrary(game, relative, missing);
                try
                {
                    releaseSystem = Export<Release>(module, "FMOD_System_Release");
                    releaseSound = Export<Release>(module, "FMOD_Sound_Release");
                    stream = Export<CreateStream>(module, "FMOD_System_CreateStream");
                    length = Export<GetLength>(module, "FMOD_Sound_GetLength");
                    defaults = Export<GetDefaults>(module, "FMOD_Sound_GetDefaults");
                    Check(Export<Create>(module, "FMOD_System_Create")(out system, 0x00020314), "System_Create");
                    Check(Export<SetOutput>(module, "FMOD_System_SetOutput")(system, 2), "System_SetOutput"); // NOSOUND
                    Check(Export<Init>(module, "FMOD_System_Init")(system, 8, 0, IntPtr.Zero), "System_Init");
                }
                catch (EntryPointNotFoundException error) { Dispose(); throw new InvalidDataException(missing, error); }
                catch { Dispose(); throw; }
            }

            internal unsafe long Duration(string path)
            {
                using var source = SngPackage.Container(path) == null ? null : new SngAudio(path, false);
                var callbacks = source?.Callbacks() ?? default;
                IntPtr sound = IntPtr.Zero;
                try
                {
                    Check(stream(system, source == null ? path : Path.GetFileName(path), 0x4000,
                        source == null ? IntPtr.Zero : (IntPtr)(&callbacks), out sound), "System_CreateStream"); // ACCURATETIME
                    Check(length(sound, out uint frames, 2), "Sound_GetLength"); // PCM frames
                    Check(defaults(sound, out float rate, IntPtr.Zero), "Sound_GetDefaults");
                    if (frames == 0 || !(rate > 0)) throw new InvalidDataException("FMOD returned an empty audio stream");
                    return Micros(frames, rate);
                }
                finally { if (sound != IntPtr.Zero) Check(releaseSound(sound), "Sound_Release"); }
            }

            public void Dispose()
            {
                if (system != IntPtr.Zero) { releaseSystem(system); system = IntPtr.Zero; }
                if (module != IntPtr.Zero) { NativeLibrary.Free(module); module = IntPtr.Zero; }
            }
        }
    }
}
