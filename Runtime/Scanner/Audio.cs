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
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            if (AudioRank(path) < 0 || !File.Exists(path)) continue;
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

    private sealed class AudioInspector : IDisposable
    {
        private readonly string game;
        private SilentFmod fmod;

        internal AudioInspector(string game) => this.game = game;
        public void Dispose() => fmod?.Dispose();

        // Ordinary imports use container metadata. Comparisons between competing
        // song.* files use the decoder to avoid preferring a damaged encode.
        internal long Duration(string path, bool compare = false)
        {
            bool opus = false;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            bool quick = !compare || string.IsNullOrEmpty(game);
            if (quick || ext is ".ogg" or ".opus")
            {
                using var file = File.OpenRead(path);
                long duration = ext switch
                {
                    ".wav" => WaveDuration(file),
                    ".aiff" or ".aif" => AiffDuration(file),
                    ".flac" => FlacDuration(file),
                    ".mp3" => Mp3Duration(file),
                    ".ogg" or ".opus" => OggDuration(file, quick, out opus),
                    _ => 0
                };
                if (duration > 0) return duration;
            }
            if (opus) return OpusDuration(path);
            return (fmod ??= new SilentFmod(game)).Duration(path);
        }

        private static long Micros(double frames, double rate) => frames > 0 && rate > 0
            ? checked((long)Math.Round(frames * 1_000_000 / rate)) : 0;

        private static bool Fill(Stream file, Span<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                int count = file.Read(bytes);
                if (count == 0) return false;
                bytes = bytes[count..];
            }
            return true;
        }

        private static long WaveDuration(Stream file)
        {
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
                    frameBytes = channels * ((bits + 7L) / 8);
                }
                else if (header.StartsWith("data"u8))
                {
                    if (frameBytes == 0 || rate == 0) return 0;
                    long frames = Math.Min(size, file.Length - start) / frameBytes;
                    if (frames <= 0) throw new InvalidDataException("The WAV file contains no complete audio frames");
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

        private static long Mp3Duration(Stream file)
        {
            Span<byte> tag = stackalloc byte[10];
            long start = 0, length = file.Length;
            if (Fill(file, tag) && tag.StartsWith("ID3"u8))
            {
                start = 10 + (tag[6] << 21) + (tag[7] << 14) + (tag[8] << 7) + tag[9];
                if (tag[3] == 4 && (tag[5] & 16) != 0) start += 10;
            }
            if (start >= length) return 0;
            var bytes = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                file.Position = start;
                ReadOnlySpan<byte> head = bytes.AsSpan(0, (int)Math.Min(65536, length - start));
                if (!Fill(file, bytes.AsSpan(0, head.Length))) return 0;
                if (length >= 128)
                {
                    file.Position = length - 128;
                    if (Fill(file, tag[..3]) && tag.StartsWith("TAG"u8)) length -= 128;
                }
                for (int i = 0; i < head.Length - 4; i++)
                {
                    if (head[i] != 255) continue;
                    var first = Mp3Frame(head, i);
                    if (first.Size == 0) continue;
                    var second = Mp3Frame(head, i + first.Size);
                    if (first.Rate != second.Rate || first.Samples != second.Samples) continue;
                    int xing = i + first.Xing;
                    if (xing + 12 <= head.Length && (head[xing..].StartsWith("Xing"u8) || head[xing..].StartsWith("Info"u8))
                        && (BinaryPrimitives.ReadUInt32BigEndian(head[(xing + 4)..]) & 1) != 0)
                    {
                        uint count = BinaryPrimitives.ReadUInt32BigEndian(head[(xing + 8)..]);
                        if (count > 0) return Micros((long)count * first.Samples, first.Rate);
                    }
                    if (i + 54 <= head.Length && head[(i + 36)..].StartsWith("VBRI"u8))
                    {
                        uint count = BinaryPrimitives.ReadUInt32BigEndian(head[(i + 50)..]);
                        if (count > 0) return Micros((long)count * first.Samples, first.Rate);
                    }
                    if (first.Bitrate != second.Bitrate) return 0;
                    return Micros(length - start - i, first.Bitrate / 8);
                }
                return 0;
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
                var handle = open(path, out long frames, out int code);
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

            internal long Duration(string path)
            {
                IntPtr sound = IntPtr.Zero;
                try
                {
                    Check(stream(system, path, 0x4000, IntPtr.Zero, out sound), "System_CreateStream"); // ACCURATETIME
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
