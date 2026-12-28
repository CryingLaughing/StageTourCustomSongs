using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Fields = System.Collections.Generic.Dictionary<string, string>;
using JsonMap = System.Collections.Generic.Dictionary<string, object>;
using AudioPaths = System.Collections.Generic.Dictionary<string, string[]>;

namespace StageTourCustomSongs;

internal static partial class SongImporter
{
    internal sealed record Package(string Id, Dictionary<string, byte[]> Files, int Skipped);
    internal sealed record Prepared(string Fingerprint, Package Package, List<string> Warnings, string ChartName, string Checksum);

    internal static string ReadLegacyText(string path)
    {
        // Bound allocations on the game heap if a mislabeled audio file is passed as text.
        using var input = SngPackage.Open(path);
        if (input.Length > 64L * 1024 * 1024)
            throw new InvalidDataException($"{Path.GetFileName(path)} exceeds the 64 MiB text chart limit.");
        using var reader = new BinaryReader(input);
        return DecodeLegacyText(reader.ReadBytes((int)input.Length), path);
    }

    private static string DecodeLegacyText(byte[] bytes, string path)
    {
        try
        {
            if (bytes.Length >= 2 && ((bytes[0] == 0xff && bytes[1] == 0xfe) || (bytes[0] == 0xfe && bytes[1] == 0xff)))
                return new UnicodeEncoding(bytes[0] == 0xfe, false, true).GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf)
                return new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
            string text = DecodeMidiText(bytes);
            // MIDI tolerates undefined Windows-1252 bytes. A text chart only permits
            // the replacement character if it was literally encoded in UTF-8.
            if (text.Contains('\ufffd')) return new UTF8Encoding(false, true).GetString(bytes);
            return text;
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} could not be decoded as UTF-8 or Windows-1252", error);
        }
    }

    private static Fields ParseSongIni(string text, string path)
    {
        var sections = new Dictionary<string, Fields>(StringComparer.Ordinal);
        Fields current = null;
        string key = null;
        int indent = 0, blank = 0, number = 0;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is string raw)
        {
            number++;
            string line = raw.Trim();
            if (line.Length == 0) { blank++; continue; }
            if (line[0] is '#' or ';' || line.StartsWith("//", StringComparison.Ordinal)) continue;
            int depth = raw.Length - raw.TrimStart().Length;
            if (key != null && depth > indent)
            {
                current[key] += new string('\n', blank + 1) + line;
                blank = 0;
                continue;
            }
            indent = depth;
            blank = 0;
            int end = line.LastIndexOf(']');
            if (line[0] == '[' && end > 1)
            {
                string name = line[1..end];
                if (!sections.TryGetValue(name, out current)) sections[name] = current = new Fields();
                key = null;
                continue;
            }
            int sep = line.IndexOfAny(new[] { '=', ':' });
            if (current == null || sep < 1)
                throw new InvalidDataException(FormattableString.Invariant($"{path}, line {number}: invalid song.ini entry {line}"));
            key = line[..sep].TrimEnd().ToLowerInvariant();
            current[key] = line[(sep + 1)..].Trim();
        }
        var songs = sections.Where(pair => pair.Key.Equals("song", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (songs.Length != 1) throw new InvalidDataException("song.ini must contain one [song] section");
        var result = sections.GetValueOrDefault("DEFAULT") ?? new Fields();
        foreach (var pair in songs[0].Value) result[pair.Key] = pair.Value;
        return result.ToDictionary(pair => pair.Key, pair => pair.Value.Trim().Trim('"'));
    }

    private static Fields ReadSongIni(string path, List<string> warnings)
    {
        if (SngPackage.Container(path) == null && !File.Exists(path)) throw new InvalidDataException("Missing song.ini in the song folder");
        string text = ReadLegacyText(path);
        try { return ParseSongIni(text, path); }
        catch (InvalidDataException)
        {
            var lines = Regex.Split(text.TrimEnd(), @"\r\n?|\n");
            string warning;
            if (lines[0].Trim().Equals("[song", StringComparison.OrdinalIgnoreCase))
            {
                lines[0] = "[song]";
                warning = "Read an incomplete [song] header in song.ini.";
            }
            else
            {
                string previous = lines.SkipLast(1).LastOrDefault(line => !string.IsNullOrWhiteSpace(line)) ?? "";
                if (!Regex.IsMatch(previous, @"^\s*loading_phrase\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                    || !Regex.IsMatch(lines[^1].Trim(), @"^(?:\\|[^\[\]=:]+[.!?])\z")) throw;
                lines = lines[..^1];
                warning = "Ignored a trailing line of loading_phrase text in song.ini.";
            }
            var result = ParseSongIni(string.Join("\n", lines), path);
            warnings.Add(warning);
            return result;
        }
    }

    // These bytes are also input to the cache and score hashes. Match json.dumps
    // with ensure_ascii=False, two spaces per level and one final LF on Windows.
    internal static byte[] JsonContent(object value)
    {
        var output = new StringBuilder();
        void Quoted(string text)
        {
            output.Append('"');
            foreach (char c in text)
            {
                switch (c)
                {
                    case '"': output.Append("\\\""); break;
                    case '\\': output.Append("\\\\"); break;
                    case '\n': output.Append("\\n"); break;
                    case '\r': output.Append("\\r"); break;
                    case '\t': output.Append("\\t"); break;
                    case '\f': output.Append("\\f"); break;
                    case '\b': output.Append("\\b"); break;
                    default:
                        if (c < ' ') output.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else output.Append(c);
                        break;
                }
            }
            output.Append('"');
        }
        void Write(object item, int depth)
        {
            bool any = false;
            void Next(string name, object child)
            {
                if (any) output.Append(',');
                any = true;
                output.Append('\n').Append(' ', 2 * (depth + 1));
                if (name != null) { Quoted(name); output.Append(": "); }
                Write(child, depth + 1);
            }
            void Close(char c)
            {
                if (any) output.Append('\n').Append(' ', 2 * depth);
                output.Append(c);
            }
            switch (item)
            {
                case null: output.Append("null"); break;
                case string text: Quoted(text); break;
                case bool flag: output.Append(flag ? "true" : "false"); break;
                case double or float:
                    string number = ((IFormattable)item).ToString("R", CultureInfo.InvariantCulture).Replace('E', 'e');
                    output.Append(number);
                    if (!number.Contains('.') && !number.Contains('e') && char.IsDigit(number[^1])) output.Append(".0");
                    break;
                case JsonValue node:
                    if (node.TryGetValue<JsonElement>(out var parsed)) Write(parsed, depth);
                    else Write(node.GetValue<object>(), depth);
                    break;
                case JsonElement element:
                    switch (element.ValueKind)
                    {
                        case JsonValueKind.String: Quoted(element.GetString()); break;
                        case JsonValueKind.Object:
                            output.Append('{');
                            foreach (var property in element.EnumerateObject()) Next(property.Name, property.Value);
                            Close('}');
                            break;
                        case JsonValueKind.Array:
                            output.Append('[');
                            foreach (var child in element.EnumerateArray()) Next(null, child);
                            Close(']');
                            break;
                        default: output.Append(element.GetRawText()); break;
                    }
                    break;
                case JsonObject map:
                    output.Append('{');
                    foreach (var pair in map) Next(pair.Key, pair.Value);
                    Close('}');
                    break;
                case IDictionary dictionary:
                    output.Append('{');
                    foreach (DictionaryEntry pair in dictionary) Next((string)pair.Key, pair.Value);
                    Close('}');
                    break;
                case IEnumerable sequence:
                    output.Append('[');
                    foreach (object child in sequence) Next(null, child);
                    Close(']');
                    break;
                case IFormattable numberValue: output.Append(numberValue.ToString(null, CultureInfo.InvariantCulture)); break;
                default: Write(JsonSerializer.SerializeToElement(item), depth); break;
            }
        }
        Write(value, 0);
        return Encoding.UTF8.GetBytes(output.Append('\n').ToString());
    }

    private static string SongIdentifier(Fields ini, string artist, string title, string folder, string previousId)
    {
        string id = ini.GetValueOrDefault("id");
        if (!string.IsNullOrEmpty(id))
        {
            if (!Regex.IsMatch(id, @"^custom_[a-z0-9][a-z0-9_]{0,55}\z"))
                throw new InvalidDataException("song.ini id must start with custom_ and use lowercase ASCII letters, numbers or underscores");
            return id;
        }
        if (!string.IsNullOrEmpty(previousId)) return previousId;
        static string Fold(string s) => s.ToLowerInvariant().Replace("ß", "ss").Replace("İ", "i\u0307").Replace('ς', 'σ');
        string key = (Fold(artist) + "\0" + Fold(title)).Normalize(NormalizationForm.FormKC);
        string ascii = new string(key.Normalize(NormalizationForm.FormKD).Where(c => c < 128).ToArray());
        string slug = Regex.Replace(ascii, "[^a-z0-9]+", "_").Trim('_');
        if (slug.Length > 40) slug = slug[..40].TrimEnd('_');
        if (slug.Length == 0) slug = "song";
        return "custom_" + slug + "_" + Sha256(Encoding.UTF8.GetBytes(key + "\0" + PathKey(folder)))[..10];
    }

    private static string ChartAuthor(Fields ini, Fields chart, string artist)
    {
        const string tag = @"</?(?:color|size|font|cspace|mark|b|i|u|s)(?:[=\s][^<>]*)?";
        const RegexOptions flags = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        foreach (string credit in new[] { ini.GetValueOrDefault("charter"), ini.GetValueOrDefault("frets"), chart.GetValueOrDefault("charter") })
        {
            if (string.IsNullOrEmpty(credit)) continue;
            string name = credit;
            if (credit.Contains('<'))
            {
                if (Regex.IsMatch(credit, tag + "$", flags)) continue;
                name = Regex.Replace(credit, tag + ">", "", flags);
            }
            name = Regex.Replace(name.Trim(), @"\s+", " ").ToLowerInvariant();
            if (name is not ("" or "unknown" or "unknown charter" or "unknown author" or "rbn unknown author")) return credit;
        }
        return artist;
    }

    private static string PackageHash(byte[] data) => Convert.ToBase64String(MD5.HashData(data));

    internal const int MaxPreviewLengthMs = 45_000;

    internal static (int Start, int End) PreviewRange(long start, long end, long durationMs)
    {
        const int defaultLength = 20_000;
        const int minimumLength = 250;
        if (durationMs is <= 0 or > int.MaxValue)
            throw new InvalidDataException("Invalid recording length for the song preview.");
        if (start < 0 || start >= durationMs) start = 0;
        // A start just before EOF would otherwise leave only a click or silence.
        if (durationMs - start < minimumLength)
            return ((int)Math.Max(0, durationMs - defaultLength), (int)durationMs);
        if (end < start + minimumLength) end = start + defaultLength;
        return ((int)start, (int)Math.Min(durationMs, Math.Min(end, start + MaxPreviewLengthMs)));
    }

    // Apply the same bounds to older manifests in memory before publishing the catalog.
    internal static void NormalizePreview(JsonObject entry, long durationMs)
    {
        if (entry["Chart"] is not JsonObject chart || durationMs is <= 0 or > int.MaxValue) return;
        static long Time(JsonNode node)
        {
            if (node is not JsonValue value) return 0;
            if (value.TryGetValue<int>(out var ms)) return ms;
            return value.TryGetValue<long>(out var wide) && wide is >= 0 and <= int.MaxValue ? wide : 0;
        }
        var (start, end) = PreviewRange(Time(chart["PreviewStart"]), Time(chart["PreviewEnd"]), durationMs);
        chart["PreviewStart"] = start;
        chart["PreviewEnd"] = end;
    }

    private static (string Id, JsonMap Entry) ManifestEntry(Fields ini, Fields chart, byte[] data, byte[] audio,
        long size, long duration, double bpm, Dictionary<string, string[]> parts, string folder, string previousId)
    {
        string Field(string key, string fallback = null) =>
            !string.IsNullOrEmpty(ini.GetValueOrDefault(key)) ? ini[key] :
            !string.IsNullOrEmpty(chart.GetValueOrDefault(key)) ? chart[key] : fallback;
        long Preview(string key, string other)
        {
            string value = ini.GetValueOrDefault(key);
            bool fromIni = !string.IsNullOrEmpty(value);
            if (!fromIni) value = chart.GetValueOrDefault(other);
            if (decimal.TryParse(value?.Replace("_", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal time)
                && time >= 0 && time <= int.MaxValue)
            {
                if (!fromIni) time *= 1000;
                if (time <= int.MaxValue) return (long)decimal.Round(time);
            }
            return 0;
        }
        string title = Field("name"), artist = Field("artist");
        if (title == null || artist == null) throw new InvalidDataException("Set a name and artist in song.ini or in the chart's [Song] section");
        string year = Regex.Match(Field("year", ""), @"\b\d{4}\b").Value;
        var (start, end) = PreviewRange(Preview("preview_start_time", "previewstart"),
            Preview("preview_end_time", "previewend"), duration);
        string id = SongIdentifier(ini, artist, title, folder, previousId);
        var song = new JsonMap
        {
            ["Name"] = title,
            ["Artist"] = artist,
            ["Album"] = Field("album", title),
            ["Genre"] = Field("genre", "Other"),
            ["Year"] = year.Length == 0 ? 0 : int.Parse(year, CultureInfo.InvariantCulture),
            ["SongLength"] = duration,
            ["BPM"] = bpm
        };
        string track = ini.GetValueOrDefault("album_track");
        if (string.IsNullOrEmpty(track)) track = ini.GetValueOrDefault("track");
        if (int.TryParse(track, NumberStyles.None, CultureInfo.InvariantCulture, out int index)) song["AlbumTrack"] = index;
        var difficulty = new JsonMap { ["Band"] = 0 };
        foreach (var (part, levels) in parts)
        {
            var group = new JsonMap();
            if (part == "Vocals") group["Rating"] = 0.0;
            else foreach (string level in levels)
                {
                    string name = level == "expert_plus" ? "ExpertPlus" : char.ToUpperInvariant(level[0]) + level[1..];
                    group[name] = new JsonMap { ["Rating"] = part is "Drums" or "ProDrums" ? 0 : 1 };
                }
            difficulty[part] = group;
        }
        return (id, new JsonMap
        {
            ["Song"] = song,
            ["Chart"] = new JsonMap
            {
                ["Author"] = ChartAuthor(ini, chart, artist),
                ["PreviewStart"] = start,
                ["PreviewEnd"] = end,
                ["AudioStart"] = 0,
                ["FileSize"] = data.Length + size,
                ["ChartHash"] = PackageHash(data),
                ["AudioHash"] = PackageHash(audio)
            },
            ["Difficulty"] = difficulty,
            ["Credits"] = new JsonMap()
        });
    }

    private sealed record AudioIdentity(JsonMap Entries, long Size);

    private static AudioIdentity AudioFileIdentity(AudioPaths sources, string rebase = null)
    {
        var entries = new JsonMap();
        long total = 0;
        foreach (var (stem, paths) in sources)
        {
            var files = new object[paths.Length][];
            for (int i = 0; i < paths.Length; i++)
            {
                if (SngPackage.Container(paths[i]) is string package)
                {
                    using var lease = SngPackage.Acquire(package);
                    var name = Path.GetFileName(paths[i]);
                    var entry = lease.Source.Get(name);
                    total += entry.Length;
                    files[i] = new object[] { rebase == null ? paths[i] : Path.Combine(rebase, name),
                        entry.Length, lease.Source.Modified };
                    continue;
                }
                var file = new FileInfo(paths[i]);
                long size = file.Length;
                total += size;
                long modified = checked((file.LastWriteTimeUtc.Ticks - DateTime.UnixEpoch.Ticks) * 100L);
                files[i] = new object[] { rebase == null ? paths[i] : Path.Combine(rebase, file.Name), size, modified };
            }
            entries[stem] = IsSplit(stem, paths) ? files : files[0];
        }
        return new AudioIdentity(entries, total);
    }

    private static string SourceFingerprint(string[] dependencies, AudioIdentity audio, Fields checksums = null)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            foreach (string path in dependencies)
            {
                string name = Path.GetFileName(path);
                digest.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
                using var stream = SngPackage.Open(path);
                using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var md5 = checksums != null && name is "notes.chart" or "notes.mid"
                    ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
                int count;
                while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
                {
                    content.AppendData(buffer, 0, count);
                    md5?.AppendData(buffer, 0, count);
                }
                if (md5 != null) checksums[name] = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
                digest.AppendData(content.GetHashAndReset());
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
        digest.AppendData(JsonContent(audio.Entries));
        return Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
    }

    private static bool MatchesRelocatedSource(JsonObject record, string origin, string customRoot, string[] dependencies, AudioPaths paths)
    {
        string id = RecordIdentifier(record);
        if (id == null || customRoot == null || !SourceMissing(origin)) return false;
        string original;
        try
        {
            // Cache keys are lowercased. Restore the spelling actually used in the original fingerprint.
            var file = Path.Combine(customRoot, id, "audio.sources.json");
            using var json = JsonDocument.Parse(File.ReadAllBytes(file));
            var entries = json.RootElement.EnumerateObject();
            if (!entries.MoveNext()) return false;
            var first = entries.Current.Value;
            if (first.ValueKind == JsonValueKind.Array)
            {
                if (first.GetArrayLength() == 0) return false;
                first = first[0];
            }
            original = Path.GetDirectoryName(first.GetString());
            if (string.IsNullOrEmpty(original) || !Path.IsPathFullyQualified(original) || PathKey(original) != origin) return false;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or IOException or
            UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
        return SourceFingerprint(dependencies, AudioFileIdentity(paths, original)) == record["fingerprint"]?.ToString();
    }

    private static bool SongInputError(Exception error) => error is InvalidDataException or IOException or
        UnauthorizedAccessException or FormatException or OverflowException or ArgumentException;

    private static InvalidDataException BothChartsFailed(Exception midiError, Exception textError) =>
        new($"notes.mid failed ({midiError.Message}); notes.chart also failed ({textError.Message})", textError);

    private static SourceChart TextFallback(string chartPath, Exception midiError)
    {
        SourceChart text;
        try { text = SourceChart.FromText(ReadLegacyText(chartPath)); }
        catch (Exception error) when (SongInputError(error)) { throw BothChartsFailed(midiError, error); }
        text.Warn("Using notes.chart after notes.mid failed: " + midiError.Message);
        return text;
    }

    internal static Prepared PrepareImport(string folder, string backing, JsonObject record, string game,
        bool reuse = false, string origin = null, string customRoot = null)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        using var archive = SngPackage.IsPackage(folder) ? SngPackage.Acquire(folder) : null;
        if (archive == null && !Directory.Exists(folder)) throw new InvalidDataException("Pass the song folder containing song.ini and notes.chart or notes.mid");
        string iniFile = Path.Combine(folder, "song.ini");
        var warnings = new List<string>();
        var ini = ReadSongIni(iniFile, warnings);
        string chartPath = Path.Combine(folder, "notes.chart"), midiPath = Path.Combine(folder, "notes.mid");
        // Clone Hero selects one file per folder. Never mix tracks across independent tempo maps.
        bool midi = SngPackage.Exists(midiPath), text = SngPackage.Exists(chartPath);
        if (!midi && !text) throw new InvalidDataException("Missing notes.chart or notes.mid in the song folder");
        string selected = midi ? midiPath : chartPath;
        SourceChart source;
        try { source = midi ? ReadMidi(midiPath, ini) : SourceChart.FromText(ReadLegacyText(chartPath)); }
        catch (Exception error) when (midi && text && SongInputError(error))
        {
            selected = chartPath;
            source = TextFallback(chartPath, error);
        }
        foreach (string warning in warnings) source.Warn(warning);
        var paths = SelectAudioSources(folder, source, backing, game);
        var identity = AudioFileIdentity(paths);
        bool both = midi && text;
        // Keep fingerprint order independent of which chart is playable.
        string[] dependencies = both ? new[] { iniFile, chartPath, midiPath } : new[] { iniFile, selected };
        if (origin != null && !MatchesRelocatedSource(record, origin, customRoot, dependencies, paths)) return null;
        // Fingerprint the initial selection even if compilation later falls back to text
        // or another audio encoding. The duplicate index uses the final chart's raw MD5.
        var checksums = new Fields();
        string fingerprint = SourceFingerprint(dependencies, identity, checksums);
        string name = Path.GetFileName(selected);
        if (reuse && !both && record?["fingerprint"]?.ToString() == fingerprint
            && (record["drum_reader_version"]?.ToString() == DrumReaderVersion.ToString(CultureInfo.InvariantCulture) || !source.HasDrums)
            && !IgnoredAudio(record) && source.Warnings.Where(s => s.StartsWith("Ignored split drum audio:", StringComparison.Ordinal))
                .All(warning => record["chart_warnings"] is JsonArray old && old.Any(node => node?.ToString() == warning)))
            return new Prepared(fingerprint, null, new List<string>(), name, checksums[name]);

        string previousId = RecordIdentifier(record);
        Package package;
        try
        {
            package = CompilePackage(source, ini, selected, paths, identity, game, previousId, backing);
        }
        catch (SongCompileFailure error)
        {
            if (selected != midiPath || !both) throw new InvalidDataException(error.Message, error.InnerException);
            var fallback = TextFallback(chartPath, error);
            try
            {
                var audio = SelectAudioSources(folder, fallback, backing, game);
                package = CompilePackage(fallback, ini, chartPath, audio, AudioFileIdentity(audio), game, previousId, backing);
            }
            catch (BackingChoiceException) { throw; }
            catch (Exception textError) when (textError is SongCompileFailure || SongInputError(textError))
            {
                throw BothChartsFailed(error, textError);
            }
            foreach (string warning in fallback.Warnings) source.Warn(warning);
            name = Path.GetFileName(chartPath);
        }
        return new Prepared(fingerprint, package, source.Warnings, name, checksums[name]);
    }

    // Only compilation errors trigger a second chart choice. Audio and metadata
    // errors belong to the song itself and must reach the scanner unchanged.
    private sealed class SongCompileFailure : Exception
    {
        internal SongCompileFailure(Exception reason) : base(reason.Message, reason) { }
    }

    private static Package CompilePackage(SourceChart source, Fields ini, string chartFile, AudioPaths paths,
        AudioIdentity identity, string game, string previousId, string backing)
    {
        string folder = Path.GetDirectoryName(chartFile);
        var (playable, durations, splitError) = ReadableStems(source, folder, paths, game, backing);
        if (paths.Count != playable.Count || paths.Any(p => !playable.TryGetValue(p.Key, out var files) || !files.SequenceEqual(p.Value)))
        {
            paths = playable;
            identity = AudioFileIdentity(paths);
        }
        long audioUs = durations.Where(p => p.Key is not ("crowd" or "count-in" or "backing-vocals"))
            .Select(p => p.Value).DefaultIfEmpty(durations.GetValueOrDefault("backing-vocals")).Max();
        if (audioUs == 0 && !string.IsNullOrEmpty(splitError)) throw new InvalidDataException(splitError);
        long duration = (long)Math.Round(audioUs / 1000.0);
        if (duration <= 0 || duration > int.MaxValue)
            throw new InvalidDataException("Original song duration is outside the game's signed 32-bit millisecond range");
        bool midi = Path.GetExtension(chartFile).Equals(".mid", StringComparison.OrdinalIgnoreCase);
        var options = midi ? ini.Where(p => p.Key is not ("hopo_frequency" or "hopofreq" or "eighthnote_hopo"))
            .ToDictionary(p => p.Key, p => p.Value) : ini;
        (byte[] Data, Dictionary<string, string[]> Parts, double Bpm, int Skipped) compiled;
        try { compiled = source.Compile(audioUs, options); }
        catch (Exception error) when (error is InvalidDataException or FormatException or OverflowException or ArgumentException)
        {
            throw new SongCompileFailure(error);
        }
        var (data, parts, bpm, skipped) = compiled;
        var (id, entry) = ManifestEntry(ini, source.Metadata, data, JsonContent(identity.Entries), identity.Size, duration,
            bpm, parts, folder, previousId);
        var manifest = new JsonMap { ["Source"] = "Base", ["Songs"] = new JsonMap { [id] = entry }, ["Genres"] = new JsonMap() };
        byte[] power = null;
        if (source.PowerVariants is { Count: > 0 })
        {
            var variants = source.PowerVariants.ToDictionary(p => p.Key, p => Convert.ToBase64String(DeltaSeries(p.Value)));
            byte[] bytes = JsonContent(variants);
            if (bytes.Length <= 768 * 1024) { manifest["PowerByDifficulty"] = variants; power = bytes; }
            else source.Warn("Using shared power phrases because the difficulty lists exceed the manifest limit.");
        }
        if (source.GameplayEndUs != audioUs)
        {
            manifest["GameplayEndMs"] = (source.GameplayEndUs + 999) / 1000;
            long extra = source.GameplayEndUs - audioUs;
            if (extra > 3000000)
                source.Warn(FormattableString.Invariant($"Chart extends {extra / 1000000.0:F2} seconds past the audio. Check the recording if unexpected."));
        }
        var scoring = WithoutAnimation(data);
        bool hasVocals = parts.ContainsKey("Vocals");
        if (hasVocals && parts.Count > 1)
        {
            manifest["InstrumentalChartHash"] = PackageHash(WithoutVocals(source.PrePercussionChart ?? scoring));
            byte[] vocals = source.PreSoloChart ?? scoring;
            if (!vocals.AsSpan().SequenceEqual(data)) manifest["VocalChartHash"] = PackageHash(vocals);
        }
        else if (!scoring.AsSpan().SequenceEqual(data)) manifest["InstrumentalChartHash"] = PackageHash(scoring);
        byte[] prior = source.PrePercussionChart != null ? source.PrePercussionSoloChart : source.PreSoloChart;
        if (prior != null && parts.Keys.Any(p => p is not ("LeadGuitar" or "Vocals")))
            manifest["NonLeadInstrumentalChartHash"] = PackageHash(hasVocals ? WithoutVocals(prior) : prior);
        if (power != null)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            hash.AppendData(scoring);
            hash.AppendData(power);
            manifest["InstrumentalChartHash"] = Convert.ToBase64String(hash.GetHashAndReset());
        }
        var audioMap = new JsonMap();
        foreach (var (stem, files) in paths) audioMap[stem] = IsSplit(stem, files) ? files : files[0];
        return new Package(id, new Dictionary<string, byte[]>
        {
            ["manifest.json"] = JsonContent(manifest),
            ["chart.stsg"] = data,
            ["audio.sources.json"] = JsonContent(audioMap)
        }, skipped);
    }

    internal static void PreserveScoreRevisions(string target, string identifier, Dictionary<string, byte[]> files, bool sameSource)
    {
        var previous = JsonNode.Parse(File.ReadAllBytes(Path.Combine(target, "manifest.json")))?.AsObject();
        var current = JsonNode.Parse(files["manifest.json"])?.AsObject();
        if (previous == null || current == null) throw new InvalidDataException("Invalid song manifest");
        if (!sameSource)
        {
            var oldPower = previous["PowerByDifficulty"]?.AsObject();
            var newPower = current["PowerByDifficulty"]?.AsObject();
            if (oldPower?.Count != newPower?.Count || (oldPower != null && oldPower.Any(pair =>
                !newPower.ContainsKey(pair.Key) || pair.Value?.ToString() != newPower[pair.Key]?.ToString()))) return;
            if (!WithoutAnimation(File.ReadAllBytes(Path.Combine(target, "chart.stsg"))).AsSpan()
                .SequenceEqual(WithoutAnimation(files["chart.stsg"]))) return;
        }
        (string Vocals, string Lead, string Other) Revisions(JsonObject manifest)
        {
            string chart = manifest["Songs"]?[identifier]?["Chart"]?["ChartHash"]?.GetValue<string>()
                ?? throw new InvalidDataException("Missing ChartHash in song manifest");
            string lead = manifest["InstrumentalChartHash"]?.GetValue<string>() ?? chart;
            return (manifest["VocalChartHash"]?.GetValue<string>() ?? chart, lead,
                manifest["NonLeadInstrumentalChartHash"]?.GetValue<string>() ?? lead);
        }
        var revisions = Revisions(previous);
        if (revisions == Revisions(current)) return;
        current["InstrumentalChartHash"] = revisions.Lead;
        if (current["Songs"][identifier]["Difficulty"].AsObject().ContainsKey("Vocals")) current["VocalChartHash"] = revisions.Vocals;
        if (revisions.Other != revisions.Lead || current.ContainsKey("NonLeadInstrumentalChartHash"))
            current["NonLeadInstrumentalChartHash"] = revisions.Other;
        files["manifest.json"] = JsonContent(current);
    }
}
